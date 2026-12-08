'use strict';
/* Gallery: the phone's photos and videos, newest first, by month. The list comes from Android's own media
   index (gallery.list); thumbnails and files from https://lunyx.local/media/ (native/Web/Media.cs).
   Only the rows near the screen are drawn, so thousands of items scroll as lightly as a few.
   Uses app.js's helpers (h, api, act, ask, toast, svgIcon, ICON, state…), which load after this file. */

const GAL_SIZES = { s: 116, m: 168, l: 244 };
const GAL_GAP = 4, GAL_HEAD = 48;

const galUrl = (phone, it, what) => what === 'thumb'
  ? `media/thumb?phone=${encodeURIComponent(phone)}&id=${it.id}&video=${it.video ? 1 : 0}&m=${it.mtime}`
  : `media/file?phone=${encodeURIComponent(phone)}&path=${encodeURIComponent(it.path)}&m=${it.mtime}`;
const galName = (it) => it.path.slice(it.path.lastIndexOf('/') + 1);
const galDir = (it) => it.path.slice(0, it.path.lastIndexOf('/')) || '/';
const galMonth = (t) => { const d = new Date(t); return d.getFullYear() * 12 + d.getMonth(); };
const galMonthName = (t) => new Date(t).toLocaleDateString([], { month: 'long', year: 'numeric' });
const galWhen = (t) => new Date(t).toLocaleString([], { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
const galCount = (n, one) => `${n.toLocaleString()} ${one}${n === 1 ? '' : 's'}`;
const fmtLen = (ms) => {
  const s = Math.round((ms || 0) / 1000), m = Math.floor(s / 60), hh = Math.floor(m / 60), ss = String(s % 60).padStart(2, '0');
  return hh ? `${hh}:${String(m % 60).padStart(2, '0')}:${ss}` : `${m}:${ss}`;
};
// "3 photos", "a video", "5 items" for a dialog or a toast.
const galWhat = (items) => items.length === 1 ? (items[0].video ? 'this video' : 'this photo')
  : galCount(items.length, items.every((i) => i.video) ? 'video' : items.every((i) => !i.video) ? 'photo' : 'item');

let galView = null;   // the open viewer: { close }

function gallery(root) {
  root.classList.add('full');
  if (needPhone(root)) return;
  const phone = curId();
  const cache = state.gallery?.phone === phone ? state.gallery : null;
  let all = cache?.items || null, sig = cache?.sig || '';
  let kind = state.galKind || 'all', album = state.galAlbum || '';
  let tile = GAL_SIZES[state.settings.gallery?.size] ? state.settings.gallery.size : 'm';
  let shown = [], rows = [], drawn = new Map(), sel = new Set(), last = null, width = 0, gone = false, queued = false;

  const count = h('span', { class: 'dim' });
  const albums = h('select', { title: 'Album', onchange: (e) => { album = state.galAlbum = e.target.value; refilter(); } });
  const sizer = h('div', { class: 'seg icons' });
  const selbar = h('div', { class: 'gal-sel' });
  const note = h('div', { class: 'gal-note' });
  const canvas = h('div', { class: 'gal-canvas' });
  const scroller = h('div', { class: 'gal-scroll', tabIndex: -1 }, note, canvas);
  const refresh = h('button', { class: 'btn icon', title: 'Refresh', onclick: () => load() }, svgIcon(ICON.refresh));
  const box = h('div', { class: 'gallery' },
    h('div', { class: 'toolbar' },
      seg([['all', 'All'], ['photos', 'Photos'], ['videos', 'Videos']], kind, (v) => { kind = state.galKind = v; refilter(); }),
      albums, count, h('span', { class: 'grow' }), sizer, refresh),
    selbar, scroller);
  root.replaceChildren(box);

  function drawSizer() {
    sizer.replaceChildren(Object.keys(GAL_SIZES).map((k) => h('button', {
      type: 'button', class: k === tile ? 'on' : '', title: { s: 'Small tiles', m: 'Medium tiles', l: 'Large tiles' }[k],
      onclick: () => {
        if (k === tile) return;
        tile = k; drawSizer(); layout(true);
        saveSettings({ gallery: { ...(state.settings.gallery || {}), size: k } });
      },
    }, svgIcon(ICON['tiles' + k.toUpperCase()]))));
  }
  drawSizer();

  // ---- what is shown
  const fits = (it) => (kind === 'all' || (kind === 'videos') === it.video) && (!album || it.album === album);
  function drawAlbums() {
    const n = new Map();
    for (const it of all) if (kind === 'all' || (kind === 'videos') === it.video) n.set(it.album, (n.get(it.album) || 0) + 1);
    if (album && !n.has(album)) album = state.galAlbum = '';
    albums.replaceChildren(h('option', { value: '' }, 'All albums'),
      [...n].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])).map(([name, c]) => h('option', { value: name }, `${name}  (${c.toLocaleString()})`)));
    albums.value = album;
  }
  // keep: a fresh list of the same phone, or a new tile size: stay where the user was, selection and all.
  function refilter(keep) {
    drawAlbums();
    shown = all.filter(fits);
    if (keep) { const ids = new Set(shown.map((i) => i.id)); for (const id of sel) if (!ids.has(id)) sel.delete(id); }
    else { sel.clear(); last = null; }
    const nv = shown.filter((i) => i.video).length, np = shown.length - nv;
    count.textContent = [np ? galCount(np, 'photo') : null, nv ? galCount(nv, 'video') : null].filter(Boolean).join(' · ');
    note.replaceChildren(shown.length ? null : all.length ? 'Nothing here.' : 'No photos or videos on this phone yet.');
    drawSel();
    layout(keep);
  }

  // ---- the grid: a month heading, then rows of square tiles. rows[] holds where each one goes.
  function layout(keep) {
    const at = keep && anchor();
    width = scroller.clientWidth;
    const cols = Math.max(2, Math.floor((width + GAL_GAP) / (GAL_SIZES[tile] + GAL_GAP)));
    const side = Math.floor((width - GAL_GAP * (cols - 1)) / cols);
    canvas.style.setProperty('--cols', cols);
    rows = [];
    let y = 0;
    for (let i = 0; i < shown.length;) {
      let j = i + 1;
      while (j < shown.length && shown[j].mk === shown[i].mk) j++;
      rows.push({ y, h: GAL_HEAD, head: true, from: i, to: j });
      y += GAL_HEAD;
      for (let k = i; k < j; k += cols) { rows.push({ y, h: side, from: k, to: Math.min(j, k + cols) }); y += side + GAL_GAP; }
      i = j;
    }
    canvas.style.height = `${y + 90}px`;   // room to scroll the last row above the transfers dock
    for (const el of drawn.values()) el.remove();
    drawn.clear();
    if (at) { const r = rows.find((r) => !r.head && r.from <= at.i && at.i < r.to); scroller.scrollTop = r ? r.y - at.dy : 0; }
    else if (!keep) scroller.scrollTop = 0;
    paint();
  }
  // The first item on screen and how far down it sits, to find it again after a new layout.
  function anchor() {
    const top = scroller.scrollTop;
    const r = rows.find((r) => !r.head && r.y + r.h > top);
    return r ? { i: r.from, dy: r.y - top } : null;
  }
  function paint() {
    queued = false;
    if (gone) return;
    const top = scroller.scrollTop, view = scroller.clientHeight, pad = Math.max(400, view);
    let lo = 0, hi = rows.length;
    while (lo < hi) { const m = (lo + hi) >> 1; if (rows[m].y + rows[m].h < top - pad) lo = m + 1; else hi = m; }
    let end = lo;
    while (end < rows.length && rows[end].y <= top + view + pad) end++;
    for (const [r, el] of drawn) if (r < lo || r >= end) { el.remove(); drawn.delete(r); }
    for (let r = lo; r < end; r++) if (!drawn.has(r)) { const el = rowEl(rows[r]); drawn.set(r, el); canvas.append(el); }
  }
  scroller.addEventListener('scroll', () => { if (!queued) { queued = true; requestAnimationFrame(paint); } }, { passive: true });

  function rowEl(r) {
    if (r.head) {
      return h('div', { class: 'gal-head', style: `top:${r.y}px` },
        h('b', {}, galMonthName(shown[r.from].taken)), h('span', { class: 'dim' }, (r.to - r.from).toLocaleString()),
        h('button', { class: 'btn sm', onclick: () => {
          const month = shown.slice(r.from, r.to), on = month.every((i) => sel.has(i.id));
          for (const i of month) on ? sel.delete(i.id) : sel.add(i.id);
          drawSel();
        } }, 'Select month'));
    }
    return h('div', { class: 'gal-row', style: `top:${r.y}px;height:${r.h}px` }, shown.slice(r.from, r.to).map((it, k) => tileEl(it, r.from + k)));
  }
  function tileEl(it, i) {
    const img = h('img', { alt: '', draggable: false, decoding: 'async' });
    img.onload = () => img.classList.add('in');
    img.onerror = () => {
      if (!img.isConnected) return;
      // Once more after a moment (the phone may have been busy), then a small photo from the file itself,
      // then its type alone.
      if (!img.dataset.again) { img.dataset.again = '1'; setTimeout(() => { if (img.isConnected) img.src = galUrl(phone, it, 'thumb') + '&again=1'; }, 1500); }
      else if (!it.video && it.size < 3 << 20 && !img.dataset.file) { img.dataset.file = '1'; img.src = galUrl(phone, it, 'file'); }
      else img.replaceWith(h('span', { class: 'gal-ph' }, (galName(it).match(/\.([a-z0-9]{1,5})$/i)?.[1] || '?').toUpperCase()));
    };
    img.src = galUrl(phone, it, 'thumb');
    return h('div', { class: 'tile' + (sel.has(it.id) ? ' sel' : ''), 'data-i': i, title: galName(it), onclick: (e) => (e.shiftKey || e.ctrlKey || sel.size ? pick(i, e.shiftKey) : open(i)) },
      img,
      it.video ? h('span', { class: 'len' }, svgIcon(ICON.play), fmtLen(it.dur)) : null,
      h('span', { class: 'tick', title: 'Select', onclick: (e) => { e.stopPropagation(); pick(i, e.shiftKey); } }, svgIcon(ICON.check)));
  }

  // ---- choosing several
  const picked = () => shown.filter((it) => sel.has(it.id));
  function pick(i, range) {
    if (range && last != null) { const [a, b] = last < i ? [last, i] : [i, last]; for (let k = a; k <= b; k++) sel.add(shown[k].id); }
    else { const id = shown[i].id; sel.has(id) ? sel.delete(id) : sel.add(id); }
    last = i;
    drawSel();
  }
  function drawSel() {
    for (const el of canvas.querySelectorAll('.tile')) el.classList.toggle('sel', sel.has(shown[+el.dataset.i]?.id));
    box.classList.toggle('picking', sel.size > 0);
    const items = picked();
    selbar.classList.toggle('on', items.length > 0);
    selbar.replaceChildren(!items.length ? null : [
      h('b', {}, `${items.length.toLocaleString()} selected`), h('span', { class: 'dim' }, fmtBytes(items.reduce((s, i) => s + (i.size || 0), 0))),
      h('span', { class: 'grow' }),
      h('button', { class: 'btn', onclick: () => copy(items) }, svgIcon(ICON.down), 'Copy to PC'),
      h('button', { class: 'btn danger', onclick: () => remove(items) }, svgIcon(ICON.trash), 'Delete'),
      h('button', { class: 'btn', title: 'Esc', onclick: () => { sel.clear(); drawSel(); } }, 'Cancel')]);
  }
  async function copy(items) {
    if (await act('files.download', { phone, paths: items.map((i) => i.path) })) { sel.clear(); drawSel(); }
  }
  // Answers whether they were deleted.
  async function remove(items) {
    const what = galWhat(items);
    const ok = await ask({ title: `Delete ${what}?`, ok: 'Delete', danger: true,
      text: 'This cannot be undone. Lunyx deletes from the phone directly, so nothing goes to its trash.' });
    if (!ok || !await act('files.delete', { phone, paths: items.map((i) => i.path) }, `Deleted ${what}`)) return false;
    const ids = new Set(items.map((i) => i.id));
    all = all.filter((i) => !ids.has(i.id));
    sig = '';
    state.gallery = { phone, items: all, sig };
    if (!gone) refilter(true);
    return true;
  }

  // ---- one at a time
  function open(i) {
    galViewer(phone, shown, i, {
      onDelete: (it) => remove([it]),
      onClose: (it) => {
        const k = it ? shown.indexOf(it) : -1;
        const r = k >= 0 && rows.find((r) => !r.head && r.from <= k && k < r.to);
        if (r && (r.y < scroller.scrollTop || r.y + r.h > scroller.scrollTop + scroller.clientHeight)) scroller.scrollTop = r.y - (scroller.clientHeight - r.h) / 2;
        scroller.focus({ preventScroll: true });
      },
    });
  }

  box.addEventListener('keydown', (e) => {
    if (e.target.closest('input, select, dialog')) return;
    if (e.key === 'a' && e.ctrlKey) { e.preventDefault(); for (const it of shown) sel.add(it.id); drawSel(); }
    else if (e.key === 'Escape' && sel.size) { sel.clear(); drawSel(); }
    else if (e.key === 'Delete' && sel.size) remove(picked());
  });

  // ---- the list, asked for each time the page opens; the last one is shown meanwhile
  async function load() {
    refresh.disabled = true;
    if (!all) note.replaceChildren(loading('Asking the phone for its photos and videos…'));
    try {
      const { items } = await api('gallery.list', { phone });
      if (gone) return;
      const s = items.length + ':' + items.map((i) => i.id + '.' + i.mtime).join(',');
      if (all && s === sig) return;
      for (const it of items) it.mk = galMonth(it.taken);
      const again = !!all;
      all = items; sig = s;
      state.gallery = { phone, items, sig };
      refilter(again);
    } catch (e) {
      if (gone) return;
      if (all) toast(e.message, true);
      else note.replaceChildren(h('div', { class: 'err' }, e.message), h('button', { class: 'btn', style: 'margin-top:12px', onclick: () => load() }, 'Try again'));
    } finally { refresh.disabled = false; }
  }

  const ro = new ResizeObserver(() => { if (!all) return; if (scroller.clientWidth !== width) layout(true); else paint(); });
  ro.observe(scroller);
  cleanup = () => { gone = true; state.galTop = scroller.scrollTop; ro.disconnect(); galView?.close(); };
  // Back from another page: where it was left.
  if (all) { refilter(false); scroller.scrollTop = state.galTop || 0; paint(); }
  scroller.focus({ preventScroll: true });
  load();
}

