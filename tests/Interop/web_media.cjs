const assert = require("node:assert/strict");
const {createHash} = require("node:crypto");
const {setTimeout:delay} = require("node:timers/promises");
const fs = require("node:fs"), path = require("node:path"), vm = require("node:vm");

function verifyWorkletSamples() {
  let processor;
  const emitted = [];
  const globals = {
    AudioWorkletProcessor:class { constructor() { this.port = {postMessage:buffer => emitted.push(new Int16Array(buffer))}; } },
    registerProcessor:(name,type) => { assert.equal(name,"desk-pcm"); processor = type; }
  };
  vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,"../../src/Remote.Web/wwwroot/audio-capture.js"),"utf8"),globals);
  const worklet = new processor(), left = new Float32Array(128).fill(.25), right = new Float32Array(128).fill(-.75);
  for (let i = 0; i < 8; i++) assert.equal(worklet.process([[left,right]]),true);
  assert.equal(emitted.length,1); assert.equal(emitted[0].length,2048);
  for (let i = 0; i < emitted[0].length; i += 2) { assert.equal(emitted[0][i],8192); assert.equal(emitted[0][i+1],-24576); }
  for (let i = 0; i < 8; i++) worklet.process([[right]]);
  assert.equal(emitted[1][0],-24576); assert.equal(emitted[1][1],-24576);
}

