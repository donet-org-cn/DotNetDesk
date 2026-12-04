// Run after a Release build. Requires Playwright with WebKit and Chromium installed.
// PLAYWRIGHT_MODULE and CHROMIUM_PATH optionally select an existing installation.
const { chromium, webkit, devices } = require(process.env.PLAYWRIGHT_MODULE || "playwright");
const assert = require("node:assert/strict");
const { spawn } = require("node:child_process");
const net = require("node:net");
const path = require("node:path");
const { once } = require("node:events");
const { setTimeout: delay } = require("node:timers/promises");
const { deflateSync, inflateSync } = require("node:zlib");

function rfbServer() {
  let presses = 0, releases = 0, sendAudio = false, tight = false;
  const storedFiles = new Map();
  const audioClients = new Set();
  const sockets = new Set(), selections = new Set(), pasted = [], offered = [];
  const server = net.createServer(async socket => {
    let remoteText, localText = "", ctrl = false;
    const useTight = tight; let writing, blocks = [];
    function cutMessage(body) {
      const head = Buffer.alloc(8); head[0] = 3; head.writeInt32BE(-body.length,4);
      socket.write(Buffer.concat([head,body]));
    }
    function remoteCopy(text) { remoteText = text; cutMessage(Buffer.from([8,0,0,1])); }
    sockets.add(socket); selections.add(remoteCopy);
    socket.on("close", () => { sockets.delete(socket); selections.delete(remoteCopy); audioClients.delete(socket); });
    const stream = socket[Symbol.asyncIterator]();
    let buffer = Buffer.alloc(0);
    async function take(size) {
      while (buffer.length < size) {
        const item = await stream.next();
        if (item.done) throw new Error("connection closed");
        buffer = Buffer.concat([buffer, item.value]);
      }
      const part = buffer.subarray(0,size); buffer = buffer.subarray(size);
      return part;
    }
    try {
      const banner = useTight ? "RFB 003.008\n" : "RFB 003.003\n";
      socket.write(banner); assert.equal((await take(12)).toString(),banner);
      if (useTight) {
        socket.write(Buffer.from([1,16])); assert.equal((await take(1))[0],16); socket.write(Buffer.alloc(12));
      } else socket.write(Buffer.from([0,0,0,1]));
      await take(1);
      const init = Buffer.alloc(24); init.writeUInt16BE(64); init.writeUInt16BE(48,2);
      Buffer.from([32,24,0,1,0,255,0,255,0,255,16,8,0]).copy(init,4);
      socket.write(init);
      if (useTight) {
        const serverCaps = [[0x107,"FTSFURLY"],[0x109,"FTSUDRLY"],[0x10b,"FTSUERLY"],[0x114,"FTSFTRLY"],[0x116,"FTSFMRLY"],[0x119,"FTLRFRLY"]];
        const clientCaps = [[0x106,"FTCFURST"],[0x108,"FTCUDRST"],[0x10a,"FTCUERST"],[0x113,"FTCFRRST"],[0x115,"FTCFMRST"]];
        const capHeader = Buffer.alloc(8); capHeader.writeUInt16BE(serverCaps.length); capHeader.writeUInt16BE(clientCaps.length,2);
        socket.write(capHeader);
        for (const [op,sig] of [...serverCaps,...clientCaps]) {
          const cap=Buffer.alloc(16); cap.writeUInt32BE(0xfc000000+op); cap.write("TGHT"+sig,4,"ascii"); socket.write(cap);
        }
      }
      let sent = false, color;
      while (true) {
        const type = (await take(1))[0];
        if (type === 0) {
          const format = await take(19);
          assert.equal(format[3],32); assert.equal(format[5],0);
          color = Buffer.alloc(4);
          color.writeUInt32LE(((205 << format[13]) | (90 << format[14]) | (49 << format[15])) >>> 0);
        }
        else if (type === 2) {
          const header = await take(3), encodings = await take(4 * header.readUInt16BE(1));
          assert.ok(encodings.includes(Buffer.from("c0a1e5ce","hex")));
          cutMessage(Buffer.from([31,0,0,1,0,32,0,0]));
        }
        else if (type === 3) {
          await take(9);
          if (sent) continue;
          sent = true;
          const header = Buffer.alloc(16); header.writeUInt16BE(1,2); header.writeUInt16BE(64,8); header.writeUInt16BE(48,10);
          socket.write(Buffer.concat([header, Buffer.alloc(64 * 48 * 4, color)]));
          if (sendAudio) { const caps=Buffer.alloc(16); caps.writeUInt16BE(1,2); caps.writeInt32BE(-259,12); socket.write(caps); }
        } else if (type === 252) {
          const op = (await take(3)).readUIntBE(0,3);
          const str = async () => { const b=await take((await take(4)).readUInt32BE()); assert.equal(b.at(-1),0); return b.subarray(0,-1).toString("utf8"); };
          let answer=op+1, detail;
          if (op===0x106) {
            writing=await str(); assert.match(writing,/^\/C:\/Inbox\/\.remote-[a-f0-9]{32}\.part$/);
            assert.deepEqual(await take(9),Buffer.alloc(9)); blocks=[];
          } else if (op===0x108) {
            assert.ok(writing); const h=await take(9); assert.equal(h[0],0); assert.equal(h.readUInt32BE(1),h.readUInt32BE(5));
            blocks.push(await take(h.readUInt32BE(1)));
          } else if (op===0x10a) {
            await take(10); storedFiles.set(writing,Buffer.concat(blocks)); writing=null;
          } else if (op===0x115) {
            const src=await str(), dst=await str();
            if (storedFiles.has(dst)) {answer=0x119; detail=Buffer.from("destination exists\0");}
            else {storedFiles.set(dst,storedFiles.get(src)); storedFiles.delete(src);}
          } else if (op===0x113) storedFiles.delete(await str());
          else throw Error("unexpected Tight file message");
          const code=Buffer.alloc(4); code.writeUInt32BE(0xfc000000+answer); socket.write(code);
          if (detail) {const n=Buffer.alloc(4); n.writeUInt32BE(detail.length); socket.write(Buffer.concat([n,detail]));}
        } else if (type === 255) {
          assert.equal((await take(1))[0],1); const op=(await take(2)).readUInt16BE();
          if (op === 2) assert.deepEqual(await take(6),Buffer.from([3,2,0,0,187,128]));
          else if (op === 0) audioClients.add(socket); else throw Error("unexpected audio operation");
        } else if (type === 4) {
          const key = await take(7), sym = key.readUInt32BE(3);
          if (sym === 0xffe3) ctrl = !!key[0];
          if (ctrl && key[0] && (sym === 99 || sym === 120))
            remoteCopy(sym === 99 ? "远端复制\n🌏" : "远端剪切\n🌏");
          if (ctrl && key[0] && sym === 118) pasted.push(localText);
        } else if (type === 5) {
          const pointer = await take(5);
          if (pointer[0] & 1) presses++; else releases++;
        } else if (type === 6) {
          const header = await take(7), size = header.readInt32BE(3), body = await take(Math.abs(size));
          if (size >= 0) localText = body.toString("latin1");
          else if (body[0] === 16) {
            const data = inflateSync(body.subarray(4));
            assert.equal(data.readUInt32BE(0),data.length - 4);
            localText = data.subarray(4,-1).toString("utf8").replaceAll("\r\n","\n");
          } else if (body[0] === 2) {
            const text = Buffer.from(remoteText.replaceAll("\n","\r\n") + "\0","utf8");
            const size = Buffer.alloc(4); size.writeUInt32BE(text.length);
            cutMessage(Buffer.concat([Buffer.from([16,0,0,1]),deflateSync(Buffer.concat([size,text]))]));
          } else { assert.equal(body[0],31); continue; }
          if (size >= 0 || body[0] === 16) {
            offered.push(localText); if (localText === "mobile-test") remoteCopy("echo:mobile-test");
          }
        } else throw Error("unexpected RFB message " + type);
      }
    } catch (e) { if (!socket.destroyed && e.message !== "connection closed") server.emit("error",e); }
    finally { socket.destroy(); }
  });
  return { server, buttons: () => [presses,releases], pasted, offered, copy(text) { for (const select of selections) select(text); },
    enableAudio(value) { sendAudio=value; },
    enableTight(value) { tight=value; }, storedFiles,
    tone() {
      if (!audioClients.size) return false;
      const packet=Buffer.alloc(8+24000*4); packet.set([255,1,0,2]); packet.writeUInt32BE(packet.length-8,4);
      for(let i=0;i<24000;i++){ const n=Math.round(12000*Math.sin(i*440*2*Math.PI/48000)); packet.writeInt16LE(n,8+i*4); packet.writeInt16LE(-n,10+i*4); }
      for (const peer of audioClients) peer.write(packet); return true;
    },
    close() { sockets.forEach(s => s.destroy()); server.close(); } };
}

