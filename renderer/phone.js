'use strict';
/* The 3D phone on the Home page: a CSS-3D model of the phone, the counterpart of Sunyx's laptop.
   Its edge is a stack of rounded slices, so it reads as one solid band from any angle. The front shows a
   live status screen (clock, battery, storage, how it is linked); the back carries the camera block and the
   maker's name. Drag to turn it, scroll to zoom, drag with the right button to move it; a click on the
   screen opens the mirror. */

function buildPhone3d(onScreen) {
  const W = 236, H = 500, T = 18, R = 38;            // width, height, thickness, corner radius (px)
  const model = h('div', { class: 'ph' });
  model.style.setProperty('--w', W + 'px'); model.style.setProperty('--h', H + 'px'); model.style.setProperty('--r', R + 'px');

  // The edge: slices from back to front.
  for (let z = -T / 2 + 1; z < T / 2; z += 1) {
    const s = h('i', { class: 'ph-slice' });
    s.style.transform = `translateZ(${z}px)`;
    // a brighter band in the middle, as the light catches a rounded metal frame
    const k = 1 - Math.abs(z) / (T / 2);
    s.style.filter = `brightness(${(0.7 + k * 0.55).toFixed(2)})`;
    model.append(s);
  }
  // Side keys: power and the volume rocker on the right, as most Android phones have them.
  const key = (cls, top, len) => { const k = h('i', { class: 'ph-key ' + cls }); k.style.top = top + 'px'; k.style.height = len + 'px'; return k; };
  model.append(key('vol', 120, 92), key('pwr', 236, 52));

  // ---- the back ----
  const brand = h('span', { class: 'ph-brand' });
  const back = h('div', { class: 'ph-back' },
    h('div', { class: 'ph-cams' }, h('i', { class: 'lens l1' }), h('i', { class: 'lens l2' }), h('i', { class: 'lens l3' }), h('i', { class: 'flash' })),
    brand);
  back.style.transform = `translateZ(${-T / 2}px) rotateY(180deg)`;

  // ---- the front: glass, then the status screen ----
  const clock = h('div', { class: 'ps-clock' }), date = h('div', { class: 'ps-date' });
  const batRing = h('div', { class: 'ps-ring' }), batPct = h('b'), batSub = h('small');
  const stoBar = h('i'), stoTxt = h('small'), memBar = h('i'), memTxt = h('small');
  const linkChip = h('span', { class: 'ps-link' }), nameEl = h('div', { class: 'ps-name' });
  const sbTime = h('span'), sbBat = h('span', { class: 'sb-bat' }, h('i'));
  // A drag that ends over the screen is not a click on it.
  const screen = h('div', { class: 'ph-screen', title: 'Open the mirror', onclick: () => { if (moved <= 4 && onScreen) onScreen(); } },
    h('div', { class: 'ps-status' }, sbTime, h('span', { class: 'grow' }), sbBat),
    h('i', { class: 'ph-hole' }),
    h('div', { class: 'ps-top' }, clock, date),
    nameEl,
    h('div', { class: 'ps-bat' }, batRing, h('div', {}, batPct, batSub)),
    h('div', { class: 'ps-rows' },
      h('div', { class: 'ps-row' }, h('span', {}, 'Storage'), stoTxt, h('div', { class: 'bar' }, stoBar)),
      h('div', { class: 'ps-row' }, h('span', {}, 'Memory'), memTxt, h('div', { class: 'bar' }, memBar))),
    h('div', { class: 'ps-foot' }, linkChip));
  const front = h('div', { class: 'ph-front' }, screen);
  front.style.transform = `translateZ(${T / 2}px)`;
  model.append(back, front);

  // ---- turning, zooming and moving it ----
  const HOME = { ry: -24, rx: 12 };
  let ry = HOME.ry, rx = HOME.rx, zoom = 1, px = 0, py = 0, drag = null, moved = 0;
  const apply = () => {
    model.style.setProperty('--ry', ry + 'deg'); model.style.setProperty('--rx', rx + 'deg'); model.style.setProperty('--zoom', zoom.toFixed(3));
    model.style.setProperty('--px', px.toFixed(1) + 'px'); model.style.setProperty('--py', py.toFixed(1) + 'px');
    // The side that faces the viewer decides what is clickable.
    const facing = Math.cos(ry * Math.PI / 180) * Math.cos(rx * Math.PI / 180) >= 0;
    model.classList.toggle('backside', !facing);
  };
  const scene = h('div', { class: 'ph-scene' },
    h('div', { class: 'ph-floor' }), model);
  scene.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    drag = { x: e.clientX, y: e.clientY, moved: 0 };
    scene.setPointerCapture(e.pointerId); model.classList.add('dragging');
  });
  scene.addEventListener('pointermove', (e) => {
    if (!drag) return;
    drag.moved += Math.abs(e.clientX - drag.x) + Math.abs(e.clientY - drag.y);
    ry += (e.clientX - drag.x) * 0.5; rx = Math.max(-60, Math.min(60, rx - (e.clientY - drag.y) * 0.3));
    drag.x = e.clientX; drag.y = e.clientY; apply();
  });
  const end = () => { moved = drag ? drag.moved : 0; drag = null; model.classList.remove('dragging'); };
  scene.addEventListener('pointerup', end); scene.addEventListener('pointercancel', end);
  scene.addEventListener('dblclick', () => { ry = HOME.ry; rx = HOME.rx; zoom = 1; px = py = 0; apply(); });
  wheelZoom(scene, () => zoom, (z) => { px *= z / zoom; py *= z / zoom; zoom = z; apply(); }, 0.5, 2.2);
  rightPan(scene, () => [px, py], (x, y) => { px = x; py = y; apply(); }, () => zoom);
  apply();

  const tick = () => {
    const d = new Date();
    clock.textContent = d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }).replace(/[^\d:.]/g, '');   // as a lock screen shows it: 2:40
    sbTime.textContent = clock.textContent;
    date.textContent = d.toLocaleDateString([], { weekday: 'long', day: 'numeric', month: 'long' });
  };
  tick();

  return {
    el: scene,
    tick,
    set(phone, info) {
      nameEl.textContent = phone ? phone.name : 'No phone';
      brand.textContent = (info && info.brand) || (phone && phone.maker) || '';
      const b = info && info.battery;
      const lvl = b && b.level != null ? Math.round(b.level * 100 / (b.scale || 100)) : null;
      batRing.style.setProperty('--p', lvl == null ? 0 : lvl);
      batRing.classList.toggle('charging', !!(b && b.charging));
      batRing.classList.toggle('low', lvl != null && lvl <= 15 && !(b && b.charging));
      batPct.textContent = lvl == null ? '–' : lvl + '%';
      batSub.textContent = !b ? '' : b.charging ? `Charging${b.plugged ? ' · ' + b.plugged : ''}` : b.full ? 'Full' : b.plugged ? 'Plugged in' : 'On battery';
      sbBat.firstChild.style.width = (lvl ?? 0) + '%';
      sbBat.classList.toggle('charging', !!(b && b.charging));
      const st = info && info.storage;
      stoBar.style.width = st && st.total ? (st.used / st.total * 100).toFixed(1) + '%' : '0';
      stoTxt.textContent = st && st.total ? `${fmtBytes(st.free)} free` : '';
      const m = info && info.memory;
      memBar.style.width = m && m.total ? ((m.total - m.available) / m.total * 100).toFixed(1) + '%' : '0';
      memTxt.textContent = m && m.total ? `${fmtBytes(m.available)} free` : '';
      const via = phone && phone.ready ? (phone.links.find((l) => l.state === 'device' && !l.wifi) ? 'USB' : 'Wi-Fi') : null;
      linkChip.textContent = via ? `Linked over ${via}` : phone ? phone.via : 'Not connected';
      linkChip.className = 'ps-link ' + (via === 'USB' ? 'usb' : via ? 'wifi' : '');
      model.classList.toggle('off', !phone || !phone.ready);
      model.classList.toggle('charging', !!(b && b.charging));
    },
  };
}

