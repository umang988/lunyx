'use strict';
/* The mirror: the phone's screen in the window, with the phone's sound, and the mouse and keyboard
   working on the phone.
   - The app streams scrcpy's packets on a WebSocket (native/Mirror/Mirror.cs has the message format).
   - Video is H.264, decoded by the graphics card through WebCodecs and drawn on a canvas as each frame
     is ready: no buffering, so it follows the phone as closely as the link allows.
   - Sound is raw 48 kHz stereo, played through an AudioWorklet (audio.js) that keeps ~60 ms queued.
   - Input is built here in scrcpy's control format (its ControlMessageReader.java) and sent as it is:
     left button or a finger = touch, right button = Back, middle = Home, wheel = scroll, typing = text. */

const MSG = (() => {
  const buf = (n) => { const b = new ArrayBuffer(n); return [b, new DataView(b)]; };
  const fp16 = (f) => { const v = Math.max(-1, Math.min(1, f / 16)); return v >= 1 ? 0x7fff : Math.max(-0x8000, Math.round(v * 0x8000)); };
  return {
    // INJECT_KEYCODE: type 0, action, keycode, repeat, meta state
    key(action, code, repeat, meta) { const [b, v] = buf(14); v.setUint8(0, 0); v.setUint8(1, action); v.setUint32(2, code); v.setUint32(6, repeat); v.setUint32(10, meta); return b; },
    // INJECT_TEXT: type 1, length, UTF-8 (the server takes up to 300 characters)
    text(s) { const t = new TextEncoder().encode(s); const b = new Uint8Array(5 + t.length); new DataView(b.buffer).setUint32(1, t.length); b[0] = 1; b.set(t, 5); return b.buffer; },
    // INJECT_TOUCH_EVENT: type 2, action, pointer id (u64), x, y, screen w, h (u16), pressure (u16 fixed point), action button, buttons
    touch(action, id, x, y, w, h, pressure, actionButton, buttons) {
      const [b, v] = buf(32);
      v.setUint8(0, 2); v.setUint8(1, action); v.setBigUint64(2, id); v.setInt32(10, x); v.setInt32(14, y);
      v.setUint16(18, w); v.setUint16(20, h); v.setUint16(22, pressure); v.setUint32(24, actionButton); v.setUint32(28, buttons);
      return b;
    },
    // INJECT_SCROLL_EVENT: type 3, x, y, w, h, hscroll, vscroll (i16 fixed point of [-16, 16]), buttons
    scroll(x, y, w, h, hs, vs) {
      const [b, v] = buf(21);
      v.setUint8(0, 3); v.setInt32(1, x); v.setInt32(5, y); v.setUint16(9, w); v.setUint16(11, h);
      v.setInt16(13, fp16(hs)); v.setInt16(15, fp16(vs)); v.setUint32(17, 0);
      return b;
    },
    back: (action) => new Uint8Array([4, action]).buffer,      // BACK_OR_SCREEN_ON: Back, or wakes the screen if it is off
    one: (type) => new Uint8Array([type]).buffer,              // 5 notifications, 6 quick settings, 7 collapse, 11 rotate, 17 new key frame
    copy: (key) => new Uint8Array([8, key]).buffer,            // GET_CLIPBOARD: 1 copy, 2 cut (the phone then sends its clipboard)
  };
})();

const MOUSE = 0xFFFFFFFFFFFFFFFFn;   // scrcpy's pointer id for the mouse (-1)
const META = { shift: 0x1, alt: 0x2, ctrl: 0x1000, meta: 0x10000 };
// Android key codes for keys that are not text.
const KEYCODES = {
  Enter: 66, NumpadEnter: 66, Backspace: 67, Tab: 61, Escape: 111, Delete: 112,
  ArrowUp: 19, ArrowDown: 20, ArrowLeft: 21, ArrowRight: 22, Home: 122, End: 123, PageUp: 92, PageDown: 93, Insert: 124,
  F1: 131, F2: 132, F3: 133, F4: 134, F5: 135, F6: 136, F7: 137, F8: 138, F9: 139, F10: 140, F11: 141, F12: 142,
  Space: 62, Minus: 69, Equal: 70, BracketLeft: 71, BracketRight: 72, Backslash: 73, Semicolon: 74, Quote: 75, Slash: 76, Comma: 55, Period: 56, Backquote: 68,
};
const keycodeOf = (code) => {
  if (code in KEYCODES) return KEYCODES[code];
  if (/^Key[A-Z]$/.test(code)) return 29 + code.charCodeAt(3) - 65;   // KEYCODE_A = 29
  if (/^Digit[0-9]$/.test(code)) return 7 + Number(code[5]);           // KEYCODE_0 = 7
  return null;
};

