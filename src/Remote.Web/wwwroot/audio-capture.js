"use strict";
class DeskPcm extends AudioWorkletProcessor {
  constructor() { super(); this.frame = new Int16Array(2048); this.at = 0; }
  process(inputs) {
    const left = inputs[0]?.[0], right = inputs[0]?.[1] || left;
    if (!left) return true;
    for (let i=0; i<left.length; i++) {
      this.frame[this.at++] = Math.max(-32768,Math.min(32767,left[i]*32768));
      this.frame[this.at++] = Math.max(-32768,Math.min(32767,right[i]*32768));
      if (this.at === this.frame.length) {
        this.port.postMessage(this.frame.buffer,[this.frame.buffer]); this.frame = new Int16Array(2048); this.at = 0;
      }
    }
    return true;
  }
}
registerProcessor("desk-pcm",DeskPcm);
