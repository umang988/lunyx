'use strict';
/* Lunyx UI. Text from the phone is inserted via textContent (h()), never innerHTML. */
// The helpers (h, api, toast, ask, seg…) are in base.js, which index.html loads first.

// ------------------------------------------------------------------ state
const state = { info: null, settings: {}, phones: [], adbReady: false, problem: null, phone: null, page: null, transfers: [], dockOpen: true, update: null };
let timers = [], navToken = 0, cleanup = null;

function every(ms, fn) {
  const token = navToken; let busy = false;
  const run = async () => {
    if (busy || document.hidden || token !== navToken) return;
    busy = true;
    try { await fn(); } catch (e) { console.warn(e); }
    busy = false;
  };
  run();
  timers.push(setInterval(run, ms));
}

// The phone in use: the one picked last, else the first that is ready.
const cur = () => state.phones.find((p) => p.id === state.phone) || state.phones.find((p) => p.ready) || state.phones[0] || null;
const curId = () => cur()?.id;
const viaOf = (p) => (!p || !p.ready ? null : p.links.some((l) => l.state === 'device' && !l.wifi) ? 'usb' : 'wifi');

function setPhones(d) {
  const before = cur(), wasReady = before?.ready, wasVia = viaOf(before);
  state.phones = d.phones || [];
  state.adbReady = d.ready;
  state.problem = d.problem;
  renderPhoneBox();
  const now = cur();
  // Pages that show a phone are drawn again when it comes, goes or changes link; the mirror decides for itself.
  if (state.page && (before?.id !== now?.id || wasReady !== now?.ready || wasVia !== viaOf(now))) {
    if (state.onPhones) state.onPhones(); else go(state.page);
  }
}

function renderPhoneBox() {
  const box = $('#phoneBox');
  const p = cur();
  if (!p) {
    box.replaceChildren(h('div', { class: 'phonecard', onclick: () => go('connect') },
      h('i', { class: 'dot' }),
      h('div', {}, h('b', {}, state.problem ? 'adb is not running' : 'No phone'), h('small', {}, state.problem ? 'See Connect' : state.adbReady ? 'Plug it in, or connect over Wi-Fi' : 'Looking…'))));
    return;
  }
  const via = viaOf(p);
  const card = h('div', { class: 'phonecard', title: p.links.map((l) => `${l.wifi ? 'Wi-Fi' : 'USB'}: ${l.serial} (${l.state})`).join('\n'), onclick: () => go('connect') },
    h('i', { class: 'dot ' + (via || (p.ready ? '' : 'wait')) }),
    h('div', {}, h('b', {}, p.name), h('small', {}, p.ready ? `${via === 'usb' ? 'USB' : 'Wi-Fi'}${p.android ? ' · Android ' + p.android : ''}` : p.via)));
  const pick = state.phones.length > 1 ? h('select', { onchange: (e) => usePhone(e.target.value) },
    state.phones.map((x) => h('option', { value: x.id, selected: x.id === p.id }, `${x.name} (${x.ready ? viaOf(x) === 'usb' ? 'USB' : 'Wi-Fi' : x.via})`))) : null;
  box.replaceChildren(card, pick);
}

// Makes another phone the one in use, as the picker under the sidebar does.
function usePhone(id) {
  state.phone = id;
  api('app.settings', { patch: { phone: id } }).catch(() => {});
  renderPhoneBox();
  go(state.page);
}

// What a page shows when it needs a phone and there is none ready. Returns true when it drew that.
function needPhone(root) {
  const p = cur();
  if (p && p.ready) return false;
  if (p && /permission/i.test(p.via)) {
    root.replaceChildren(h('div', { class: 'card span12 empty' },
      h('h2', {}, `Allow ${p.name} to talk to this PC`),
      h('p', {}, 'Unlock your phone. It asks "Allow USB debugging?" — tick "Always allow from this computer", then tap Allow.')));
    return true;
  }
  root.replaceChildren(h('div', { class: 'empty' },
    h('h2', {}, state.problem ? 'adb could not start' : 'No phone connected'),
    h('p', {}, state.problem || 'Plug your phone in with a USB cable (with USB debugging turned on), or connect it over Wi-Fi.'),
    h('button', { class: 'btn primary', onclick: () => go('connect') }, 'How to connect')));
  return true;
}

// ------------------------------------------------------------------ transfers dock
function renderDock() {
  const dock = $('#dock');
  const list = state.transfers.filter((t) => !t.hidden);
  if (!list.length) { dock.replaceChildren(); return; }
  const active = list.filter((t) => t.state === 'running' || t.state === 'preparing');
  const speed = active.reduce((s, t) => s + (t.speed || 0), 0);
  const head = h('div', { class: 'dock-head', onclick: () => { state.dockOpen = !state.dockOpen; renderDock(); } },
    h('b', {}, active.length ? `Copying ${active.length === 1 ? '1 item' : active.length + ' items'}` : 'Transfers'),
    active.length ? h('span', { class: 'speed' }, fmtSpeed(speed)) : h('span', { class: 'dim' }, 'all done'),
    h('span', { class: 'grow' }),
    !active.length ? h('button', { class: 'btn sm', onclick: (e) => { e.stopPropagation(); api('transfers.clear').catch(() => {}); state.transfers = []; renderDock(); } }, 'Clear') : null,
    h('span', { class: 'dim' }, state.dockOpen ? '▾' : '▴'));
  const items = state.dockOpen ? h('div', { class: 'dock-list' }, list.map(xferRow)) : null;
  dock.replaceChildren(h('div', { class: 'dock' }, head, items));
}

function xferRow(t) {
  const up = t.kind === 'up', running = t.state === 'running' || t.state === 'preparing';
  const pctDone = t.total ? Math.min(100, t.done / t.total * 100) : (t.state === 'done' ? 100 : 0);
  const left = running && t.speed > 0 && t.total ? (t.total - t.done) / t.speed : null;
  const avg = t.seconds > 0 ? t.done / t.seconds : 0;
  const meta = t.state === 'preparing' ? ['Getting ready…']
    : running ? [`${fmtBytes(t.done)} of ${fmtBytes(t.total)}`, t.files > 1 ? `${t.filesDone} of ${t.files} files` : null, h('span', { class: 'speed' }, fmtSpeed(t.speed)), left != null ? `${fmtDur(left)} left` : null]
    : t.state === 'done' ? [`${fmtBytes(t.total)}${t.files > 1 ? ` · ${t.files} files` : ''} in ${fmtDur(t.seconds)}`, avg > 0 && t.seconds >= 1 ? `average ${fmtSpeed(avg)}` : null, t.wifi ? 'over Wi-Fi' : 'over USB']
    : t.state === 'cancelled' ? ['Stopped'] : [h('span', { class: 'err' }, t.error || 'Failed')];
  const after = t.state === 'done'
    ? (t.kind === 'down' || t.kind === 'backup' ? h('button', { class: 'btn sm', onclick: () => act('app.reveal', { path: t.result }) }, 'Show')
      : t.kind === 'up' ? h('button', { class: 'btn sm', onclick: () => { state.filesPath = t.result; go('files'); } }, 'Show on phone') : null)
    : running ? h('button', { class: 'btn sm danger', onclick: () => api('transfers.cancel', { id: t.id }) }, 'Stop') : null;
  return h('div', { class: 'xfer ' + t.state },
    h('div', { class: 'top' },
      h('span', { class: up ? 'arrow-up' : 'arrow-down', title: up ? 'To the phone' : 'To this PC' }, up ? '↑' : '↓'),
      h('span', { class: 'name', title: t.current || t.title }, t.title + (running && t.current && t.files > 1 ? ` — ${t.current}` : '')),
      after),
    running || t.state === 'failed' ? h('div', { class: 'bar' }, h('i', { style: `width:${pctDone.toFixed(1)}%` })) : null,
    h('div', { class: 'meta' }, meta));
}

// ------------------------------------------------------------------ Home
async function home(root) {
  const p = cur();
  const model = buildPhone3d(() => go('mirror'));
  model.set(p, null);
  const cards = h('div', { class: 'cards' });
  root.replaceChildren(h('div', { class: 'home' }, model.el, cards));
  if (!p || !p.ready) {
    const box = h('div', { class: 'card wide' });
    cards.replaceChildren(box);
    needPhone(box);
    return;
  }
  timers.push(setInterval(model.tick, 10000));
  const C = {
    bat: h('div', { class: 'card' }), sto: h('div', { class: 'card' }), mem: h('div', { class: 'card' }), net: h('div', { class: 'card' }),
    dev: h('div', { class: 'card wide' }), quick: h('div', { class: 'card wide' }),
  };
  const via = viaOf(p);
  C.quick.append(h('h3', {}, 'Do'), h('div', { class: 'quick' },
    h('button', { class: 'btn', onclick: () => go('mirror') }, h('div', {}, 'Show the screen', h('small', {}, 'Mirror and control it'))),
    h('button', { class: 'btn', onclick: () => go('gallery') }, h('div', {}, 'Gallery', h('small', {}, 'Photos and videos'))),
    h('button', { class: 'btn', onclick: () => go('messages') }, h('div', {}, 'Messages', h('small', {}, 'Texts and codes'))),
    h('button', { class: 'btn', onclick: () => go('files') }, h('div', {}, 'Files', h('small', {}, 'Copy both ways'))),
    h('button', { class: 'btn', onclick: shot }, h('div', {}, 'Screenshot', h('small', {}, 'Saved and copied'))),
    via === 'usb' ? h('button', { class: 'btn', onclick: () => toWifi() },h('div', {}, 'Switch to Wi-Fi', h('small', {}, 'Then unplug the cable'))) : null,
    h('button', { class: 'btn', onclick: () => act('phone.key', { phone: p.id, code: 26 }) }, h('div', {}, 'Power key', h('small', {}, 'Screen on or off'))),
    h('button', { class: 'btn', onclick: () => go('apps') }, h('div', {}, 'Apps', h('small', {}, 'Open, install, remove')))));
  const ctl = controlsCard(p);
  cards.replaceChildren(C.bat, C.sto, C.mem, C.net, C.quick, ctl.el, C.dev);
  for (const c of [C.bat, C.sto, C.mem, C.net, C.dev]) c.append(loading());
  every(5000, ctl.refresh);

  every(4000, async () => {
    const i = await api('phone.info', { phone: p.id });
    model.set(cur(), i);
    const b = i.battery, lvl = b.level != null ? Math.round(b.level * 100 / (b.scale || 100)) : null;
    C.bat.replaceChildren(h('h3', {}, 'Battery', b.temp != null ? h('span', {}, `${b.temp.toFixed(1)} °C`) : null),
      h('div', { class: 'big bat' }, lvl == null ? '–' : lvl, h('small', {}, '%')),
      h('div', { class: 'sub' }, [b.charging ? 'Charging' : b.full ? 'Full' : 'Discharging', b.plugged ? `from ${b.plugged}` : null, b.health && b.health !== 'Good' ? b.health : null, b.voltage ? `${b.voltage.toFixed(2)} V` : null].filter(Boolean).join(' · ')));
    const st = i.storage;
    C.sto.replaceChildren(h('h3', {}, 'Storage'), h('div', { class: 'big ssd' }, st.free != null ? fmtBytes(st.free, 0) : '–', h('small', {}, 'free')),
      h('div', { class: 'bar' }, h('i', { style: `width:${st.total ? (st.used / st.total * 100).toFixed(1) : 0}%` })),
      h('div', { class: 'sub' }, st.total ? `${fmtBytes(st.used, 0)} used of ${fmtBytes(st.total, 0)}` : ''));
    const m = i.memory;
    C.mem.replaceChildren(h('h3', {}, 'Memory'), h('div', { class: 'big ram' }, m.available != null ? fmtBytes(m.available, 1) : '–', h('small', {}, 'free')),
      h('div', { class: 'bar' }, h('i', { style: `width:${m.total ? ((m.total - m.available) / m.total * 100).toFixed(1) : 0}%; background: var(--c-ram)` })),
      h('div', { class: 'sub' }, m.total ? `of ${fmtBytes(m.total, 0)}` : ''));
    C.net.replaceChildren(h('h3', {}, 'Link'), h('div', { class: 'big', style: `color: var(${i.via === 'USB' ? '--c-usb' : '--c-wifi'})` }, i.via),
      h('div', { class: 'sub' }, [i.ip ? `Phone at ${i.ip}` : 'Not on Wi-Fi', i.awake === false ? 'screen off' : null].filter(Boolean).join(' · ')));
    C.dev.replaceChildren(h('h3', {}, 'This phone'), h('dl', { class: 'kv' },
      h('dt', {}, 'Name'), h('dd', {}, cur()?.name || p.name),
      h('dt', {}, 'Model'), h('dd', {}, [cur()?.maker, cur()?.model].filter(Boolean).join(' ')),
      h('dt', {}, 'Android'), h('dd', {}, `${cur()?.android || '–'}${i.patch ? ` · security update ${i.patch}` : ''}`),
      i.build ? [h('dt', {}, 'Build'), h('dd', {}, i.build)] : null,
      i.chip ? [h('dt', {}, 'Chip'), h('dd', {}, [i.chipMaker, i.chip].filter(Boolean).join(' ') + (i.abi ? ` (${i.abi})` : ''))] : null,
      i.screen ? [h('dt', {}, 'Screen'), h('dd', {}, `${i.screen.width} × ${i.screen.height}${i.screen.dpi ? ` · ${i.screen.dpi} dpi` : ''}`)] : null,
      h('dt', {}, 'Up for'), h('dd', {}, fmtUp(i.uptime || 0)),
      h('dt', {}, 'Serial'), h('dd', {}, p.id)));
  });
}

