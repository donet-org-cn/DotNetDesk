"use strict";
const $ = id => document.getElementById(id);
const canvas = $("screen"), stage = $("stage"), ctx = canvas.getContext("2d", {alpha:false});
const keys = new Map(), buttons = new Set();
const heldModifiers = new Map();
let socket, audio, nextAudio = 0, queuedMove, animation = 0, lastPoint = {x:0,y:0}, frameChain;
let pointerUrl, pointerRevision = 0;
let pendingCertificate = null;
const isFingerprint = value => typeof value === "string" && /^[0-9a-f]{64}$/i.test(value);
const say = message => { $("message").textContent = message; $("message").hidden = !message; };
const send = data => { if (socket && socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(data)); };
const clipboard = createBrowserClipboard({canvas,stage,send,releaseModifiers,openDialog,closeDialog,
  session:() => !stage.hidden && socket?.readyState === WebSocket.OPEN ? socket : null});
const transfers = createDeskTransfers({canvas,stage,send,openDialog,closeDialog,notice:clipboard.notice});
let muted = false;
let resumingAudio, retryAudioAt = 0, pendingAudioBytes = 0;
const pendingAudio = [], scheduledAudio = new Set();
const maxPendingAudioAgeMs = 1500;
const protocol = () => document.querySelector("input[name=protocol]:checked").value;
let tokenRequired = false, gatewayAllowed = true;
if (typeof window.fetch === "function") fetch("/gateway-info", {cache:"no-store"}).then(r => r.ok ? r.json() : null).then(info => {
  if (!info || typeof info.requiresToken !== "boolean") return;
  gatewayAllowed = info.allowed !== false;
  tokenRequired = info.requiresToken; $("gateway-access").hidden = !tokenRequired;
  if (Array.isArray(info.targets)) for (const address of info.targets) {
    if (typeof address !== "string") continue;
    const option = document.createElement("option"); option.value = address; $("targets").appendChild(option);
  }
}).catch(() => {});
function splitHostPort() {
  const input = $("host"), address = input.value.trim().replace(/：/g, ":");
  const match = /^\[([^\[\]]+)\](?::([0-9]+))?$/.exec(address) || /^([^:\[\]]+):([0-9]+)$/.exec(address);
  if (!match || (address[0] === "[" && !match[1].includes(":"))) return;
  if (match[2] !== undefined) $("port").value = match[2];
  input.value = address[0] === "[" ? "[" + match[1] + "]" : match[1];
}
$("host").addEventListener("change", splitHostPort);
function openDialog(dialog, focus) {
  if (typeof dialog.showModal === "function") dialog.showModal();
  else {
    dialog.setAttribute("open", ""); dialog.classList.add("fallback");
    $("dialog-shade").hidden = false;
  }
  focus.focus();
}
function closeDialog(dialog) {
  if (!dialog.hasAttribute("open")) return;
  if (!dialog.classList.contains("fallback")) { dialog.close(); return; }
  dialog.removeAttribute("open"); dialog.classList.remove("fallback"); $("dialog-shade").hidden = true;
}
function progress(label) {
  $("status").textContent = label; $("go-label").textContent = label;
}
function stopScheduledAudio() {
  for (const source of scheduledAudio) {
    source.onended = null;
    try { source.stop(); } catch { /* already ended */ }
    source.disconnect();
  }
  scheduledAudio.clear(); nextAudio = 0;
}
function clearPendingAudio() { pendingAudio.length = 0; pendingAudioBytes = 0; }
function flushPendingAudio(context) {
  if (!pendingAudio.length || context !== audio || muted || context.state !== "running") return;
  const cutoff = performance.now() - maxPendingAudioAgeMs;
  for (const packet of pendingAudio) if (packet.at >= cutoff) scheduleAudio(packet.data);
  clearPendingAudio();
}
function startAudio(gesture = true) {
  if (!$("audio").checked || muted) return;
  const Audio = window.AudioContext || window.webkitAudioContext;
  if (!Audio) { retryAudioAt = performance.now() + 1000; audioState(); return; }
  try {
    if (!audio || audio.state === "closed") {
      audio = new Audio();
      const context = audio;
      context.onstatechange = () => {
        if (audio !== context) return;
        if (context.state === "running") { retryAudioAt = 0; flushPendingAudio(context); }
        else {
          stopScheduledAudio();
          if (context.state === "closed") { resumingAudio = null; retryAudioAt = 0; }
        }
        audioState();
      };
    }
    const context = audio;
    if (context.state === "running") flushPendingAudio(context);
    else if (context.resume && (gesture || (!resumingAudio && performance.now() >= retryAudioAt))) {
      retryAudioAt = performance.now() + 1000;
      const attempt = resumingAudio = Promise.resolve(context.resume());
      const finish = () => {
        if (resumingAudio === attempt) resumingAudio = null;
        if (audio === context) {
          if (context.state === "running") retryAudioAt = 0;
          flushPendingAudio(context); audioState();
        }
      };
      attempt.then(finish,finish);
    }
  } catch { retryAudioAt = performance.now() + 1000; }
  audioState();
}
function audioState() {
  const playing = !muted && audio?.state === "running";
  $("audio-toggle").disabled = !$("audio").checked;
  $("audio-toggle").textContent = playing ? "静音" : "开启声音";
  $("audio-state").textContent = !$("audio").checked ? "连接选项中已关闭声音" : muted ? "本机已静音" :
    playing ? "本机播放已开启" : audio ? "浏览器已暂停，请点开启声音" : "等待启用本机音频设备";
}
$("audio-toggle").onclick = () => {
  if (!muted && audio?.state === "running") {
    muted = true; clearPendingAudio(); stopScheduledAudio(); audio.suspend().catch(audioState); audioState();
  } else { muted = false; startAudio(); }
};
for (const kind of ["pointerdown","keydown"]) stage.addEventListener(kind,() => {
  if (!stage.hidden && !muted && audio?.state !== "running") startAudio();
},{capture:true});
document.addEventListener("visibilitychange",() => {
  if (!document.hidden && !stage.hidden && audio?.state !== "running") startAudio(false);
});
document.querySelectorAll("input[name=protocol]").forEach(el => el.onchange = () => {
  const rdp = protocol() === "rdp"; $("port").value = rdp ? 3389 : 5900;
  $("user").placeholder = rdp ? "计算机名\\用户名 或 域\\用户名" : "用户名";
  $("size-row").hidden = !rdp; $("tls-row").hidden = rdp;
});
function view(live) {
  if (live) document.body.append($("message"));
  else $("connect").insertBefore($("message"), $("go"));
  document.body.classList.toggle("live", live); $("setup").hidden = live; stage.hidden = !live;
  for (const id of ["selection-copy","local-paste","clip","media","full"]) $(id).hidden = !live;
  if (live) canvas.focus();
}
function reset() {
  pendingCertificate = null;
  closeDialog($("certificate"));
  ++pointerRevision; setCursor("default");
  keys.clear(); heldModifiers.clear(); buttons.clear(); cancelAnimationFrame(animation); animation = 0; queuedMove = null;
  canvas.width = canvas.height = 1; clipboard.reset(); transfers.reset();
  closeDialog($("clipboard"));
  clearPendingAudio(); stopScheduledAudio();
  if (audio && audio.close) { try { Promise.resolve(audio.close()).catch(() => {}); } catch { /* device removed */ } }
  audio = null; resumingAudio = null; retryAudioAt = 0; muted = false;
  if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  view(false); $("go").disabled = false; $("go-label").textContent = "连接"; $("end").hidden = true; $("status").textContent = "未连接";
}
$("connect").addEventListener("invalid", e => {
  if (e.target === $("pin")) {
    e.target.closest("details").open = true; say("服务器指纹应为 64 位十六进制字符，也可以留空。");
  } else if (e.target === $("host")) say("请填写远端服务器的主机名或 IP 地址。");
  else if (e.target === $("port")) say("请输入 1 到 65535 之间的端口号。");
}, true);
$("connect").onsubmit = e => {
  e.preventDefault(); if (socket || pendingCertificate) return;
  splitHostPort();
  if (!$("connect").reportValidity()) return;
  if (window.isSecureContext === false || (location.protocol !== "https:" && !["localhost","127.0.0.1","[::1]"].includes(location.hostname))) {
    say(location.protocol === "https:" ? "浏览器未将当前页面视为安全连接。请核对网关证书，并使用系统浏览器打开此地址。" :
      "请通过 HTTPS 或本机回环地址打开网关。"); return;
  }
  if (!gatewayAllowed) { say("网关未允许当前网络访问远程会话。请确认手机使用的是网关允许的局域网。"); return; }
  if (!ctx || !window.WebSocket) { say("当前浏览器缺少画布或 WebSocket 支持，请用系统浏览器打开。"); return; }
  if (tokenRequired && !$("token").value) {
    say("请填写此网关配置的访问令牌。"); $("token").focus(); return;
  }
  say(""); $("go").disabled = true; $("end").hidden = false;
  progress("正在连接网关…"); startAudio();
  const [width,height] = sessionSize($("size").value);
  const command = {type:"connect",protocol:protocol(),host:$("host").value.trim(),port:+$("port").value,
    user:$("user").value,password:$("password").value,pin:$("pin").value.trim(),
    tls:protocol() === "vnc" && $("tls").checked,audio:$("audio").checked,files:true,motion:$("quality").value==="motion",width,height,certificatePrompt:true,legacyPrompt:true};
  if (tokenRequired) command.token = $("token").value;
  let host = command.host.toLowerCase().replace(/\.$/, "");
  if (host.includes(":")) {
    try { host = new URL("http://[" + host.replace(/^\[|\]$/g,"") + "]").hostname; } catch { /* gateway validates the host */ }
  }
  const storageKey = "remote.certificate.v1:" + JSON.stringify([command.protocol,host,command.port]);
  if (!command.pin) {
    try { command.rememberedPin = localStorage.getItem(storageKey); } catch { /* browser storage is unavailable */ }
    if (command.rememberedPin != null && !isFingerprint(command.rememberedPin)) {
      reset(); say("此浏览器保存的服务器指纹格式无效。"); return;
    }
  }
  openAttempt(command, storageKey);
};
function openAttempt(command, storageKey, approvedPin = null, remember = false, legacyCredSspPin = null) {
  progress("正在连接网关…");
  let storageNotice = "", tokenError = false, ready = false, ws;
  try { ws = new WebSocket((location.protocol === "https:" ? "wss://" : "ws://") + location.host + "/session"); }
  catch { reset(); say("浏览器未能打开网关 WebSocket。请用系统浏览器通过 HTTPS 打开此地址。"); return; }
  socket = ws; ws.binaryType = "arraybuffer"; frameChain = Promise.resolve();
  let timer;
  function watch(milliseconds, message) {
    clearTimeout(timer);
    timer = setTimeout(() => {
      if (socket !== ws) return;
      socket = null; ws.close(); reset(); say(message);
    },milliseconds);
  }
  watch(12000, "网关 WebSocket 连接超时，请核对 HTTPS 地址与手机网络。");
  ws.onopen = () => {
    if (ws !== socket) return;
    progress("正在连接远端…");
    watch(48000, "网关未在时限内返回远端的连接结果。可以重新连接。");
    try { ws.send(JSON.stringify({...command, approvedPin, legacyCredSspPin})); }
    catch { say("与网关的连接在发送请求时中断。"); ws.close(); }
  };
  ws.onmessage = e => {
    if (ws !== socket) return;
    if (typeof e.data === "string") {
      const m = JSON.parse(e.data);
      const legacy = m.type === "legacyCredSsp" && command.protocol === "rdp" && !legacyCredSspPin &&
        [2,3,4].includes(m.version) && isFingerprint(m.fingerprint);
      if (legacy || (m.type === "certificate" && !approvedPin && !command.pin && m.certificate && isFingerprint(m.certificate.fingerprint))) {
        clearTimeout(timer); socket = null; ws.close();
        const cert = legacy ? {fingerprint:m.fingerprint,reason:m.message} : m.certificate;
        pendingCertificate = {command,storageKey,fingerprint:cert.fingerprint,legacy,approvedPin};
        $("cert-title").textContent = legacy ? "允许 CredSSP " + m.version + " 登录？" :
          cert.previousFingerprint ? (cert.isPublicKey ? "VNC 公钥已更改" : "服务器证书已更改") : "是否信任此服务器？";
        const host = command.host.includes(":") ? "[" + command.host.replace(/^\[|\]$/g,"") + "]" : command.host;
        $("cert-target").textContent = command.protocol.toUpperCase() + "  ·  " + host + ":" + command.port;
        $("cert-reason").textContent = cert.reason; $("cert-name").textContent = cert.name || "";
        $("cert-name-label").hidden = $("cert-name").hidden = $("cert-remember").hidden = legacy;
        $("cert-name-label").textContent = cert.isPublicKey ? "服务器公钥" : "证书名称";
        $("cert-fingerprint-label").textContent = cert.isPublicKey ? "VNC 公钥 SHA-256" : "服务器证书 SHA-256";
        $("cert-once").textContent = legacy ? "本次允许旧版登录" : "仅本次信任";
        $("cert-fingerprint").textContent = cert.fingerprint; $("cert-previous").textContent = cert.previousFingerprint || "";
        $("cert-previous-label").hidden = $("cert-previous").hidden = !cert.previousFingerprint;
        progress(legacy ? "等待确认旧版登录…" : "等待确认证书…"); openDialog($("certificate"), $("cert-cancel")); return;
      }
      if (m.type === "certificateVerified" && remember && m.fingerprint === approvedPin) {
        remember = false;
        try { localStorage.setItem(storageKey, approvedPin); }
        catch { storageNotice = "本次已信任，浏览器未能保存指纹。"; say(storageNotice); }
      }
      if (m.type === "ready") {
        clearTimeout(timer); ready = true; $("status").textContent = command.host + " · " + command.protocol.toUpperCase();
        view(true); fit(); transfers.start(m.transfer,command.protocol); $("media").hidden = !m.transfer; audioState();
      }
      if (m.type === "remoteFiles") {
        if (m.count > 0) { clipboard.filesReceived(); clipboard.notice("远端已复制 " + m.count + " 个文件，可在“文件与声音”下载。"); }
        transfers.changed(false);
      }
      if (m.type === "transferChanged") transfers.changed();
      if (m.type === "error") {
        tokenError = m.code === "gateway_token_required" || m.code === "gateway_token_invalid";
        if (tokenError) { tokenRequired = true; $("gateway-access").hidden = false; }
        clearTimeout(timer); say([storageNotice,m.message].filter(Boolean).join(" ")); ws.close(); return;
      }
      if (m.type === "clipboard") clipboard.receive(m.text);
      if (m.type === "clipboardStatus") clipboard.notice(m.message);
      return;
    }
    const data = new DataView(e.data);
    if (data.getUint8(0) === 2) { play(data); return; }
    if (data.getUint8(0) === 5) { updateCursor(data); return; }
    frameChain = frameChain.then(async () => {
      if (ws !== socket) return;
      const type = data.getUint8(0), w = data.getUint16(1,true), h = data.getUint16(3,true);
      const x = data.getUint16(5,true), y = data.getUint16(7,true);
      if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; fit(); }
      if (type === 3) {
        ctx.putImageData(new ImageData(new Uint8ClampedArray(e.data,13),data.getUint16(9,true),data.getUint16(11,true)),x,y);
        send({type:"ack"}); return;
      }
      const img = await decodeImage(new Blob([e.data.slice(13)], {type:type===4?"image/jpeg":"image/png"}));
      try {
        if (ws !== socket) return;
        ctx.drawImage(img,x,y); send({type:"ack"});
      } finally { if (img.close) img.close(); }
    }).catch(() => { if (ws === socket) { say("浏览器未能解码远端画面。"); ws.close(); } });
  };
  ws.onerror = () => { if (ws === socket) say("无法与网关建立 WebSocket 会话，请核对网关地址和 HTTPS 连接。"); };
  ws.onclose = e => {
    clearTimeout(timer);
    if (ws !== socket) return;
    socket = null; reset();
    if (tokenError) { $("token").focus(); $("token").select(); }
    if ($("message").hidden) say(ready ? (e.reason || "远程会话已结束。") :
      "桌面尚未就绪，网关连接已结束" + (e.reason ? "（" + e.reason + "）。" : "。"));
  };
}
async function decodeImage(blob) {
  if (typeof window.createImageBitmap === "function") {
    try { return await window.createImageBitmap(blob); } catch { /* older Safari may only decode this format through Image */ }
  }
  const url = URL.createObjectURL(blob);
  try {
    return await new Promise((resolve, reject) => {
      const img = new Image(); img.onload = () => resolve(img); img.onerror = reject; img.src = url;
    });
  } finally { URL.revokeObjectURL(url); }
}
function decideCertificate(decision) {
  const pending = pendingCertificate;
  if (!pending) return;
  pendingCertificate = null; closeDialog($("certificate"));
  if (decision === "cancel") { reset(); say("已取消连接。"); $("go").focus(); return; }
  if (pending.legacy) openAttempt(pending.command, pending.storageKey, pending.approvedPin, false, pending.fingerprint);
  else openAttempt(pending.command, pending.storageKey, pending.fingerprint, decision === "remember");
}
$("cert-cancel").onclick = () => decideCertificate("cancel");
$("cert-once").onclick = () => decideCertificate("once");
$("cert-remember").onclick = () => decideCertificate("remember");
$("certificate").oncancel = e => { e.preventDefault(); decideCertificate("cancel"); };
function setCursor(css,url) {
  canvas.style.cursor = css;
  if (pointerUrl) URL.revokeObjectURL(pointerUrl);
  pointerUrl = url;
}
function updateCursor(data) {
  const revision = ++pointerRevision, style = data.getUint8(1);
  if (style !== 2) { setCursor(style === 1 ? "none" : "default"); return; }
  const w = data.getUint16(2,true), h = data.getUint16(4,true);
  const image = document.createElement("canvas"); image.width = w; image.height = h;
  image.getContext("2d").putImageData(new ImageData(new Uint8ClampedArray(data.buffer,10),w,h),0,0);
  const scale = Math.min(1,128 / Math.max(w,h));
  let surface = image;
  if (scale < 1) {
    surface = document.createElement("canvas");
    surface.width = Math.max(1,Math.floor(w*scale)); surface.height = Math.max(1,Math.floor(h*scale));
    surface.getContext("2d").drawImage(image,0,0,surface.width,surface.height);
  }
  surface.toBlob(blob => {
    if (!blob || revision !== pointerRevision) return;
    const url = URL.createObjectURL(blob);
    const x = Math.floor(data.getUint16(6,true)*scale), y = Math.floor(data.getUint16(8,true)*scale);
    setCursor("url(" + url + ") " + x + " " + y + ", default",url);
  });
}
function sessionSize(value) {
  if (value !== "auto") return value.split(" × ").map(Number);
  const dpi = window.devicePixelRatio || 1;
  const w = (window.screen.width || window.innerWidth) * dpi, h = (window.screen.height || window.innerHeight) * dpi;
  const scale = Math.min(1, 4096 / w, 2160 / h);
  return [Math.max(200, Math.round(w * scale)), Math.max(200, Math.round(h * scale))];
}
function fit() {
  if (stage.hidden) return;
  const scale = Math.min(1 / (window.devicePixelRatio || 1), stage.clientWidth / canvas.width, stage.clientHeight / canvas.height);
  canvas.style.width = Math.floor(canvas.width * scale) + "px";
  canvas.style.height = Math.floor(canvas.height * scale) + "px";
}
if (window.ResizeObserver) new ResizeObserver(fit).observe(stage);
else window.addEventListener("resize", fit);
function play(d) {
  if (muted || !$("audio").checked || d.byteLength < 7) return;
  if (audio?.state === "running") { flushPendingAudio(audio); scheduleAudio(d); return; }
  // Keep a brief alert while the browser reopens the device. Drop stale audio if it requires a gesture.
  const now = performance.now();
  pendingAudio.push({data:d,at:now}); pendingAudioBytes += d.byteLength;
  while (pendingAudio.length && (now - pendingAudio[0].at > maxPendingAudioAgeMs || pendingAudio.length > 16 || pendingAudioBytes > 1024*1024+7))
    pendingAudioBytes -= pendingAudio.shift().data.byteLength;
  if (!resumingAudio && now >= retryAudioAt) startAudio(false);
}
function scheduleAudio(d) {
  const rate = d.getUint32(1,true), ch = d.getUint8(5), bits = d.getUint8(6);
  if ((ch !== 1 && ch !== 2) || (bits !== 8 && bits !== 16) || rate < 8000 || rate > 192000) return;
  const count = (d.byteLength - 7) / (ch * bits / 8); if (!count || !Number.isInteger(count)) return;
  if (nextAudio - audio.currentTime > 0.3) return;
  const buffer = audio.createBuffer(ch, count, rate);
  for (let c=0;c<ch;c++) {
    const out = buffer.getChannelData(c);
    for (let i=0;i<count;i++) {
      const pos = 7 + (i * ch + c) * bits / 8;
      out[i] = bits === 8 ? (d.getUint8(pos) - 128) / 128 : d.getInt16(pos,true) / 32768;
    }
  }
  const source = audio.createBufferSource(); source.buffer = buffer; source.connect(audio.destination);
  scheduledAudio.add(source);
  source.onended = () => { scheduledAudio.delete(source); source.disconnect(); };
  if (nextAudio < audio.currentTime || !nextAudio) nextAudio = audio.currentTime + .045;
  source.start(nextAudio); nextAudio += buffer.duration;
}
function point(e) {
  const r = canvas.getBoundingClientRect();
  return lastPoint = {x:Math.max(0,Math.min(canvas.width-1,Math.floor((e.clientX-r.left)*canvas.width/r.width))),
    y:Math.max(0,Math.min(canvas.height-1,Math.floor((e.clientY-r.top)*canvas.height/r.height)))};
}
function flushMove() { cancelAnimationFrame(animation); animation = 0; if (queuedMove) send(queuedMove); queuedMove = null; }
canvas.onpointermove = e => {
  queuedMove = {type:"move",...point(e)};
  if (!animation) animation = requestAnimationFrame(flushMove);
};
canvas.onpointerdown = e => {
  if (e.button > 2) return; flushMove(); canvas.focus(); forwardModifiers();
  if (canvas.setPointerCapture) canvas.setPointerCapture(e.pointerId); buttons.add(e.button);
  send({type:"button",...point(e),button:e.button,down:true}); e.preventDefault();
};
canvas.onpointerup = e => {
  if (!buttons.delete(e.button)) return; flushMove(); send({type:"button",...point(e),button:e.button,down:false});
  if (!buttons.size && canvas.hasPointerCapture && canvas.hasPointerCapture(e.pointerId)) canvas.releasePointerCapture(e.pointerId);
};
function release() {
  flushMove();
  buttons.forEach(button => send({type:"button",...lastPoint,button,down:false})); buttons.clear();
  keys.forEach((key,code) => send({type:"key",code,key,down:false})); keys.clear();
  heldModifiers.clear();
}
function forwardModifiers() {
  for (const [code,modifier] of heldModifiers) {
    if (keys.has(code)) continue;
    keys.set(code,modifier.key); send({type:"key",code,key:modifier.key,down:true});
  }
}
function releaseModifiers() {
  for (const [code,modifier] of heldModifiers) {
    modifier.used = true;
    if (keys.delete(code)) send({type:"key",code,key:modifier.key,down:false});
  }
}
canvas.onpointercancel = canvas.onlostpointercapture = () => {
  buttons.forEach(button => send({type:"button",...lastPoint,button,down:false})); buttons.clear();
};
if (!window.PointerEvent) {
  let touchId = null;
  canvas.addEventListener("touchstart", e => {
    e.preventDefault(); if (touchId !== null) return;
    const t = e.changedTouches[0]; touchId = t.identifier; canvas.focus(); buttons.add(0);
    send({type:"button",...point(t),button:0,down:true});
  }, {passive:false});
  canvas.addEventListener("touchmove", e => {
    e.preventDefault(); const t = Array.from(e.changedTouches).find(t => t.identifier === touchId);
    if (t) canvas.onpointermove(t);
  }, {passive:false});
  const endTouch = e => {
    e.preventDefault(); const t = Array.from(e.changedTouches).find(t => t.identifier === touchId);
    if (!t) return;
    touchId = null; flushMove();
    if (buttons.delete(0)) send({type:"button",...point(t),button:0,down:false});
  };
  canvas.addEventListener("touchend", endTouch, {passive:false});
  canvas.addEventListener("touchcancel", endTouch, {passive:false});
}
window.addEventListener("blur", release);
stage.addEventListener("focusout", e => { if (!stage.contains(e.relatedTarget)) release(); });
canvas.oncontextmenu = e => e.preventDefault();
canvas.addEventListener("wheel",e => { e.preventDefault(); flushMove(); forwardModifiers(); send({type:"wheel",...point(e),delta:-Math.sign(e.deltaY)*120}); },{passive:false});
canvas.onkeydown = e => {
  if (e.isComposing || clipboard.shortcut(e)) return;
  e.preventDefault();
  if (/^(Control|Meta|Shift)(Left|Right)$/.test(e.code)) {
    if (!heldModifiers.has(e.code)) heldModifiers.set(e.code,{key:e.key,used:false});
    return;
  }
  forwardModifiers();
  keys.set(e.code,e.key); send({type:"key",code:e.code,key:e.key,down:true});
};
stage.addEventListener("keyup", e => {
  e.preventDefault();
  const modifier = heldModifiers.get(e.code);
  if (modifier && !modifier.used && !keys.has(e.code)) {
    // Preserve a standalone modifier tap, including the Windows key.
    keys.set(e.code,modifier.key); send({type:"key",code:e.code,key:modifier.key,down:true});
  }
  heldModifiers.delete(e.code);
  const key = keys.get(e.code);
  if (key !== undefined) { send({type:"key",code:e.code,key,down:false}); keys.delete(e.code); }
});
$("end").onclick = () => {
  if (pendingCertificate) { decideCertificate("cancel"); return; }
  release();
  const ws = socket;
  if (ws) { send({type:"close"}); socket = null; ws.close(); }
  reset(); say("已断开连接。");
};
$("full").onclick = () => {
  if (!document.documentElement.requestFullscreen) { say("此浏览器未启用全屏。"); return; }
  const change = document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
  change.then(() => canvas.focus()).catch(() => say("此浏览器未启用全屏。"));
};
document.addEventListener("fullscreenchange", () => { $("full").textContent = document.fullscreenElement ? "退出全屏" : "全屏"; });
document.addEventListener("keydown", e => {
  const dialog = document.querySelector("dialog.fallback[open]");
  if (!dialog) return;
  if (e.key === "Escape") {
    if (dialog === $("certificate")) decideCertificate("cancel"); else if (dialog === $("transfer-panel")) transfers.close(); else $("clip-close").click();
    e.preventDefault();
  } else if (e.key === "Tab") {
    const items = dialog.querySelectorAll("button:not([hidden]), textarea");
    const first = items[0], last = items[items.length - 1];
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }
});
$("boot-note").hidden = true; $("go-label").textContent = "连接"; $("go").disabled = false;
