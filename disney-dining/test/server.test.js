import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createApp } from '../server.js';

test('join, vote, persist, and reject bad input', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'dining-'));
  const dataFile = join(dir, 'party.json');
  const start = async () => {
    const app = await createApp({ dataFile, partyCode: 'mouse' });
    await new Promise(done => app.listen(0, done));
    const call = async (method, path, body, code = 'mouse') => {
      const res = await fetch(`http://localhost:${app.address().port}/api/${path}`, {
        method, headers: { 'content-type': 'application/json', 'x-party-code': code }, body: body && JSON.stringify(body),
      });
      return [res.status, await res.json()];
    };
    return { app, call };
  };
  let { app, call } = await start();
  t.after(async () => { app.close(); await rm(dir, { recursive: true }); });

  assert.equal((await call('GET', 'state', undefined, 'wrong'))[0], 401);
  const trip = { name: 'Sam', start: '2027-03-01', end: '2027-03-05' };
  const [, joined] = await call('POST', 'people', trip);
  assert.equal((await call('POST', 'people', { ...trip, name: 'sam' }))[0], 409);
  assert.equal((await call('POST', 'people', { ...trip, name: 'Bo', end: '2027-02-01' }))[0], 400);
  assert.equal((await call('POST', 'people', { ...trip, name: 'Bo', end: '2027-02-30' }))[0], 400);
  const vote = { personId: joined.added, restaurantId: 'space-220', value: 3 };
  assert.equal((await call('PUT', 'votes', vote))[0], 200);
  assert.equal((await call('PUT', 'votes', { ...vote, value: 9 }))[0], 400);

  app.close();
  ({ app, call } = await start());
  const [, state] = await call('GET', 'state');
  assert.equal(state.votes[joined.added]['space-220'], 3);
});
