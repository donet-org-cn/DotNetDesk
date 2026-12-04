"use strict";

// The browser and remote helper use separate, session-scoped HTTP-only cookies.
async function joinTransfer(base, key) {
  const r = await fetch(base + "join",{method:"POST",headers:{"X-Transfer-Key":key},cache:"no-store"});
  if (!r.ok) throw Error("本次文件会话已失效，请重新连接。");
}
async function transferList(base) {
  const r = await fetch(base + "list",{cache:"no-store"});
  if (!r.ok) {
    const ended = [403,404,410].includes(r.status);
    throw Object.assign(Error(ended ? "文件会话已结束，或浏览器未允许会话 Cookie。" : "暂时无法刷新文件列表。"),{ended});
  }
  return r.json();
}
function uploadOne(base,file,signal,progress) {
  return new Promise((resolve,reject) => {
    if (signal.aborted) { reject(Error("已取消上传。")); return; }
    const xhr = new XMLHttpRequest();
    const abort = () => xhr.abort();
    xhr.open("POST",base + "upload");
    xhr.setRequestHeader("X-File-Name",encodeURIComponent(file.name));
    xhr.setRequestHeader("X-File-Size",String(file.size));
    xhr.setRequestHeader("Content-Type","application/octet-stream");
    xhr.upload.onprogress = e => progress(e.loaded);
    xhr.onload = () => {
      if (xhr.status === 200) { try { resolve(JSON.parse(xhr.responseText)); } catch { reject(Error("文件响应无效。")); } }
      else reject(Error(xhr.responseText || "文件未上传，HTTP " + xhr.status));
    };
    xhr.onerror = () => reject(Error("上传连接中断。")); xhr.onabort = () => reject(Error("已取消上传。"));
    xhr.onloadend = () => signal.removeEventListener("abort",abort);
    signal.addEventListener("abort",abort,{once:true}); xhr.send(file);
  });
}
function showDownloadList(list,base,files) {
  const signature = JSON.stringify(files);
  if (list.dataset.files === signature) return;
  list.dataset.files = signature; list.replaceChildren();
  for (const item of files) {
    const row = document.createElement("li"), link = document.createElement("a");
    link.href = base + "get/" + encodeURIComponent(item.id); link.download = item.name;
    link.textContent = item.name + (item.size >= 0 ? "  ·  " + new Intl.NumberFormat().format(item.size) + " B" : "");
    row.append(link); list.append(row);
  }
}
function createDeskTransfers({stage,canvas,send,openDialog,closeDialog,notice}) {
  const el = id => document.getElementById(id), dialog = el("transfer-panel"), picker = el("upload-picker");
  let state, controller, poll, dragging = 0;
  function reset() {
    state = null; controller?.abort(); controller = null; clearInterval(poll); dragging = 0;
    el("drop-hint").hidden = true; closeDialog(dialog); el("peer-url").value = ""; el("file-result").textContent = "";
    el("upload-progress").hidden = el("cancel-upload").hidden = el("received").hidden = true;
    el("received-list").replaceChildren(); delete el("received-list").dataset.files;
    el("remote-directory").value = ""; el("native-destination").hidden = el("write-remote").hidden = true;
    el("choose-files").disabled = el("write-remote").disabled = false;
  }
  function start(meta,protocol) {
    reset(); if (!meta) return;
    const base = "/transfer/" + meta.id + "/";
    const current = {base:base+"viewer/",peer:location.origin+base+"peer/#"+meta.peerKey,protocol};
    state = current; current.joined = joinTransfer(current.base,meta.viewerKey);
    current.joined.catch(e => { if (state === current) notice(e.message); });
    el("peer-url").value = current.peer;
  }
  async function refresh(current = state) {
    if (!current) return;
    await current.joined; const data = await transferList(current.base); if (state !== current) return;
    el("remote-audio-state").textContent = data.audio || "";
    el("native-destination").hidden = !data.native;
    el("file-instructions").textContent = data.paste ? "先在远端打开目标文件夹，将本机文件拖到画面即可粘贴。远端复制的文件可在此下载。" :
      data.drive ? "上传的文件可从远端的 \\\\tsclient\\Share 复制到目标文件夹。" :
      data.native ? "填写远端目标目录后，拖入或选择文件即可通过 TightVNC 直接写入。" : "拖入或选择文件后，可在远端传输页下载。";
    showDownloadList(el("received-list"),current.base,data.files); el("received").hidden = !data.files.length;
    return data;
  }
  function open() {
    if (!state) return;
    if (!dialog.hasAttribute("open")) openDialog(dialog,el("choose-files"));
    const current = state;
    const update = () => refresh(current).catch(e => { if (current === state) el("file-result").textContent = e.message; });
    update(); clearInterval(poll); poll = setInterval(update,2200);
  }
  function close() { clearInterval(poll); closeDialog(dialog); if (state) canvas.focus(); }
  async function upload(files) {
    const current = state; if (!current || !files.length) return;
    if (controller) { notice("已有上传任务正在进行。"); return; }
    controller = new AbortController(); const control = controller, ids = [], names = [];
    const result = el("file-result"), bar = el("upload-progress");
    open(); bar.hidden = el("cancel-upload").hidden = false; el("choose-files").disabled = true;
    let done = 0; bar.max = Math.max(1,files.reduce((n,f) => n + f.size,0)); bar.value = 0;
    try {
      await current.joined;
      for (const file of files) {
        result.textContent = "正在上传 " + file.name;
        const item = await uploadOne(current.base,file,control.signal,n => { if (state === current) bar.value = done+n; });
        if (state !== current) return;
        ids.push(item.id); names.push(item.name); done += file.size; bar.value = done;
      }
      const data = await refresh(current); if (!data || control.signal.aborted) return;
      if (data.paste) {
        send({type:"pasteFiles",fileIds:ids}); close();
        notice("已向远端当前文件夹发送 " + ids.length + " 个文件的粘贴请求。");
      } else if (data.native) {
        current.staged = (current.staged || []).concat(ids); el("write-remote").hidden = false;
        if (el("remote-directory").value.trim()) await writeNative(current,control.signal);
        else { result.textContent = "文件已就绪，请填写远端目录后点“写入此目录”。"; el("remote-directory").focus(); }
      } else if (data.drive) result.textContent = "已放入远端映射目录 \\\\tsclient\\Share，可复制到需要的位置。";
      else {
        send({type:"clipboard",text:current.peer});
        result.textContent = "文件已就绪，传输页地址已发到远端剪贴板。在远端浏览器粘贴地址，打开后点文件名下载。";
      }
    } catch (e) { if (state === current) result.textContent = (names.length ? "已接收 " + names.length + " 个文件。" : "") + e.message; }
    finally { if (controller === control) { controller = null; el("choose-files").disabled = false; bar.hidden = el("cancel-upload").hidden = true; } }
  }
  async function writeNative(current,signal) {
    const directory = el("remote-directory").value.trim();
    if (!directory || current.writing || !current.staged?.length) return;
    current.writing = true; el("write-remote").disabled = true;
    try {
      while (current.staged.length && current === state) {
        el("file-result").textContent = "正在写入远端目录 " + directory;
        const r = await fetch(current.base+"native/"+current.staged[0],{method:"POST",signal,headers:{"X-Remote-Directory":encodeURIComponent(directory)}});
        if (!r.ok) throw Error(await r.text() || "远端未接收文件。");
        current.staged.shift();
      }
      if (current === state) { el("file-result").textContent = "远端服务已确认文件写入 " + directory; el("write-remote").hidden = true; }
    } finally { current.writing = false; if (current === state) el("write-remote").disabled = false; }
  }
  el("write-remote").onclick = () => { const current = state; if (current) writeNative(current).catch(e => { if (state === current) el("file-result").textContent = e.message; }); };
  const hasFiles = e => Array.from(e.dataTransfer?.types || []).includes("Files");
  document.addEventListener("dragenter",e => { if (state && hasFiles(e)) { e.preventDefault(); dragging++; el("drop-hint").hidden = false; } });
  document.addEventListener("dragover",e => { if (state && hasFiles(e)) { e.preventDefault(); e.dataTransfer.dropEffect = "copy"; } });
  document.addEventListener("dragleave",() => { if (dragging && --dragging === 0) el("drop-hint").hidden = true; });
  document.addEventListener("drop",e => {
    if (!state || !hasFiles(e)) return;
    e.preventDefault(); dragging = 0; el("drop-hint").hidden = true; upload(Array.from(e.dataTransfer.files));
  });
  stage.addEventListener("paste",e => {
    if (e.clipboardData?.files.length && state) {
      e.preventDefault(); e.stopImmediatePropagation(); upload(Array.from(e.clipboardData.files));
    }
  },true);
  el("media").onclick = open; el("transfer-close").onclick = close;
  dialog.addEventListener("close",() => { if (!dialog.hasAttribute("open")) clearInterval(poll); }); el("choose-files").onclick = () => picker.click();
  picker.onchange = () => { const files = Array.from(picker.files); picker.value = ""; upload(files); };
  el("cancel-upload").onclick = () => controller?.abort();
  el("peer-clipboard").onclick = () => { if (state) { send({type:"clipboard",text:state.peer}); el("file-result").textContent = "请在远端浏览器地址栏粘贴并打开传输页。"; } };
  function changed(announce = true) {
    if (!state) return;
    if (dialog.hasAttribute("open")) refresh().catch(e => { if (state) el("file-result").textContent = e.message; });
    else if (announce) notice("收到远端文件，可在“文件与声音”下载。");
  }
  window.addEventListener("focus",() => { if (state && dialog.hasAttribute("open")) changed(); });
  return {start,reset,close,open,changed};
}