async function digestDownload(page,link) {
  const event = page.waitForEvent("download"); await link.click();
  const file = await event, stream = await file.createReadStream(), hash = createHash("sha256");
  for await (const chunk of stream) hash.update(chunk);
  return {name:file.suggestedFilename(), hash:hash.digest("hex")};
}
function observePlayback() {
  // Listen to the rendered Web Audio graph as well as the samples scheduled on it.
  window.mediaProbe = {started:0,peak:0};
  const start = AudioBufferSourceNode.prototype.start;
  AudioBufferSourceNode.prototype.start = function(...args) {
    const probe = window.mediaProbe, ctx = this.context;
    if (!probe.analyser) {
      probe.analyser = ctx.createAnalyser(); probe.split = ctx.createChannelSplitter(2); probe.split.connect(probe.analyser,0);
      const quiet = ctx.createGain(); quiet.gain.value = 0;
      probe.analyser.connect(quiet).connect(ctx.destination);
      const samples = new Float32Array(probe.analyser.fftSize);
      setInterval(() => { probe.analyser.getFloatTimeDomainData(samples); for (const v of samples) probe.peak = Math.max(probe.peak,Math.abs(v)); },8);
    }
    this.connect(probe.split); probe.started++; return start.apply(this,args);
  };
}
function syntheticCapture() {
  // Exercise the real MediaStream, worklet, network and playback pipeline using a generated tone.
  Object.defineProperty(navigator.mediaDevices,"getDisplayMedia",{value:async () => {
    const context = new AudioContext({sampleRate:48000}); await context.resume();
    const osc = context.createOscillator(), gain = context.createGain(), dest = context.createMediaStreamDestination();
    osc.frequency.value = 443; gain.gain.value = .33; osc.connect(gain).connect(dest); osc.start();
    dest.stream.getAudioTracks()[0].addEventListener("ended",() => context.close());
    return dest.stream;
  }});
}
module.exports = async function webMedia(browser,base,fixture) {
  verifyWorkletSamples();
  const ctx = await browser.newContext(), other = await browser.newContext(), guest = await browser.newContext();
  await ctx.addInitScript(observePlayback); await other.addInitScript(syntheticCapture);
  const page = await ctx.newPage(), peer = await other.newPage(), errors = [];
  let step = "QEMU audio";
  for (const p of [page,peer]) p.on("pageerror",e => errors.push(e.message));
  const bytes = Buffer.alloc(2*1024*1024+17); for (let i=0;i<bytes.length;i++) bytes[i] = (i*13+91)&255;
  const hash = data => createHash("sha256").update(data).digest("hex");
  try {
    fixture.enableAudio(true);
    await page.goto(base); await page.getByText("VNC",{exact:true}).click();
    await page.locator("#host").fill("127.0.0.1:" + fixture.server.address().port); await page.locator("#go").click();
    await page.waitForFunction(() => document.querySelector("#screen").width === 64);
    await page.locator("#media").click();
    for(let i=0;i<80 && !fixture.tone();i++) await delay(30);
    await page.waitForFunction(() => window.mediaProbe.peak > .1);
    // A system interruption leaves the user's playback switch on. A single sound
    // after idle must reach the output even if no further packets or clicks follow.
    await delay(650);
    await page.evaluate(async () => {
      const context = window.mediaProbe.analyser.context;
      await context.suspend(); window.mediaProbe.peak = 0;
      const resume = context.resume.bind(context);
      context.resume = async () => {
        delete context.resume;
        await new Promise(resolve => setTimeout(resolve,450)); return resume();
      };
    });
    assert.ok(fixture.tone());
    await page.waitForFunction(() => window.mediaProbe.analyser.context.state === "running" && window.mediaProbe.peak > .1, null, {timeout:4000});
    await page.locator("#audio-toggle").click(); await page.waitForFunction(() => document.querySelector("#audio-state").textContent.includes("静音"));
    await page.evaluate(() => { window.mediaProbe.peak = 0; });
    const scheduled = await page.evaluate(() => window.mediaProbe.started);
    assert.ok(fixture.tone()); await delay(650);
    assert.equal(await page.evaluate(() => window.mediaProbe.started), scheduled);
    await page.locator("#audio-toggle").click(); await page.waitForFunction(() => document.querySelector("#audio-state").textContent.includes("已开启"));
    assert.equal(await page.evaluate(() => window.mediaProbe.started), scheduled);
    assert.ok(fixture.tone());
    await page.waitForFunction(previous => window.mediaProbe.started > previous && window.mediaProbe.peak > .1, scheduled);
    await page.locator("#transfer-close").click();
    step = "browser file drop";
    await page.locator("#stage").evaluate((stage,length) => {
      const bytes = new Uint8Array(length); for(let i=0;i<length;i++) bytes[i]=(i*13+91)&255;
      const drop = new DataTransfer(); drop.items.add(new File([bytes],"报告🌙.bin")); drop.items.add(new File([],"empty.txt"));
      stage.dispatchEvent(new DragEvent("drop",{dataTransfer:drop,bubbles:true,cancelable:true}));
    },bytes.length);
    await page.waitForFunction(() => document.querySelector("#file-result").textContent.includes("传输页地址已发"));
    const url = await page.locator("#peer-url").inputValue(); assert.ok(url.startsWith(base + "/transfer/"));
    for(let i=0;i<80 && fixture.offered.at(-1)!==url;i++) await delay(20);
    assert.equal(fixture.offered.at(-1)===url,true,"link arrived on the VNC peer clipboard");
    const peerBase = url.split("#")[0], localBase = peerBase.replace("/peer/","/viewer/");
    assert.equal((await guest.request.get(peerBase+"list")).status(),403);
    step = "remote page pickup"; await peer.goto(url); await peer.locator("#peer-controls").waitFor();
    assert.ok(!peer.url().includes("#"));
    const download = await digestDownload(peer,peer.getByRole("link",{name:/报告/}));
    assert.deepEqual(download,{name:"报告🌙.bin",hash:hash(bytes)});
    assert.equal((await digestDownload(peer,peer.getByRole("link",{name:/empty/}))).hash,hash(Buffer.alloc(0)));
    assert.equal((await other.request.get(localBase+"list")).status(),403);
    step = "reverse transfer"; await peer.locator("#peer-picker").setInputFiles({name:"返程.txt",mimeType:"text/plain",buffer:Buffer.from("返回文件\n✅")});
    await peer.waitForFunction(() => document.querySelector("#peer-result").textContent.includes("已发送"));
    await page.bringToFront();
    await page.locator("#received-list a").waitFor();
    assert.deepEqual(await digestDownload(page,page.getByRole("link",{name:/返程/})),{name:"返程.txt",hash:hash(Buffer.from("返回文件\n✅"))});
    // The file helper uses the same path on a plain VNC server with no audio extension.
    step = "audio worklet relay"; await page.evaluate(() => { window.mediaProbe.peak=0; });
    await peer.bringToFront(); await peer.locator("#share-sound").click();
    await peer.waitForFunction(() => document.querySelector("#share-status").textContent.includes("正在共享") || !document.querySelector("#resume-sound").hidden);
    if (await peer.locator("#resume-sound").isVisible()) await peer.locator("#resume-sound").click();
    await peer.waitForFunction(() => document.querySelector("#share-status").textContent.includes("正在共享"));
    await page.bringToFront();
    await page.waitForFunction(() => window.mediaProbe.peak > .12);
    const capturedWith = await peer.evaluate(() => capture.node.constructor.name);
    await peer.locator("#share-sound").click();
    await page.locator("#transfer-close").click(); await page.locator("#end").click();
    for(let i=0;i<100 && (await other.request.get(peerBase+"list")).status() !== 404;i++) await delay(25);
    assert.equal((await other.request.get(peerBase+"list")).status(),404);
    step = "native TightVNC upload"; fixture.enableTight(true); fixture.enableAudio(false);
    await page.locator("#go").click(); await page.locator("#media").click();
    await page.locator("#remote-directory").fill("C:\\Inbox");
    await page.locator("#upload-picker").setInputFiles({name:"原生🌙.bin",mimeType:"application/octet-stream",buffer:bytes});
    await page.waitForFunction(() => document.querySelector("#file-result").textContent.includes("远端服务已确认"));
    assert.equal(hash(fixture.storedFiles.get("/C:/Inbox/原生🌙.bin")),hash(bytes));
    fixture.storedFiles.set("/C:/Inbox/existing.bin",Buffer.from("original"));
    await page.locator("#transfer-panel").evaluate(panel => {
      const data = new DataTransfer(); data.items.add(new File(["new"],"existing.bin"));
      panel.dispatchEvent(new DragEvent("drop",{dataTransfer:data,bubbles:true,cancelable:true}));
    });
    await page.waitForFunction(() => document.querySelector("#file-result").textContent.includes("destination exists"));
    assert.equal(fixture.storedFiles.get("/C:/Inbox/existing.bin").toString(),"original");
    assert.ok(![...fixture.storedFiles.keys()].some(n=>n.endsWith(".part")));
    await page.locator("#transfer-close").click(); await page.locator("#end").click();
    assert.deepEqual(errors,[]);
    console.log("Chromium: native TightVNC and browser file uploads, reverse download/SHA-256, role isolation and revocation, QEMU and shared Web Audio ("+capturedWith+") passed");
  } catch (e) {
    console.error("media check",step,await page.locator("#file-result").textContent(),await page.locator("#audio-state").textContent(),
      await peer.locator("#share-status").count() ? await peer.evaluate(() => [byId("share-status").textContent,byId("peer-result").textContent,capture?.ctx?.state,!!capture?.node,!!capture?.ws]) : "",
      await page.evaluate(() => [window.mediaProbe?.started,window.mediaProbe?.peak]),errors);
    throw e;
  } finally { fixture.enableAudio(false); fixture.enableTight(false); await Promise.all([ctx.close(),other.close(),guest.close()]); }
};
