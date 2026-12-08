// window.lh: the page's way to the app (Api.cs), over the WebView2 message channel. Runs before the
// page's own scripts.
//   lh.call(name, args, files?)  answers with the handler's data; files (File objects from a drop) reach
//                                the app as their paths on the PC, in args.paths
//   lh.on(name, fn)              notices the app sends by itself ('phones', 'transfers')
(() => {
  const wv = window.chrome && window.chrome.webview;
  if (!wv) return;
  let seq = 0;
  const waiting = new Map();
  const listeners = [];
  wv.addEventListener('message', (e) => {
    const m = e.data;
    if (!m) return;
    if (m.id != null) {
      const w = waiting.get(m.id);
      if (!w) return;
      waiting.delete(m.id);
      if (m.ok) w.resolve(m.data); else w.reject(new Error(m.error));
    } else if (m.ev) {
      for (const [name, fn] of listeners) if (name === m.ev) { try { fn(m.data); } catch (err) { console.error(err); } }
    }
  });
  Object.defineProperty(window, 'lh', {
    value: Object.freeze({
      call: (name, args, files) => new Promise((resolve, reject) => {
        const id = ++seq;
        waiting.set(id, { resolve, reject });
        const msg = { id, name, args: args == null ? {} : args };
        if (files && files.length && wv.postMessageWithAdditionalObjects) wv.postMessageWithAdditionalObjects(msg, files);
        else wv.postMessage(msg);
      }),
      on: (name, fn) => { listeners.push([name, fn]); },
    }),
  });
})();