// Scrolling over a 3D view zooms it; a touchpad pinch arrives as a small wheel step with Ctrl held and gets a
// stronger push (as in Sunyx's lapWheelZoom).
function wheelZoom(el, get, set, lo, hi) {
  el.addEventListener('wheel', (e) => {
    e.preventDefault();
    const dy = e.deltaY * (e.deltaMode === 1 ? 33 : e.deltaMode === 2 ? 400 : 1);
    const z = Math.max(lo, Math.min(hi, get() * Math.exp(-dy * (e.ctrlKey && Math.abs(dy) < 50 ? 0.01 : 0.0015))));
    if (z !== get()) set(z);
  }, { passive: false });
}

// Dragging with the right button moves a 3D view across its frame instead of turning it (Sunyx's lapRightPan).
function rightPan(el, get, set, zoom) {
  let at = null;
  el.addEventListener('pointerdown', (e) => {
    if (e.button !== 2) return;
    at = { x: e.clientX, y: e.clientY };
    el.setPointerCapture(e.pointerId);
  });
  el.addEventListener('pointermove', (e) => {
    if (!at) return;
    const [x, y] = get(), w = el.clientWidth / 2 * zoom(), ht = el.clientHeight / 2 * zoom();
    set(Math.max(-w, Math.min(w, x + e.clientX - at.x)), Math.max(-ht, Math.min(ht, y + e.clientY - at.y)));
    at = { x: e.clientX, y: e.clientY };
  });
  const end = () => { at = null; };
  el.addEventListener('pointerup', end); el.addEventListener('pointercancel', end);
  el.addEventListener('contextmenu', (e) => e.preventDefault());
}