// The viewer: one photo or video over the whole window, with the ones around it a key away.
// A photo shows its thumbnail at once and itself once it is in; the next photo is fetched meanwhile.
function galViewer(phone, items, index, { onDelete, onClose }) {
  galView?.close();
  const list = items.slice();
  let i = index, zoom = 1, tx = 0, ty = 0, media = null, timer = null, pre = null, drag = null;
  const stage = h('div', { class: 'v-stage' });
  const spin = h('span', { class: 'v-spin spin', hidden: true });
  const note = h('div', { class: 'v-note', hidden: true });
  const title = h('div', { class: 'v-title' });
  const pos = h('span', { class: 'v-pos' });
  const side = h('aside', { class: 'v-info' });
  const prev = h('button', { class: 'v-nav prev', title: 'Previous (←)', onclick: () => step(-1) }, svgIcon(ICON.back));
  const next = h('button', { class: 'v-nav next', title: 'Next (→)', onclick: () => step(1) }, svgIcon(ICON.fwd));
  const infoBtn = h('button', { class: 'btn icon', title: 'Details (I)', onclick: () => { state.galInfo = !state.galInfo; drawInfo(); } }, svgIcon(ICON.info));
  const item = () => list[i];
  const el = h('div', { class: 'viewer', tabIndex: -1, role: 'dialog', 'aria-label': 'Photo viewer' },
    h('div', { class: 'v-top' },
      h('button', { class: 'btn icon', title: 'Back to the gallery (Esc)', onclick: () => close() }, svgIcon(ICON.back)),
      title, h('span', { class: 'grow' }), pos,
      h('button', { class: 'btn', onclick: () => act('files.download', { phone, paths: [item().path] }) }, svgIcon(ICON.down), 'Copy to PC'),
      h('button', { class: 'btn', title: 'Open it in this PC\'s own app for it', onclick: () => { stopVideo(); act('files.open', { phone, path: item().path }); } }, svgIcon(ICON.open), 'Open on PC'),
      h('button', { class: 'btn icon', title: 'Show its folder in Files', onclick: () => { state.filesPath = galDir(item()); go('files'); } }, svgIcon(ICON.files)),
      infoBtn,
      h('button', { class: 'btn icon danger', title: 'Delete (Del)', onclick: () => del() }, svgIcon(ICON.trash))),
    h('div', { class: 'v-body' }, h('div', { class: 'v-main' }, stage, prev, next, spin, note), side));

  function show() {
    const it = item();
    clearTimeout(timer);
    stopVideo();
    zoom = 1; tx = ty = 0; drag = null;
    note.hidden = true;
    title.replaceChildren(h('b', { title: galName(it) }, galName(it)), h('small', {}, galWhen(it.taken)));
    pos.textContent = `${(i + 1).toLocaleString()} of ${list.length.toLocaleString()}`;
    prev.disabled = i === 0; next.disabled = i === list.length - 1;
    spin.hidden = false;
    if (it.video) {
      media = h('video', { class: 'v-media', controls: true, autoplay: true, poster: galUrl(phone, it, 'thumb'), src: galUrl(phone, it, 'file') });
      media.addEventListener('waiting', () => { spin.hidden = false; });
      for (const ev of ['playing', 'canplay', 'pause']) media.addEventListener(ev, () => { spin.hidden = true; });
      media.addEventListener('error', () => {
        if (item() !== it || !media.getAttribute('src')) return;
        spin.hidden = true;
        note.textContent = 'This video does not play here. Open on PC plays it with this PC\'s own player.'; note.hidden = false;
      });
      stage.replaceChildren(media);
      return drawInfo();
    }
    media = h('img', { class: 'v-media', src: galUrl(phone, it, 'thumb'), alt: '', draggable: false });
    stage.replaceChildren(media);
    // While keys flip through quickly, only thumbnails: the photo is asked for once one stays a moment.
    const url = galUrl(phone, it, 'file');
    timer = setTimeout(() => {
      const full = h('img', { class: 'v-media', alt: '', draggable: false });
      const done = () => {
        if (item() !== it) return;
        spin.hidden = true;
        if (!full.naturalWidth) { note.textContent = 'Only a preview: this photo does not open here in full. Open on PC shows all of it.'; note.hidden = false; return; }
        full.style.transform = media.style.transform;
        media.replaceWith(full); media = full;
        const n = list[i + 1];
        if (n && !n.video) { pre = new Image(); pre.src = galUrl(phone, n, 'file'); }
      };
      full.src = url;
      full.decode().then(done, done);
    }, pre?.src.endsWith(url) ? 0 : 160);
    drawInfo();
  }
  function stopVideo() {
    if (media?.tagName !== 'VIDEO') return;
    media.pause(); media.removeAttribute('src'); media.load();
  }
  function step(d) {
    const k = i + d;
    if (k < 0 || k >= list.length) return;
    i = k; show();
  }
  function drawInfo() {
    el.classList.toggle('info', !!state.galInfo);
    infoBtn.classList.toggle('on', !!state.galInfo);
    if (!state.galInfo) return;
    const it = item();
    side.replaceChildren(h('h3', {}, 'Details'), h('dl', { class: 'kv' },
      h('dt', {}, 'Name'), h('dd', {}, galName(it)),
      h('dt', {}, it.video ? 'Recorded' : 'Taken'), h('dd', {}, new Date(it.taken).toLocaleString([], { dateStyle: 'full', timeStyle: 'short' })),
      it.w && it.h ? [h('dt', {}, 'Dimensions'), h('dd', {}, `${it.w} × ${it.h}` + (it.video ? '' : ` · ${(it.w * it.h / 1e6).toFixed(1)} MP`))] : null,
      it.video ? [h('dt', {}, 'Length'), h('dd', {}, fmtLen(it.dur))] : null,
      h('dt', {}, 'File'), h('dd', {}, fmtBytes(it.size) + (it.mime ? ` · ${it.mime.replace(/^\w+\//, '').toUpperCase()}` : '')),
      h('dt', {}, 'Album'), h('dd', {}, it.album),
      h('dt', {}, 'Folder'), h('dd', {}, galDir(it).replace(/^\/storage\/emulated\/0(?=\/|$)/, 'Phone'))));
  }
  async function del() {
    const it = item();
    if (!await onDelete(it)) { el.focus(); return; }
    if (!el.isConnected) return;
    list.splice(i, 1);
    if (!list.length) return close();
    i = Math.min(i, list.length - 1);
    show(); el.focus();
  }
  function close() {
    if (!el.isConnected) return;
    clearTimeout(timer);
    stopVideo();
    el.remove();
    galView = null;
    onClose?.(item());
  }

  // ---- zoom (wheel, double-click, + and −) and pan (drag), for photos
  function apply() {
    media.style.transform = zoom === 1 ? '' : `translate(${tx}px, ${ty}px) scale(${zoom})`;
    stage.classList.toggle('zoomed', zoom > 1);
  }
  function zoomTo(z, cx, cy) {
    if (item().video) return;
    z = Math.min(Math.max(z, 1), 12);
    const r = stage.getBoundingClientRect();
    const ox = (cx ?? r.left + r.width / 2) - r.left - r.width / 2, oy = (cy ?? r.top + r.height / 2) - r.top - r.height / 2;
    tx = ox - (ox - tx) * (z / zoom); ty = oy - (oy - ty) * (z / zoom);
    zoom = z;
    if (zoom === 1) tx = ty = 0;
    apply();
  }
  // The zoom at which one pixel of the photo is one pixel of the screen (at least 2x).
  function actual() {
    const it = item(), r = stage.getBoundingClientRect();
    const fit = Math.min(r.width / (it.w || r.width), r.height / (it.h || r.height));
    return Math.max(2, 1 / fit / devicePixelRatio);
  }
  stage.addEventListener('wheel', (e) => { if (item().video) return; e.preventDefault(); zoomTo(zoom * Math.exp(-e.deltaY * 0.002), e.clientX, e.clientY); }, { passive: false });
  stage.addEventListener('dblclick', (e) => { if (zoom > 1) zoomTo(1); else zoomTo(actual(), e.clientX, e.clientY); });
  stage.addEventListener('pointerdown', (e) => {
    if (zoom === 1 || e.button !== 0) return;
    drag = { x: e.clientX - tx, y: e.clientY - ty };
    stage.setPointerCapture(e.pointerId);
    stage.classList.add('drag');
  });
  stage.addEventListener('pointermove', (e) => { if (!drag) return; tx = e.clientX - drag.x; ty = e.clientY - drag.y; apply(); });
  for (const ev of ['pointerup', 'pointercancel']) stage.addEventListener(ev, () => { drag = null; stage.classList.remove('drag'); });

  el.addEventListener('keydown', (e) => {
    const onVideo = e.target.tagName === 'VIDEO';
    if (e.key === 'Escape') { e.preventDefault(); if (zoom > 1) zoomTo(1); else close(); }
    else if (e.key === 'ArrowLeft' && !onVideo) step(-1);
    else if (e.key === 'ArrowRight' && !onVideo) step(1);
    else if (e.key === 'Home' && !onVideo) { i = 0; show(); }
    else if (e.key === 'End' && !onVideo) { i = list.length - 1; show(); }
    else if (e.key === 'Delete') del();
    else if (e.key === 'i' || e.key === 'I') { state.galInfo = !state.galInfo; drawInfo(); }
    else if (e.key === '+' || e.key === '=') zoomTo(zoom * 1.5);
    else if (e.key === '-') zoomTo(zoom / 1.5);
    else return;
    e.stopPropagation();
  });

  document.body.append(el);
  galView = { close };
  show();
  el.focus();
}
