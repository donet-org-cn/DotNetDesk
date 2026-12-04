"use strict";
const byId = id => document.getElementById(id);
const base = location.pathname.replace(/\/?$/,"/");
let timer, uploadControl, capture, generation = 0, polling = false;
async function list() {
  if (polling) return; polling = true;
  try {
    const data = await transferList(base);
    byId("peer-controls").hidden = false; byId("peer-state").textContent = "已连接到远程桌面会话。";
    showDownloadList(byId("peer-list"),base,data.files); byId("peer-empty").hidden = !!data.files.length;
    byId("sound-share").hidden = !data.audioAllowed;
  } finally { polling = false; }
}
function lost(e) {
  byId("peer-state").textContent = e.message;
  if (!e.ended) return;
  byId("peer-controls").hidden = true;
  clearInterval(timer); stopAudio(); uploadControl?.abort();
}
(async () => {
  const key = location.hash.slice(1);
  if (key) { await joinTransfer(base,key); history.replaceState(null,"",base); }
  timer = setInterval(() => list().catch(lost),2000); await list();
})().catch(lost);
byId("peer-choose").onclick = () => byId("peer-picker").click();
byId("peer-cancel").onclick = () => uploadControl?.abort();
byId("peer-picker").onchange = async e => {
  const files = Array.from(e.target.files); e.target.value = "";
  if (!files.length || uploadControl) return;
  uploadControl = new AbortController(); byId("peer-choose").disabled = true;
  const bar = byId("peer-progress"); bar.hidden = byId("peer-cancel").hidden = false;
  try {
    for (const f of files) {
      bar.max = Math.max(1,f.size); bar.value = 0; byId("peer-result").textContent = "正在发送 " + f.name;
      await uploadOne(base,f,uploadControl.signal,n => {bar.value = n;});
    }
    byId("peer-result").textContent = "已发送 " + files.length + " 个文件，对方可在“文件与声音”下载。";
  } catch (err) { byId("peer-result").textContent = err.message; }
  finally { uploadControl = null; bar.hidden = byId("peer-cancel").hidden = true; byId("peer-choose").disabled = false; }
};
function stopAudio(message = "") {
  generation++;
  const old = capture; capture = null;
  if (old) {
    old.node?.disconnect(); old.source?.disconnect(); old.gain?.disconnect();
    if (old.ws) { old.ws.onclose = null; old.ws.close(); }
    old.stream?.getTracks().forEach(t => t.stop());
    if (old.ctx) { old.ctx.onstatechange = null; old.ctx.close().catch(() => {}); }
  }
  byId("resume-sound").hidden = true;
  byId("share-sound").textContent = "开始共享声音"; byId("share-status").textContent = message;
}
function captureState(current) {
  if (capture !== current || !current.node) return;
  const running = current.ctx.state === "running";
  byId("resume-sound").hidden = running;
  byId("share-status").textContent = running ? "正在共享所选来源的声音。" : "浏览器已暂停，请点“启用音频采集”。";
}
byId("resume-sound").onclick = () => {
  const current = capture;
  if (current?.ctx) current.ctx.resume().then(() => captureState(current),() => captureState(current));
};
async function captureNode(ctx,emit) {
  if (ctx.audioWorklet && window.AudioWorkletNode) {
    let timeout;
    try {
      await Promise.race([ctx.audioWorklet.addModule("/audio-capture.js"),new Promise((_,reject) => {
        timeout = setTimeout(() => reject(Error("音频处理器启动超时。")),2500);
      })]);
      const node = new AudioWorkletNode(ctx,"desk-pcm");
      node.port.onmessage = e => emit(e.data);
      return node;
    } catch (e) { if (!ctx.createScriptProcessor || ctx.state === "closed") throw e; }
    finally { clearTimeout(timeout); }
  }
  if (!ctx.createScriptProcessor) throw Error("此浏览器无法采集共享音轨。");
  const node = ctx.createScriptProcessor(1024,2,1);
  node.onaudioprocess = e => {
    const input = e.inputBuffer, left = input.getChannelData(0), right = input.numberOfChannels > 1 ? input.getChannelData(1) : left;
    const pcm = new Int16Array(left.length * 2);
    for (let i = 0; i < left.length; i++) {
      pcm[2*i] = Math.max(-32768,Math.min(32767,left[i]*32768));
      pcm[2*i+1] = Math.max(-32768,Math.min(32767,right[i]*32768));
    }
    emit(pcm.buffer);
  };
  return node;
}
byId("share-sound").onclick = async () => {
  if (capture) { stopAudio("声音共享已停止。"); return; }
  const current = {}; capture = current; const version = ++generation;
  byId("share-sound").textContent = "停止共享声音";
  byId("share-status").textContent = "请在浏览器选择要共享的声音来源。";
  try {
    if (!navigator.mediaDevices?.getDisplayMedia || !window.AudioContext)
      throw Error("此浏览器缺少音频共享功能，请通过 HTTPS 在桌面版 Edge 或 Chrome 中打开此页。");
    const request = navigator.mediaDevices.getDisplayMedia({video:true,audio:true,systemAudio:"include"});
    current.ctx = new AudioContext(); current.ctx.resume().catch(() => {});
    current.ctx.onstatechange = () => captureState(current);
    const stream = await request;
    if (version !== generation) { stream.getTracks().forEach(t => t.stop()); return; }
    current.stream = stream;
    const tracks = stream.getAudioTracks();
    if (!tracks.length) throw Error("所选来源没有音轨。请重新选择提供声音的标签页或屏幕，并勾选共享音频。");
    byId("share-status").textContent = "正在启动音频采集。";
    for (const track of stream.getTracks()) track.onended = () => { if (capture === current) stopAudio("来源已结束共享。"); };
    current.source = current.ctx.createMediaStreamSource(new MediaStream(tracks));
    current.gain = current.ctx.createGain(); current.gain.gain.value = 0;
    current.source.connect(current.gain).connect(current.ctx.destination);
    const emit = bytes => {
      if (current.ws?.readyState === WebSocket.OPEN && current.ws.bufferedAmount < 65536) current.ws.send(bytes);
    };
    const node = await captureNode(current.ctx,emit);
    if (version !== generation) return;
    const url = new URL(base+"audio",location.href); url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
    url.searchParams.set("rate",String(current.ctx.sampleRate));
    const ws = new WebSocket(url); current.ws = ws;
    byId("share-status").textContent = "正在连接声音通道。";
    ws.onclose = () => { if (capture === current) stopAudio("声音连接已结束。"); };
    ws.onopen = () => {
      if (capture !== current) { ws.close(); return; }
      try {
        current.node = node; current.source.disconnect();
        current.source.connect(node).connect(current.gain);
        captureState(current);
      } catch (err) { stopAudio(err.message); }
    };
  } catch (e) { if (capture === current) stopAudio(e.name === "NotAllowedError" ? "未获准共享声音。" : e.message); }
};
window.addEventListener("pagehide",() => { clearInterval(timer); stopAudio(); uploadControl?.abort(); });
