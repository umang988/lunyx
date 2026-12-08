'use strict';
/* What every Lunyx page uses (index.html and an app's own window, window.html): making elements, calling the
   app, toasts and dialogs, and sending dropped files to the phone. Text from the phone is inserted via
   textContent (h()), never innerHTML. */

// ------------------------------------------------------------------ helpers (as in Sunyx)
const $ = (s) => document.querySelector(s);
function h(tag, attrs, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k === 'class') e.className = v;
    else if (k === 'style') e.style.cssText = v;
    else if (k in e) e[k] = v;
    else e.setAttribute(k, v === true ? '' : v);
  }
  e.append(...kids.flat(Infinity).filter((k) => k != null && k !== false));
  return e;
}
for (const method of ['append', 'prepend', 'replaceChildren']) {
  const native = Element.prototype[method];
  Element.prototype[method] = function (...kids) { return native.apply(this, kids.flat(Infinity).filter((k) => k != null && k !== false)); };
}
window.__errors = [];
window.addEventListener('error', (e) => window.__errors.push(String(e.message)));
window.addEventListener('unhandledrejection', (e) => window.__errors.push(String(e.reason && e.reason.message || e.reason)));

const fmtBytes = (b, d = 1) => {
  if (b == null || isNaN(b)) return '–';
  const u = ['B', 'KB', 'MB', 'GB', 'TB']; let i = 0; b = Number(b);
  while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; }
  return `${b.toFixed(i ? d : 0)} ${u[i]}`;
};
const fmtSpeed = (bps) => (bps > 0 ? fmtBytes(bps, bps >= 1048576 * 100 ? 0 : 1) + '/s' : '–');
const fmtDur = (s) => {
  s = Math.max(0, Math.round(s));
  if (s < 60) return `${s} s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} min ${s % 60 ? (s % 60) + ' s' : ''}`.trim();
  return `${Math.floor(m / 60)} h ${m % 60} min`;
};
// m:ss, or h:mm:ss (a recording's length).
const fmtClock = (s) => { s = Math.max(0, Math.floor(s)); const hh = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), ss = String(s % 60).padStart(2, '0'); return hh ? `${hh}:${String(m).padStart(2, '0')}:${ss}` : `${m}:${ss}`; };
const fmtUp = (s) => { s = Math.floor(s); const d = Math.floor(s / 86400), hh = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60); return d ? `${d}d ${hh}h` : hh ? `${hh}h ${m}m` : `${m}m`; };
const fmtDate = (t) => {
  if (!t) return '';
  const d = new Date(t * 1000), now = new Date();
  return d.toDateString() === now.toDateString() ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
    : d.toLocaleDateString([], { day: 'numeric', month: 'short', year: d.getFullYear() === now.getFullYear() ? undefined : 'numeric' });
};
const svgIcon = (paths, cls = 'ico') => { const s = document.createElementNS('http://www.w3.org/2000/svg', 'svg'); s.setAttribute('viewBox', '0 0 24 24'); s.setAttribute('class', cls); s.innerHTML = paths; return s; };

function toast(msg, err, action) {
  const t = h('div', { class: 'toast' + (err ? ' err' : '') }, h('span', {}, msg),
    action ? h('button', { class: 'btn sm', onclick: () => { action[1](); t.remove(); } }, action[0]) : null);
  $('#toasts').append(t);
  setTimeout(() => t.remove(), err ? 7000 : action ? 8000 : 3500);
}
const api = (name, args, files) => window.lh.call(name, args, files);
async function act(name, args, okMsg) {
  try { const r = await api(name, args); if (okMsg) toast(okMsg); return r ?? true; }
  catch (e) { toast(e.message, true); return false; }
}

// A question in a dialog. With input, answers the text typed (or null); otherwise true or false.
// alt: a third button between the two, which answers 'alt'.
function ask({ title, text, ok = 'OK', cancel = 'Cancel', alt, danger, input, placeholder }) {
  return new Promise((resolve) => {
    const field = input != null ? h('input', { type: 'text', value: input, placeholder: placeholder || '' }) : null;
    const d = h('dialog', { class: 'ask' + (danger ? ' danger' : '') },
      h('h2', {}, title), text ? h('p', {}, text) : null, field,
      h('div', { class: 'row' },
        cancel ? h('button', { class: 'btn', onclick: () => close(false) }, cancel) : null,
        alt ? h('button', { class: 'btn', onclick: () => close('alt') }, alt) : null,
        h('button', { class: 'btn ' + (danger ? 'danger' : 'primary'), onclick: () => close(true) }, ok)));
    const close = (yes) => { d.close(); d.remove(); resolve(field ? (yes ? field.value.trim() : null) : yes); };
    d.addEventListener('cancel', (e) => { e.preventDefault(); close(false); });
    if (field) field.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); close(true); } });
    document.body.append(d);
    d.showModal();
    if (field) { field.focus(); const dot = field.value.lastIndexOf('.'); field.setSelectionRange(0, dot > 0 ? dot : field.value.length); }
  });
}

function seg(options, current, onPick) {
  const el = h('div', { class: 'seg' });
  const draw = (cur) => el.replaceChildren(...options.map(([val, label]) => h('button', { type: 'button', class: val === cur ? 'on' : '', onclick: async () => { if (await onPick(val) !== false) draw(val); } }, label)));
  draw(current); el.set = draw;
  return el;
}

const loading = (txt) => h('div', { class: 'empty' }, h('span', { class: 'spin' }), txt || 'Loading…');

// Files dropped from File Explorer (onto the mirror or an app's window) go to the phone: an APK is installed,
// anything else is copied to its Download folder.
async function sendToPhone(phone, fileList) {
  const all = [...fileList];
  const apks = all.filter((f) => /\.apk$/i.test(f.name)), rest = all.filter((f) => !/\.apk$/i.test(f.name));
  if (rest.length) {
    try { await api('files.upload', { phone, dir: '/sdcard/Download', paths: [] }, rest); toast(rest.length === 1 ? `Sending ${rest[0].name} to the phone's Download folder` : `Sending ${rest.length} items to the phone's Download folder`); }
    catch (e) { toast(e.message, true); }
  }
  if (apks.length) {
    toast(apks.length === 1 ? `Installing ${apks[0].name}…` : `Installing ${apks.length} apps…`);
    try { const r = await api('apps.install', { phone, paths: [] }, apks); toast(`Installed ${r.join(', ')}`); }
    catch (e) { toast(e.message, true); }
  }
}

// A drop target: an overlay that says what dropping does while files are dragged over el.
function dropZone(el, label, onFiles) {
  const cover = h('div', { class: 'drop' }, label);
  el.append(cover);
  let depth = 0;
  const files = (e) => [...e.dataTransfer.types].includes('Files');
  el.addEventListener('dragenter', (e) => { if (files(e)) { depth++; cover.classList.add('on'); e.preventDefault(); } });
  el.addEventListener('dragover', (e) => { if (files(e)) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } });
  el.addEventListener('dragleave', () => { if (--depth <= 0) { depth = 0; cover.classList.remove('on'); } });
  el.addEventListener('drop', (e) => {
    e.preventDefault(); depth = 0; cover.classList.remove('on');
    const fl = [...e.dataTransfer.files];
    if (fl.length) onFiles(fl);
  });
  return cover;
}