// ------------------------------------------------------------------ quick controls (Home)
// The phone's quick settings, read every few seconds (controls.get) and changed one command at a time: media
// volume, brightness, Wi-Fi, Bluetooth, Do Not Disturb, dark mode, the music, a link to open, and ringing it.
function controlsCard(p) {
  let c = null, hold = 0;   // the settings as last read; sliders are left alone until hold (ms) after a change
  const el = h('div', { class: 'card wide ctl' });
  const set = async (what, value) => {
    if (!c) return;
    c = { ...c, [what]: value };
    draw();
    try { c = await api('controls.set', { phone: p.id, what, value }); }
    catch (e) { toast(e.message, true); await refresh(); }
    draw();
  };
  const slider = (what) => {
    const s = h('input', { type: 'range', min: 0, step: 1 });
    s.addEventListener('input', () => { hold = Date.now() + 2500; draw(true); });
    s.addEventListener('change', () => { hold = Date.now() + 2500; set(what, Number(s.value)); });
    return s;
  };
  const vol = slider('volume'), bri = slider('brightness');
  const volVal = h('span', { class: 'val' }), briVal = h('span', { class: 'val' });
  const autoBtn = h('button', { class: 'btn sm', title: 'Let the phone set its brightness from the light around it', onclick: () => set('auto', !c?.auto) }, 'Auto');
  const tog = (key, label, icon) => { const b = h('button', { class: 'tog', onclick: () => set(key, !c?.[key]) }, svgIcon(ICON[icon]), h('span', {}, label)); b.key = key; return b; };
  const toggles = [tog('wifi', 'Wi-Fi', 'wifi'), tog('bluetooth', 'Bluetooth', 'bt'), tog('dnd', 'Do Not Disturb', 'dnd'), tog('dark', 'Dark mode', 'moon')];
  const media = (code, icon, title) => h('button', { class: 'btn icon', title, onclick: async () => { await act('phone.key', { phone: p.id, code }); setTimeout(refresh, 700); } }, svgIcon(ICON[icon]));
  const playing = h('div', { class: 'np' });
  const ringBtn = h('button', { class: 'btn sm ring', title: 'Rings at full volume, even when the phone is on silent', onclick: ring });
  const url = h('input', { type: 'text', placeholder: 'Paste a link to open it on the phone', spellcheck: false });
  const openBtn = h('button', { class: 'btn', onclick: openUrl }, svgIcon(ICON.open), 'Open');
  url.addEventListener('keydown', (e) => { if (e.key === 'Enter') openUrl(); });
  el.append(
    h('h3', {}, 'Controls', ringBtn),
    h('div', { class: 'crow' }, svgIcon(ICON.sound), h('span', { class: 'lbl' }, 'Volume'), vol, volVal),
    h('div', { class: 'crow' }, svgIcon(ICON.sun), h('span', { class: 'lbl' }, 'Brightness'), bri, briVal, autoBtn),
    h('div', { class: 'togs' }, toggles),
    h('div', { class: 'crow music' }, media(88, 'prev', 'Previous'), media(85, 'playpause', 'Play or pause'), media(87, 'next', 'Next'), playing),
    h('div', { class: 'crow link' }, url, openBtn));
  ringBtn.replaceChildren(svgIcon(ICON.bell), 'Find my phone');

  function draw(local) {
    if (!c) return;
    const now = Date.now() < hold;
    vol.disabled = c.volume == null;
    vol.max = c.volumeMax ?? 15;
    if (!now && !local) vol.value = c.volume ?? 0;
    volVal.textContent = c.volume == null ? '–' : `${vol.value} / ${vol.max}`;
    bri.disabled = c.brightness == null;
    bri.max = c.brightnessMax || 255;
    if (!now && !local) bri.value = c.brightness ?? 0;
    briVal.textContent = c.brightness == null ? '–' : `${Math.round(bri.value / bri.max * 100)}%`;
    bri.classList.toggle('auto', !!c.auto);
    autoBtn.classList.toggle('on', !!c.auto);
    for (const b of toggles) {
      const v = c[b.key];
      b.classList.toggle('on', !!v);
      // Wi-Fi off would cut Lunyx off from a phone it reaches only over Wi-Fi.
      const cut = b.key === 'wifi' && v && c.via === 'wifi';
      b.disabled = v == null || cut;
      b.title = v == null ? 'This phone does not say' : cut ? 'Lunyx reaches the phone over Wi-Fi: plug in the cable to turn Wi-Fi off from here' : '';
    }
    playing.replaceChildren(c.media ? [h('b', { title: c.media.title }, c.media.title), c.media.playing ? null : h('small', {}, 'paused')] : h('span', { class: 'dim' }, 'Nothing playing'));
    ringBtn.classList.toggle('on', !!c.ringing);
    ringBtn.lastChild.textContent = c.ringing ? 'Stop ringing' : 'Find my phone';
  }
  async function refresh() {
    try { c = await api('controls.get', { phone: p.id }); draw(); }
    catch (e) { if (!c) el.replaceChildren(h('h3', {}, 'Controls'), h('div', { class: 'sub err' }, e.message)); }
  }
  async function ring() {
    if (ringBtn.disabled) return;
    ringBtn.disabled = true;
    if (c?.ringing) await act('phone.ringStop', { phone: p.id }, 'Stopped ringing');
    else if (await act('phone.ring', { phone: p.id })) toast(`${p.name} is ringing loudly. Tap Stop on it, or Stop ringing here.`);
    ringBtn.disabled = false;
    refresh();
  }
  async function openUrl() {
    if (!url.value.trim()) { url.focus(); return; }
    const r = await act('phone.open', { phone: p.id, url: url.value });
    if (r) { toast(`Opened ${r} on the phone`); url.value = ''; }
  }
  return { el, refresh };
}

async function shot() {
  const r = await act('phone.screenshot', { phone: curId() });
  if (r) toast('Screenshot saved and copied', false, ['Open', () => act('app.open', { path: r.path })]);
}

async function toWifi(phone = curId()) {
  toast('Switching to Wi-Fi…');
  const r = await act('phone.wifi', { phone });
  if (r) toast(`On Wi-Fi at ${r.host}. You can unplug the cable.`);
}

