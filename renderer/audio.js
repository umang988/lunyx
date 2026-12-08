'use strict';
/* The mirror's sound (mirror.js): interleaved stereo floats arrive from the page and are played in order.
   The queue is kept short, so the sound stays with the picture: playback starts once 40 ms are queued, and
   if more than 200 ms pile up (the PC was busy) the oldest are dropped down to 60 ms. */
class LunyxPcm extends AudioWorkletProcessor {
  constructor() {
    super();
    this.cap = 48000 * 2 * 2;        // two seconds of stereo
    this.buf = new Float32Array(this.cap);
    this.r = 0; this.w = 0; this.n = 0;
    this.playing = false;
    this.port.onmessage = (e) => this.add(e.data);
  }

  add(f) {
    const { buf, cap } = this;
    for (let i = 0; i < f.length; i++) { buf[this.w] = f[i]; this.w = (this.w + 1) % cap; }
    this.n += f.length;
    const max = 48000 * 2 * 0.2, keep = 48000 * 2 * 0.06;
    if (this.n > max) { const drop = this.n - keep; this.r = (this.r + drop) % cap; this.n = keep; }
  }

  process(inputs, outputs) {
    const out = outputs[0], L = out[0], R = out[1] || out[0];
    if (!this.playing) {
      if (this.n >= 48000 * 2 * 0.04) this.playing = true;
      else { L.fill(0); R.fill(0); return true; }
    }
    const { buf, cap } = this;
    for (let i = 0; i < L.length; i++) {
      if (this.n >= 2) {
        L[i] = buf[this.r]; R[i] = buf[(this.r + 1) % cap];
        this.r = (this.r + 2) % cap; this.n -= 2;
      } else { L[i] = 0; R[i] = 0; this.playing = false; }
    }
    return true;
  }
}
registerProcessor('lunyx-pcm', LunyxPcm);
