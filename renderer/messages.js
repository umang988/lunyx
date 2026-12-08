'use strict';
/* Messages and Calls: the phone's texts, its call log and its contacts, read through adb from Android's own
   providers (native/Api/MessagesApi.cs). Lunyx only reads them. Replying and calling hand over to the phone's
   own Messages and Phone apps with the number and the text filled in; the phone sends when Send is tapped.
   Uses app.js's helpers (h, api, act, ask, toast, svgIcon, ICON, state…), which load after this file. */

// ---------------------------------------------------------------- shared
const digitsOf = (s) => String(s || '').replace(/\D/g, '');
// What two ways of writing one number share: +91 98765 43210 and 098765-43210 both give 9876543210.
// A sender name such as VM-HDFCBK, or a short code, is its own key.
const numKey = (s) => { s = String(s || '').trim(); const d = digitsOf(s); return /[a-z]/i.test(s) || d.length < 7 ? s.toUpperCase() : d.slice(-10); };
// A business: a sender name (AX-HDFCBK) or a short code (56767). Neither takes replies.
const isBiz = (a) => /[a-z]/i.test(a || '') || digitsOf(a).length <= 6;
// A business that writes over RCS has an address such as <base32>@bot.rcs.google.com, which decodes to
// "jiomart_lo0ym6po_agent__AT__rbm.goog_;_JioMart_;_#D0021B": its name and its brand colour. { name, color } or null.
const rcsCache = new Map();
function rcsBusiness(a) {
  const m = /^([a-z2-7]+)=*@bot\.rcs\.google\.com$/i.exec(a || '');   // with or without base32's = padding
  if (!m) return null;
  if (rcsCache.has(a)) return rcsCache.get(a);
  const abc = 'abcdefghijklmnopqrstuvwxyz234567', bytes = [];
  let bits = 0, val = 0;
  for (const c of m[1].toLowerCase()) {
    val = ((val << 5) | abc.indexOf(c)) & 0xffff; bits += 5;
    if (bits >= 8) { bits -= 8; bytes.push((val >>> bits) & 255); }
  }
  const parts = new TextDecoder().decode(new Uint8Array(bytes)).split('_;_');
  const r = parts[1]?.trim() ? { name: parts[1].trim(), color: /^#[0-9a-f]{6}$/i.test(parts[2] || '') ? parts[2] : null } : null;
  rcsCache.set(a, r);
  return r;
}
// AX-HDFCBK-S → HDFCBK: Indian sender names carry the operator's prefix and a kind suffix.
const prettyAddr = (a) => {
  const rcs = rcsBusiness(a);
  if (rcs) return rcs.name;
  const m = /^[A-Z]{2}-([A-Z0-9]{3,9})(?:-[A-Z])?$/i.exec(a || '');
  return m ? m[1].toUpperCase() : a || 'Unknown';
};

// The contacts, kept for five minutes: { list, byKey } where byKey finds a contact by numKey.
function people(phone, fresh) {
  const c = state.people;
  if (!fresh && c?.phone === phone && Date.now() - c.at < 300000) return c.ready;
  const p = { phone, at: Date.now() };
  p.ready = api('contacts.list', { phone }).then((list) => {
    const byKey = new Map();
    for (const x of list) for (const n of x.phones) if (!byKey.has(numKey(n.number))) byKey.set(numKey(n.number), x);
    return { list, byKey };
  });
  p.ready.catch(() => { if (state.people === p) state.people = null; });
  state.people = p;
  return p.ready;
}

// A round badge with the first letter, in a colour of its own (a business's brand colour when it has one).
function avatar(title, key, biz, color) {
  let x = 0;
  for (const c of String(key)) x = (x * 31 + c.charCodeAt(0)) >>> 0;
  const ch = (String(title).match(/[\p{L}\p{N}]/u) || ['#'])[0].toUpperCase();
  return h('span', { class: 'av' + (biz ? ' biz' : ''), style: `background:${color || `hsl(${x % 360} 42% 30%)`}` }, ch);
}

const dayStart = (d) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
const timeOf = (ms) => new Date(ms).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
// 14:05 today, Mon this week, 8 Dec this year, 8 Dec 2024 before.
function whenShort(ms) {
  const d = new Date(ms), now = new Date(), days = Math.round((dayStart(now) - dayStart(d)) / 864e5);
  if (days === 0) return timeOf(ms);
  if (days > 0 && days < 7) return d.toLocaleDateString([], { weekday: 'short' });
  return d.toLocaleDateString([], { day: 'numeric', month: 'short', year: d.getFullYear() === now.getFullYear() ? undefined : 'numeric' });
}
function dayName(ms) {
  const d = new Date(ms), now = new Date(), days = Math.round((dayStart(now) - dayStart(d)) / 864e5);
  if (days === 0) return 'Today';
  if (days === 1) return 'Yesterday';
  return d.toLocaleDateString([], { weekday: days > 0 && days < 7 ? 'long' : undefined, day: 'numeric', month: 'long', year: d.getFullYear() === now.getFullYear() ? undefined : 'numeric' });
}

function copyText(s, msg = 'Copied') { navigator.clipboard.writeText(s).then(() => toast(msg), () => toast('Could not copy', true)); }

// The one-time code in a text such as "Your OTP is 482913", or null. Of the 4 to 8 digit numbers, amounts
// (Rs 5000) and card or account endings (XX1234, ending 1234) are passed over; one after the keyword and
// right after "is" or ":" is preferred.
function findCode(text) {
  const k = text.search(/\b(otp|one[- ]time|verification|verify|passcode|pass code|security code|login code|code|pin)\b/i);
  if (k < 0) return null;
  let best = null, bestScore = -1;
  for (const m of text.matchAll(/(?<![\d.,/:₹$-])\b(\d{4,8})\b(?![.,/:-]?\d)/g)) {
    const before = text.slice(Math.max(0, m.index - 16), m.index);
    if (/(rs\.?|inr|₹|\$|x+|\*+|ending( with)?|a\/c( no\.?)?|acct?( no\.?)?|card( no\.?)?)\s*$/i.test(before)) continue;
    const score = (m.index > k ? 2 : 0) + (/(\bis|:|-)\s*$/i.test(before) ? 2 : 0) + (m[1].length === 6 ? 1 : 0);
    if (score > bestScore) { best = m[1]; bestScore = score; }
  }
  return best;
}

// text with each place q appears wrapped in <mark>, as nodes (never HTML).
function marked(text, q) {
  if (!q) return text;
  const lc = text.toLowerCase(), out = [];
  let i = 0, j;
  while ((j = lc.indexOf(q, i)) >= 0) { out.push(text.slice(i, j), h('mark', {}, text.slice(j, j + q.length))); i = j + q.length; }
  out.push(text.slice(i));
  return out;
}
// A line of a long text around where q appears, for a list row.
function around(text, q) {
  const flat = text.replace(/\s+/g, ' ');
  const i = flat.toLowerCase().indexOf(q);
  return i > 30 ? '…' + flat.slice(i - 20) : flat;
}

// Rows drawn 150 at a time, the next 150 as the list nears its end: thousands stay light.
// keep: drawn again in place (new data), at the same scroll position and length.
function lazyRows(box, items, row, keep) {
  const top = keep ? box.scrollTop : 0;
  let n = Math.min(items.length, keep ? Math.max(150, box._n || 0) : 150);
  box.replaceChildren(items.slice(0, n).map(row));
  box._n = n;
  box.scrollTop = top;
  box.onscroll = () => {
    if (n >= items.length || box.scrollTop + box.clientHeight < box.scrollHeight - 500) return;
    const end = Math.min(items.length, n + 150);
    box.append(items.slice(n, end).map(row));
    n = box._n = end;
  };
}

async function callNumber(number, who) {
  if (!await ask({ title: `Call ${who || number}?`, text: `The phone calls ${number}. You talk on the phone itself.`, ok: 'Call' })) return;
  if (await act('calls.dial', { phone: curId(), number, now: true })) toast(`Calling ${who || number} on the phone`, false, ['Show', () => go('mirror')]);
}
function messageNumber(number, name) { state.msgTo = { number, name }; go('messages'); }

function showPhoto(src) {
  const ov = h('div', { class: 'm-photo', tabIndex: -1, onclick: () => ov.remove() }, h('img', { src, alt: '' }));
  ov.addEventListener('keydown', (e) => { if (e.key === 'Escape') ov.remove(); });
  document.body.append(ov);
  ov.focus();
}

// A business card (RCS) from its JSON: [{ title, text }], or null when there is nothing to show.
function parseCard(json) {
  let o;
  try { o = JSON.parse(json); } catch { return null; }
  const str = (x) => (typeof x === 'string' ? x.trim() : '');
  const one = (c) => ({ title: str(c?.title), text: str(c?.description) });
  const msg = o?.message || o || {};
  const cards = msg.generalPurposeCard ? [one(msg.generalPurposeCard.content)]
    : msg.generalPurposeCardCarousel ? (msg.generalPurposeCardCarousel.content || []).map(one)
      : typeof msg.text === 'string' ? [{ title: '', text: msg.text.trim() }] : [];
  const shown = cards.filter((c) => c.title || c.text);
  return shown.length ? shown : null;
}

const mkey = (m) => (m.mms ? 'm' : 's') + m.id;
function partLabel(m) {
  const t = (m.parts || []).map((p) => p.type);
  return t.some((x) => x.includes('botmessage')) ? 'Business message' : t.some((x) => x.startsWith('image/')) ? 'Photo'
    : t.some((x) => x.startsWith('video/')) ? 'Video' : t.length ? 'Attachment' : 'Message';
}

// ---------------------------------------------------------------- Messages
function messages(root) {
  root.classList.add('full');
  if (needPhone(root)) return;
  const phone = curId();
  let data = state.msgs?.phone === phone ? state.msgs : null;   // { phone, msgs (newest first), threads: Map, max, at }
  let byKey = new Map(), threads = [];
  let filter = state.msgFilter || 'all', q = '', open = state.msgOpen ?? null, shown = 150, busy = false;
  let composeBox = null, io = null, searchTimer = 0, gone = false;
  let want = state.msgTo; state.msgTo = null;
  const drafts = state.msgDrafts ||= new Map();
  const cards = state.msgCards ||= new Map();   // `${phone}:${part id}` → [cards], or null when there is nothing

  const search = h('input', { type: 'text', placeholder: 'Search messages…', spellcheck: false });
  const list = h('div', { class: 'm-list' });
  const main = h('div', { class: 'm-main' });
  root.replaceChildren(h('div', { class: 'msgs' },
    h('div', { class: 'm-side' },
      h('div', { class: 'toolbar' }, search,
        h('button', { class: 'btn icon', title: 'New message', onclick: () => openThread('new') }, svgIcon(ICON.edit)),
        h('button', { class: 'btn icon', title: 'Read everything from the phone again', onclick: () => load(true) }, svgIcon(ICON.refresh))),
      seg([['all', 'All'], ['people', 'People'], ['biz', 'Businesses'], ['unread', 'Unread']], filter, (v) => { filter = state.msgFilter = v; drawList(); }),
      list),
    main));

  // The conversations, newest first, from the messages and what Android files each conversation under.
  function build() {
    const by = new Map();
    for (const m of data.msgs) { let a = by.get(m.thread); if (!a) by.set(m.thread, a = []); a.push(m); }
    threads = [...by].map(([id, msgs]) => {
      const info = data.threads.get(id);
      const addrs = info?.addrs?.length ? info.addrs : [...new Set(msgs.map((m) => m.from).filter(Boolean))];
      const names = addrs.map((a) => byKey.get(numKey(a))?.name);
      const biz = addrs.length > 0 && addrs.every((a, i) => !names[i] && isBiz(a));
      const title = addrs.map((a, i) => names[i] || prettyAddr(a)).join(', ') || 'Unknown sender';
      const unread = info && !info.read ? Math.max(1, msgs.filter((m) => !m.read && m.box === 1).length) : 0;
      return { id, addrs, names, title, biz, msgs, last: msgs[0], unread, key: numKey(addrs[0] || String(id)), color: addrs.length === 1 ? rcsBusiness(addrs[0])?.color : null };
    }).sort((a, b) => b.last.date - a.last.date);
  }

  function drawList(keep) {
    if (!data) return;
    const fd = digitsOf(q), rows = [];
    for (const t of threads) {
      if ((filter === 'people' && t.biz) || (filter === 'biz' && !t.biz) || (filter === 'unread' && !t.unread)) continue;
      let hit = null;
      if (q) {
        const named = t.title.toLowerCase().includes(q) || t.addrs.some((a) => !rcsBusiness(a) && a.toLowerCase().includes(q)) || (fd.length >= 3 && t.addrs.some((a) => digitsOf(a).includes(fd)));
        hit = t.msgs.find((m) => (m.lc ??= m.text.toLowerCase()).includes(q)) || null;
        if (!named && !hit) continue;
      }
      rows.push({ t, hit });
    }
    if (!rows.length) { list.replaceChildren(h('div', { class: 'empty' }, q ? 'Nothing matches.' : filter === 'unread' ? 'Nothing unread.' : 'No messages here.')); return; }
    lazyRows(list, rows, threadRow, keep);
  }
  const snippet = (m) => (m.box !== 1 ? 'You: ' : '') + (m.text ? m.text.replace(/\s+/g, ' ') : partLabel(m));
  const threadRow = ({ t, hit }) => h('button', {
    class: 'm-row' + (t.id === open ? ' on' : '') + (t.unread ? ' unread' : ''), 'data-id': t.id, onclick: () => openThread(t.id, hit),
  }, avatar(t.title, t.key, t.biz, t.color),
  h('div', { class: 'm-rt' },
    h('div', { class: 'm-r1' }, h('b', {}, t.title), h('time', {}, whenShort((hit || t.last).date))),
    h('div', { class: 'm-r2' }, h('span', {}, hit ? marked(around(hit.text, q), q) : snippet(t.last)),
      t.unread ? h('i', { class: 'm-badge' }, t.unread > 99 ? '99+' : String(t.unread)) : null)));

  function openThread(id, hit) {
    saveDraft();
    open = state.msgOpen = id;
    const t = threads.find((x) => x.id === id);
    shown = Math.max(150, hit && t ? t.msgs.indexOf(hit) + 30 : 0);
    for (const b of list.querySelectorAll('.m-row')) b.classList.toggle('on', b.dataset.id === String(id));
    drawThread(true);
  }
  function saveDraft() {
    if (composeBox && typeof open === 'number') { const v = composeBox.value; if (v.trim()) drafts.set(open, v); else drafts.delete(open); }
    composeBox = null;
  }

  const emptyMain = () => h('div', { class: 'm-empty' }, h('div', {},
    svgIcon(ICON.messages, 'ico m-big'),
    h('b', {}, data ? `${data.msgs.length.toLocaleString()} messages in ${threads.length.toLocaleString()} conversations` : 'Messages'),
    h('p', {}, data ? 'Pick a conversation on the left.' : 'Reading them from the phone…'),
    h('p', { class: 'm-small' }, 'Texts and MMS come from the phone. Chats sent with Google Messages\' chat features (RCS) stay inside that app and do not show here.')));

  // The open conversation: its newest messages, oldest at the top, and a box to reply.
  function drawThread(toBottom) {
    io?.disconnect();
    if (open === 'new') return drawNew('');
    const t = open == null ? null : threads.find((x) => x.id === open);
    if (!t) { saveDraft(); main.replaceChildren(emptyMain()); return; }
    const old = main.querySelector('.m-scroll');
    const fromBottom = old ? old.scrollHeight - old.scrollTop : 0;
    const atBottom = !old || old.scrollHeight - old.scrollTop - old.clientHeight < 80;
    const scroll = h('div', { class: 'm-scroll' });
    const items = [];
    if (t.msgs.length > shown) items.push(h('button', { class: 'btn sm m-more', onclick: () => { shown += 150; drawThread(false); } }, `Show earlier messages (${(t.msgs.length - shown).toLocaleString()} more)`));
    let day = null;
    for (const m of t.msgs.slice(0, shown).reverse()) {
      const d = new Date(m.date).toDateString();
      if (d !== day) { day = d; items.push(h('div', { class: 'm-day' }, dayName(m.date))); }
      items.push(bubble(m, t));
    }
    scroll.append(items);
    const draft = composeBox?.value;
    composeBox = null;
    main.replaceChildren(head(t), scroll, t.biz ? h('div', { class: 'm-note' }, 'This sender does not take replies.') : composer(t, draft));
    if (toBottom || atBottom) scroll.scrollTop = scroll.scrollHeight;
    else scroll.scrollTop = scroll.scrollHeight - fromBottom;
    if (q && toBottom) { const ms = scroll.querySelectorAll('mark'); if (ms.length) ms[ms.length - 1].scrollIntoView({ block: 'center' }); }
    watchCards(scroll);
  }

  const head = (t) => h('div', { class: 'm-head' }, avatar(t.title, t.key, t.biz, t.color),
    h('div', { class: 'm-ht' }, h('b', {}, t.title),
      h('small', {}, [(t.names.some(Boolean) || t.title !== t.addrs.join(', ')) && !t.addrs.some(rcsBusiness) ? t.addrs.join(', ') : t.addrs.some(rcsBusiness) ? 'Business chat (RCS)' : null, `${t.msgs.length.toLocaleString()} message${t.msgs.length === 1 ? '' : 's'}`].filter(Boolean).join(' · '))),
    h('span', { class: 'grow' }),
    !t.biz && t.addrs.length === 1 ? h('button', { class: 'btn sm', onclick: () => callNumber(t.addrs[0], t.names[0]) }, svgIcon(ICON.calls), 'Call') : null,
    t.addrs.length && !t.addrs.some(rcsBusiness) ? h('button', { class: 'btn sm', onclick: () => copyText(t.addrs.join(', '), t.biz ? 'Sender copied' : t.addrs.length > 1 ? 'Numbers copied' : 'Number copied') }, svgIcon(ICON.copy), t.biz ? 'Copy sender' : 'Copy number') : null);

  function bubble(m, t) {
    const out = m.box !== 1;
    const code = !out && m.text ? findCode(m.text) : null;
    const status = m.box === 5 ? h('span', { class: 'err' }, 'Not sent') : m.box === 3 ? 'Draft' : m.box === 4 || m.box === 6 ? 'Sending' : null;
    const from = !out && t.addrs.length > 1 && m.from ? h('div', { class: 'b-from' }, byKey.get(numKey(m.from))?.name || m.from) : null;
    return h('div', { class: 'b ' + (out ? 'out' : 'in') + (m.box === 5 ? ' failed' : '') },
      from,
      (m.parts || []).map(partEl),
      m.text ? h('div', { class: 'b-text' }, marked(m.text, q)) : null,
      code ? h('button', { class: 'b-code', title: 'Copy this code', onclick: () => copyText(code, `Copied ${code}`) }, svgIcon(ICON.copy), code) : null,
      h('div', { class: 'b-meta' }, status, h('time', { title: new Date(m.date).toLocaleString() }, timeOf(m.date)),
        m.text ? h('button', { class: 'b-copy', title: 'Copy the text', onclick: () => copyText(m.text) }, svgIcon(ICON.copy)) : null));
  }

  function partEl(p) {
    if (p.type.startsWith('image/')) {
      const src = `media/part?phone=${encodeURIComponent(phone)}&id=${p.id}`;
      return h('img', { class: 'b-img', loading: 'lazy', src, alt: 'Picture', onclick: () => showPhoto(src),
        onerror: (e) => e.target.replaceWith(h('div', { class: 'b-file' }, svgIcon(ICON.gallery), 'Picture not available')) });
    }
    if (p.type.includes('botmessage')) return cardEl(p);
    const kind = p.type.startsWith('video/') ? 'Video' : p.type.startsWith('audio/') ? 'Voice message' : p.type === 'application/pdf' ? 'PDF' : 'Attachment';
    return h('div', { class: 'b-file' }, svgIcon(ICON.files), `${kind}: open it on the phone`);
  }

  // A business card fills in once it scrolls into view: each is read from the phone on its own (about a second).
  function cardEl(p) {
    const k = `${phone}:${p.id}`;
    const el = h('div', { class: 'b-card' });
    el.fill = () => {
      const c = cards.get(k);
      if (c === undefined) { el.dataset.part = p.id; el.replaceChildren(h('span', { class: 'spin' }), 'Business message'); return; }
      delete el.dataset.part;
      el.replaceChildren(c === null ? h('span', { class: 'dim' }, 'Business message: open it on the phone')
        : c.map((x) => h('div', { class: 'b-c1' }, x.title ? h('b', {}, marked(x.title, q)) : null, x.text ? h('div', { class: 'b-text' }, marked(x.text, q)) : null)));
    };
    el.fill();
    return el;
  }
  const queue = [];
  let running = 0;
  function watchCards(scroll) {
    queue.length = 0;
    io = new IntersectionObserver((es) => {
      for (const e of es) if (e.isIntersecting) { io.unobserve(e.target); queue.push(e.target); }
      pump();
    }, { root: scroll, rootMargin: '300px' });
    for (const el of scroll.querySelectorAll('.b-card[data-part]')) io.observe(el);
  }
  function pump() {
    while (running < 2 && queue.length) {
      const el = queue.pop();   // the newest asked first
      if (!el.isConnected) continue;
      const id = Number(el.dataset.part), k = `${phone}:${id}`;
      if (cards.has(k)) { el.fill(); continue; }
      running++;
      api('msgs.part', { phone, id }).then((j) => cards.set(k, j ? parseCard(j) : null), () => cards.set(k, null))
        .finally(() => { running--; if (el.isConnected) el.fill(); pump(); });
    }
  }

  const sent = () => toast('The text is ready in Messages on the phone. Tap Send there.', false, ['Show', () => go('mirror')]);
  function composer(t, draft) {
    const box = composeBox = h('textarea', { rows: 1, placeholder: `Text ${t.names[0] || t.addrs[0] || ''}`.trim(), value: draft ?? drafts.get(t.id) ?? '' });
    const size = () => { box.style.height = 'auto'; box.style.height = Math.min(160, box.scrollHeight + 2) + 'px'; };
    const btn = h('button', { class: 'btn primary', onclick: () => send() }, svgIcon(ICON.send), 'Send from phone');
    async function send() {
      const body = box.value.trim();
      if (!body || btn.disabled) { box.focus(); return; }
      btn.disabled = true;
      const ok = await act('msgs.compose', { phone, to: t.addrs, body });
      btn.disabled = false;
      if (ok) { box.value = ''; drafts.delete(t.id); size(); sent(); }
    }
    box.addEventListener('input', size);
    box.addEventListener('keydown', (e) => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); send(); } });
    requestAnimationFrame(size);
    return [h('div', { class: 'm-compose' }, box, btn),
      h('div', { class: 'm-hint' }, 'Enter opens Messages on the phone with this text written in. The phone sends it when you tap Send there.')];
  }

  // A text to anyone: a number, a contact's name, or several of either with commas between.
  function drawNew(to0) {
    open = state.msgOpen = 'new';
    for (const b of list.querySelectorAll('.m-row.on')) b.classList.remove('on');
    const to = h('input', { type: 'text', placeholder: 'Name or number', value: to0, spellcheck: false });
    to.setAttribute('list', 'm-people');
    const dl = h('datalist', { id: 'm-people' });
    people(phone).then((p) => dl.replaceChildren(p.list.flatMap((x) => x.phones.map((n) => h('option', { value: `${x.name} (${n.number})` }))))).catch(() => {});
    const body = h('textarea', { rows: 5, placeholder: 'Text message' });
    const btn = h('button', { class: 'btn primary', onclick: () => send() }, svgIcon(ICON.send), 'Send from phone');
    async function send() {
      if (btn.disabled) return;
      let ps = null;
      try { ps = await people(phone); } catch { /* names then cannot be looked up */ }
      const nums = to.value.split(/[,;]/).map((s) => s.trim()).filter(Boolean).map((s) => {
        const inParens = /\(([^()]+)\)\s*$/.exec(s)?.[1];
        if (inParens) return inParens;
        if (/\d/.test(s)) return s;
        const p = ps?.list.find((x) => x.name.toLowerCase() === s.toLowerCase());
        return p?.phones[0]?.number || s;
      });
      if (!nums.length) { to.focus(); return; }
      btn.disabled = true;
      const ok = await act('msgs.compose', { phone, to: nums, body: body.value.trim() });
      btn.disabled = false;
      if (ok) { body.value = ''; sent(); }
    }
    main.replaceChildren(h('div', { class: 'm-head' }, h('span', { class: 'av new' }, svgIcon(ICON.edit)), h('div', { class: 'm-ht' }, h('b', {}, 'New message'))),
      h('div', { class: 'm-new' },
        h('label', { class: 'field' }, h('span', {}, 'To'), to, dl),
        h('label', { class: 'field' }, h('span', {}, 'Message'), body),
        h('div', { class: 'row' }, btn, h('span', { class: 'dim' }, 'Messages opens on the phone with the number and the text filled in. Tap Send there.'))));
    (to0 ? body : to).focus();
  }

  async function load(full) {
    if (busy) return;
    busy = true;
    try {
      if (full || !data) {
        if (!data) list.replaceChildren(loading('Reading messages from the phone…'));
        const r = await api('msgs.list', { phone });
        data = state.msgs = { phone, msgs: r.msgs, threads: new Map(r.threads.map((t) => [t.id, t])), max: r.max, at: Date.now() };
        build(); drawList(!!full);
        if (want) openWanted(); else drawThread(true);
        return;
      }
      const r = await api('msgs.list', { phone, since: data.max });
      const have = new Set(data.msgs.map(mkey));
      const add = r.msgs.filter((m) => !have.has(mkey(m)));
      const unread = (ts) => [...ts.values()].filter((t) => !t.read).map((t) => t.id).join();
      const was = unread(data.threads);
      if (add.length) data.msgs = add.concat(data.msgs).sort((a, b) => b.date - a.date);
      data.threads = new Map(r.threads.map((t) => [t.id, t]));
      data.max = r.max; data.at = Date.now();
      if (!add.length && was === unread(data.threads)) return;
      build(); drawList(true);
      if (add.some((m) => m.thread === open)) drawThread(false);
    } catch (e) {
      if (!data) list.replaceChildren(h('div', { class: 'empty err' }, e.message));
      else if (full) toast(e.message, true);
    } finally { busy = false; }
  }
  // Opened from Calls or Contacts to text someone: their conversation, or a new one to them.
  function openWanted() {
    const w = want;
    want = null;
    const k = numKey(w.number);
    const t = threads.find((x) => x.addrs.length === 1 && numKey(x.addrs[0]) === k);
    if (t) openThread(t.id); else drawNew(w.name ? `${w.name} (${w.number})` : w.number);
  }

  search.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => { q = search.value.trim().toLowerCase(); drawList(); if (typeof open === 'number') drawThread(true); }, 160);
  });
  search.addEventListener('keydown', (e) => { if (e.key === 'Escape' && search.value) { search.value = ''; search.dispatchEvent(new Event('input')); } });

  main.replaceChildren(emptyMain());
  people(phone).then((p) => {
    byKey = p.byKey;
    if (data && !gone) { build(); drawList(true); if (typeof open === 'number') drawThread(false); }
  }).catch((e) => console.warn(e));
  if (data) { build(); drawList(); if (want) openWanted(); else drawThread(true); }
  else load(true);
  // New messages every 20 s while the page is open (every() pauses while the window is hidden).
  every(20000, () => (data && Date.now() - data.at > 15000 ? load(false) : null));
  cleanup = () => { gone = true; saveDraft(); io?.disconnect(); document.querySelector('.m-photo')?.remove(); clearTimeout(searchTimer); };
}