// ------------------------------------------------------------------ Mirror
let mirrorView = null;
function mirror(root) {
  root.classList.add('full');
  if (needPhone(root)) return;
  const stage = h('div', { class: 'mirror-stage' });
  const msg = h('div', { class: 'mirror-msg' });
  const stats = h('div', { class: 'stats' });
  const mset = () => state.settings.mirror || {};
  let screenOff = !!mset().screenOff, muted = false;
  const view = mirrorView = new MirrorView(stage, onState);
  stage.append(view.frame, msg);
  view.frame.style.visibility = 'hidden';
  // Files dragged from File Explorer onto the screen: apps are installed, anything else goes to Download.
  dropZone(stage, 'Drop to send to the phone · an APK is installed', (fl) => sendToPhone(curId(), fl));

  const K = (label, code, title, icon) => h('button', { class: 'btn', title, onclick: () => { code === 'back' ? view.backKey() : view.keycode(code); view.canvas.focus(); } }, icon ? svgIcon(icon) : label);
  const offBtn = h('button', { class: 'btn wide' + (screenOff ? ' on' : ''), title: 'The phone keeps working and streaming with its own screen dark', onclick: async () => {
    screenOff = !screenOff; offBtn.classList.toggle('on', screenOff); await view.power(!screenOff);
  } }, svgIcon(ICON.moon), 'Phone screen off');
  const soundBtn = h('button', { class: 'btn wide', onclick: async () => {
    const on = !mset().audio;
    await saveSettings({ mirror: { ...mset(), audio: on } });
    view.start(curId(), { screenOff });
  } }, svgIcon(ICON.sound), 'Sound on this PC');
  const quality = h('select', { onchange: async (e) => { await saveSettings({ mirror: { ...mset(), maxSize: Number(e.target.value) } }); view.start(curId(), { screenOff }); } },
    [[0, 'Full resolution'], [1920, '1920 px'], [1600, '1600 px'], [1280, '1280 px'], [1024, '1024 px'], [800, '800 px']].map(([v, l]) => h('option', { value: v, selected: (mset().maxSize || 0) === v }, l)));
  let rec = null, recTimer = null;   // the recording under way: { path }
  const recBtn = h('button', { class: 'btn wide rec', title: 'Record the screen and sound to an MP4 file on this PC', onclick: () => toggleRec() }, h('i', { class: 'recdot' }), h('span', {}, 'Record'));
  const recInfo = h('div', { class: 'stats' });
  const rail = h('div', { class: 'rail' },
    h('div', { class: 'group' }, h('small', {}, 'Phone keys'), h('div', { class: 'keys' },
      K('Back', 'back', 'Back (or right-click the screen)', ICON.back), K('Home', 3, 'Home (or middle-click)', ICON.homeKey), K('Apps', 187, 'Recent apps', ICON.recents),
      K('Vol−', 25, 'Volume down', ICON.volDown), K('Vol+', 24, 'Volume up', ICON.volUp), K('Power', 26, 'Power', ICON.power))),
    h('div', { class: 'group' }, h('small', {}, 'Screen'),
      h('button', { class: 'btn wide', onclick: () => view.one(5) }, svgIcon(ICON.bell), 'Notifications'),
      h('button', { class: 'btn wide', onclick: () => view.one(6) }, svgIcon(ICON.sliders), 'Quick settings'),
      h('button', { class: 'btn wide', onclick: () => view.one(11) }, svgIcon(ICON.rotate), 'Rotate'),
      h('button', { class: 'btn wide', onclick: shot }, svgIcon(ICON.camera), 'Screenshot'),
      offBtn,
      h('button', { class: 'btn wide', onclick: () => (document.fullscreenElement ? document.exitFullscreen() : stage.requestFullscreen()).catch(() => {}) }, svgIcon(ICON.full), 'Full screen')),
    h('div', { class: 'group' }, h('small', {}, 'Record'), recBtn, recInfo),
    h('div', { class: 'group' }, h('small', {}, 'Stream'), quality, soundBtn, stats));
  root.replaceChildren(h('div', { class: 'mirror' }, stage, rail));

  // Recording: the app writes the phone's own video and sound to an MP4 in Videos\Lunyx as they stream.
  async function toggleRec() {
    if (!view.session || recBtn.disabled) return;
    recBtn.disabled = true;
    try {
      if (!rec) {
        rec = await api('mirror.record', { id: view.session.id, on: true });
        if (rec.note) toast(rec.note);
        recTimer = setInterval(recTick, 1000);
        recTick();
      } else recSaved(await api('mirror.record', { id: view.session.id, on: false }));
    } catch (e) { toast(e.message, true); }
    recBtn.disabled = false;
    drawRec();
  }
  async function recTick() {
    if (!rec || !view.session) return;
    try {
      const r = await api('mirror.recstat', { id: view.session.id });
      if (rec) recInfo.replaceChildren(h('div', {}, h('b', {}, fmtClock(r.seconds)), ' · ', fmtBytes(r.bytes)));
    } catch { /* the mirror ended: onState says so */ }
  }
  // r: what stopping answered, or nothing when the mirror ended on its own (the app finished the file then).
  function recSaved(r) {
    const was = rec;
    clearInterval(recTimer); recTimer = null; rec = null;
    recInfo.replaceChildren();
    drawRec();
    if (!was) return;
    const files = r ? r.files || [] : [was.path];
    if (files.length) toast(files.length > 1 ? `Recording saved in ${files.length} files (the phone turned)` : 'Recording saved', false, ['Show', () => act('app.reveal', { path: files[0] })]);
    else toast(r?.note || 'Nothing was recorded: no picture came from the phone.', true);
  }
  function drawRec() {
    recBtn.classList.toggle('on', !!rec);
    recBtn.lastChild.textContent = rec ? 'Stop recording' : 'Record';
  }

  function drawSound() { soundBtn.classList.toggle('on', !!mset().audio && !!view.session?.audio); }
  function onState(s) {
    if ((s.state === 'starting' || s.state === 'ended') && rec) recSaved(null);
    if (s.state === 'starting') { msg.replaceChildren(h('div', {}, h('span', { class: 'spin' }), 'Starting the mirror…')); msg.style.display = ''; }
    else if (s.state === 'live') {
      msg.style.display = 'none'; view.frame.style.visibility = '';
      view.canvas.focus();
      drawSound();
      if (view.session?.audioNote && mset().audio) toast(view.session.audioNote);
    } else if (s.state === 'stats') {
      const ss = view.session;
      stats.replaceChildren(h('div', {}, h('b', {}, `${view.vw} × ${view.vh}`)),
        h('div', {}, h('b', {}, view.stats.fps), ' fps · ', h('b', {}, view.stats.mbps.toFixed(1)), ' Mbit/s'),
        ss ? h('div', {}, `over ${ss.via}`) : null);
    } else if (s.state === 'ended') {
      view.frame.style.visibility = 'hidden';
      msg.style.display = '';
      msg.replaceChildren(h('div', {}, h('b', {}, s.failed ? 'The mirror did not start' : 'The mirror stopped'), h('p', {}, s.reason || ''),
        cur()?.ready ? h('button', { class: 'btn primary', onclick: () => view.start(curId(), { screenOff }) }, 'Start again') : h('p', {}, 'Waiting for the phone…')));
      // The cable came out but the phone is still on Wi-Fi: carry on there.
      if (!s.failed && s.session && cur()?.ready && viaOf(cur()) === 'wifi' && s.session.via === 'USB') setTimeout(() => { if (mirrorView === view && !view.session) view.start(curId(), { screenOff }); }, 600);
    }
  }
  state.onPhones = () => {
    const p = cur();
    if (!view.session && p?.ready && msg.textContent.includes('Waiting')) view.start(curId(), { screenOff });
    if (!p?.ready && !view.session) onState({ state: 'ended', reason: 'The phone is not connected.' });
  };
  cleanup = () => { if (rec) recSaved(null); view.dispose(); if (mirrorView === view) mirrorView = null; if (document.fullscreenElement) document.exitFullscreen().catch(() => {}); };
  view.start(curId(), { screenOff });
}

async function saveSettings(patch) {
  try { state.settings = await api('app.settings', { patch }); }
  catch (e) { toast(e.message, true); }
}

// ------------------------------------------------------------------ Files
const PLACES = [
  ['Phone', '/sdcard'], ['Camera', '/sdcard/DCIM/Camera'], ['Screenshots', '/sdcard/Pictures/Screenshots'], ['Downloads', '/sdcard/Download'],
  ['Documents', '/sdcard/Documents'], ['Pictures', '/sdcard/Pictures'], ['Music', '/sdcard/Music'], ['Movies', '/sdcard/Movies'],
  ['WhatsApp', '/sdcard/Android/media/com.whatsapp/WhatsApp/Media'],
];
const EXT_COLORS = { jpg: '#ff3d6e', jpeg: '#ff3d6e', png: '#ff3d6e', webp: '#ff3d6e', heic: '#ff3d6e', gif: '#ff3d6e', mp4: '#9a6bff', mkv: '#9a6bff', mov: '#9a6bff', '3gp': '#9a6bff', mp3: '#3fe3e0', m4a: '#3fe3e0', aac: '#3fe3e0', opus: '#3fe3e0', ogg: '#3fe3e0', wav: '#3fe3e0', flac: '#3fe3e0', pdf: '#ff8a3c', apk: '#28e08a', zip: '#ffbe28', rar: '#ffbe28', '7z': '#ffbe28', txt: '#8a93a8', doc: '#28beff', docx: '#28beff', xls: '#28e08a', xlsx: '#28e08a', ppt: '#ff8a3c', pptx: '#ff8a3c' };

function files(root) {
  root.classList.add('full');
  if (needPhone(root)) return;
  const phone = curId();
  let path = state.filesPath || '/sdcard', items = [], sel = new Set(), last = null, sortKey = 'name', dir = 1, loadSeq = 0;
  const crumbs = h('div', { class: 'crumbs' });
  const tbody = h('tbody');
  const ths = [['name', 'Name'], ['size', 'Size'], ['mtime', 'Modified']].map(([k, t]) =>
    h('th', { class: k === 'size' ? 'num' : '', onclick: () => { if (sortKey === k) dir = -dir; else { sortKey = k; dir = k === 'name' ? 1 : -1; } draw(); } }, t));
  const drop = h('div', { class: 'drop' }, 'Drop to copy to the phone');
  const wrap = h('div', { class: 'tablewrap' }, h('table', {}, h('thead', {}, h('tr', {}, ths)), tbody), drop);
  const count = h('span', { class: 'dim' });
  const B = (label, fn, icon, needSel) => { const b = h('button', { class: 'btn', onclick: fn }, icon ? svgIcon(icon) : null, label); b.needSel = needSel; return b; };
  const acts = [
    B('Copy to phone', () => pick('files'), ICON.up),
    B('Folder to phone', () => pick('folders'), ICON.folderUp),
    B('New folder', mkdir, ICON.plus),
    B('Copy to PC', download, ICON.down, 1),
    B('Open', () => open(), ICON.open, 1),
    B('Rename', rename, ICON.edit, 1),
    B('Delete', del, ICON.trash, 1),
  ];
  acts[6].classList.add('danger');
  root.replaceChildren(h('div', { class: 'files' },
    h('div', { class: 'toolbar' }, h('button', { class: 'btn icon', title: 'Up one folder', onclick: () => load(parent(path)) }, svgIcon(ICON.upFolder)), crumbs, h('span', { class: 'grow' }), count,
      h('button', { class: 'btn icon', title: 'Refresh', onclick: () => load(path) }, svgIcon(ICON.refresh))),
    h('div', { class: 'places' }, PLACES.map(([n, p]) => h('button', { class: 'btn', onclick: () => load(p) }, n))),
    h('div', { class: 'toolbar' }, acts),
    wrap));

  const parent = (p) => p.replace(/\/[^/]+$/, '') || '/';
  const join = (n) => (path === '/' ? '/' : path + '/') + n;
  const selected = () => items.filter((i) => sel.has(i.name));
  function drawActs() {
    const n = sel.size;
    for (const b of acts) if (b.needSel) b.disabled = n === 0 || ((b.textContent === 'Rename' || b.textContent === 'Open') && n !== 1) || (b.textContent === 'Open' && selected()[0]?.dir);
    count.textContent = n ? `${n} selected` : `${items.length} items`;
  }
  function drawCrumbs() {
    const parts = path.split('/').filter(Boolean);
    const out = [];
    let acc = '';
    parts.forEach((p, i) => {
      acc += '/' + p;
      const to = acc;
      if (i) out.push(h('span', {}, '›'));
      out.push(h('button', { onclick: () => load(to) }, i === 0 && p === 'sdcard' ? 'Phone' : p));
    });
    if (!parts.length) out.push(h('button', {}, '/'));
    crumbs.replaceChildren(...out);
  }
  function icon(i) {
    if (i.dir) return h('span', { class: 'fi dir' }, svgIcon(ICON.folder, ''));
    const ext = (i.name.match(/\.([a-z0-9]{1,5})$/i) || [])[1]?.toLowerCase() || '';
    const c = EXT_COLORS[ext] || '#4a5266';
    return h('span', { class: 'fi', style: `background:${c}33;color:${c}` }, (ext || '·').slice(0, 4).toUpperCase());
  }
  function draw() {
    ths.forEach((th, i) => { th.dataset.sort = ['name', 'size', 'mtime'][i] === sortKey ? (dir > 0 ? 'asc' : 'desc') : ''; });
    const rs = [...items].sort((a, b) => {
      if (a.dir !== b.dir) return a.dir ? -1 : 1;
      const x = a[sortKey], y = b[sortKey];
      return (sortKey === 'name' ? String(x).localeCompare(String(y), undefined, { numeric: true, sensitivity: 'base' }) : (x ?? 0) - (y ?? 0)) * dir;
    });
    if (!rs.length) tbody.replaceChildren(h('tr', {}, h('td', { colSpan: 3, class: 'empty' }, 'This folder is empty. Drop files here to copy them to the phone.')));
    else tbody.replaceChildren(...rs.map((i, idx) => h('tr', {
      class: sel.has(i.name) ? 'sel' : '',
      onclick: (e) => {
        if (e.shiftKey && last != null) { const [a, b] = [Math.min(last, idx), Math.max(last, idx)]; if (!e.ctrlKey) sel.clear(); for (let k = a; k <= b; k++) sel.add(rs[k].name); }
        else if (e.ctrlKey) { sel.has(i.name) ? sel.delete(i.name) : sel.add(i.name); last = idx; }
        else { sel = new Set([i.name]); last = idx; }
        draw();
      },
      ondblclick: () => (i.dir ? load(join(i.name)) : open(i)),
    }, h('td', { title: i.name }, icon(i), i.name, i.link ? h('span', { class: 'dim' }, '  ↗') : null),
      h('td', { class: 'num dim' }, i.dir ? '' : fmtBytes(i.size)),
      h('td', { class: 'dim' }, fmtDate(i.mtime)))));
    drawActs();
  }
  async function load(p) {
    const seq = ++loadSeq;
    tbody.replaceChildren(h('tr', {}, h('td', { colSpan: 3 }, loading())));
    try {
      const r = await api('files.list', { phone, path: p });
      if (seq !== loadSeq) return;
      path = state.filesPath = r.path; items = r.items; sel.clear(); last = null;
    } catch (e) {
      if (seq !== loadSeq) return;
      toast(e.message, true);
      if (p !== path) return load(path);
      items = [];
    }
    drawCrumbs(); draw();
  }
  async function pick(kind) {
    const paths = await api('app.pick', { kind, title: kind === 'files' ? 'Files to copy to the phone' : 'Folders to copy to the phone' }).catch((e) => { toast(e.message, true); return []; });
    if (paths.length) send(paths);
  }
  async function send(paths, fileObjs) {
    try { await api('files.upload', { phone, dir: path, paths: paths || [] }, fileObjs); }
    catch (e) { toast(e.message, true); }
  }
  async function download() {
    const s = selected();
    if (!s.length) return;
    await act('files.download', { phone, paths: s.map((i) => join(i.name)) });
  }
  async function open(i) {
    i = i || selected()[0];
    if (!i || i.dir) return;
    await act('files.open', { phone, path: join(i.name) });
  }
  async function mkdir() {
    const name = await ask({ title: 'New folder', input: 'New folder', ok: 'Make' });
    if (!name) return;
    if (await act('files.mkdir', { phone, path: join(name) })) load(path);
  }
  async function rename() {
    const i = selected()[0];
    if (!i) return;
    const name = await ask({ title: `Rename ${i.name}`, input: i.name, ok: 'Rename' });
    if (!name || name === i.name) return;
    if (await act('files.rename', { phone, from: join(i.name), name })) load(path);
  }
  async function del() {
    const s = selected();
    if (!s.length) return;
    const what = s.length === 1 ? s[0].name : `${s.length} items`;
    const ok = await ask({ title: `Delete ${what}?`, text: s.some((i) => i.dir) ? 'Folders are deleted with everything in them. This cannot be undone: the phone has no recycle bin for these.' : 'This cannot be undone.', ok: 'Delete', danger: true });
    if (!ok) return;
    if (await act('files.delete', { phone, paths: s.map((i) => join(i.name)) }, `Deleted ${what}`)) load(path);
  }

  // Drag files and folders from File Explorer onto the list.
  let depth = 0;
  wrap.addEventListener('dragenter', (e) => { if ([...e.dataTransfer.types].includes('Files')) { depth++; drop.classList.add('on'); e.preventDefault(); } });
  wrap.addEventListener('dragover', (e) => { if ([...e.dataTransfer.types].includes('Files')) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } });
  wrap.addEventListener('dragleave', () => { if (--depth <= 0) { depth = 0; drop.classList.remove('on'); } });
  wrap.addEventListener('drop', (e) => {
    e.preventDefault(); depth = 0; drop.classList.remove('on');
    const fl = [...e.dataTransfer.files];
    if (fl.length) send(null, fl);
  });
  root.tabIndex = -1;
  root.addEventListener('keydown', (e) => {
    if (e.target.closest('input, select, dialog')) return;
    if (e.key === 'Delete') del();
    else if (e.key === 'F2') rename();
    else if (e.key === 'Backspace') load(parent(path));
    else if (e.key === 'Enter') { const s = selected(); if (s.length === 1) s[0].dir ? load(join(s[0].name)) : open(s[0]); }
    else if (e.key === 'a' && e.ctrlKey) { e.preventDefault(); sel = new Set(items.map((i) => i.name)); draw(); }
  });
  // A copy into this folder finished: show what arrived.
  state.onTransfer = (t) => { if (t.kind === 'up' && t.state === 'done' && t.target === path) load(path); };
  cleanup = () => { state.onTransfer = null; };
  load(path);
}