async function expectPaste(fixture, count, text) {
  for (let i = 0; i < 150 && fixture.pasted.length < count; i++) await delay(20);
  assert.equal(fixture.pasted.length,count); assert.equal(fixture.pasted.at(-1),text);
}

function mobileClipboard(deny) {
  // Isolate the device clipboard, with a gesture-dependent delayed write as in WebKit.
  window.testClipboard = "";
  Object.defineProperty(navigator,"clipboard",{configurable:true,value:{
    async write(items) {
      if (deny || navigator.userActivation?.isActive === false) throw Error("gesture required");
      const blob = await items[0].getType("text/plain"); window.testClipboard = (await blob.text()).replaceAll("\r\n","\n");
    },
    async writeText() { throw Error("gesture required"); },
    async readText() { if (deny) throw Error("paste permission"); return window.testClipboard; }
  }});
  if (typeof ClipboardItem !== "function") window.ClipboardItem = class {
    constructor(types) { this.types = types; } getType(type) { return this.types[type]; }
  };
}

async function runBrowser(browser, device, base, fixture, fallback) {
  const ctx = await browser.newContext(devices[device]);
  const page = await ctx.newPage(), errors = [];
  page.setDefaultTimeout(10000); page.on("pageerror", err => errors.push(err.message));
  try {
    await page.addInitScript(mobileClipboard, fallback);
    if (fallback) await page.addInitScript(() => {
      window.AudioContext = class { constructor() { throw Error("unavailable"); } };
      window.HTMLDialogElement.prototype.showModal = undefined;
      window.ResizeObserver = window.createImageBitmap = undefined;
    });
    const landing = await page.goto(base);
    assert.equal(landing.headers()["cache-control"],"no-store");
    assert.ok(landing.headers()["content-security-policy"].includes(base.replace("http:", "ws:")));
    const js = await page.locator("script[src*='desk.js']").getAttribute("src");
    assert.match(js,/desk\.js\?v=[0-9A-F]{16}/); assert.equal(await page.locator("#boot-note").isHidden(),true);
    assert.match(await page.locator("script[src*='clipboard.js']").getAttribute("src"),/clipboard\.js\?v=[0-9A-F]{16}/);
    await page.getByText("VNC",{exact:true}).tap();
    const port = fixture.server.address().port;
    await page.locator("#targets option").waitFor({state:"attached"});
    assert.equal(await page.locator("#targets option").getAttribute("value"),"127.0.0.1:" + port);
    if (fallback) await page.locator("#host").fill("127.0.0.1：" + port);
    else { await page.locator("#host").fill("127.0.0.1"); await page.locator("#port").fill(String(port)); }
    await page.locator("#go").tap();
    await page.waitForFunction(() => {
      const c = document.querySelector("#screen");
      return c.width === 64 && c.getContext("2d").getImageData(0,0,1,1).data[0] === 205;
    });
    const prior = fixture.buttons();
    await page.locator("#screen").tap();
    await page.locator("#clip").tap(); await page.locator("#cliptext").fill("mobile-test");
    await page.locator("#push").tap();
    await page.waitForFunction(() => document.querySelector("#cliptext").value === "echo:mobile-test");
    const after = fixture.buttons(); assert.ok(after[0] > prior[0] && after[1] > prior[1]);
    await page.locator("#clip-close").tap();
    await page.locator("#media").tap();
    const chooser = page.waitForEvent("filechooser");
    await page.locator("#choose-files").tap();
    await (await chooser).setFiles({name:"手机照片.bin",mimeType:"application/octet-stream",buffer:Buffer.from([0,128,255])});
    await page.waitForFunction(() => document.querySelector("#file-result").textContent.includes("传输页地址已发"));
    await page.locator("#transfer-close").tap();
    let count = fixture.pasted.length;
    await page.locator("#selection-copy").tap();
    if (fallback) {
      await page.locator("#take-remote").waitFor();
      // Avoid touching a developer's OS clipboard through the legacy selection fallback.
      await page.evaluate(() => { document.execCommand = () => false; });
      await page.locator("#take-remote").tap();
      assert.equal(await page.locator("#cliptext").inputValue(),"远端复制\n🌏");
      await page.locator("#clip-close").tap(); await page.locator("#local-paste").tap();
      await page.locator("#clipboard[open]").waitFor();
      await page.locator("#cliptext").evaluate(box => {
        const data = new DataTransfer(); data.setData("text/plain","系统粘贴\n🍐");
        box.dispatchEvent(new ClipboardEvent("paste", {bubbles:true,cancelable:true,clipboardData:data}));
      });
      await expectPaste(fixture,++count,"系统粘贴\n🍐");
    } else {
      await page.waitForFunction(() => window.testClipboard === "远端复制\n🌏");
      await page.evaluate(() => { window.testClipboard = "本机手机\n🍐"; });
      await page.locator("#local-paste").tap(); await expectPaste(fixture,++count,"本机手机\n🍐");
      await page.locator("#screen").focus(); await page.keyboard.press("Meta+x");
      await page.waitForFunction(() => window.testClipboard === "远端剪切\n🌏");
      await page.evaluate(() => { navigator.clipboard.readText = () => new Promise(resolve => { window.finishRead = resolve; }); });
      await page.locator("#local-paste").tap();
      await page.evaluate(() => { window.dispatchEvent(new Event("focus")); window.finishRead("授权后粘贴"); });
      await expectPaste(fixture,++count,"授权后粘贴");
      await page.locator("#local-paste").tap();
    }
    await page.locator("#end").tap();
    if (!fallback) {
      await page.evaluate(() => window.finishRead("过期的会话")); await delay(70);
      assert.equal(fixture.pasted.length,count);
    }
    assert.equal(await page.locator("#go").isEnabled(),true);
    await page.locator("#host").fill("127.0.0.1:1"); await page.locator("#go").tap();
    await page.waitForFunction(() => document.querySelector("#message").textContent.includes("网关未配置目标 127.0.0.1:1") && !document.querySelector("#go").disabled);
    const pin = "a".repeat(64);
    await page.routeWebSocket("**/session", route => {
      route.onMessage(msg => {
        const command = JSON.parse(msg);
        if (command.host === "closed.invalid") route.close({code:1000});
        else if (command.approvedPin) route.send(JSON.stringify({type:"error",message:"fixture login result"}));
        else route.send(JSON.stringify({type:"certificate",certificate:{fingerprint:pin,reason:"fixture identity"}}));
      });
    });
    // WebKit installs Playwright's route hook when the next document initializes.
    await page.goto(base); await page.locator("#host").fill("127.0.0.1");
    await page.locator("#go").tap(); await page.locator("#cert-once").waitFor();
    assert.equal(await page.locator("#cert-fingerprint").textContent(),pin); await page.locator("#cert-once").tap();
    await page.waitForFunction(() => document.querySelector("#message").textContent === "fixture login result");
    await page.locator("#go:enabled").waitFor(); await page.locator("#host").fill("closed.invalid"); await page.locator("#go").tap();
    await page.waitForFunction(() => document.querySelector("#message").textContent.includes("桌面尚未就绪") && !document.querySelector("#go").disabled);
    assert.deepEqual(errors,[]);
    console.log(device + (fallback ? " clipboard permission denied" : " clipboard gesture granted") + " passed frame, touch, file picker upload, direct clipboard and certificate confirmation");
  } catch (error) {
    console.error(device, {fallback, status:await page.locator("#status").textContent(),
      message:await page.locator("#message").textContent(), errors});
    throw error;
  } finally { await ctx.close(); }
}

