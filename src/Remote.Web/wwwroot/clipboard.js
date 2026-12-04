"use strict";

function createBrowserClipboard({canvas, stage, session, send, releaseModifiers, openDialog, closeDialog}) {
  const el = id => document.getElementById(id);
  const sink = el("native-paste"), panel = el("clipboard"), editor = el("cliptext");
  const note = el("clip-notice"), take = el("take-remote"), status = el("clipstatus");
  const maxChars = editor.maxLength;
  let pendingCopy, pendingRead, pasteTimer, noticeTimer, latest, lastShared, revision = 0, localRead = 0;
  let waitingForPaste = false, editorDirty = false, needsLocalCopy = false;
  const comparable = text => text.replace(/\r\n/g,"\n");

  function notice(message = "", canCopy = false) {
    clearTimeout(noticeTimer);
    el("clip-notice-text").textContent = message; take.hidden = !canCopy; note.hidden = !message;
    if (message && !canCopy) noticeTimer = setTimeout(() => { note.hidden = true; }, 7000);
  }
  function cancelCopy() {
    if (!pendingCopy) return;
    clearTimeout(pendingCopy.timer);
    pendingCopy.reject?.(new Error("Copy ended"));
    pendingCopy = null;
  }
  function reset() {
    cancelCopy(); pendingRead = null; clearTimeout(pasteTimer); ++revision; ++localRead;
    latest = lastShared = undefined; waitingForPaste = editorDirty = needsLocalCopy = false;
    sink.value = editor.value = status.textContent = ""; notice();
  }
  function openPanel(forPaste) {
    waitingForPaste = editorDirty = forPaste;
    el("push").textContent = forPaste ? "粘贴到远端" : "发送到远端";
    if (forPaste) {
      editor.value = "";
      status.textContent = "请在文本框中使用系统的“粘贴”，文本会直接粘贴到远端。";
    } else if (latest !== undefined) editor.value = latest;
    if (!panel.hasAttribute("open")) openDialog(panel, editor);
    else editor.focus();
  }
  function closePanel() {
    waitingForPaste = editorDirty = false; closeDialog(panel);
    if (session()) canvas.focus();
  }
  function copySelection(cut) {
    const ws = session(); if (!ws) return;
    cancelCopy(); pendingRead = null; releaseModifiers(); ++localRead; notice();
    const attempt = {}; pendingCopy = attempt;
    // WebKit requires write() in the gesture itself. Supply its Blob when the peer replies.
    if (navigator.clipboard?.write && typeof ClipboardItem === "function") {
      const content = new Promise((resolve, reject) => { attempt.resolve = resolve; attempt.reject = reject; });
      content.catch(() => {});
      try {
        const item = new ClipboardItem({"text/plain":content});
        attempt.written = navigator.clipboard.write([item]).then(() => true, () => false);
      } catch { attempt.reject(new Error("ClipboardItem unavailable")); }
    }
    attempt.timer = setTimeout(() => {
      if (pendingCopy !== attempt || session() !== ws) return;
      cancelCopy(); notice("未收到远端文本。请确认已选中文字，并检查远端剪贴板重定向。");
    }, 5000);
    send({type:cut ? "cut" : "copy"});
  }
  async function receive(text) {
    const ws = session(); if (!ws || typeof text !== "string") return;
    const seq = ++revision, attempt = pendingCopy;
    ++localRead; pendingCopy = null; latest = text; needsLocalCopy = true;
    if (!editorDirty) editor.value = text;
    status.textContent = "已收到远端文本";
    const current = () => session() === ws && seq === revision;
    let written = false;
    if (attempt) {
      clearTimeout(attempt.timer);
      if (attempt.written) {
        attempt.resolve(new Blob([text], {type:"text/plain"}));
        written = await attempt.written;
      }
    }
    if (!current()) return;
    if (!written && !pendingRead && document.hasFocus() && document.visibilityState === "visible" && navigator.clipboard?.writeText) {
      try { await navigator.clipboard.writeText(text); written = true; } catch { /* Offer an explicit user gesture below. */ }
    }
    if (!current()) return;
    if (written) {
      lastShared = comparable(text); needsLocalCopy = false; status.textContent = "已复制到本机"; notice();
    } else notice("已收到远端文本，浏览器需要点按确认。", true);
  }
  async function copyLocal(text) {
    const ws = session(), seq = revision; if (!ws) return;
    try {
      await navigator.clipboard.writeText(text);
      if (session() !== ws || revision !== seq) return;
      lastShared = comparable(text); needsLocalCopy = false; status.textContent = "已复制到本机"; notice();
      if (!panel.hasAttribute("open")) canvas.focus();
    } catch {
      if (session() !== ws || revision !== seq) return;
      openPanel(false); editor.value = text; editor.select();
      // A selection also supports the native copy menu on browsers without async clipboard.
      let copied = false;
      try { copied = document.execCommand("copy"); } catch { /* Keep the selection for native copy. */ }
      status.textContent = copied ? "已复制到本机" : "已选中文本，请使用系统的“复制”。";
      if (copied) { lastShared = comparable(text); needsLocalCopy = false; }
      notice();
    }
  }
  function paste(text) {
    if (!session()) return;
    clearTimeout(pasteTimer); cancelCopy(); pendingRead = null; ++localRead; ++revision;
    sink.value = ""; releaseModifiers();
    if (panel.hasAttribute("open")) closePanel();
    if (text.length > maxChars) { notice("文本超过剪贴板上限，请分段粘贴。"); canvas.focus(); return; }
    lastShared = comparable(text); needsLocalCopy = false; notice();
    send({type:"paste", text}); canvas.focus();
  }
  function nativePaste(event) {
    if (!session()) return;
    event.preventDefault(); clearTimeout(pasteTimer);
    const data = event.clipboardData;
    if (!data || !Array.from(data.types).includes("text/plain")) {
      notice("本次粘贴需要纯文本。"); if (!panel.hasAttribute("open")) canvas.focus(); return;
    }
    paste(data.getData("text/plain"));
  }
  function focusPasteTarget() {
    pendingRead = null; ++localRead; clearTimeout(pasteTimer); releaseModifiers(); sink.value = ""; sink.focus({preventScroll:true});
    // Leave the browser's default paste action enabled for the editable target.
    pasteTimer = setTimeout(() => {
      if (document.activeElement !== sink) return;
      canvas.focus(); notice("浏览器未送出粘贴内容，可点上方“粘贴”。");
    }, 2500);
  }
  async function pasteButton() {
    const ws = session(); if (!ws) return;
    const read = ++localRead; pendingRead = read;
    try {
      const text = await navigator.clipboard.readText();
      if (session() === ws && pendingRead === read) paste(text);
    } catch {
      if (session() === ws && pendingRead === read) openPanel(true);
    } finally { if (pendingRead === read) pendingRead = null; }
  }
  // A previously granted foreground read also refreshes the remote application's Paste menu.
  async function syncLocal(contextMenu) {
    const ws = session();
    if (!ws || (needsLocalCopy && !contextMenu) || pendingRead || pendingCopy || panel.hasAttribute("open") || !document.hasFocus() ||
        !navigator.permissions?.query || !navigator.clipboard?.readText) return;
    const read = ++localRead;
    const current = () => session() === ws && read === localRead && document.hasFocus() && !document.hidden;
    try {
      const permission = await navigator.permissions.query({name:"clipboard-read"});
      if (permission.state !== "granted" || !current()) return;
      const text = await navigator.clipboard.readText();
      if (!current() || !text.length || text.length > maxChars) return;
      const normalized = comparable(text);
      if (normalized === lastShared) return;
      lastShared = normalized; send({type:"clipboard",text});
    } catch { /* Native paste remains available with prompt-only or unsupported permissions. */ }
  }
  function shortcut(e) {
    if (e.isComposing || e.altKey) return false;
    const primary = (e.ctrlKey || e.metaKey) && !e.shiftKey;
    if ((primary && e.code === "KeyV") || (e.shiftKey && !e.ctrlKey && !e.metaKey && e.code === "Insert")) {
      if (e.repeat) e.preventDefault(); else focusPasteTarget();
      return true;
    }
    if (primary && (e.code === "KeyC" || e.code === "KeyX" || e.code === "Insert")) {
      e.preventDefault(); if (!e.repeat) copySelection(e.code === "KeyX");
      return true;
    }
    return false;
  }
  stage.addEventListener("paste", nativePaste);
  for (const type of ["copy","cut"]) canvas.addEventListener(type, e => {
    e.preventDefault(); copySelection(type === "cut");
  });
  editor.addEventListener("paste", e => { if (waitingForPaste) nativePaste(e); });
  editor.addEventListener("input", () => { editorDirty = true; });
  window.addEventListener("focus", () => syncLocal(false));
  canvas.addEventListener("pointerdown", e => { if (e.button === 2) syncLocal(true); });
  el("selection-copy").onclick = () => { canvas.focus(); copySelection(false); };
  el("local-paste").onclick = pasteButton;
  take.onclick = () => { if (latest !== undefined) copyLocal(latest); };
  el("clip").onclick = () => openPanel(false);
  el("clip-close").onclick = closePanel;
  panel.onclose = () => {
    if (panel.hasAttribute("open")) return;
    waitingForPaste = editorDirty = false; if (session()) canvas.focus();
  };
  el("copy").onclick = () => copyLocal(editor.value);
  el("push").onclick = () => {
    if (waitingForPaste) { paste(editor.value); return; }
    lastShared = comparable(editor.value); editorDirty = false;
    send({type:"clipboard",text:editor.value}); status.textContent = "已发送到远端";
  };
  return {receive, shortcut, reset, notice, filesReceived:cancelCopy};
}