// ------------------------------------------------------------------ Apps
function apps(root) {
  if (needPhone(root)) return;
  const phone = curId();
  let list = [], filter = 'user', q = '';
  const tbody = h('tbody');
  const hue = (s) => { let x = 0; for (const c of s) x = (x * 31 + c.charCodeAt(0)) >>> 0; return x % 360; };
  const install = async (paths, fl) => {
    toast('Installing…');
    try { const r = await api('apps.install', { phone, paths: paths || [] }, fl); toast(`Installed ${r.join(', ')}`); load(true); }
    catch (e) { toast(e.message, true); }
  };
  const draw = () => {
    const f = q.toLowerCase();
    const rs = list.filter((a) => (filter === 'all' || (filter === 'user' ? a.user : !a.user)) && (!f || a.name.toLowerCase().includes(f) || a.package.includes(f)));
    if (!rs.length) { tbody.replaceChildren(h('tr', {}, h('td', { colSpan: 3, class: 'empty' }, list.length ? 'No app matches.' : 'No apps.'))); return; }
    tbody.replaceChildren(...rs.map((a) => h('tr', {},
      h('td', { title: a.package }, h('span', { class: 'appav', style: `background:hsl(${hue(a.package)} 55% 32%)` }, a.name.slice(0, 1).toUpperCase()), a.name),
      h('td', { class: 'dim' }, a.package),
      h('td', {}, h('div', { class: 'row' },
        h('button', { class: 'btn sm', onclick: async () => { if (await act('apps.launch', { phone, package: a.package })) toast(`${a.name} opened on the phone`, false, ['Show', () => go('mirror')]); } }, 'Open'),
        h('button', { class: 'btn sm', title: 'Open it in its own window on this PC, on a screen of its own: the phone stays free for something else', onclick: () => act('apps.window', { phone, package: a.package, name: a.name }) }, svgIcon(ICON.window), 'Window'),
        h('button', { class: 'btn sm', onclick: () => act('apps.stop', { phone, package: a.package }, `${a.name} stopped`) }, 'Stop'),
        h('button', { class: 'btn sm', onclick: () => act('apps.details', { phone, package: a.package }, 'Opened its settings on the phone') }, 'Settings'),
        h('button', { class: 'btn sm', onclick: () => act('apps.save', { phone, package: a.package }) }, 'Save APK'),
        a.user ? h('button', { class: 'btn sm danger', onclick: async () => {
          if (!await ask({ title: `Remove ${a.name}?`, text: 'The app and its data are removed from the phone.', ok: 'Remove', danger: true })) return;
          if (await act('apps.uninstall', { phone, package: a.package }, `${a.name} removed`)) load(true);
        } }, 'Remove') : null)))));
  };
  const load = async (fresh) => {
    tbody.replaceChildren(h('tr', {}, h('td', { colSpan: 3 }, loading('Asking the phone for its apps…'))));
    try { list = await api('apps.list', { phone, fresh: !!fresh }); draw(); }
    catch (e) { tbody.replaceChildren(h('tr', {}, h('td', { colSpan: 3, class: 'empty err' }, e.message))); }
  };
  const wrap = h('div', { class: 'tablewrap' }, h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, 'App'), h('th', {}, 'Package'), h('th', {}, ''))), tbody));
  root.replaceChildren(
    h('div', { class: 'toolbar' },
      seg([['user', 'Yours'], ['system', 'Built in'], ['all', 'All']], filter, (v) => { filter = v; draw(); }),
      h('input', { type: 'text', placeholder: 'Search apps…', oninput: (e) => { q = e.target.value; draw(); } }),
      h('span', { class: 'grow' }),
      h('button', { class: 'btn', onclick: async () => { const p = await api('app.pick', { kind: 'files', title: 'Apps to install', filter: 'Android apps|*.apk' }).catch(() => []); if (p.length) install(p); } }, svgIcon(ICON.plus), 'Install APK'),
      h('button', { class: 'btn icon', title: 'Refresh', onclick: () => load(true) }, svgIcon(ICON.refresh))),
    wrap);
  wrap.addEventListener('dragover', (e) => { if ([...e.dataTransfer.types].includes('Files')) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } });
  wrap.addEventListener('drop', (e) => { e.preventDefault(); const fl = [...e.dataTransfer.files].filter((f) => /\.apk$/i.test(f.name)); if (fl.length) install(null, fl); });
  load(false);
}

// ------------------------------------------------------------------ Connect
// The phones there are, then the ways to add one: a QR code the phone scans, a pairing code, the cable, an address.
const WAYS = [
  ['qr', 'QR code', 'Scan it with the phone', 'qr'],
  ['code', 'Pairing code', 'Type six digits', 'pin'],
  ['usb', 'USB cable', 'Any Android, fastest', 'usb'],
  ['addr', 'Address', 'Known IP, VPN, Tailscale', 'globe'],
];
const LINK_STATE = { unauthorized: 'tap Allow on the phone', authorizing: 'tap Allow on the phone', offline: 'not answering', connecting: 'connecting', 'no permissions': 'no USB permission' };

// n characters from abc, from the crypto source, without modulo bias.
function randomText(n, abc) {
  let s = '';
  while (s.length < n)
    for (const b of crypto.getRandomValues(new Uint8Array(n))) if (b < 256 - (256 % abc.length) && s.length < n) s += abc[b % abc.length];
  return s;
}

// A QR code as an SVG: the dark modules in one path, a rectangle per run.
function qrSvg(text) {
  const m = QR.encode(text), n = m.length;
  let d = '';
  m.forEach((row, y) => {
    for (let x = 0; x < n; x++) {
      if (!row[x]) continue;
      let w = 1;
      while (x + w < n && row[x + w]) w++;
      d += `M${x} ${y}h${w}v1h${-w}z`;
      x += w - 1;
    }
  });
  const svg = svgIcon(`<path d="${d}"/>`, 'qr-svg');
  svg.setAttribute('viewBox', `0 0 ${n} ${n}`);
  svg.setAttribute('shape-rendering', 'crispEdges');
  return svg;
}