async function desktopClipboard(browser, base, fixture) {
  const ctx = await browser.newContext();
  await ctx.grantPermissions(["clipboard-read","clipboard-write"], {origin:base});
  const page = await ctx.newPage(), editor = await ctx.newPage(), errors = [];
  page.on("pageerror", err => errors.push(err.message));
  try {
    await editor.route("**/test-editor", r => r.fulfill({contentType:"text/html",body:'<textarea id="text"></textarea>'}));
    await editor.goto(base + "/test-editor");
    await page.bringToFront(); await page.goto(base); await page.getByText("VNC",{exact:true}).click();
    await page.locator("#host").fill("127.0.0.1:" + fixture.server.address().port); await page.locator("#go").click();
    await page.waitForFunction(() => document.querySelector("#screen").width === 64);
    const screen = page.locator("#screen"), local = editor.locator("#text");
    if (await page.evaluate(() => document.fullscreenEnabled)) {
      await page.locator("#full").click(); await page.waitForFunction(() => document.fullscreenElement === document.documentElement);
      assert.ok(await page.locator("#local-paste").isVisible());
      await page.locator("#full").click(); await page.waitForFunction(() => !document.fullscreenElement);
    }
    const expectLocal = async (expected) => {
      await page.waitForFunction(() => document.querySelector("#clipstatus").textContent === "已复制到本机");
      await editor.bringToFront(); await local.fill(""); await local.focus();
      await editor.keyboard.press("Control+v"); assert.equal(await local.inputValue(),expected);
    };
    await screen.focus(); await page.keyboard.press("Control+c"); await expectLocal("远端复制\n🌏");
    // Copy with the browser's native shortcut in an independent text editor, then paste on the canvas.
    const ours = "跨窗口粘贴\n行二 🌙";
    await local.fill(ours); await local.press("Control+a"); await editor.keyboard.press("Control+c");
    await page.bringToFront(); await screen.focus();
    let count = fixture.pasted.length;
    await page.keyboard.press("Control+v"); await expectPaste(fixture,++count,ours);
    await page.keyboard.press("Control+x");
    await page.waitForFunction(() => document.querySelector("#cliptext").value === "远端剪切\n🌏");
    await expectLocal("远端剪切\n🌏");
    // A selection published from a remote application's menu arrives independently of any local copy key.
    await page.bringToFront(); await screen.focus(); fixture.copy("远端菜单\n✅");
    await page.waitForFunction(() => document.querySelector("#cliptext").value === "远端菜单\n✅");
    await expectLocal("远端菜单\n✅");
    await local.fill("右键菜单文本"); await local.press("Control+a"); await editor.keyboard.press("Control+c");
    await page.bringToFront(); await screen.click({button:"right"});
    for (let i = 0; i < 100 && fixture.offered.at(-1) !== "右键菜单文本"; i++) await delay(20);
    assert.equal(fixture.offered.at(-1),"右键菜单文本");
    // Native paste events remain usable even when script cannot access the clipboard.
    await page.evaluate(() => Object.defineProperty(navigator,"clipboard",{configurable:true,value:undefined}));
    await editor.bringToFront(); await local.fill("原生粘贴 🌱"); await local.press("Control+a"); await editor.keyboard.press("Control+c");
    await page.bringToFront(); await screen.focus(); await page.keyboard.press("Control+v");
    await expectPaste(fixture,++count,"原生粘贴 🌱");
    await page.locator("#end").click();
    assert.deepEqual(errors,[]);
    console.log("Desktop Chromium native cross-window Ctrl+C/X/V, remote menus, native paste without Clipboard API and Unicode multiline paste passed");
  } finally { await ctx.close(); }
}

