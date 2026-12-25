// Arranges voted restaurants into meal slots. Pure functions, shared by the page and the tests.
//
// A restaurant may hold several sittings, so one person's plan never takes a table away from
// another. That makes each person's plan an independent matching problem (restaurant -> day and
// meal, with a daily limit), solved exactly with augmenting paths. Eating together is then
// optimised on top, without ever costing anyone a meal they could otherwise have had.

export const MEALS = ['breakfast', 'lunch', 'dinner'];
export const WANT = 1;
export const MUST = 3;

export function tripDays(start, end) {
  const days = [];
  for (let t = Date.parse(start); t <= Date.parse(end); t += 86400000) {
    days.push(new Date(t).toISOString().slice(0, 10));
  }
  return days;
}

export function buildSchedule({ people, restaurants, votes, maxPerDay = 2 }) {
  const byId = new Map(restaurants.map(r => [r.id, r]));
  const wanted = new Map(); // restaurant id -> [{ person, value }]
  for (const person of people) {
    for (const [rid, value] of Object.entries(votes[person.id] || {})) {
      if (!byId.has(rid) || !value) continue;
      if (!wanted.has(rid)) wanted.set(rid, []);
      wanted.get(rid).push({ person, value });
    }
  }
  const score = rid => wanted.get(rid).reduce((n, v) => n + v.value, 0);
  const ranked = [...wanted.keys()].sort((a, b) =>
    score(b) - score(a) || byId.get(a).meals.length - byId.get(b).meals.length || byId.get(a).name.localeCompare(byId.get(b).name));

  // Several deterministic orderings; keep whichever keeps the most people together.
  let best = null;
  const random = seeded(1);
  const attempts = Math.max(6, Math.min(60, Math.round(300 / (people.length || 1))));
  for (let attempt = 0; attempt < attempts; attempt++) {
    const order = attempt === 0 ? ranked : jitter(ranked, score, random);
    const result = arrange(people, byId, wanted, order, maxPerDay);
    if (!best || better(result.quality, best.quality)) best = result;
  }

  const sittings = [...best.sittings.values()]
    .filter(s => s.people.size)
    .map(s => ({ date: s.date, meal: s.meal, restaurantId: s.rid, people: [...s.people] }))
    .sort((a, b) => a.date.localeCompare(b.date) || MEALS.indexOf(a.meal) - MEALS.indexOf(b.meal) || b.people.length - a.people.length);

  return { sittings, alerts: findAlerts(people, byId, wanted, ranked, sittings, maxPerDay), ranked, score };
}

function arrange(people, byId, wanted, order, maxPerDay) {
  const sittings = new Map();
  const plans = new Map(people.map(p => [p.id, { days: tripDays(p.start, p.end), slots: new Map() }]));
  const served = new Set(); // "person|restaurant"

  const seat = (pid, slot, rid) => {
    plans.get(pid).slots.set(slot, rid);
    const key = `${slot}|${rid}`;
    if (!sittings.has(key)) {
      const [date, meal] = slot.split('|');
      sittings.set(key, { date, meal, rid, people: new Set() });
    }
    sittings.get(key).people.add(pid);
    served.add(`${pid}|${rid}`);
  };
  const unseat = (pid, slot) => {
    const rid = plans.get(pid).slots.get(slot);
    plans.get(pid).slots.delete(slot);
    sittings.get(`${slot}|${rid}`).people.delete(pid);
  };
  const dayCount = (pid, date) => MEALS.filter(m => plans.get(pid).slots.has(`${date}|${m}`)).length;
  const isFree = (pid, slot) => !plans.get(pid).slots.has(slot) && dayCount(pid, slot.split('|')[0]) < maxPerDay;

  // Must-dos are settled completely before any "want" can take a slot. For each level, seat
  // whole groups, then shuffle the meals of anyone still missing something to make room.
  for (const level of [MUST, WANT]) {
    for (const rid of order) {
      const restaurant = byId.get(rid);
      for (;;) {
        const waiting = wanted.get(rid).filter(v => v.value >= level && !served.has(`${v.person.id}|${rid}`));
        const dates = [...new Set(waiting.flatMap(v => plans.get(v.person.id).days))].sort();
        let choice = null;
        for (const date of dates) {
          for (const meal of restaurant.meals) {
            const slot = `${date}|${meal}`;
            const group = waiting.filter(v => plans.get(v.person.id).days.includes(date) && isFree(v.person.id, slot));
            if (!group.length) continue;
            const ids = group.map(v => v.person.id);
            const already = sittings.get(`${slot}|${rid}`)?.people.size || 0;
            const sameArea = ids.filter(id => MEALS.some(m => {
              const other = plans.get(id).slots.get(`${date}|${m}`);
              return other && byId.get(other).area === restaurant.area;
            })).length;
            // People who could join later, so a must-do lands on a date friends can make.
            const joiners = wanted.get(rid).filter(v => v.value < level && plans.get(v.person.id).days.includes(date) && isFree(v.person.id, slot)).length;
            const key = [
              group.reduce((n, v) => n + v.value, 0) + already,
              joiners,
              sameArea / ids.length,
              -ids.reduce((n, id) => n + dayCount(id, date), 0) / ids.length,
              meal === 'dinner' ? 1 : 0,
            ];
            if (!choice || better(key, choice.key)) choice = { key, slot, ids };
          }
        }
        if (!choice) break;
        for (const id of choice.ids) seat(id, choice.slot, rid);
      }
    }
    for (const rid of order) {
      for (const { person, value } of wanted.get(rid)) {
        if (value === level && !served.has(`${person.id}|${rid}`)) makeRoom(person.id, rid, new Set());
      }
    }
  }

  function makeRoom(pid, rid, visited) {
    const plan = plans.get(pid);
    const slots = plan.days.flatMap(d => byId.get(rid).meals.map(m => `${d}|${m}`))
      .sort((a, b) => (sittings.get(`${b}|${rid}`)?.people.size || 0) - (sittings.get(`${a}|${rid}`)?.people.size || 0));
    for (const slot of slots) {
      if (visited.has(slot)) continue;
      visited.add(slot);
      if (isFree(pid, slot)) { seat(pid, slot, rid); return true; }
      // Either this slot is taken, or the day is full: try moving one of the meals in the way.
      const date = slot.split('|')[0];
      const blockers = plan.slots.has(slot) ? [slot] : MEALS.map(m => `${date}|${m}`).filter(s => plan.slots.has(s));
      for (const blocked of blockers) {
        const other = plan.slots.get(blocked);
        unseat(pid, blocked);
        seat(pid, slot, rid);
        if (makeRoom(pid, other, visited)) return true;
        unseat(pid, slot);
        seat(pid, blocked, other);
      }
    }
    return false;
  }

  let musts = 0, wants = 0, together = 0, count = 0;
  for (const s of sittings.values()) {
    if (!s.people.size) continue;
    count++;
    together += s.people.size ** 2;
    for (const pid of s.people) {
      if (wanted.get(s.rid).find(v => v.person.id === pid).value === MUST) musts++; else wants++;
    }
  }
  return { sittings, quality: [musts, wants, together, -count] };
}