function connect(root) {
  const list = h('div', { class: 'plist' });
  const count = h('small');
  const ways = h('div', { class: 'ways', role: 'tablist' });
  const panel = h('div', { class: 'card way-panel', role: 'tabpanel' });
  let way = state.connectWay || 'qr';
  let seen = [];      // what phones announce on the network (phone.mdns), every 1.5 s
  let live = null;    // redraws the part of the open panel that changes
  let qr = null;      // the code on show: { name, pass, svg, phase: wait | pairing | done | failed, since, host, serial, msg }

  // ---- the phones
  const linkChip = (l) => {
    const ok = l.state === 'device';
    const where = !l.wifi ? null : l.serial.includes('._adb-tls-connect.') ? 'Wireless debugging' : l.serial;
    return h('span', { class: `chip ${ok ? (l.wifi ? 'wifi' : 'usb') : 'warn'}`, title: l.serial },
      h('i'), l.wifi ? 'Wi-Fi' : 'USB', where ? h('em', {}, where) : null, ok ? null : h('em', {}, LINK_STATE[l.state] || l.state));
  };
  const phoneRow = (p) => {
    const via = viaOf(p);
    const asking = !p.ready && /permission/i.test(p.via);
    const wifi = p.links.filter((l) => l.wifi);
    const inUse = state.phones.length > 1 && p.id === curId();
    return h('div', { class: 'prow' + (inUse ? ' cur' : '') },
      h('span', { class: 'pglyph ' + (via || (asking ? 'wait' : '')) }, svgIcon(ICON.home)),
      h('div', { class: 'pinfo' },
        h('div', { class: 'pname' }, h('b', {}, p.name), inUse ? h('span', { class: 'tag' }, 'In use') : null),
        h('div', { class: 'chips' }, p.links.map(linkChip)),
        h('small', {}, [p.android ? `Android ${p.android}` : null, p.id].filter(Boolean).join(' · '))),
      h('div', { class: 'pact' },
        asking ? h('span', { class: 'hint' }, 'Unlock the phone and tap Allow') : null,
        state.phones.length > 1 && !inUse && p.ready ? h('button', { class: 'btn sm', onclick: () => usePhone(p.id) }, 'Use this phone') : null,
        via === 'usb' && !wifi.some((l) => l.state === 'device') ? h('button', { class: 'btn', onclick: () => toWifi(p.id) }, svgIcon(ICON.wifi), 'Switch to Wi-Fi') : null,
        wifi.length ? h('button', { class: 'btn sm', title: wifi.map((l) => l.serial).join('\n'), onclick: async () => {
          for (const l of wifi) if (!await act('phone.disconnect', { serial: l.serial })) return;
          toast('Disconnected from Wi-Fi');
        } }, 'Disconnect Wi-Fi') : null));
  };
  const awayRow = ([id, k]) => h('div', { class: 'prow off' },
    h('span', { class: 'pglyph' }, svgIcon(ICON.home)),
    h('div', { class: 'pinfo' },
      h('div', { class: 'pname' }, h('b', {}, k.name || id)),
      h('small', {}, 'Last on Wi-Fi at ', h('code', {}, k.host), '. Lunyx reconnects by itself while the phone still listens there (until it restarts).')),
    h('div', { class: 'pact' },
      h('button', { class: 'btn sm', onclick: () => act('phone.connect', { host: k.host }, 'Connected') }, 'Connect'),
      h('button', { class: 'btn sm danger', onclick: async () => { const kn = { ...state.settings.known }; delete kn[id]; await saveSettings({ known: kn }); drawPhones(); } }, 'Forget')));

  function drawPhones() {
    const onWifi = (id) => state.phones.some((p) => p.id === id && p.links.some((l) => l.wifi && l.state === 'device'));
    const away = Object.entries(state.settings.known || {}).filter(([id]) => !onWifi(id));
    const ready = state.phones.filter((p) => p.ready).length;
    count.textContent = ready ? `${ready} connected` : '';
    list.replaceChildren(
      state.problem ? h('div', { class: 'note' }, state.problem)
        : !state.adbReady ? h('div', { class: 'pempty' }, h('span', { class: 'spin' }), 'Starting adb…')
          : state.phones.length ? state.phones.map(phoneRow)
            : h('div', { class: 'pempty' }, h('span', { class: 'pglyph' }, svgIcon(ICON.home)),
              h('div', {}, h('b', {}, 'No phone connected'), 'Pick a way to connect one below. Nothing gets installed on the phone.')),
      away.length ? [h('div', { class: 'psub' }, 'Remembered on Wi-Fi'), away.map(awayRow)] : null);
  }

  // ---- the ways to add one
  function drawWays() {
    ways.replaceChildren(WAYS.map(([id, title, sub, icon]) => h('button', {
      class: 'way' + (id === way ? ' on' : ''), role: 'tab', 'aria-selected': String(id === way),
      onclick: () => { if (way === id) return; way = state.connectWay = id; drawWays(); drawPanel(); },
    }, h('span', { class: 'wi' }, svgIcon(ICON[icon])), h('div', {}, h('b', {}, title), h('small', {}, sub)))));
  }
  function drawPanel() {
    live = null;
    panel.replaceChildren(({ qr: qrPanel, code: codePanel, usb: usbPanel, addr: addrPanel })[way]());
    live?.();
  }
  const intro = (title, lead) => [h('h3', { class: 'way-title' }, title), h('p', { class: 'way-lead' }, lead)];
  // phone.pair answers serial null when the phone paired but was not found on the network afterwards.
  const NOT_FOUND = 'Paired, but the phone did not turn up on the network. Type the IP address & Port its Wireless debugging screen shows.';
  const toAddr = () => { way = state.connectWay = 'addr'; drawWays(); drawPanel(); };
  const paired = (serial) => serial ? toast('Paired and connected') : toast(NOT_FOUND, false, ['Type address', toAddr]);

  // Android's "Pair device with QR code" reads WIFI:T:ADB;S:<name>;P:<password>;; then announces a pairing
  // service under that name. When it shows up in phone.mdns, Lunyx pairs with the password.
  function newQr() {
    const name = 'lunyx-' + randomText(6, 'abcdefghijkmnpqrstuvwxyz23456789');
    const pass = randomText(10, 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789');
    qr = { name, pass, svg: qrSvg(`WIFI:T:ADB;S:${name};P:${pass};;`), phase: 'wait', since: Date.now() };
  }
  async function pairQr(host) {
    const me = qr;
    me.phase = 'pairing'; me.host = host;
    live?.();
    try {
      const r = await api('phone.pair', { host, code: me.pass, qr: true });
      me.phase = 'done'; me.serial = r.serial;
      if (way !== 'qr') paired(r.serial);
    } catch (e) { me.phase = 'failed'; me.msg = e.message; }
    live?.();
  }
  function qrPanel() {
    if (!qr) newQr();
    const tile = h('div', { class: 'qr-tile' }, qr.svg, h('span', { class: 'qr-ok' }, svgIcon(ICON.check)));
    const frame = h('div', { class: 'qr-frame' }, ['tl', 'tr', 'bl', 'br'].map((c) => h('i', { class: 'c ' + c })), tile);
    const status = h('div', { class: 'qr-status', role: 'status' });
    const more = h('p', { class: 'qr-more' });
    const again = h('button', { class: 'btn sm', onclick: () => { newQr(); drawPanel(); } });
    live = () => {
      const p = qr.serial && state.phones.find((x) => x.links.some((l) => l.serial === qr.serial));
      frame.className = 'qr-frame ' + qr.phase;
      status.replaceChildren(
        qr.phase === 'wait' ? [h('i', { class: 'pulse' }), 'Waiting for the phone to scan this code…']
          : qr.phase === 'pairing' ? [h('span', { class: 'spin' }), `Found it at ${qr.host}. Pairing…`]
            : qr.phase === 'done' ? [svgIcon(ICON.check, 'ico ok'), p ? `${p.name} is connected` : qr.serial ? 'Paired and connected' : NOT_FOUND]
              : [svgIcon(ICON.cross, 'ico bad'), qr.msg || 'Pairing did not work.']);
      more.textContent = qr.phase === 'wait' && Date.now() - qr.since > 40000
        ? 'Nothing yet? The phone and this PC must be on the same Wi-Fi network. Guest and office networks often keep devices apart; a USB cable works anywhere.' : '';
      again.textContent = qr.phase === 'done' ? 'Pair another phone' : qr.phase === 'failed' ? 'Try again' : 'New code';
      again.disabled = qr.phase === 'pairing';
    };
    return [
      h('div', { class: 'way-text' }, intro('Pair with a QR code', 'No cable needed. Android 11 or later, on the same Wi-Fi as this PC.'),
        h('ol', { class: 'steps' },
          h('li', {}, 'On the phone, open ', h('b', {}, 'Developer options'), '. If you cannot find them, tap ', h('b', {}, 'Build number'), ' seven times in ', h('b', {}, 'Settings › About phone'), ' first.'),
          h('li', {}, 'Turn on ', h('b', {}, 'Wireless debugging'), ', then tap its name to open it.'),
          h('li', {}, 'Tap ', h('b', {}, 'Pair device with QR code'), ' and point the camera at this code. Lunyx pairs and connects by itself.'))),
      h('div', { class: 'qr-side' }, frame, status, more, again)];
  }

  function codePanel() {
    const host = h('input', { type: 'text', placeholder: '192.168.1.20:37099', spellcheck: false });
    const code = h('input', { type: 'text', class: 'pin', placeholder: '000000', maxLength: 6, inputMode: 'numeric', autocomplete: 'off', spellcheck: false });
    const found = h('div', { class: 'seen' });
    const btn = h('button', { class: 'btn primary', onclick: () => pair() }, 'Pair');
    let typed = false, shown = null;
    async function pair() {
      if (btn.disabled) return;
      btn.disabled = true; btn.replaceChildren(h('span', { class: 'spin' }), 'Pairing…');
      const r = await act('phone.pair', { host: host.value, code: code.value });
      btn.disabled = false; btn.replaceChildren('Pair');
      if (r) { paired(r.serial); code.value = ''; }
    }
    host.addEventListener('input', () => { typed = true; });
    code.addEventListener('input', () => {
      code.value = code.value.replace(/\D/g, '').slice(0, 6);
      if (code.value.length === 6 && host.value.trim()) pair();
    });
    for (const f of [host, code]) f.addEventListener('keydown', (e) => { if (e.key === 'Enter') pair(); });
    live = () => {
      const pairing = seen.filter((s) => s.type.startsWith('_adb-tls-pairing') && s.name.toLowerCase() !== qr?.name);
      if (pairing.length === 1 && !typed) host.value = pairing[0].host;
      const key = pairing.map((s) => s.host).join(' ');
      if (key === shown) return;
      shown = key;
      found.replaceChildren(pairing.length
        ? [h('span', { class: 'dim' }, 'Seen on the network:'), pairing.map((s) => h('button', { class: 'chip wifi', onclick: () => { host.value = s.host; typed = true; code.focus(); } }, h('i'), s.host))]
        : h('span', { class: 'dim' }, 'The address fills itself in once Lunyx sees the phone showing its code.'));
    };
    return [
      h('div', { class: 'way-text' }, intro('Pair with a six-digit code', 'For when the camera is not handy. Android 11 or later, on the same Wi-Fi as this PC.'),
        h('ol', { class: 'steps' },
          h('li', {}, 'In ', h('b', {}, 'Developer options'), ', turn on ', h('b', {}, 'Wireless debugging'), ' and tap its name to open it.'),
          h('li', {}, 'Tap ', h('b', {}, 'Pair device with pairing code'), '.'),
          h('li', {}, 'Type the ', h('b', {}, 'Wi-Fi pairing code'), ' it shows. Lunyx pairs as soon as the six digits are in.'))),
      h('div', { class: 'form-side' },
        h('label', { class: 'field' }, h('span', {}, 'IP address & port'), host),
        found,
        h('label', { class: 'field' }, h('span', {}, 'Wi-Fi pairing code'), code),
        btn)];
  }

  function usbPanel() {
    return [
      h('div', { class: 'way-text' }, intro('Plug in a USB cable', 'Works with any Android version, and copies files the fastest.'),
        h('ol', { class: 'steps' },
          h('li', {}, 'On the phone, open ', h('b', {}, 'Settings › About phone'), ' and tap ', h('b', {}, 'Build number'), ' seven times. On realme it is under ', h('b', {}, 'About device › Version'), '.'),
          h('li', {}, 'Open ', h('b', {}, 'Developer options'), ' (in Settings › System, or Additional settings) and turn on ', h('b', {}, 'USB debugging'), '.'),
          h('li', {}, 'Plug the phone in and tap ', h('b', {}, 'Allow'), ' when it asks. Tick "Always allow from this computer".'))),
      h('div', { class: 'tips' },
        h('div', { class: 'tip' }, svgIcon(ICON.wifi), h('div', {}, h('b', { class: 'tt' }, 'Then go wireless'),
          'Press ', h('b', {}, 'Switch to Wi-Fi'), ' next to the phone above, then unplug it. Everything keeps working until the phone restarts.')),
        h('div', { class: 'tip' }, svgIcon(ICON.files), h('div', {}, h('b', { class: 'tt' }, 'Both at once'),
          'With the cable and Wi-Fi both connected, Lunyx copies over the cable, the faster of the two.')))];
  }

  function addrPanel() {
    const addr = h('input', { type: 'text', placeholder: '192.168.1.20 or 192.168.1.20:5555', spellcheck: false });
    const btn = h('button', { class: 'btn primary', onclick: () => connectTo() }, 'Connect');
    async function connectTo() {
      if (btn.disabled) return;
      btn.disabled = true;
      await act('phone.connect', { host: addr.value }, 'Connected');
      btn.disabled = false;
    }
    addr.addEventListener('keydown', (e) => { if (e.key === 'Enter') connectTo(); });
    return [
      h('div', { class: 'way-text' }, intro('Connect to an address', 'For a phone that already listens for this PC:'),
        h('ul', { class: 'bullets' },
          h('li', {}, 'one you switched to Wi-Fi before (port 5555),'),
          h('li', {}, 'a paired phone, at the ', h('b', {}, 'IP address & Port'), ' that Wireless debugging shows,'),
          h('li', {}, 'a phone reached through a VPN such as Tailscale, from anywhere.'))),
      h('div', { class: 'form-side' },
        h('label', { class: 'field' }, h('span', {}, 'Address'), addr),
        h('div', { class: 'sub', style: 'margin:0' }, 'Port 5555 when none is given.'),
        btn)];
  }

  root.replaceChildren(h('div', { class: 'connect' },
    h('section', {}, h('div', { class: 'sect' }, h('h2', {}, 'Phones'), count), list),
    h('section', {}, h('div', { class: 'sect' }, h('h2', {}, 'Add a phone')), ways, panel)));
  drawPhones(); drawWays(); drawPanel();
  state.onPhones = () => { drawPhones(); live?.(); };
  every(1500, async () => {
    seen = await api('phone.mdns');
    if (qr?.phase === 'wait') {
      const s = seen.find((x) => x.type.startsWith('_adb-tls-pairing') && x.name.toLowerCase() === qr.name);
      if (s) pairQr(s.host);
    }
    live?.();
  });
}

// ------------------------------------------------------------------ Settings
// Sections of rows: what a setting does on the left, its control on the right. Each change is saved at once,
// and the section says so for a moment.
function settingsPage(root) {
  const s = state.settings;
  const m = () => state.settings.mirror || {};
  const marks = {};
  const flash = (sec) => { const el = marks[sec]; el.classList.remove('on'); void el.offsetWidth; el.classList.add('on'); };
  const save = async (sec, patch) => {
    try { state.settings = await api('app.settings', { patch }); flash(sec); return true; }
    catch (e) { toast(e.message, true); return false; }
  };
  const setM = (k, v) => save('mirror', { mirror: { ...m(), [k]: v } });

  const section = (id, icon, title, sub, ...rows) => h('section', { class: 'card sset s-' + id },
    h('header', {}, icon, h('div', {}, h('h3', {}, title), h('small', {}, sub)),
      marks[id] = h('span', { class: 'saved', 'aria-live': 'polite' }, svgIcon(ICON.check), 'Saved')),
    rows);
  const badge = (name) => h('span', { class: 'sicon' }, svgIcon(ICON[name]));
  const text = (label, sub) => h('div', { class: 'stext' }, h('b', {}, label), sub ? h('small', {}, sub) : null);
  const group = (title) => h('div', { class: 'sgroup' }, title);

  // A switch row. fn answers true once the change is saved; otherwise the switch goes back.
  // when: for a setting that only matters while another one is on.
  const deps = [];
  const refresh = () => deps.forEach(([row, input, when]) => { const off = !when(); row.classList.toggle('off', off); input.disabled = off; });
  const toggle = (label, sub, on, fn, when) => {
    const input = h('input', { type: 'checkbox', role: 'switch', checked: !!on });
    input.addEventListener('change', async () => {
      const want = input.checked;
      input.disabled = true;
      const ok = await fn(want);
      input.disabled = false;
      if (!ok) input.checked = !want;
      refresh();
    });
    const row = h('label', { class: 'srow' }, text(label, sub), h('span', { class: 'switch' }, input, h('i')));
    if (when) deps.push([row, input, when]);
    return row;
  };
  const choice = (label, sub, options, value, fn) => h('div', { class: 'srow choice' }, text(label, sub), seg(options, value, fn));

  // Where things from the phone land, with a way to open the folder (and to choose another for files).
  const recvRow = h('div', { class: 'srow folder' });
  const drawRecv = () => recvRow.replaceChildren(
    h('div', { class: 'stext' }, h('b', {}, 'Files from the phone'), h('small', {}, 'What you copy to this PC from the Files page.'),
      h('div', { class: 'spath', title: state.info.received }, svgIcon(ICON.folder), state.info.received)),
    h('div', { class: 'sbtns' },
      h('button', { class: 'btn sm', onclick: () => act('app.open', { path: state.info.received }) }, 'Open'),
      h('button', { class: 'btn sm', onclick: async () => {
        const p = await api('app.pick', { kind: 'folder', title: 'Where files from the phone go' }).catch(() => []);
        if (p.length) setRecv(p[0]);
      } }, 'Change'),
      state.settings.downloadDir ? h('button', { class: 'btn sm', title: 'Back to Downloads\\Lunyx', onclick: () => setRecv('') }, 'Reset') : null));
  const setRecv = async (dir) => {
    if (!await save('files', { downloadDir: dir })) return;
    try { state.info = await api('app.info'); } catch (e) { toast(e.message, true); }
    drawRecv();
  };
  drawRecv();

  // A folder Lunyx saves into, with buttons to open it (and to choose another, for those that can move).
  const folderRow = (label, sub, path, icon, change, reset) => h('div', { class: 'srow folder' },
    h('div', { class: 'stext' }, h('b', {}, label), sub ? h('small', {}, sub) : null,
      h('div', { class: 'spath', title: path }, svgIcon(ICON[icon]), path)),
    h('div', { class: 'sbtns' },
      h('button', { class: 'btn sm', onclick: () => act('app.open', { path }) }, 'Open'),
      change ? h('button', { class: 'btn sm', onclick: change }, 'Change') : null,
      reset ? h('button', { class: 'btn sm', onclick: reset }, 'Reset') : null));

  // Battery alerts (native Core/Alerts.cs checks once a minute, window open or not).
  const al = () => state.settings.alerts || {};
  const setA = (k, v) => save('alerts', { alerts: { ...al(), [k]: v } });

  // Camera backup: the switch, what it includes, where it goes, and what the phone has that is new.
  const bk = () => state.settings.backup || {};
  const setB = (k, v) => save('backup', { backup: { ...bk(), [k]: v } });
  const bkDir = h('div');
  const drawBkDir = () => bkDir.replaceChildren(folderRow('Saved in', 'A folder for each phone inside it.', state.info.backup, 'folder',
    async () => { const d = await api('app.pick', { kind: 'folder', title: 'Where camera backups go' }).catch(() => []); if (d.length) setBkDir(d[0]); },
    bk().dir ? () => setBkDir('') : null));
  const setBkDir = async (dir) => {
    if (!await setB('dir', dir)) return;
    try { state.info = await api('app.info'); } catch (e) { toast(e.message, true); }
    drawBkDir(); drawBk();
  };
  drawBkDir();
  const bkRow = h('div', { class: 'srow bk' });
  let bkSeq = 0;
  async function drawBk() {
    const seq = ++bkSeq;
    const ph = cur();
    if (!ph?.ready) { bkRow.replaceChildren(text('On the phone', 'Connect the phone to see what is new on it.')); return; }
    bkRow.replaceChildren(text('On the phone', h('span', {}, h('span', { class: 'spin' }), 'Looking at its Camera folder…')));
    let st;
    try { st = await api('backup.status', { phone: ph.id }); }
    catch (e) { if (seq === bkSeq) bkRow.replaceChildren(text('On the phone', h('span', { class: 'err' }, e.message))); return; }
    if (seq !== bkSeq) return;
    const what = st.count === 0 ? `Everything is backed up${st.done ? ` (${st.done.toLocaleString()} photos and videos)` : ''}.`
      : `${st.count.toLocaleString()} new, ${fmtBytes(st.bytes)}${st.done ? ` · ${st.done.toLocaleString()} backed up before` : ''}.`;
    bkRow.replaceChildren(text(ph.name, st.running ? 'Backing up now…' : what),
      h('div', { class: 'sbtns' },
        st.count ? h('button', { class: 'btn sm', title: 'Count these as backed up: only photos taken from now on are copied', onclick: async () => {
          if (!await ask({ title: `Skip the ${st.count.toLocaleString()} new photos and videos?`, text: 'They stay on the phone but are counted as backed up, so only ones taken from now on are copied.', ok: 'Skip them' })) return;
          if (await act('backup.skip', { phone: ph.id }, 'Skipped')) drawBk();
        } }, 'Skip these') : null,
        st.count && !st.running ? h('button', { class: 'btn sm primary', onclick: async () => { if (await act('backup.run', { phone: ph.id }, 'Backing up the camera')) setTimeout(drawBk, 800); } }, 'Back up now') : null));
  }
  // Turning automatic backup on with photos already waiting: copy them all now, or only new ones from now on.
  async function backupOn() {
    const ph = cur();
    if (!ph?.ready) return true;
    let st;
    try { st = await api('backup.status', { phone: ph.id }); } catch { return true; }
    if (!st.count) return true;
    const r = await ask({ title: `Copy the ${st.count.toLocaleString()} photos and videos already on ${ph.name}?`,
      text: `That is ${fmtBytes(st.bytes)}. Or count them as done, and copy only ones taken from now on.`, ok: 'Copy them all', alt: 'Only new ones', cancel: 'Cancel' });
    if (!r) return false;
    if (r === 'alt' && !await act('backup.skip', { phone: ph.id })) return false;
    return true;
  }

  // Updates: the newest release on GitHub (native Core/Updates.cs). Install downloads it, puts it in place of
  // this exe and restarts; the backend's "update" notices redraw this as it goes.
  const updRow = h('div', { class: 'srow upd' });
  const updNotes = h('div', { class: 'unotes', hidden: true });
  let updKey = null, updBar = null, updGot = null;
  const ago = (ms) => {
    const sec = (Date.now() - ms) / 1000;
    if (sec < 60) return 'just now';
    if (sec < 3600) return `${Math.floor(sec / 60)} min ago`;
    return new Date(ms).toDateString() === new Date().toDateString() ? 'at ' + fmtDate(ms / 1000) : 'on ' + fmtDate(ms / 1000);
  };
  const progress = (u) => {
    const total = u.latest?.size || 0;
    updBar.style.width = total ? `${Math.min(100, (u.got / total) * 100).toFixed(1)}%` : '0';
    updGot.textContent = total ? `${fmtBytes(u.got)} of ${fmtBytes(total)}` : fmtBytes(u.got);
  };
  function drawUpd() {
    const u = state.update;
    if (!u) { updRow.replaceChildren(text('Lunyx ' + state.info.version)); return; }
    const L = u.latest;
    // Redrawn only when something other than the download's progress changed, so buttons stay put.
    const key = [u.phase, u.available, u.none, u.error, u.checkedAt, L?.version, L?.file].join('|');
    if (key === updKey) { if (u.phase === 'downloading') progress(u); return; }
    updKey = key;
    const btn = (label, fn, cls = '') => h('button', { class: 'btn sm ' + cls, onclick: fn }, label);
    const err = u.error ? h('small', { class: 'err' }, u.error) : null;
    let left, right = [];
    if (u.phase === 'checking') left = text('Looking for a new version…', h('span', {}, h('span', { class: 'spin' }), 'Asking GitHub'));
    else if (u.phase === 'downloading') {
      updBar = h('i'); updGot = h('span');
      left = h('div', { class: 'stext' }, h('b', {}, `Downloading Lunyx ${L.version}`), h('small', {}, updGot), h('div', { class: 'bar' }, updBar));
      right = [btn('Cancel', () => act('update.cancel'))];
      progress(u);
    } else if (u.phase === 'installing') left = text(`Installing Lunyx ${L.version}`, h('span', {}, h('span', { class: 'spin' }), 'Lunyx closes and opens again in a moment.'));
    else if (u.available) {
      const facts = [`You have ${u.current}.`, L.date ? `Released ${fmtDate(L.date / 1000)}.` : '', L.file && L.size ? `${fmtBytes(L.size)} to download.` : ''];
      left = h('div', { class: 'stext' }, h('b', {}, `Lunyx ${L.version} is available`), h('small', {}, facts.filter(Boolean).join(' ')),
        L.file ? null : h('small', { class: 'err' }, 'Its Lunyx.exe is not on GitHub yet. Try again in a few minutes.'), err);
      right = [btn('On GitHub', () => act('update.page')), L.file ? btn('Install and restart', install, 'primary') : btn('Check again', () => act('update.check'))];
    } else {
      const title = !L || L.version === u.current ? `Lunyx ${u.current}` + (L ? ' is up to date' : '') : `Lunyx ${u.current}`;
      const sub = [u.none ? 'No release on GitHub yet.' : L && L.version !== u.current ? `The newest release on GitHub is ${L.version}.` : '',
        u.checkedAt ? `Checked ${ago(u.checkedAt)}.` : 'Not checked yet.'];
      left = h('div', { class: 'stext' }, h('b', {}, title), h('small', {}, sub.filter(Boolean).join(' ')), err);
      right = [btn('Check now', () => act('update.check'))];
    }
    updRow.replaceChildren(left, h('div', { class: 'sbtns' }, right));
    const notes = u.available && u.phase !== 'installing' && L.notes ? plainNotes(L.notes) : '';
    updNotes.textContent = notes;
    updNotes.hidden = !notes;
  }
  // Asks first, saying what a restart would stop, then starts the download.
  async function install() {
    let u;
    try { u = await api('update.state'); } catch (e) { toast(e.message, true); return; }
    state.update = u;
    if (!u.available) { drawUpd(); return; }
    const stops = [];
    if (u.busy.mirrors) stops.push(u.busy.mirrors === 1 ? 'the mirror' : `${u.busy.mirrors} mirrors`);
    if (u.busy.transfers) stops.push(u.busy.transfers === 1 ? 'a copy in progress' : `${u.busy.transfers} copies in progress`);
    if (!await ask({ title: `Install Lunyx ${u.latest.version}?`,
      text: `Lunyx downloads it from GitHub${u.latest.size ? ` (${fmtBytes(u.latest.size)})` : ''}, then closes and opens again.${stops.length ? ` That stops ${stops.join(' and ')}.` : ''}`,
      ok: 'Install and restart' })) return;
    try { state.update = await api('update.install'); drawUpd(); } catch (e) { toast(e.message, true); }
  }

  const p = cur();
  const appSec = section('app', badge('settings'), 'Lunyx', 'Starting, and staying in the tray',
      toggle('Start with Windows', 'Lunyx opens when you sign in.', state.info.autostart, async (on) => {
        try { state.info.autostart = await api('app.autostart', { on }); flash('app'); return state.info.autostart === on; }
        catch (e) { toast(e.message, true); return false; }
      }),
      toggle('Start hidden in the tray', 'When it starts with Windows, the window stays closed until you open it from the tray icon.',
        s.startMinimized, (on) => save('app', { startMinimized: on }), () => state.info.autostart),
      toggle('Keep running when the window is closed', 'Lunyx stays in the tray and copies carry on. Quit from the tray icon.',
        s.closeToTray, (on) => save('app', { closeToTray: on })),
      toggle('"Send to › Lunyx" in File Explorer', 'Right-click files, then Send to › Lunyx: an app (APK) is installed on the phone, anything else goes to its Download folder.',
        s.sendTo !== false, (on) => save('app', { sendTo: on })));

  const mirrorSec = section('mirror', badge('mirror'), 'Mirror', 'How the phone\'s screen comes to this PC. Changes apply the next time it starts.',
      group('Picture'),
      choice('Resolution', 'The longest side, in pixels. Smaller is lighter on Wi-Fi.',
        [[0, 'Full'], [1920, '1920'], [1600, '1600'], [1280, '1280'], [1024, '1024'], [800, '800']], m().maxSize || 0, (v) => setM('maxSize', v)),
      choice('Quality', 'Megabits a second. Higher is sharper but needs a faster link.',
        [[4, '4'], [8, '8'], [12, '12'], [16, '16'], [24, '24'], [32, '32']], m().bitRate || 12, (v) => setM('bitRate', v)),
      choice('Frame rate', 'Frames a second, at most. A still screen sends fewer.',
        [[30, '30'], [60, '60'], [90, '90'], [120, '120']], m().maxFps || 60, (v) => setM('maxFps', v)),
      group('While mirroring'),
      toggle('Play the phone\'s sound on this PC', 'Android 11 and later. The phone itself goes quiet meanwhile.', m().audio !== false, (on) => setM('audio', on)),
      toggle('Copy the phone\'s clipboard to this PC', 'Text copied on the phone can be pasted here. Ctrl+V in the mirror pastes this PC\'s text on the phone.',
        s.clipboardSync, (on) => save('mirror', { clipboardSync: on })),
      toggle('Turn the phone\'s screen off', 'It keeps working and streaming; only its own display goes dark.', m().screenOff, (on) => setM('screenOff', on)),
      toggle('Keep the phone awake while plugged in', null, m().stayAwake !== false, (on) => setM('stayAwake', on)),
      toggle('Show touches on the phone', 'A dot on the phone\'s screen wherever you click.', m().showTouches, (on) => setM('showTouches', on)));

  const filesSec = section('files', badge('files'), 'Saved on this PC', 'Where files, screenshots and recordings from the phone go',
      recvRow,
      folderRow('Screenshots', 'Each one is also copied to the clipboard.', state.info.shots, 'camera'),
      folderRow('Screen recordings', 'MP4 files with the phone\'s sound, from Record on the Mirror page.', state.info.recordings, 'mirror'));

  const alertsSec = section('alerts', badge('battery'), 'Battery alerts', 'A Windows notification, with this window closed too. Checked once a minute while the phone is connected.',
      toggle('When it has charged up', 'Time to unplug it. Stopping short of full is kinder to the battery.', al().fullOn !== false, (on) => setA('fullOn', on)),
      choice('Charged to', null, [[80, '80%'], [85, '85%'], [90, '90%'], [95, '95%'], [100, '100%']], al().full || 80, (v) => setA('full', v)),
      toggle('When the battery is low', 'Time to plug it in.', al().lowOn !== false, (on) => setA('lowOn', on)),
      choice('Low at', null, [[10, '10%'], [15, '15%'], [20, '20%'], [25, '25%'], [30, '30%']], al().low || 20, (v) => setA('low', v)));

  const backupSec = section('backup', badge('gallery'), 'Camera backup', 'New photos and videos from the phone\'s Camera folder, copied to this PC',
      toggle('Back up when the phone connects', 'Ones copied before are skipped, even if you delete them here later. A notification says how many came.',
        bk().on, async (on) => { if (on && !await backupOn()) return false; return setB('on', on); }),
      toggle('Include videos', null, bk().videos !== false, (on) => setB('videos', on)),
      toggle('Over Wi-Fi too', 'Off: only while the cable is plugged in, which is faster for videos.', bk().wifi !== false, (on) => setB('wifi', on)),
      bkDir, bkRow);

  const updateSec = section('update', badge('update'), 'Updates', 'New versions of Lunyx, from its releases on GitHub',
      updRow, updNotes,
      toggle('Check for new versions automatically', `Once a day, at github.com/${state.info.update?.repo || 'umang988/lunyx'}. A notification says when one is out; nothing is installed until you press Install.`,
        s.updateCheck !== false, async (on) => {
          const ok = await save('update', { updateCheck: on });
          if (ok && on && !state.update?.checkedAt) api('update.check').catch(() => {});
          return ok;
        }));

  const aboutSec = section('about', h('span', { class: 'logo' }), 'Lunyx ' + state.info.version, 'Controls your Android phone from this PC. Nothing is installed on the phone.',
      h('div', { class: 'srow info' }, text('Phone in use'), h('span', { class: 'sval' }, p ? `${p.name}${p.android ? ' · Android ' + p.android : ''}` : 'None')),
      h('div', { class: 'srow info' }, text('adb'), h('span', { class: 'sval' }, state.info.adb ? `server protocol ${parseInt(state.info.adb, 16)}` : 'not running')),
      h('div', { class: 'srow info' }, text('Mirroring'), h('span', { class: 'sval' }, 'scrcpy server 5.0.1 · Apache License 2.0')));

  root.replaceChildren(h('div', { class: 'settings' },
    h('div', { class: 'scol' }, appSec, filesSec, backupSec, aboutSec),
    h('div', { class: 'scol' }, mirrorSec, alertsSec, updateSec)));
  refresh();
  drawBk();
  drawUpd();
  // Fresh from the app; asked of GitHub once a run when this page opens, if automatic checks are on.
  api('update.state').then((u) => {
    state.update = u; markUpdate(); drawUpd();
    if (u.auto && !u.checkedAt && u.phase === 'idle') api('update.check').catch(() => {});
  }).catch(() => {});
  state.onPhones = () => drawBk();
  state.onTransfer = (t) => { if (t.kind === 'backup') drawBk(); };
  state.onUpdate = drawUpd;
  cleanup = () => { state.onTransfer = null; state.onUpdate = null; };
}

// A release's notes (Markdown) as plain text: headings, bold and list marks dropped.
const plainNotes = (md) => md.replace(/\r/g, '').replace(/<!--[\s\S]*?-->/g, '').replace(/^#{1,6}\s*/gm, '')
  .replace(/\*\*(.+?)\*\*/g, '$1').replace(/^\s*[-*+]\s+/gm, '• ').replace(/\n{3,}/g, '\n\n').trim();
// A dot on Settings while a new version waits to be installed.
const markUpdate = () => document.querySelector('#nav button[data-id="settings"]')?.classList.toggle('dot', !!state.update?.available);

// ------------------------------------------------------------------ navigation
const ICON = {
  home: '<rect x="6" y="2.5" width="12" height="19" rx="2.5"/><path d="M11 18.5h2"/>',
  mirror: '<rect x="2.5" y="4" width="13" height="9" rx="1.5"/><rect x="14" y="8" width="7.5" height="12" rx="1.5"/><path d="M6 17h5"/>',
  files: '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>',
  apps: '<rect x="4" y="4" width="6" height="6" rx="1.5"/><rect x="14" y="4" width="6" height="6" rx="1.5"/><rect x="4" y="14" width="6" height="6" rx="1.5"/><rect x="14" y="14" width="6" height="6" rx="1.5"/>',
  connect: '<path d="M5 12.5a10 10 0 0 1 14 0M8 15.5a5.5 5.5 0 0 1 8 0"/><circle cx="12" cy="19" r="1"/><path d="M2 9a14.5 14.5 0 0 1 20 0"/>',
  settings: '<circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.8l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-1.8-.3 1.7 1.7 0 0 0-1 1.5V21a2 2 0 1 1-4 0v-.1a1.7 1.7 0 0 0-1.1-1.5 1.7 1.7 0 0 0-1.8.3l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1a1.7 1.7 0 0 0 .3-1.8 1.7 1.7 0 0 0-1.5-1H3a2 2 0 1 1 0-4h.1a1.7 1.7 0 0 0 1.5-1.1 1.7 1.7 0 0 0-.3-1.8l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1a1.7 1.7 0 0 0 1.8.3H9a1.7 1.7 0 0 0 1-1.5V3a2 2 0 1 1 4 0v.1a1.7 1.7 0 0 0 1 1.5 1.7 1.7 0 0 0 1.8-.3l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1a1.7 1.7 0 0 0-.3 1.8V9a1.7 1.7 0 0 0 1.5 1H21a2 2 0 1 1 0 4h-.1a1.7 1.7 0 0 0-1.5 1z"/>',
  back: '<path d="M15 18l-6-6 6-6"/>', homeKey: '<circle cx="12" cy="12" r="6.5"/>', recents: '<rect x="6" y="6" width="12" height="12" rx="2"/>',
  volUp: '<path d="M4 9v6h4l5 4V5L8 9z"/><path d="M17 9v6M14 12h6"/>', volDown: '<path d="M4 9v6h4l5 4V5L8 9z"/><path d="M15.5 12h5"/>',
  power: '<path d="M12 3v8"/><path d="M6.4 6.6a8 8 0 1 0 11.2 0"/>',
  bell: '<path d="M6 16V11a6 6 0 1 1 12 0v5l1.5 2h-15z"/><path d="M10 20.5h4"/>', sliders: '<path d="M4 7h10M18 7h2M4 17h4M12 17h8"/><circle cx="16" cy="7" r="2"/><circle cx="10" cy="17" r="2"/>',
  rotate: '<path d="M20 12a8 8 0 1 1-2.3-5.7"/><path d="M20 4v5h-5"/>', camera: '<path d="M4 8h3l2-2.5h6L17 8h3v11H4z"/><circle cx="12" cy="13" r="3.5"/>',
  moon: '<path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z"/>', full: '<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>',
  sound: '<path d="M4 9v6h4l5 4V5L8 9z"/><path d="M16.5 8.5a5 5 0 0 1 0 7M19 6a8.5 8.5 0 0 1 0 12"/>',
  up: '<path d="M12 19V5M6 11l6-6 6 6"/>', down: '<path d="M12 5v14M6 13l6 6 6-6"/>', folderUp: '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/><path d="M12 16v-5M9.5 13.5 12 11l2.5 2.5"/>',
  plus: '<path d="M12 5v14M5 12h14"/>', open: '<path d="M14 4h6v6M20 4l-9 9"/><path d="M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5"/>',
  edit: '<path d="M4 20h4L19 9l-4-4L4 16z"/>', trash: '<path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"/>',
  upFolder: '<path d="M12 19V7M7 12l5-5 5 5"/>', refresh: '<path d="M20 12a8 8 0 1 1-2.3-5.7"/><path d="M20 4v5h-5"/>',
  folder: '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>',
  wifi: '<path d="M5 12.5a10 10 0 0 1 14 0M8 15.5a5.5 5.5 0 0 1 8 0"/><circle cx="12" cy="19" r="1"/>',
  qr: '<rect x="4" y="4" width="6" height="6" rx="1"/><rect x="14" y="4" width="6" height="6" rx="1"/><rect x="4" y="14" width="6" height="6" rx="1"/><path d="M14 14h2v2h-2zM18 18h2v2h-2zM18 14h2M14 18v2"/>',
  pin: '<rect x="2.5" y="6.5" width="19" height="11" rx="2.5"/><path d="M7 12h.01M10.5 12h.01M14 12h.01M17.5 12h.01" stroke-width="2.6"/>',
  usb: '<path d="M9 2.5v4M15 2.5v4"/><path d="M6.5 6.5h11v4a5.5 5.5 0 0 1-11 0z"/><path d="M12 16v5.5"/>',
  globe: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18"/><path d="M12 3a14 14 0 0 1 0 18a14 14 0 0 1 0-18z"/>',
  check: '<path d="M5 12.5l4.5 4.5L19 7.5"/>',
  cross: '<path d="M6.5 6.5l11 11M17.5 6.5l-11 11"/>',
  gallery: '<rect x="3" y="4.5" width="18" height="15" rx="2.5"/><circle cx="8.5" cy="9.5" r="1.7"/><path d="M21 15l-5-5-9.5 9.5"/>',
  play: '<path d="M7 4.5v15l12.5-7.5z"/>', fwd: '<path d="M9 18l6-6-6-6"/>',
  info: '<circle cx="12" cy="12" r="9"/><path d="M12 11v6M12 7.5v.01"/>',
  tilesS: '<path d="M4 4h4v4H4zM10 4h4v4h-4zM16 4h4v4h-4zM4 10h4v4H4zM10 10h4v4h-4zM16 10h4v4h-4zM4 16h4v4H4zM10 16h4v4h-4zM16 16h4v4h-4z"/>',
  tilesM: '<rect x="4" y="4" width="7" height="7" rx="1"/><rect x="13" y="4" width="7" height="7" rx="1"/><rect x="4" y="13" width="7" height="7" rx="1"/><rect x="13" y="13" width="7" height="7" rx="1"/>',
  tilesL: '<rect x="4" y="4" width="16" height="16" rx="2"/>',
  messages: '<path d="M20 15a2.5 2.5 0 0 1-2.5 2.5H9.5L4.5 21V6.5A2.5 2.5 0 0 1 7 4h10.5A2.5 2.5 0 0 1 20 6.5z"/><path d="M8.5 9h7M8.5 12.5h4.5"/>',
  calls: '<path d="M5.5 3.5h3l1.8 4.6-2.3 1.4a11.5 11.5 0 0 0 6.5 6.5l1.4-2.3 4.6 1.8v3a2 2 0 0 1-2.2 2A17 17 0 0 1 3.5 5.7a2 2 0 0 1 2-2.2z"/>',
  copy: '<rect x="8.5" y="8.5" width="11.5" height="11.5" rx="2"/><path d="M15.5 8.5V6a2 2 0 0 0-2-2H6a2 2 0 0 0-2 2v7.5a2 2 0 0 0 2 2h2.5"/>',
  send: '<path d="M4 11.5 20 4l-7.5 16-2-6.5z"/><path d="M10.5 13.5 20 4"/>',
  call_in: '<path d="M18 6 7 17M7 9v8h8"/>', call_out: '<path d="M7 17 18 6M10 6h8v8"/>',
  call_missed: '<path d="M4 7.5l7.5 7.5L20 6.5"/><path d="M4 12.5V7.5h5"/>',
  call_declined: '<circle cx="12" cy="12" r="8"/><path d="M6.4 6.4l11.2 11.2"/>', call_blocked: '<circle cx="12" cy="12" r="8"/><path d="M6.4 6.4l11.2 11.2"/>',
  call_vm: '<circle cx="7" cy="12" r="3.5"/><circle cx="17" cy="12" r="3.5"/><path d="M7 15.5h10"/>',
  sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2.5v2M12 19.5v2M2.5 12h2M19.5 12h2M5.3 5.3l1.4 1.4M17.3 17.3l1.4 1.4M5.3 18.7l1.4-1.4M17.3 6.7l1.4-1.4"/>',
  bt: '<path d="M7 7.5l10 9-5 4.5V3l5 4.5-10 9"/>',
  dnd: '<circle cx="12" cy="12" r="8.5"/><path d="M8 12h8"/>',
  prev: '<path d="M6 5v14M19 5l-9.5 7L19 19z"/>', next: '<path d="M18 5v14M5 5l9.5 7L5 19z"/>',
  playpause: '<path d="M4 5v14l8-7z"/><path d="M15.5 5v14M20 5v14"/>',
  battery: '<rect x="3" y="7" width="16" height="10" rx="2"/><path d="M21 10.5v3"/><path d="M6.5 10v4M9.5 10v4"/>',
  window: '<rect x="3" y="4.5" width="18" height="15" rx="2.5"/><path d="M3 9h18"/>',
  update: '<path d="M12 4v11M7.5 10.5 12 15l4.5-4.5"/><path d="M4.5 15.5V18a2 2 0 0 0 2 2h11a2 2 0 0 0 2-2v-2.5"/>',
};
const PAGES = {
  home: ['Home', home], mirror: ['Mirror', mirror], gallery: ['Gallery', gallery], messages: ['Messages', messages], calls: ['Calls', calls],
  files: ['Files', files], apps: ['Apps', apps], connect: ['Connect', connect], settings: ['Settings', settingsPage],
};

async function go(id) {
  if (!PAGES[id]) id = 'home';
  navToken++;
  timers.forEach(clearInterval); timers = [];
  if (cleanup) { try { cleanup(); } catch (e) { console.warn(e); } cleanup = null; }
  state.onPhones = null;
  state.page = id;
  const [title, fn] = PAGES[id];
  $('#title').textContent = title;
  $('#headRight').replaceChildren(cur()?.ready ? h('span', {}, cur().name) : null);
  for (const b of document.querySelectorAll('#nav button')) b.classList.toggle('on', b.dataset.id === id);
  const root = $('#page');
  root.className = '';
  root.replaceChildren();
  try { await fn(root); } catch (e) { console.error(e); root.replaceChildren(h('div', { class: 'empty err' }, 'This page could not be shown: ' + e.message)); }
}
window.go = go;

async function init() {
  $('#nav').replaceChildren(...Object.entries(PAGES).map(([id, [t]]) => h('button', { 'data-id': id, onclick: () => go(id) }, svgIcon(ICON[id]), t)));
  try { state.info = await api('app.info'); } catch (e) { $('#page').replaceChildren(h('div', { class: 'empty err' }, e.message)); return; }
  state.settings = state.info.settings || {};
  state.phone = state.settings.phone || null;
  state.update = state.info.update || null;
  markUpdate();
  if (state.info.updated) toast(`Lunyx is now version ${state.info.version}`);
  lh.on('update', (u) => { state.update = u; markUpdate(); state.onUpdate?.(); });
  lh.on('phones', setPhones);
  lh.on('transfers', (list) => {
    const before = new Map(state.transfers.map((t) => [t.id, t.state]));
    state.transfers = list;
    for (const t of list) {
      const was = before.get(t.id);
      if (was && was !== t.state && t.state === 'done' && state.onTransfer) state.onTransfer(t);
      if (was && was !== t.state && t.kind === 'down' && t.state === 'done') toast(`${t.title} copied to this PC`, false, ['Show', () => act('app.reveal', { path: t.result })]);
    }
    renderDock();
  });
  setPhones(await api('phones.list'));
  state.transfers = await api('transfers.list');
  renderDock();
  go('home');
}
init();
