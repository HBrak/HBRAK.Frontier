// The page only shows the state the app sends (spec 25) and posts button presses.
// Text from the game is data: always textContent, never HTML.
'use strict';
const $ = id => document.getElementById(id);
const demo = location.hash === '#demo';
let state = null, items = [], typed = 0;

const num = n => n == null ? '?' : n.toLocaleString('en-GB', { maximumFractionDigits: n < 10 ? 1 : 0 });
const time = iso => new Date(iso).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
const show = (id, on) => { $(id).hidden = !on; };
const text = (id, t) => { if ($(id).textContent !== t) $(id).textContent = t; };
function el(tag, cls, t) { const e = document.createElement(tag); if (cls) e.className = cls; if (t != null) e.textContent = t; return e; }
function amount(x) {
  if (x.done == null && x.total == null) return '';
  const unit = x.unit ? ' ' + x.unit : '';
  return x.total == null ? num(x.done) + unit : `${num(x.done ?? 0)} of ${num(x.total)}${unit}`;
}

// Rebuild a list only when it changed, so focus and text selection survive the updates.
const seen = {};
function list(id, data, make) {
  const key = JSON.stringify(data);
  if (seen[id] === key) return;
  seen[id] = key;
  const focus = document.activeElement?.dataset?.key;
  $(id).replaceChildren(...data.map(make));
  if (focus) [...$(id).querySelectorAll('[data-key]')].find(b => b.dataset.key === focus)?.focus();
}

async function call(method, path, body) {
  if (demo) return { ok: true, data: {} };
  try {
    const r = await fetch('/api/' + path, {
      method, headers: { 'X-Frontier': '1', ...(body ? { 'Content-Type': 'application/json' } : {}) },
      body: body ? JSON.stringify(body) : undefined
    });
    const data = await r.json().catch(() => ({}));
    if (!r.ok) message(data.error || 'That did not work.', true);
    return { ok: r.ok, data };
  } catch {
    message('The app does not answer. Is it still running?', true);
    return { ok: false, data: {} };
  }
}
function message(t, bad) { $('addMsg').className = 'sub' + (bad ? ' bad' : ''); text('addMsg', t); }

const marks = { done: '✓', doing: '▸', next: '·', failed: '✕', skipped: '–' };
const words = { done: 'done', doing: 'now', next: 'to do', failed: 'failed', skipped: 'skipped' };
function step(s) {
  const li = el('li', s.state);
  const m = el('span', 'mark', marks[s.state] || '·');
  m.setAttribute('role', 'img'); m.setAttribute('aria-label', words[s.state] || s.state);
  li.append(m, el('span', 't', s.text), el('span', 'sub', s.state === 'next' && !s.done ? '' : amount(s)));
  if (s.detail) li.append(el('span', 'd', s.detail));
  return li;
}

function headline(s) {
  if (s.connection.state !== 'connected') return [{ no_game: 'Game not running', not_paired: 'Not connected to the game', baseline: 'Needs your approval', starting: 'Starting' }[s.connection.state] || s.connection.state, ''];
  if (s.safety.level === 'stopped') return ['Stopped for safety', 'bad'];
  if (s.safety.level === 'hold') return ['Danger', 'bad'];
  if (s.mode.takeOver) return ['You are flying', 'busy'];
  if (s.safety.cooling) return ['Cooling down', 'busy'];
  if (s.now) return ['Working', 'good'];
  return [s.mode.resting ? 'Idle, ship switched off' : 'Idle', ''];
}