async function main() {
  const dll = path.resolve(__dirname, "../../src/Remote.Web/bin/Release/net10.0/Remote.Web.dll");
  const fixture = rfbServer();
  fixture.server.listen(0,"127.0.0.1"); await once(fixture.server,"listening");
  const app = spawn("dotnet",[dll,"--urls=http://127.0.0.1:0","--Gateway:AllowedTargets:0=127.0.0.1:" + fixture.server.address().port],{cwd:path.dirname(dll),windowsHide:true});
  try {
    const base = await new Promise((resolve,reject) => {
      const timeout = setTimeout(() => reject(Error("gateway startup timed out")),15000);
      let log = ""; app.stdout.on("data", data => {
        log = (log + data).slice(-8192);
        const match = log.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/);
        if (match) { clearTimeout(timeout); resolve(match[1]); }
      });
      app.once("error",reject); app.once("exit", code => { clearTimeout(timeout); reject(Error("gateway exit "+code)); });
    });
    for (const [engine,device,options] of [[webkit,"iPhone 13",{}],[chromium,"Pixel 7",{executablePath:process.env.CHROMIUM_PATH}]]) {
      if (process.env.MEDIA_ONLY && engine !== chromium) continue;
      const browser = await engine.launch(options);
      try {
        if (!process.env.MEDIA_ONLY) {
          for (const fallback of [false,true]) await runBrowser(browser,device,base,fixture,fallback);
          if (engine === chromium) await desktopClipboard(browser,base,fixture);
        }
        if (engine === chromium) await require("./web_media.cjs")(browser,base,fixture);
      }
      finally { await browser.close(); }
    }
  } finally { fixture.close(); app.kill(); }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