function findAlerts(people, byId, wanted, ranked, sittings, maxPerDay) {
  const alerts = [];
  const name = new Map(people.map(p => [p.id, p.name]));
  const got = new Set(sittings.flatMap(s => s.people.map(p => `${p}|${s.restaurantId}`)));

  for (const person of people) {
    const missed = level => ranked.filter(rid =>
      !got.has(`${person.id}|${rid}`) && wanted.get(rid).some(v => v.person.id === person.id && v.value === level));
    const musts = missed(MUST);
    if (musts.length) {
      const days = tripDays(person.start, person.end).length;
      const all = ranked.filter(rid => wanted.get(rid).some(v => v.person.id === person.id && v.value === MUST));
      const limits = MEALS.map(meal => {
        const only = all.filter(rid => byId.get(rid).meals.join() === meal).length;
        return only > days ? `${only} must-dos serve only ${meal}, but the trip has ${days}.` : '';
      }).filter(Boolean);
      const room = days * Math.min(maxPerDay, MEALS.length);
      if (all.length > room) limits.unshift(`${all.length} must-dos, but only ${room} meals (${days} days × ${maxPerDay}).`);
      alerts.push({
        level: 'error', personId: person.id,
        title: `Impossible: ${person.name} can't fit ${musts.length} must-do${musts.length > 1 ? 's' : ''}`,
        detail: `Left out: ${musts.map(r => byId.get(r).name).join(', ')}. ${limits.join(' ') || 'Their meal times clash.'}`,
      });
    }
    const wants = missed(WANT);
    if (wants.length) {
      alerts.push({
        level: 'info', personId: person.id,
        title: `${person.name}: ${wants.length} "want" pick${wants.length > 1 ? 's' : ''} didn't fit`,
        detail: wants.map(r => byId.get(r).name).join(', '),
      });
    }
  }

  for (const rid of ranked) {
    const fans = wanted.get(rid).map(v => v.person);
    if (fans.length < 2) continue;
    // Merge overlapping trips into waves that could never share a table.
    const waves = [];
    for (const p of [...fans].sort((a, b) => a.start.localeCompare(b.start))) {
      const last = waves.at(-1);
      if (last && p.start <= last.end) { last.people.push(p); if (p.end > last.end) last.end = p.end; }
      else waves.push({ end: p.end, people: [p] });
    }
    const tables = sittings.filter(s => s.restaurantId === rid);
    const list = ids => ids.map(id => name.get(id)).join(', ');
    if (waves.length > 1) {
      alerts.push({
        level: 'warning',
        title: `${byId.get(rid).name}: not everyone can go together`,
        detail: `Trips don't overlap: ${waves.map(w => list(w.people.map(p => p.id))).join(' / ')}.`,
      });
    } else if (tables.length > 1) {
      alerts.push({
        level: 'warning',
        title: `${byId.get(rid).name}: split into ${tables.length} sittings`,
        detail: tables.map(t => `${t.date} ${t.meal}: ${list(t.people)}`).join(' · '),
      });
    }
  }

  const rank = { error: 0, warning: 1, info: 2 };
  return alerts.sort((a, b) => rank[a.level] - rank[b.level]);
}

function better(a, b) {
  for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return a[i] > b[i];
  return false;
}

function jitter(ranked, score, random) {
  return ranked.map(rid => [rid, score(rid) * (0.5 + random())]).sort((a, b) => b[1] - a[1]).map(x => x[0]);
}

function seeded(seed) {
  return () => (seed = (seed * 48271) % 2147483647) / 2147483647;
}