function render(s) {
  state = s;
  const connected = s.connection.state === 'connected';
  const [h, dot] = headline(s);
  text('statusText', h); $('dot').className = 'dot ' + dot;
  document.title = (s.now ? s.now.title : h) + ' · Frontier';

  $('auto').setAttribute('aria-checked', s.mode.auto); text('autoLabel', s.mode.auto ? 'Auto mode on' : 'Auto mode off');
  $('auto').disabled = !connected && !s.mode.auto;
  $('stop').disabled = $('park').disabled = !(s.mode.active || s.now);
  show('takeover', s.mode.active || s.mode.takeOver); text('takeover', s.mode.takeOver ? 'Give back control' : 'Take over');

  const v = s.ship, rows = [];
  if (v) {
    if (v.fuel != null) rows.push(['Fuel', `${num(v.fuel)} / ${num(v.fuelMax)} kg`, v.fuelMax && v.fuel / v.fuelMax < .1]);
    if (v.cargo != null) rows.push(['Hold', `${num(v.cargo)} / ${num(v.cargoMax)} m³`]);
    if (v.hull != null) rows.push(['Hull', Math.round(v.hull * 100) + '%', v.hull < .5]);
    if (v.temperature != null) rows.push(['Heat', num(v.temperature) + ' K', v.temperature >= 470]);
    if (v.power != null) rows.push(['Power', v.power ? 'on' : 'off']);
    if (v.place) rows.push(['At', v.place]);
  }
  list('ship', rows, ([k, val, low]) => { const d = el('div', low ? 'low' : ''); d.append(el('dt', '', k), el('dd', '', val)); return d; });

  show('connect', !connected); text('connectText', s.connection.text || '');
  const act = { pair: 'Connect to the game', accept_baseline: 'Check and approve' }[s.connection.action];
  show('connectBtn', !!act); if (act) text('connectBtn', act);
  show('safety', connected && (s.safety.level !== 'clear') && !!s.safety.text); text('safetyText', s.safety.text || '');

  show('question', !!s.question); text('questionText', s.question?.text || '');
  list('questionButtons', s.question ? s.question.options.map((o, i) => [s.question.id, o, i]) : [], ([id, o, i]) => {
    const b = el('button', '', o); b.dataset.key = id + i;
    b.onclick = () => call('POST', 'answer', { id, index: i }); return b;
  });
  show('notice', !!s.notice && !s.question); text('noticeText', s.notice || '');

  const n = s.now;
  show('now', !!n); show('skip', !!n?.jobId);
  text('nowEmpty', n ? '' : !connected ? 'Nothing. Jobs you add wait until the game is connected.'
    : s.queue.some(q => q.state === 'paused' || q.state === 'waiting') && !s.mode.active ? 'Nothing. Press Run queue to start your jobs.'
    : 'Nothing. Switch on auto mode or add a job.');
  if (n) {
    text('nowTitle', n.title);
    text('nowSub', amount(n));
    const part = n.total ? Math.min(1, (n.done || 0) / n.total) : null;
    show('nowMeter', part != null); $('nowMeter').firstElementChild.style.width = (part || 0) * 100 + '%';
    list('steps', n.steps, step);
  }
  list('alongside', s.alongside, a => {
    const li = el('li'); li.append(el('span', '', a.title), el('span', 'sub', [amount(a), a.endsAt ? 'ready at ' + time(a.endsAt) : ''].filter(Boolean).join(', '))); return li;
  });

  const waiting = s.queue.filter(q => q.state !== 'running');
  show('runQueue', connected && waiting.some(q => q.state === 'paused' || (!s.mode.active && q.state !== 'failed')));
  list('queue', waiting, q => {
    const li = el('li', q.state), t = el('div'), acts = el('div', 'acts');
    t.append(el('span', '', q.title));
    const sub = q.state === 'failed' ? 'Failed: ' + (q.text || 'unknown reason') : q.text || (q.state === 'paused' ? 'Paused' : '');
    if (sub) t.append(el('span', 'sub', sub));
    const btn = (label, name, f) => { const b = el('button', 'quiet', label); b.title = name; b.setAttribute('aria-label', `${name}: ${q.title}`); b.dataset.key = q.id + name; b.onclick = f; acts.append(b); };
    if (q.state === 'failed') btn('Try again', 'Try again', () => call('POST', `queue/${encodeURIComponent(q.id)}/retry`));
    const at = s.queue.findIndex(x => x.id === q.id);
    const before = s.queue[at - 1];
    if (before && before.state !== 'running') btn('↑', 'Move up', () => call('POST', `queue/${encodeURIComponent(q.id)}/move`, { to: at - 1 }));
    btn('✕', 'Remove', () => call('DELETE', `queue/${encodeURIComponent(q.id)}`));
    li.append(t, acts); return li;
  });
  text('nextEmpty', waiting.length || s.autoNext.length ? '' : 'No jobs waiting.');
  show('autoNextBox', s.autoNext.length > 0);
  text('autoNextH', s.mode.auto ? (waiting.length ? 'Then, in auto mode' : 'In auto mode') : 'If you switch on auto mode');
  list('autoNext', s.autoNext, a => { const li = el('li', '', a.title); if (a.why) li.append(el('span', 'sub', a.why)); return li; });

  show('tierCard', !!s.tier);
  if (s.tier) {
    const done = s.tier.checks.filter(c => c.done).length;
    text('tierTitle', `Stage ${s.tier.index} of ${s.tier.count}: ${s.tier.title}`); text('tierSub', `${done} of ${s.tier.checks.length} done`);
    list('checks', s.tier.checks, c => step({ state: c.done ? 'done' : 'next', text: c.text }));
    show('goalsBox', s.goals.length > 0); list('goals', s.goals, g => el('li', '', g));
  }
  list('log', s.log.slice(-60).reverse(), l => { const li = el('li', l.kind === 'info' ? '' : l.kind); li.append(el('time', '', time(l.at)), el('span', '', l.text)); return li; });
}