// ---------------------------------------------------------------- Calls: the call log and the contacts
const CALL_TYPES = { 1: ['in', 'Incoming'], 2: ['out', 'Outgoing'], 3: ['missed', 'Missed'], 4: ['vm', 'Voicemail'], 5: ['declined', 'Declined'], 6: ['blocked', 'Blocked'], 7: ['in', 'Answered elsewhere'] };

function calls(root) {
  root.classList.add('full');
  if (needPhone(root)) return;
  const phone = curId();
  let tab = state.callsTab || 'recent', kind = 'all', q = '', timer = 0;
  let log = state.calls?.phone === phone ? state.calls.list : null, plist = null, byKey = new Map(), logErr = null, pErr = null;
  const search = h('input', { type: 'text', spellcheck: false });
  const kinds = seg([['all', 'All'], ['missed', 'Missed'], ['in', 'Incoming'], ['out', 'Outgoing']], kind, (v) => { kind = v; drawLog(); });
  const tabs = seg([['recent', 'Recent'], ['contacts', 'Contacts']], tab, (v) => { tab = state.callsTab = v; q = ''; search.value = ''; draw(); });
  const saveBtn = h('button', { class: 'btn', title: 'Every contact in one .vcf file, which phones, Google Contacts and Outlook can import', onclick: () => exportVcf() }, svgIcon(ICON.down), 'Save all as vCard');
  const refresh = h('button', { class: 'btn icon', title: 'Read again from the phone', onclick: () => (tab === 'recent' ? loadLog() : loadPeople(true)) }, svgIcon(ICON.refresh));
  const count = h('span', { class: 'dim' });
  const bar = h('div', { class: 'toolbar' });
  const box = h('div', { class: 'c-list' });
  root.replaceChildren(h('div', { class: 'calls' }, bar, box));

  function draw() {
    search.placeholder = tab === 'recent' ? 'Search calls…' : 'Search contacts…';
    bar.replaceChildren(tabs, search, tab === 'recent' ? kinds : null, count, h('span', { class: 'grow' }), tab === 'contacts' ? saveBtn : null, refresh);
    if (tab === 'recent') drawLog(); else drawPeople();
  }

  const actions = (number, name) => h('div', { class: 'c-act' },
    h('button', { class: 'btn sm icon', title: 'Call from the phone', onclick: () => callNumber(number, name) }, svgIcon(ICON.calls)),
    h('button', { class: 'btn sm icon', title: 'Text', onclick: () => messageNumber(number, name) }, svgIcon(ICON.messages)),
    h('button', { class: 'btn sm icon', title: 'Copy the number', onclick: () => copyText(number, 'Number copied') }, svgIcon(ICON.copy)));

  function drawLog() {
    if (tab !== 'recent') return;
    if (!log) { count.textContent = ''; box.replaceChildren(logErr ? h('div', { class: 'empty err' }, logErr) : loading('Reading the call log…')); return; }
    const f = q, fd = digitsOf(q), rows = [];
    let day = null, prev = null, n = 0;
    for (const c of log) {
      if ((kind === 'missed' && c.type !== 3) || (kind === 'in' && c.type !== 1 && c.type !== 7) || (kind === 'out' && c.type !== 2)) continue;
      const name = c.name || byKey.get(numKey(c.number))?.name || null;
      if (f && !(name || '').toLowerCase().includes(f) && !c.number.toLowerCase().includes(f) && !(fd.length >= 3 && digitsOf(c.number).includes(fd))) continue;
      n++;
      const d = new Date(c.date).toDateString();
      if (d !== day) { day = d; rows.push({ head: dayName(c.date) }); prev = null; }
      // Calls in a row with the same number, the same way, show as one: "Mum (3)".
      if (prev && numKey(prev.c.number) === numKey(c.number) && prev.c.type === c.type) { prev.n++; continue; }
      rows.push(prev = { c, name, n: 1 });
    }
    count.textContent = `${n.toLocaleString()} call${n === 1 ? '' : 's'}`;
    if (!n) { box.replaceChildren(h('div', { class: 'empty' }, f || kind !== 'all' ? 'No call matches.' : 'No calls.')); return; }
    lazyRows(box, rows, callRow);
  }
  const callRow = (r) => {
    if (r.head) return h('div', { class: 'c-day' }, r.head);
    const { c, name, n } = r, [cls, label] = CALL_TYPES[c.type] || ['in', 'Call'];
    const num = c.number || 'Private number';
    return h('div', { class: 'c-row ' + cls },
      h('span', { class: 'c-ico ' + cls, title: label }, svgIcon(ICON['call_' + cls] || ICON.calls)),
      h('div', { class: 'c-main' }, h('b', {}, name || num, n > 1 ? h('span', { class: 'c-n' }, ` (${n})`) : null),
        h('small', {}, [label, name ? num : null, c.where].filter(Boolean).join(' · '))),
      h('span', { class: 'c-dur' }, c.dur > 0 ? fmtDur(c.dur) : ''),
      h('time', { title: new Date(c.date).toLocaleString() }, timeOf(c.date)),
      c.number ? actions(c.number, name) : h('div', { class: 'c-act' }));
  };

  function drawPeople() {
    if (tab !== 'contacts') return;
    if (!plist) { count.textContent = ''; box.replaceChildren(pErr ? h('div', { class: 'empty err' }, pErr) : loading('Reading contacts…')); return; }
    const f = q, fd = digitsOf(q);
    const hits = plist.filter((p) => !f || p.name.toLowerCase().includes(f) || (p.org || '').toLowerCase().includes(f)
      || p.emails.some((e) => e.address.toLowerCase().includes(f)) || (fd.length >= 3 && p.phones.some((x) => digitsOf(x.number).includes(fd))));
    count.textContent = `${hits.length.toLocaleString()} contact${hits.length === 1 ? '' : 's'}`;
    if (!hits.length) { box.replaceChildren(h('div', { class: 'empty' }, f ? 'No contact matches.' : 'No contacts on the phone.')); return; }
    const rows = [];
    const stars = f ? [] : hits.filter((p) => p.starred);
    if (stars.length) rows.push({ head: 'Favourites' }, ...stars.map((p) => ({ p })));
    let letter = null;
    for (const p of hits) {
      const l = /\p{L}/u.test(p.name[0] || '') ? p.name[0].toLocaleUpperCase() : '#';
      if (l !== letter) { letter = l; rows.push({ head: l }); }
      rows.push({ p });
    }
    lazyRows(box, rows, personRow);
  }
  const personRow = (r) => {
    if (r.head) return h('div', { class: 'c-day' }, r.head);
    const p = r.p;
    return h('div', { class: 'p-row' },
      avatar(p.name, p.phones[0] ? numKey(p.phones[0].number) : p.name, false),
      h('div', { class: 'p-main' }, h('b', {}, p.name),
        [p.org, ...p.emails.map((e) => e.address)].filter(Boolean).length ? h('small', {}, [p.org, ...p.emails.map((e) => e.address)].filter(Boolean).join(' · ')) : null),
      h('div', { class: 'p-nums' }, p.phones.map((x) => h('div', { class: 'p-num' },
        h('span', { class: 'p-lab' }, x.label), h('span', { class: 'p-n' }, x.number), actions(x.number, p.name)))));
  };

  async function exportVcf() {
    saveBtn.disabled = true;
    const r = await act('contacts.export', { phone });
    saveBtn.disabled = false;
    if (r) toast(`Saved ${r.count.toLocaleString()} contacts as a vCard`, false, ['Show', () => act('app.reveal', { path: r.path })]);
  }

  async function loadLog() {
    logErr = null;
    if (!log) drawLog();
    try { log = await api('calls.list', { phone }); state.calls = { phone, list: log }; }
    catch (e) { if (!log) logErr = e.message; else toast(e.message, true); }
    drawLog();
  }
  function loadPeople(fresh) {
    pErr = null;
    if (fresh) { plist = null; drawPeople(); }
    people(phone, fresh).then((p) => { plist = p.list; byKey = p.byKey; drawPeople(); drawLog(); },
      (e) => { pErr = e.message; drawPeople(); });
  }

  search.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { q = search.value.trim().toLowerCase(); if (tab === 'recent') drawLog(); else drawPeople(); }, 140); });
  search.addEventListener('keydown', (e) => { if (e.key === 'Escape' && search.value) { search.value = ''; search.dispatchEvent(new Event('input')); } });
  draw();
  loadPeople(false);
  loadLog();
  cleanup = () => clearTimeout(timer);
}
