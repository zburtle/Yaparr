import { buildSchedule, WANT, MUST } from './scheduler.js';

const $ = selector => document.querySelector(selector);
const store = {
  get: key => localStorage.getItem(key) || '',
  set: (key, value) => localStorage.setItem(key, value),
};

let state = null;
let me = store.get('me');
let view = 'join';
let area = 'All';
let editing = false;
let seen = '';
let schedule = null;

// Everything typed by people goes in as text nodes, never as HTML.
function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  Object.assign(node, attrs);
  node.append(...children.filter(c => c !== null && c !== false));
  return node;
}

async function api(method, path, body) {
  const response = await fetch(`/api/${path}`, {
    method,
    headers: { 'content-type': 'application/json', 'x-party-code': encodeURIComponent(store.get('code')) },
    body: body && JSON.stringify(body),
  });
  const result = await response.json();
  if (!response.ok) throw Object.assign(new Error(result.error), { status: response.status });
  return result;
}

let version = 0; // bumps on every change, so a slow poll can't undo a newer vote

async function change(method, path, body) {
  version++;
  try {
    const result = await api(method, path, body);
    version++;
    apply(result);
    show('');
    return result;
  } catch (error) {
    show(error.message);
    return null;
  }
}

async function refresh() {
  const before = version;
  try {
    const result = await api('GET', 'state');
    if (before !== version) return;
    $('#code-form').hidden = true;
    $('#join').hidden = false;
    apply(result);
    show('');
  } catch (error) {
    if (error.status === 401) {
      state = null;
      view = 'join';
      $('#code-form').hidden = false;
      $('#join').hidden = true;
      render();
      if (store.get('code')) show('That code is not right.');
    } else show("Can't reach the server. Retrying…");
  }
}

function show(message) {
  $('#message').textContent = message;
  $('#message').hidden = !message;
}

function apply(result) {
  const { added, ...next } = result;
  if (added) { me = added; store.set('me', me); }
  const snapshot = JSON.stringify(next) + me;
  if (snapshot === seen) return;
  const first = !state;
  seen = snapshot;
  state = next;
  schedule = null;
  if (!state.people.some(p => p.id === me)) { me = ''; editing = false; }
  if (first && me) view = 'vote';
  render();
}

const current = () => state?.people.find(p => p.id === me);
const day = date => new Date(`${date}T12:00`).toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' });

function render() {
  const person = current();
  $('#who').hidden = !person;
  $('#who').textContent = person ? person.name : '';
  for (const section of document.querySelectorAll('main > section')) section.hidden = section.id !== `view-${view}`;
  for (const button of document.querySelectorAll('nav button')) button.classList.toggle('on', button.dataset.view === view);
  if (!state) return;
  schedule ||= buildSchedule(state);
  const errors = schedule.alerts.filter(a => a.level === 'error').length;
  $('#badge').hidden = !errors;
  $('#badge').textContent = errors;
  ({ join: renderJoin, vote: renderVote, plan: renderPlan })[view]();
}

function renderJoin() {
  $('#existing').hidden = !state.people.length;
  $('#people').replaceChildren(...state.people.map(p => el('button', {
    className: p.id === me ? 'chip on' : 'chip',
    onclick: () => { me = p.id; store.set('me', me); editing = false; seen = ''; view = 'vote'; render(); },
  }, p.name, el('small', {}, `${day(p.start)} – ${day(p.end)}`))));
  const person = current();
  $('#form-title').textContent = editing ? 'Your name and dates' : 'Add a person';
  $('#form-submit').textContent = editing ? 'Save' : 'Join';
  $('#cancel-edit').hidden = !editing;
  $('#remove').hidden = !editing;
  if (person && !editing && !$('#person-form').contains(document.activeElement) && !$('#person-form').name.value) {
    startEditing();
  }
}

function startEditing() {
  const person = current();
  editing = true;
  const form = $('#person-form');
  for (const key of ['name', 'start', 'end']) form.elements[key].value = person[key];
  renderJoin();
}