// ---- controls
$('auto').onclick = () => call('POST', 'auto', { on: !state?.mode.auto });
$('stop').onclick = () => call('POST', 'stop');
$('flee').onclick = () => call('POST', 'flee');
$('gobase').onclick = async () => {
  const r = await call('POST', 'queue', { kind: 'home' });
  if (!r.ok) return;
  if (r.data.id) await call('POST', `queue/${encodeURIComponent(r.data.id)}/move`, { to: 0 });
  if ((await call('POST', 'queue/run')).ok) message('Going to the base.');
};
$('park').onclick = () => call('POST', 'park');
$('takeover').onclick = () => call('POST', state?.mode.takeOver ? 'resume' : 'takeover');
$('skip').onclick = () => call('POST', 'skip');
$('runQueue').onclick = () => call('POST', 'queue/run');
$('connectBtn').onclick = () => call('POST', 'connect', { action: state.connection.action });

async function kindChanged() {
  const k = $('kind').value;
  show('itemL', k === 'get' || k === 'search'); show('amountL', k === 'get'); show('placeL', k === 'go');
  if (k === 'go' && !demo) {
    const places = await fetch('/api/places').then(r => r.json()).catch(() => []);
    $('place').replaceChildren(...places.map(p => { const o = el('option', '', p.distanceKm == null ? p.name : `${p.name}, ${num(p.distanceKm)} km`); o.value = p.id; return o; }));
    if (!places.length) message('No places known yet. Scouting will find some.');
  }
  findItems();
}
async function findItems() {
  const my = ++typed, q = $('item').value.trim();
  if (demo) items = [{ typeId: 1, name: 'Iron', kind: 'material', unit: 'kg' }, { typeId: 2, name: 'Bloom', kind: 'ore', unit: 'm³' }];
  else {
    const found = await fetch('/api/items?q=' + encodeURIComponent(q)).then(r => r.json()).catch(() => []);
    if (my !== typed) return;                 // a newer search is on its way
    items = found;
  }
  const only = $('kind').value === 'search' ? items.filter(i => i.kind === 'ore') : items;
  $('items').replaceChildren(...only.map(i => { const o = el('option'); o.value = i.name; o.label = i.kind; return o; }));
  const hit = chosen(); text('unit', hit?.unit ? `(${hit.unit})` : '');
}
const chosen = () => items.find(i => i.name.toLowerCase() === $('item').value.trim().toLowerCase());
let wait; $('item').oninput = () => { clearTimeout(wait); wait = setTimeout(findItems, 150); };
$('kind').onchange = kindChanged;

$('add').onsubmit = async e => {
  e.preventDefault();
  const kind = $('kind').value, job = { kind };
  if (kind === 'get' || kind === 'search') {
    clearTimeout(wait); await findItems();
    const i = chosen();
    if (!i) { message(`"${$('item').value.trim()}" is not a known ${kind === 'search' ? 'ore' : 'material or item'}. Pick one from the list.`, true); $('item').focus(); return; }
    job.typeId = i.typeId;
  }
  if (kind === 'get') {
    job.amount = Number($('amount').value);
    if (!(job.amount > 0)) { message('Fill in how much you want.', true); $('amount').focus(); return; }
  }
  if (kind === 'go') { job.placeId = $('place').value; if (!job.placeId) { message('Choose a place first.', true); return; } }
  const r = await call('POST', 'queue', job);
  if (r.ok) { message('Added to the queue.'); $('amount').value = ''; }
};

// ---- bases: the first is home until you choose another
async function loadBases() {
  if (demo) return;
  const all = await fetch('/api/bases').then(r => r.json()).catch(() => null);
  if (!Array.isArray(all)) return;
  $('basesCard').hidden = !all.length;
  $('bases').replaceChildren(...all.map(b => {
    const li = el('li');
    li.append(el('span', '', `Base ${b.number}${b.home ? ' (home)' : ''}`), el('span', 'sub', b.missing ? 'not found any more' : `system ${b.system}`));
    if (!b.home) { const x = el('button', '', 'Make home'); x.onclick = async () => { if ((await call('POST', `home/${b.number}`)).ok) loadBases(); }; li.append(x); }
    return li;
  }));
}
loadBases(); setInterval(loadBases, 60000);

// ---- live state
if (demo) fetch('demo.json').then(r => r.json()).then(render);
else {
  const src = new EventSource('/api/events');
  src.onmessage = e => render(JSON.parse(e.data));
  src.onerror = () => { text('statusText', 'App not running'); $('dot').className = 'dot bad'; };
}
kindChanged();
