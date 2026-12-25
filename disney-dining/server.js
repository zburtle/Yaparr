import { createServer } from 'node:http';
import { readFile, writeFile, rename, mkdir } from 'node:fs/promises';
import { randomUUID, timingSafeEqual, createHash } from 'node:crypto';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import seed from './restaurants.js';
import { MEALS, WANT, MUST, tripDays } from './public/scheduler.js';

const root = dirname(fileURLToPath(import.meta.url));
const files = {
  '/': ['index.html', 'text/html'],
  '/app.js': ['app.js', 'text/javascript'],
  '/scheduler.js': ['scheduler.js', 'text/javascript'],
  '/style.css': ['style.css', 'text/css'],
};

export async function createApp({ dataFile, partyCode = '' }) {
  let data = { people: [], votes: {}, custom: [], maxPerDay: 2 };
  try {
    data = JSON.parse(await readFile(dataFile, 'utf8'));
  } catch (error) {
    if (error.code !== 'ENOENT') throw error; // never overwrite a file we can't read
  }
  await mkdir(dirname(dataFile), { recursive: true });

  let saving = Promise.resolve();
  const save = () => {
    saving = saving.catch(() => {}).then(async () => {
      await writeFile(`${dataFile}.tmp`, JSON.stringify(data));
      await rename(`${dataFile}.tmp`, dataFile);
    });
    return saving;
  };

  const state = () => ({ ...data, restaurants: [...seed, ...data.custom] });
  const fail = (status, message) => { throw Object.assign(new Error(message), { status }); };
  const text = (value, label, max) => {
    const s = typeof value === 'string' ? value.trim() : '';
    if (!s || s.length > max) fail(400, `${label} must be 1 to ${max} characters.`);
    return s;
  };
  const isDate = s => typeof s === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(s) &&
    !Number.isNaN(Date.parse(s)) && new Date(s).toISOString().startsWith(s);
  const person = (body, id) => {
    const name = text(body.name, 'Name', 40);
    const { start, end } = body;
    if (!isDate(start) || !isDate(end)) fail(400, 'Enter both trip dates.');
    if (end < start) fail(400, 'The last day is before the first day.');
    if (tripDays(start, end).length > 30) fail(400, 'Trips can be at most 30 days.');
    if (data.people.some(p => p.id !== id && p.name.toLowerCase() === name.toLowerCase())) {
      fail(409, `"${name}" is already on the list. Pick them under "Who are you?"`);
    }
    return { id, name, start, end };
  };
  const findPerson = id => data.people.find(p => p.id === id) || fail(404, 'That person was removed.');

  async function api(method, path, body) {
    const [, , kind, id] = path.split('/');
    if (method === 'GET' && kind === 'state') return state();
    if (method === 'POST' && kind === 'people') {
      if (data.people.length >= 100) fail(400, 'The party is full.');
      const added = person(body, randomUUID());
      data.people.push(added);
      await save();
      return { ...state(), added: added.id };
    }
    if (method === 'PUT' && kind === 'people') {
      Object.assign(findPerson(id), person(body, id));
    } else if (method === 'DELETE' && kind === 'people') {
      findPerson(id);
      data.people = data.people.filter(p => p.id !== id);
      delete data.votes[id];
    } else if (method === 'PUT' && kind === 'votes') {
      findPerson(body.personId);
      if (!state().restaurants.some(r => r.id === body.restaurantId)) fail(404, 'No such restaurant.');
      if (![0, WANT, MUST].includes(body.value)) fail(400, 'Bad vote.');
      const mine = (data.votes[body.personId] ||= {});
      if (body.value) mine[body.restaurantId] = body.value;
      else delete mine[body.restaurantId];
    } else if (method === 'POST' && kind === 'restaurants') {
      if (data.custom.length >= 100) fail(400, 'Too many added restaurants.');
      const name = text(body.name, 'Name', 60);
      const meals = MEALS.filter(m => Array.isArray(body.meals) && body.meals.includes(m));
      if (!meals.length) fail(400, 'Choose at least one meal.');
      if (state().restaurants.some(r => r.name.toLowerCase() === name.toLowerCase())) fail(409, 'Already listed.');
      data.custom.push({ id: `custom-${randomUUID()}`, name, area: text(body.area, 'Area', 30), meals });
    } else if (method === 'PUT' && kind === 'settings') {
      if (![1, 2, 3].includes(body.maxPerDay)) fail(400, 'Choose 1, 2 or 3.');
      data.maxPerDay = body.maxPerDay;
    } else {
      fail(404, 'Not found.');
    }
    await save();
    return state();
  }

  const digest = s => createHash('sha256').update(s).digest();

  return createServer(async (req, res) => {
    const send = (status, type, content) => {
      res.writeHead(status, {
        'content-type': `${type}; charset=utf-8`,
        'cache-control': 'no-store',
        'x-content-type-options': 'nosniff',
        'content-security-policy': "default-src 'self'",
      });
      res.end(content);
    };
    try {
      const path = req.url.split('?')[0];
      if (req.method === 'GET' && files[path]) {
        const [file, type] = files[path];
        return send(200, type, await readFile(join(root, 'public', file)));
      }
      if (!path.startsWith('/api/')) return send(404, 'text/plain', 'Not found');
      if (partyCode && !timingSafeEqual(digest(String(req.headers['x-party-code'] || '')), digest(encodeURIComponent(partyCode)))) {
        fail(401, 'Enter the party code.');
      }
      let body = {};
      if (req.method === 'POST' || req.method === 'PUT') {
        // Requiring JSON keeps other websites from posting here with a plain form.
        if (!req.headers['content-type']?.startsWith('application/json')) fail(415, 'JSON only.');
        const chunks = [];
        let size = 0;
        for await (const chunk of req) {
          if ((size += chunk.length) > 10000) fail(413, 'Too big.');
          chunks.push(chunk);
        }
        try { body = JSON.parse(Buffer.concat(chunks)) || {}; } catch { fail(400, 'Bad JSON.'); }
      }
      send(200, 'application/json', JSON.stringify(await api(req.method, path, body)));
    } catch (error) {
      if (!error.status) console.error(error);
      send(error.status || 500, 'application/json', JSON.stringify({ error: error.status ? error.message : 'Something went wrong.' }));
    }
  });
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const port = process.env.PORT || 3000;
  const app = await createApp({
    dataFile: process.env.DATA_FILE || join(root, 'data', 'party.json'),
    partyCode: process.env.PARTY_CODE,
  });
  app.listen(port, () => console.log(`Disney dining planner on http://localhost:${port}`));
}