// The phone's codec config (SPS) names the H.264 profile and level WebCodecs needs: avc1.PPCCLL.
function avcCodec(config) {
  for (let i = 0; i + 4 < config.length; i++) {
    if (config[i] === 0 && config[i + 1] === 0 && config[i + 2] === 1 && (config[i + 3] & 0x1f) === 7) {
      const hx = (n) => n.toString(16).padStart(2, '0');
      return 'avc1.' + hx(config[i + 4]) + hx(config[i + 5]) + hx(config[i + 6]);
    }
  }
  return 'avc1.42E01F';
}

// Sound: the worklet holds a short queue and plays it; this side turns 16-bit samples into floats.
class Speaker {
  async open() {
    this.ctx = new AudioContext({ latencyHint: 'interactive', sampleRate: 48000 });
    await this.ctx.audioWorklet.addModule('audio.js');
    this.node = new AudioWorkletNode(this.ctx, 'lunyx-pcm', { numberOfInputs: 0, outputChannelCount: [2] });
    this.node.connect(this.ctx.destination);
    if (this.ctx.state === 'suspended') this.ctx.resume().catch(() => {});
  }
  push(u8) {
    if (!this.node) return;
    const n = u8.length >> 1, s = new Int16Array(u8.buffer, u8.byteOffset, n), f = new Float32Array(n);
    for (let i = 0; i < n; i++) f[i] = s[i] / 32768;
    this.node.port.postMessage(f, [f.buffer]);
  }
  close() { try { this.ctx && this.ctx.close(); } catch { /* closed */ } this.node = null; }
}

class MirrorView {
  // onState({ state: 'starting'|'live'|'size'|'stats'|'ended', ... }) tells the page what to show around the screen.
  // bare: the screen fills the stage edge to edge (an app's own window), without the phone's frame around it.
  constructor(stage, onState, { bare = false } = {}) {
    this.stage = stage;
    this.onState = onState;
    this.bare = bare;
    this.canvas = h('canvas', { tabIndex: 0 });
    this.ctx2d = this.canvas.getContext('2d', { alpha: false, desynchronized: true });
    this.frame = h('div', { class: 'mirror-frame' }, this.canvas);
    this.vw = 0; this.vh = 0;
    this.stats = { frames: 0, bytes: 0, fps: 0, mbps: 0 };
    this.downs = new Map();   // pointer id -> scrcpy pointer id, while pressed
    this.bind();
    this.fit = this.fit.bind(this);
    this.ro = new ResizeObserver(this.fit);
    this.ro.observe(stage);
    this.statTimer = setInterval(() => {
      this.stats.fps = this.stats.frames; this.stats.mbps = this.stats.bytes * 8 / 1e6;
      this.stats.frames = 0; this.stats.bytes = 0;
      if (this.live) this.onState({ state: 'stats' });
    }, 1000);
  }

  async start(phone, options) {
    this.stop(true);
    this.closed = false;
    this.onState({ state: 'starting' });
    // The old session must be gone first: with the same settings the app would hand it back, then stop it.
    await this.stopping;
    let r;
    try { r = await api('mirror.start', { phone, options }); }
    catch (e) { this.onState({ state: 'ended', reason: e.message, failed: true }); return; }
    if (this.closed) { api('mirror.stop', { id: r.id }).catch(() => {}); return; }
    this.session = r;
    if (r.audio) { try { this.speaker = new Speaker(); await this.speaker.open(); } catch (e) { console.warn(e); this.speaker = null; } }
    this.decoder = this.newDecoder();
    const ws = this.ws = new WebSocket(`ws://127.0.0.1:${state.info.port}/mirror?k=${state.info.key}&id=${r.id}`);
    ws.binaryType = 'arraybuffer';
    ws.onmessage = (e) => this.data(new Uint8Array(e.data));
    ws.onclose = () => { if (this.ws === ws && !this.closed) this.end(this.endReason || 'The connection to the phone closed.'); };
  }

