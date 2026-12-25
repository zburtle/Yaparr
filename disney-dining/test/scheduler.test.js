import test from 'node:test';
import assert from 'node:assert/strict';
import { buildSchedule, tripDays, MEALS, MUST, WANT } from '../public/scheduler.js';

const person = (id, start, end = start) => ({ id, name: id, start, end });
const place = (id, ...meals) => ({ id, name: id, area: 'x', meals });

test('people who overlap eat together', () => {
  const { sittings, alerts } = buildSchedule({
    people: [person('a', '2027-03-01', '2027-03-04'), person('b', '2027-03-03', '2027-03-06')],
    restaurants: [place('ohana', 'dinner')],
    votes: { a: { ohana: MUST }, b: { ohana: WANT } },
  });
  assert.equal(sittings.length, 1);
  assert.deepEqual(sittings[0].people.sort(), ['a', 'b']);
  assert.ok(['2027-03-03', '2027-03-04'].includes(sittings[0].date));
  assert.deepEqual(alerts, []);
});

test('separate trips get separate sittings and a warning', () => {
  const { sittings, alerts } = buildSchedule({
    people: [person('a', '2027-03-01'), person('b', '2027-04-01')],
    restaurants: [place('r', 'dinner')],
    votes: { a: { r: MUST }, b: { r: MUST } },
  });
  assert.equal(sittings.length, 2);
  assert.equal(alerts[0].level, 'warning');
});

test('too many dinner-only must-dos is reported as impossible', () => {
  const { sittings, alerts } = buildSchedule({
    people: [person('a', '2027-03-01')],
    restaurants: [place('r', 'dinner'), place('s', 'dinner')],
    votes: { a: { r: MUST, s: MUST } },
  });
  assert.equal(sittings.length, 1);
  assert.equal(alerts[0].level, 'error');
  assert.match(alerts[0].detail, /serve only dinner/);
});

test('a flexible meal moves aside for a restricted one', () => {
  const { sittings, alerts } = buildSchedule({
    people: [person('a', '2027-03-01'), person('b', '2027-03-01')],
    restaurants: [place('flexible', 'lunch', 'dinner'), place('late', 'dinner')],
    votes: { a: { flexible: MUST, late: MUST }, b: { flexible: MUST } },
  });
  assert.equal(sittings.filter(s => s.people.includes('a')).length, 2);
  assert.deepEqual(alerts.filter(a => a.level === 'error'), []);
});

test('matches brute force on random parties: nobody loses a meal they could have had', () => {
  let seed = 7;
  const random = n => (seed = (seed * 48271) % 2147483647) % n;
  for (let round = 0; round < 300; round++) {
    const restaurants = Array.from({ length: 2 + random(5) }, (_, i) => {
      const meals = MEALS.filter(() => random(2));
      return place(`r${i}`, ...(meals.length ? meals : ['dinner']));
    });
    const people = Array.from({ length: 1 + random(4) }, (_, i) => {
      const first = 1 + random(3);
      return person(`p${i}`, `2027-03-0${first}`, `2027-03-0${first + random(2)}`);
    });
    const votes = Object.fromEntries(people.map(p =>
      [p.id, Object.fromEntries(restaurants.map(r => [r.id, [0, WANT, MUST][random(3)]]))]));
    const maxPerDay = 1 + random(3);
    const { sittings } = buildSchedule({ people, restaurants, votes, maxPerDay });

    for (const p of people) {
      const mine = sittings.filter(s => s.people.includes(p.id));
      assert.equal(new Set(mine.map(s => s.date + s.meal)).size, mine.length, 'double booked');
      assert.equal(new Set(mine.map(s => s.restaurantId)).size, mine.length, 'repeat visit');
      const days = tripDays(p.start, p.end);
      for (const s of mine) assert.ok(days.includes(s.date));
      for (const d of days) assert.ok(mine.filter(s => s.date === d).length <= maxPerDay);

      // Score every possible plan for this person: must-dos first, then wants.
      const picks = restaurants.filter(r => votes[p.id][r.id]);
      const weight = r => (votes[p.id][r.id] === MUST ? 100 : 1);
      const best = (i, used, perDay) => {
        if (i === picks.length) return 0;
        let top = best(i + 1, used, perDay);
        for (const d of days) for (const m of picks[i].meals) {
          if (used.has(d + m) || (perDay[d] || 0) >= maxPerDay) continue;
          top = Math.max(top, weight(picks[i]) +
            best(i + 1, new Set([...used, d + m]), { ...perDay, [d]: (perDay[d] || 0) + 1 }));
        }
        return top;
      };
      const actual = mine.reduce((n, s) => n + weight(restaurants.find(r => r.id === s.restaurantId)), 0);
      assert.equal(actual, best(0, new Set(), {}), `round ${round}, ${p.id}`);
    }
  }
});