function renderVote() {
  const areas = ['All', 'My picks', ...new Set(state.restaurants.map(r => r.area))];
  $('#areas').replaceChildren(...areas.map(a => el('button', {
    className: a === area ? 'chip on' : 'chip',
    onclick: () => { area = a; renderVote(); },
  }, a)));
  $('#area-list').replaceChildren(...areas.slice(2).map(a => el('option', { value: a })));

  const mine = state.votes[me] || {};
  const search = $('#search').value.trim().toLowerCase();
  const names = new Map(state.people.map(p => [p.id, p.name]));
  const fans = rid => Object.entries(state.votes).filter(([, v]) => v[rid]);
  const total = rid => fans(rid).reduce((n, [, v]) => n + v[rid], 0);
  const rows = state.restaurants
    .filter(r => r.name.toLowerCase().includes(search))
    .filter(r => area === 'All' || (area === 'My picks' ? mine[r.id] : r.area === area))
    .sort((a, b) => total(b.id) - total(a.id) || a.name.localeCompare(b.name));

  const voteButton = (r, value, label) => el('button', {
    className: mine[r.id] === value ? 'vote on' : 'vote',
    ariaPressed: String(mine[r.id] === value),
    onclick: () => {
      if (!me) { view = 'join'; render(); show('Join or pick your name first.'); return; }
      change('PUT', 'votes', { personId: me, restaurantId: r.id, value: mine[r.id] === value ? 0 : value });
    },
  }, label);

  $('#restaurants').replaceChildren(...rows.map(r => el('li', { className: 'card' },
    el('div', {},
      el('strong', {}, r.name),
      el('small', {}, `${r.area} · ${r.meals.join(', ')}`),
      fans(r.id).length ? el('small', { className: 'fans' },
        fans(r.id).map(([id, v]) => (v[r.id] === MUST ? '❤️ ' : '') + names.get(id)).join(', ')) : null),
    el('div', { className: 'votes' }, voteButton(r, WANT, '👍 Want'), voteButton(r, MUST, '❤️ Must')))));
  if (!rows.length) $('#restaurants').append(el('li', { className: 'card' }, 'Nothing here yet.'));
}

function renderPlan() {
  $('#max').value = state.maxPerDay;
  const onlyMine = $('#scope').value === 'me' && me;
  const names = new Map(state.people.map(p => [p.id, p.name]));
  const places = new Map(state.restaurants.map(r => [r.id, r]));

  const alerts = schedule.alerts.filter(a => !onlyMine || !a.personId || a.personId === me);
  $('#alerts').replaceChildren(...alerts.map(a =>
    el('div', { className: `alert ${a.level}` }, el('strong', {}, a.title), el('p', {}, a.detail))));

  const sittings = schedule.sittings.filter(s => !onlyMine || s.people.includes(me));
  const days = Map.groupBy ? Map.groupBy(sittings, s => s.date) : group(sittings);
  $('#days').replaceChildren(...[...days].map(([date, list]) => el('div', { className: 'card' },
    el('h2', {}, day(date)),
    ...list.map(s => el('div', { className: 'sitting' },
      el('span', { className: 'meal' }, s.meal),
      el('div', {},
        el('strong', {}, places.get(s.restaurantId).name),
        el('small', {}, `${places.get(s.restaurantId).area} · party of ${s.people.length}`),
        el('small', { className: 'fans' }, s.people.map(id => names.get(id)).join(', '))))))));
  if (!sittings.length) $('#days').append(el('p', { className: 'card' }, 'Vote for some restaurants and the plan appears here.'));
}

function group(sittings) {
  const days = new Map();
  for (const s of sittings) days.set(s.date, [...(days.get(s.date) || []), s]);
  return days;
}

for (const button of document.querySelectorAll('nav button')) {
  button.onclick = () => { view = button.dataset.view; render(); scrollTo(0, 0); };
}
$('#who').onclick = () => { view = 'join'; render(); if (me) startEditing(); };
$('#search').oninput = () => state && renderVote();
$('#scope').onchange = () => renderPlan();
$('#max').onchange = event => change('PUT', 'settings', { maxPerDay: Number(event.target.value) });

$('#code-form').onsubmit = event => {
  event.preventDefault();
  store.set('code', event.target.elements.code.value);
  refresh();
};

$('#person-form').elements.start.onchange = event => {
  const end = $('#person-form').elements.end;
  end.min = event.target.value;
  if (!end.value || end.value < event.target.value) end.value = event.target.value;
};

$('#person-form').onsubmit = async event => {
  event.preventDefault();
  const body = Object.fromEntries(new FormData(event.target));
  const wasEditing = editing;
  const result = await change(wasEditing ? 'PUT' : 'POST', wasEditing ? `people/${me}` : 'people', body);
  if (!result) return;
  editing = false;
  event.target.reset();
  event.target.elements.end.min = '';
  document.activeElement.blur();
  view = wasEditing ? view : 'vote';
  render();
};

$('#cancel-edit').onclick = () => {
  editing = false;
  me = '';
  store.set('me', '');
  seen = '';
  $('#person-form').reset();
  render();
};

$('#remove').onclick = async () => {
  if (!confirm(`Remove ${current().name} and their votes?`)) return;
  if (await change('DELETE', `people/${me}`)) { $('#person-form').reset(); render(); }
};

$('#add-form').onsubmit = async event => {
  event.preventDefault();
  const form = event.target;
  const added = await change('POST', 'restaurants', {
    name: form.elements.name.value,
    area: form.elements.area.value,
    meals: ['breakfast', 'lunch', 'dinner'].filter(m => form.elements[m].checked),
  });
  if (added) form.reset();
};

refresh();
setInterval(() => { if (!document.hidden) refresh(); }, 5000);
document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