  newDecoder() {
    this.config = null; this.needKey = true;
    return new VideoDecoder({
      output: (f) => this.draw(f),
      error: (e) => { console.warn('decoder', e); this.recover(); },
    });
  }

  // A decoder error (a lost packet, a driver hiccup): start again from the next key frame.
  recover() {
    if (this.closed) return;
    try { this.decoder.close(); } catch { /* closed */ }
    this.decoder = this.newDecoder();
    this.send(MSG.one(17));
  }

  data(u8) {
    const v = new DataView(u8.buffer, u8.byteOffset, u8.byteLength);
    switch (u8[0]) {
      case 1: {   // a capture session: new size (rotation, resolution)
        const w = v.getUint32(1), ht = v.getUint32(5);
        if (w !== this.vw || ht !== this.vh) { this.vw = w; this.vh = ht; this.canvas.width = w; this.canvas.height = ht; this.fit(); this.onState({ state: 'size' }); }
        this.needKey = true;
        if (!this.live) { this.live = true; this.onState({ state: 'live' }); }
        break;
      }
      case 2: {
        this.stats.bytes += u8.length;
        const flags = u8[1], data = u8.subarray(10);
        if (flags & 1) {
          this.config = data.slice();
          if (this.decoder.state === 'closed') this.decoder = this.newDecoder(), this.config = data.slice();
          this.decoder.configure({ codec: avcCodec(this.config), optimizeForLatency: true });
          this.needKey = true;
          return;
        }
        if (!this.config || this.decoder.state !== 'configured') return;
        const key = (flags & 2) !== 0;
        if (this.needKey && !key) return;
        let chunk = data;
        if (key) { chunk = new Uint8Array(this.config.length + data.length); chunk.set(this.config); chunk.set(data, this.config.length); this.needKey = false; }
        const pts = Number(v.getBigUint64(2));
        try { this.decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: pts, data: chunk })); }
        catch (e) { console.warn(e); this.recover(); }
        break;
      }
      case 3: if (this.speaker && !this.muted) this.speaker.push(u8.subarray(10)); break;
      case 4: if (state.settings.clipboardSync) toast('Copied from the phone'); break;
      case 5: this.endReason = new TextDecoder().decode(u8.subarray(1)); break;
    }
  }

  draw(frame) {
    try {
      if (this.canvas.width !== frame.displayWidth || this.canvas.height !== frame.displayHeight) {
        this.canvas.width = frame.displayWidth; this.canvas.height = frame.displayHeight;
        this.vw = this.vw || frame.displayWidth; this.vh = this.vh || frame.displayHeight; this.fit();
      }
      this.ctx2d.drawImage(frame, 0, 0);
      this.stats.frames++;
    } finally { frame.close(); }
  }

  // The screen as large as the stage allows, at the phone's own proportions.
  fit() {
    if (!this.vw || !this.vh) return;
    const pad = this.bare ? 0 : (document.fullscreenElement === this.stage ? 0 : 20) + 24;
    const aw = this.stage.clientWidth - pad, ah = this.stage.clientHeight - pad;
    const s = Math.min(aw / this.vw, ah / this.vh);
    this.canvas.style.width = Math.max(50, Math.floor(this.vw * s)) + 'px';
    this.canvas.style.height = Math.max(50, Math.floor(this.vh * s)) + 'px';
    this.frame.classList.toggle('land', this.vw > this.vh);
  }

  send(b) { if (this.ws && this.ws.readyState === 1) this.ws.send(b); }
  keycode(code, meta = 0) { this.send(MSG.key(0, code, 0, meta)); this.send(MSG.key(1, code, 0, meta)); }
  backKey() { this.send(MSG.back(0)); this.send(MSG.back(1)); }
  one(type) { this.send(MSG.one(type)); }
  power(on) { if (this.session) return api('mirror.power', { id: this.session.id, on }); }

  // Where a pointer is, in the phone's pixels.
  at(e) {
    const r = this.canvas.getBoundingClientRect();
    const x = Math.round((e.clientX - r.left) / r.width * this.vw), y = Math.round((e.clientY - r.top) / r.height * this.vh);
    return [Math.max(0, Math.min(this.vw - 1, x)), Math.max(0, Math.min(this.vh - 1, y))];
  }

  bind() {
    const c = this.canvas;
    c.addEventListener('contextmenu', (e) => e.preventDefault());
    c.addEventListener('pointerdown', (e) => {
      c.focus();
      if (!this.live) return;
      e.preventDefault();
      if (e.pointerType === 'mouse' && e.button === 2) { this.backKey(); return; }
      if (e.pointerType === 'mouse' && e.button === 1) { this.keycode(3); return; }
      if (e.pointerType === 'mouse' && e.button !== 0) return;
      const id = e.pointerType === 'mouse' ? MOUSE : BigInt(e.pointerId);
      this.downs.set(e.pointerId, id);
      c.setPointerCapture(e.pointerId);
      const [x, y] = this.at(e);
      this.send(MSG.touch(0, id, x, y, this.vw, this.vh, 0xffff, 1, 1));
    });
    c.addEventListener('pointermove', (e) => {
      const id = this.downs.get(e.pointerId);
      if (id == null) return;
      // Every intermediate position the mouse reported, so fast swipes keep their shape.
      for (const ev of (e.getCoalescedEvents ? e.getCoalescedEvents() : [e])) {
        const [x, y] = this.at(ev);
        this.send(MSG.touch(2, id, x, y, this.vw, this.vh, 0xffff, 0, 1));
      }
    });
    const up = (e) => {
      const id = this.downs.get(e.pointerId);
      if (id == null) return;
      this.downs.delete(e.pointerId);
      const [x, y] = this.at(e);
      this.send(MSG.touch(1, id, x, y, this.vw, this.vh, 0, 1, 0));
    };
    c.addEventListener('pointerup', up);
    c.addEventListener('pointercancel', up);
    c.addEventListener('wheel', (e) => {
      if (!this.live) return;
      e.preventDefault();
      const k = e.deltaMode === 1 ? 1 / 3 : e.deltaMode === 2 ? 3 : 1 / 100;
      const [x, y] = this.at(e);
      this.send(MSG.scroll(x, y, this.vw, this.vh, -e.deltaX * k, -e.deltaY * k));
    }, { passive: false });
    c.addEventListener('keydown', (e) => this.key(e, true));
    c.addEventListener('keyup', (e) => this.key(e, false));
  }

  key(e, down) {
    if (!this.live) return;
    const ctrl = e.ctrlKey && !e.altKey;
    // Ctrl+V pastes the PC's clipboard on the phone; Ctrl+C and Ctrl+X copy the phone's selection to the PC.
    if (ctrl && e.code === 'KeyV') { e.preventDefault(); if (down) api('mirror.paste', { id: this.session.id }).catch((er) => toast(er.message, true)); return; }
    if (ctrl && (e.code === 'KeyC' || e.code === 'KeyX')) { e.preventDefault(); if (down) this.send(MSG.copy(e.code === 'KeyC' ? 1 : 2)); return; }
    if (!e.ctrlKey && !e.altKey && !e.metaKey && [...e.key].length === 1) {
      e.preventDefault();
      if (down) this.send(MSG.text(e.key));
      return;
    }
    const code = keycodeOf(e.code);
    if (code == null) return;
    e.preventDefault();
    const meta = (e.shiftKey ? META.shift : 0) | (e.altKey ? META.alt : 0) | (e.ctrlKey ? META.ctrl : 0) | (e.metaKey ? META.meta : 0);
    this.send(MSG.key(down ? 0 : 1, code, e.repeat ? 1 : 0, meta));
  }

  end(reason) {
    const was = this.session;
    this.stop(true);
    this.onState({ state: 'ended', reason, session: was });
  }

  // quiet: no "ended" state (the page is starting again or going away).
  stop(quiet) {
    this.live = false;
    const ws = this.ws; this.ws = null;
    if (ws) { try { ws.close(); } catch { /* closed */ } }
    if (this.session) { this.stopping = api('mirror.stop', { id: this.session.id }).catch(() => {}); this.session = null; }
    if (this.decoder) { try { this.decoder.close(); } catch { /* closed */ } this.decoder = null; }
    if (this.speaker) { this.speaker.close(); this.speaker = null; }
    this.endReason = null;
    this.downs.clear();
    if (!quiet) this.closed = true;
  }

  dispose() {
    this.closed = true;
    this.stop();
    this.ro.disconnect();
    clearInterval(this.statTimer);
  }
}
