'use strict';
/* One of the phone's apps in its own window on the PC (native/AppWindow.cs). The phone runs the app on a
   virtual screen of its own (scrcpy's new_display), which this page streams and controls like the Mirror page
   does (mirror.js): the mouse and keyboard work on it, files dropped on it go to the phone, and the bar under
   it has the phone's keys. The phone's own screen stays free, or off. */

const params = new URLSearchParams(location.search);
const phone = params.get('phone'), app = params.get('app'), appName = params.get('name') || app;
const state = { info: null, settings: {} };   // what mirror.js reads: the stream port and key, the settings
const ICON = {
  back: '<path d="M15 18l-6-6 6-6"/>', home: '<circle cx="12" cy="12" r="6.5"/>', recents: '<rect x="6" y="6" width="12" height="12" rx="2"/>',
  moon: '<path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z"/>',
};

async function main() {
  state.info = await api('app.info');
  state.settings = state.info.settings || {};
  const stage = $('#stage');
  const msg = h('div', { class: 'mirror-msg' });
  const view = new MirrorView(stage, onState, { bare: true });
  stage.append(view.frame, msg);
  view.frame.style.visibility = 'hidden';
  dropZone(stage, 'Drop to send to the phone', (fl) => sendToPhone(phone, fl));

  let screenOff = false;
  const key = (icon, title, fn) => h('button', { class: 'nb', title, onclick: () => { fn(); view.canvas.focus(); } }, svgIcon(icon));
  const off = key(ICON.moon, 'The phone\'s own screen off: this window keeps working', async () => {
    screenOff = !screenOff;
    off.classList.toggle('on', screenOff);
    try { await view.power(!screenOff); } catch (e) { toast(e.message, true); }
  });
  $('#bar').replaceChildren(
    h('span'),
    h('div', { class: 'keys' },
      key(ICON.back, 'Back (or right-click)', () => view.backKey()),
      key(ICON.home, 'Home (or middle-click)', () => view.keycode(3)),
      key(ICON.recents, 'Recent apps', () => view.keycode(187))),
    h('div', { class: 'end' }, off));

  const fit = () => { if (view.vw && view.vh) api('window.fit', { w: view.vw, h: view.vh }).catch(() => {}); };
  function onState(s) {
    if (s.state === 'starting') {
      msg.replaceChildren(h('div', {}, h('span', { class: 'spin' }), `Opening ${appName}…`));
      msg.style.display = '';
    } else if (s.state === 'size') fit();
    else if (s.state === 'live') {
      msg.style.display = 'none';
      view.frame.style.visibility = '';
      view.canvas.focus();
      fit();
    } else if (s.state === 'ended') {
      view.frame.style.visibility = 'hidden';
      msg.style.display = '';
      msg.replaceChildren(h('div', {}, h('b', {}, s.failed ? `${appName} did not open` : `${appName} stopped`), h('p', {}, s.reason || ''),
        h('button', { class: 'btn primary', onclick: () => view.start(phone, { app, screenOff }) }, 'Open it again')));
    }
  }
  view.start(phone, { app, screenOff: false });
}

main().catch((e) => document.body.append(h('div', { class: 'empty err' }, e.message)));
