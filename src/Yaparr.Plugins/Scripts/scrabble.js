// Scrabble, as a Yaparr plugin for two players. It runs in the sandbox (see docs/plugins.md): it has no clock, no randomness, no files and no network, and only the functions at the
// bottom are called.
//
// There is no word list: like a game round a table, players trust each other that what is played is a word. (A rule that needs a dictionary would need a download first.)
//
// Everything is worked out from the moves, so the bag is shuffled from a seed that the person who starts the game puts in what it begins with (the init).
// The racks are in the state like everything else: the app only draws your own, so this is a friendly game, not one that is safe against a changed app.
//
// The state is a JSON string:
//   g  the board, 225 characters, row by row from the top left (. is empty; A-Z a tile; a-z a blank that stands for that letter)
//   q  the tiles still in the bag, in the order they are drawn (? is a blank)
//   r  the two racks, as strings
//   s  the two scores
//   p  the two accounts: the one who started the game, and the one who plays second (null until they make their first move)
//   t  whose turn it is: 0 or 1
//   z  how many turns in a row scored nothing (a pass or a swap)
//   x  how it ended: null while playing, else "0" or "1" (the winner) or "d" (a draw)
//   y  why it ended: "out" (someone used their last tile), "passes" (six turns in a row scored nothing) or "resign"
//   l  the squares of the last play
//   n  the number of the turn
//
// A move is "h8>HELLO" (a word from square h8 to the right: letters of the whole word, those already on the board too; a lower case letter is a blank), "h8vHELLO" (downwards),
// "swap ABC" (put those tiles back and draw others), "pass" or "resign".
'use strict';

var Id = 'scrabble';
var Title = 'Scrabble';

var SIZE = 15;
var CENTER = 112;
var DIST = { A: 9, B: 2, C: 2, D: 4, E: 12, F: 2, G: 3, H: 2, I: 9, J: 1, K: 1, L: 4, M: 2, N: 6, O: 8, P: 2, Q: 1, R: 6, S: 4, T: 6, U: 4, V: 2, W: 2, X: 1, Y: 2, Z: 1, '?': 2 };
var VALUE = { A: 1, B: 3, C: 3, D: 2, E: 1, F: 4, G: 2, H: 4, I: 1, J: 8, K: 5, L: 1, M: 3, N: 1, O: 1, P: 3, Q: 10, R: 1, S: 1, T: 1, U: 1, V: 4, W: 4, X: 8, Y: 4, Z: 10, '?': 0 };

// The squares that count extra: 3 is a triple word, 2 a double word, t a triple letter, d a double letter.
var PREMIUM = (function () {
  var p = [], i;
  for (i = 0; i < 225; i++) p.push('.');
  function put(code, list) { for (var k = 0; k < list.length; k++) p[list[k][0] * SIZE + list[k][1]] = code; }
  put('3', [[0, 0], [0, 7], [0, 14], [7, 0], [7, 14], [14, 0], [14, 7], [14, 14]]);
  put('2', [[1, 1], [2, 2], [3, 3], [4, 4], [10, 10], [11, 11], [12, 12], [13, 13], [1, 13], [2, 12], [3, 11], [4, 10], [10, 4], [11, 3], [12, 2], [13, 1], [7, 7]]);
  put('t', [[1, 5], [1, 9], [5, 1], [5, 5], [5, 9], [5, 13], [9, 1], [9, 5], [9, 9], [9, 13], [13, 5], [13, 9]]);
  put('d', [[0, 3], [0, 11], [2, 6], [2, 8], [3, 0], [3, 7], [3, 14], [6, 2], [6, 6], [6, 8], [6, 12], [7, 3], [7, 11], [8, 2], [8, 6], [8, 8], [8, 12], [11, 0], [11, 7], [11, 14], [12, 6], [12, 8], [14, 3], [14, 11]]);
  return p;
})();

function seedOf(text) {
  var h = 2166136261 >>> 0;
  for (var i = 0; i < text.length; i++) { h ^= text.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
  return h >>> 0;
}

// A small generator that gives the same numbers for the same seed on every device.
function generator(seed) {
  var a = seed >>> 0;
  return function () {
    a = (a + 0x6D2B79F5) >>> 0;
    var t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function write(s) {
  return JSON.stringify({ g: s.g.join(''), q: s.q, r: s.r, s: s.s, p: s.p, t: s.t, z: s.z, x: s.x, y: s.y, l: s.l, n: s.n });
}
function parse(text) {
  var o = JSON.parse(text);
  o.g = o.g.split('');
  return o;
}

function begin(init, host) {
  if (!/^[0-9a-f]{0,32}$/.test(init)) return null;
  var tiles = [], k, c, n;
  for (c in DIST) for (n = 0; n < DIST[c]; n++) tiles.push(c);
  var next = generator(seedOf(init + '|' + host));
  for (k = tiles.length - 1; k > 0; k--) {
    var j = Math.floor(next() * (k + 1)), t = tiles[k];
    tiles[k] = tiles[j];
    tiles[j] = t;
  }
  var g = [];
  for (k = 0; k < 225; k++) g.push('.');
  var s = { g: g, q: tiles.slice(14).join(''), r: [tiles.slice(0, 7).join(''), tiles.slice(7, 14).join('')], s: [0, 0], p: [host, null], t: 0, z: 0, x: null, y: '', l: [], n: 1 };
  return write(s);
}

function rackValue(rack) {
  var v = 0;
  for (var i = 0; i < rack.length; i++) v += VALUE[rack.charAt(i)];
  return v;
}

// Whose side an account plays: 0 or 1, or -1 for someone who is only watching. Someone who is not the host takes the second side when they make their first move.
function seatOf(s, account) {
  if (account === s.p[0]) return 0;
  if (s.p[1] === null) return 1;
  return account === s.p[1] ? 1 : -1;
}

function finish(s, why, rackValues) {
  s.y = why;
  if (why === 'resign') return s;
  if (rackValues) {
    s.s[0] -= rackValue(s.r[0]);
    s.s[1] -= rackValue(s.r[1]);
  }
  s.x = s.s[0] > s.s[1] ? '0' : (s.s[1] > s.s[0] ? '1' : 'd');
  return s;
}

function occupied(g, r, c) { return r >= 0 && r < SIZE && c >= 0 && c < SIZE && g[r * SIZE + c] !== '.'; }

// The whole word that runs through a square in a direction: where it starts and what it says.
function runThrough(g, r, c, dr, dc) {
  while (occupied(g, r - dr, c - dc)) { r -= dr; c -= dc; }
  var text = '', length = 0, sr = r, sc = c;
  while (occupied(g, r, c)) { text += g[r * SIZE + c]; length++; r += dr; c += dc; }
  return { r: sr, c: sc, length: length, text: text };
}

function scoreRun(g, run, dr, dc, fresh) {
  var total = 0, mult = 1, r = run.r, c = run.c;
  for (var i = 0; i < run.length; i++) {
    var idx = r * SIZE + c, ch = g[idx], v = ch >= 'a' ? 0 : VALUE[ch];
    if (fresh[idx]) {
      var p = PREMIUM[idx];
      if (p === 'd') v *= 2; else if (p === 't') v *= 3; else if (p === '2') mult *= 2; else if (p === '3') mult *= 3;
    }
    total += v;
    r += dr; c += dc;
  }
  return total * mult;
}

function removeTile(rack, tile) {
  var i = rack.indexOf(tile);
  return i < 0 ? null : rack.substr(0, i) + rack.substr(i + 1);
}

function apply(state, move, actor) {
  var s = parse(state);
  if (s.x !== null) return null;
  var seat = seatOf(s, actor);
  if (seat < 0) return null;
  if (move === 'resign') {
    if (s.p[1] === null && seat !== 0) return null;
    s.x = seat === 0 ? '1' : '0';
    s.y = 'resign';
    return write(s);
  }
  if (s.t !== seat) return null;
  var m, rack = s.r[seat], i;
  if (move === 'pass') {
    s.z++;
    s.l = [];
  } else if ((m = /^swap ([A-Z?]{1,7})$/.exec(move)) !== null) {
    if (s.q.length < 7) return null;
    var back = m[1], drawn = '';
    for (i = 0; i < back.length; i++) {
      rack = removeTile(rack, back.charAt(i));
      if (rack === null) return null;
    }
    drawn = s.q.substr(0, back.length);
    s.q = s.q.substr(back.length) + back;
    s.r[seat] = rack + drawn;
    s.z++;
    s.l = [];
  } else if ((m = /^([a-o])(\d{1,2})([>v])([A-Za-z]{1,15})$/.exec(move)) !== null) {
    var col = m[1].charCodeAt(0) - 97, row = parseInt(m[2], 10) - 1, word = m[4];
    var dr = m[3] === 'v' ? 1 : 0, dc = m[3] === '>' ? 1 : 0;
    if (row < 0 || row >= SIZE) return null;
    if (row + dr * (word.length - 1) >= SIZE || col + dc * (word.length - 1) >= SIZE) return null;
    if (occupied(s.g, row - dr, col - dc) || occupied(s.g, row + dr * word.length, col + dc * word.length)) return null;
    var g = s.g.slice(), fresh = {}, placed = [], r = row, c = col;
    for (i = 0; i < word.length; i++) {
      var idx = r * SIZE + c, ch = word.charAt(i), there = s.g[idx];
      if (there !== '.') {
        if (there.toUpperCase() !== ch.toUpperCase()) return null;
      } else {
        rack = removeTile(rack, ch >= 'a' ? '?' : ch);
        if (rack === null) return null;
        g[idx] = ch;
        fresh[idx] = true;
        placed.push(idx);
      }
      r += dr; c += dc;
    }
    if (placed.length === 0) return null;
    // The words made: the one along the play (when longer than a letter) and one across it for each new tile.
    var main = runThrough(g, row, col, dr, dc), score = 0, made = 0, linked = false;
    if (main.length >= 2) { score += scoreRun(g, main, dr, dc, fresh); made++; }
    for (i = 0; i < placed.length; i++) {
      var pr = Math.floor(placed[i] / SIZE), pc = placed[i] % SIZE;
      var cross = runThrough(g, pr, pc, dc, dr);
      if (cross.length >= 2) { score += scoreRun(g, cross, dc, dr, fresh); made++; }
      if (occupied(s.g, pr - 1, pc) || occupied(s.g, pr + 1, pc) || occupied(s.g, pr, pc - 1) || occupied(s.g, pr, pc + 1)) linked = true;
    }
    if (made === 0) return null;
    var first = true;
    for (i = 0; i < 225; i++) if (s.g[i] !== '.') { first = false; break; }
    if (first) { if (!fresh[CENTER]) return null; }
    else if (!linked) return null;
    if (placed.length === 7) score += 50;
    s.g = g;
    var take = Math.min(placed.length, s.q.length);
    s.r[seat] = rack + s.q.substr(0, take);
    s.q = s.q.substr(take);
    s.s[seat] += score;
    s.z = 0;
    s.l = placed;
  } else {
    return null;
  }
  if (s.t === 1 && s.p[1] === null) s.p[1] = actor;
  s.t = 1 - seat;
  s.n++;
  if (s.r[seat].length === 0) {
    // Someone is out: the others' tiles count against them and for the one who went out.
    var others = rackValue(s.r[1 - seat]);
    s.s[seat] += others;
    s.s[1 - seat] -= others;
    return write(finish(s, 'out', false));
  }
  if (s.z >= 6) return write(finish(s, 'passes', true));
  return write(s);
}

function outcome(state) {
  var s = parse(state);
  return JSON.stringify({ over: s.x !== null, players: [s.p[0], s.p[1]], winner: s.x === '0' ? s.p[0] : (s.x === '1' ? s.p[1] : null) });
}

function startWords(init, by) { return by + ' started a game of Scrabble. This version of Yaparr cannot play it.'; }

// ----- what is drawn, and what a tap means -----

var BLANK_NOTE = '!';

function readSelection(text) {
  var list = JSON.parse(text || '[]'), sel = { swap: false, pick: -1, letter: '', placed: [], picks: {}, note: '' }, i, e, m;
  for (i = 0; i < list.length; i++) {
    e = list[i];
    if (e === 'm:swap') sel.swap = true;
    else if ((m = /^x(\d)$/.exec(e)) !== null) sel.picks[+m[1]] = true;
    else if ((m = /^s(\d)(?::([A-Z]))?$/.exec(e)) !== null) { sel.pick = +m[1]; sel.letter = m[2] || ''; }
    else if ((m = /^p(\d+):(\d)(?::([A-Z]))?$/.exec(e)) !== null) sel.placed.push({ sq: +m[1], i: +m[2], letter: m[3] || '' });
    else if (e.charAt(0) === BLANK_NOTE) sel.note = e.substr(1);
  }
  return sel;
}

function writeSelection(sel) {
  var out = [], i, k;
  if (sel.swap) out.push('m:swap');
  if (sel.pick >= 0) out.push('s' + sel.pick + (sel.letter ? ':' + sel.letter : ''));
  for (i = 0; i < sel.placed.length; i++) out.push('p' + sel.placed[i].sq + ':' + sel.placed[i].i + (sel.placed[i].letter ? ':' + sel.placed[i].letter : ''));
  for (k = 0; k < 7; k++) if (sel.picks[k]) out.push('x' + k);
  if (sel.note) out.push(BLANK_NOTE + sel.note);
  return out;
}

function placedAt(sel, sq) {
  for (var i = 0; i < sel.placed.length; i++) if (sel.placed[i].sq === sq) return i;
  return -1;
}
function usedIndex(sel, i) {
  for (var k = 0; k < sel.placed.length; k++) if (sel.placed[k].i === i) return true;
  return false;
}

function words(s, viewer, seat, note) {
  var me = seat >= 0 ? s.s[seat] : 0, them = seat >= 0 ? s.s[1 - seat] : 0;
  if (s.x !== null) {
    var base = s.y === 'resign' ? 'Resigned. ' : (s.y === 'passes' ? 'Six turns in a row with no points. ' : 'All the tiles are used. ');
    if (s.x === 'd') return base + 'A draw, ' + s.s[0] + ' to ' + s.s[1];
    if (seat < 0) return base + 'Player ' + (s.x === '0' ? '1' : '2') + ' wins, ' + s.s[0] + ' to ' + s.s[1];
    return base + (String(seat) === s.x ? 'You win, ' : 'You lose, ') + me + ' to ' + them;
  }
  var text;
  if (seat < 0) text = 'Player 1 ' + s.s[0] + ', player 2 ' + s.s[1] + '. ' + (s.t === 0 ? 'Player 1' : 'Player 2') + ' to play.';
  else text = (s.t === seat ? 'Your move' : 'Their move') + '. You ' + me + ', them ' + them + '.';
  text += ' ' + s.q.length + ' in the bag.';
  if (note) text += ' ' + note;
  return text;
}

function view(state, selection, viewer) {
  var s = parse(state), sel = readSelection(selection), cells = [], i, k;
  var seat = seatOf(s, viewer), over = s.x !== null;
  var mine = !over && seat >= 0 && s.t === seat;
  var rack = seat >= 0 ? s.r[seat] : '';
  var last = {}, pend = {};
  for (i = 0; i < s.l.length; i++) last[s.l[i]] = true;
  for (i = 0; i < sel.placed.length; i++) pend[sel.placed[i].sq] = sel.placed[i];
  var picking = mine && !sel.swap && sel.pick >= 0 && rack.charAt(sel.pick) === '?' && sel.letter === '';
  for (i = 0; i < 225; i++) {
    var ch = s.g[i], shade, text = '', tappable = false;
    if (ch !== '.') {
      shade = last[i] ? 'last' : 'tile';
      text = ch;
    } else if (pend[i]) {
      shade = 'pending';
      var q = pend[i];
      text = q.letter ? q.letter.toLowerCase() : rack.charAt(q.i);
      tappable = mine;
    } else {
      var p = PREMIUM[i];
      shade = p === '3' ? 'tw' : (p === '2' ? 'dw' : (p === 't' ? 'tl' : (p === 'd' ? 'dl' : 'empty')));
      if (i === CENTER) text = '\u2605';
      tappable = mine && !sel.swap && sel.pick >= 0 && !picking;
    }
    cells.push({ id: 'b' + i, text: text, shade: shade, ink: '', selected: false, tappable: tappable });
  }
  if (picking) {
    for (k = 0; k < 30; k++) {
      var letter = k < 26 ? String.fromCharCode(65 + k) : '';
      cells.push({ id: letter ? 'L' + letter : 'n' + k, text: letter, shade: letter ? 'rack' : 'none', ink: '', selected: false, tappable: letter !== '' });
    }
  } else {
    for (k = 0; k < 15; k++) {
      var slot = k - 4, tile = slot >= 0 && slot < rack.length ? rack.charAt(slot) : '';
      var gone = tile !== '' && usedIndex(sel, slot);
      if (tile === '' || gone) {
        cells.push({ id: 'n' + k, text: '', shade: 'none', ink: '', selected: false, tappable: false });
      } else {
        cells.push({
          id: 'r' + slot, text: tile === '?' ? '\u25A1' : tile, shade: 'rack', ink: '',
          selected: sel.swap ? !!sel.picks[slot] : sel.pick === slot, tappable: mine
        });
      }
    }
  }
  var buttons = [];
  if (mine && sel.swap) {
    var n = 0;
    for (k = 0; k < 7; k++) if (sel.picks[k]) n++;
    if (n > 0) buttons.push({ id: '!doswap', text: 'Swap ' + n });
    buttons.push({ id: '!cancel', text: 'Cancel' });
  } else if (mine) {
    if (sel.placed.length > 0) { buttons.push({ id: '!play', text: 'Play' }); buttons.push({ id: '!recall', text: 'Recall' }); }
    if (s.q.length >= 7) buttons.push({ id: '!swap', text: 'Swap' });
    buttons.push({ id: '!pass', text: 'Pass' });
  }
  if (!over && seat >= 0) buttons.push({ id: '!resign', text: 'Resign' });
  return JSON.stringify({ status: words(s, viewer, seat, sel.note), over: over, columns: 15, cells: cells, buttons: buttons });
}

// The move that the tiles put on the board make, or a note saying what is wrong with them.
function buildPlay(s, rack, sel) {
  var list = sel.placed, i, rows = {}, cols = {}, nr = 0, nc = 0;
  for (i = 0; i < list.length; i++) {
    var r = Math.floor(list[i].sq / SIZE), c = list[i].sq % SIZE;
    if (!rows[r]) { rows[r] = true; nr++; }
    if (!cols[c]) { cols[c] = true; nc++; }
  }
  var across;
  if (list.length === 1) {
    var r0 = Math.floor(list[0].sq / SIZE), c0 = list[0].sq % SIZE;
    across = occupied(s.g, r0, c0 - 1) || occupied(s.g, r0, c0 + 1) || !(occupied(s.g, r0 - 1, c0) || occupied(s.g, r0 + 1, c0));
  } else if (nr === 1) across = true;
  else if (nc === 1) across = false;
  else return { note: 'The tiles have to be in one row or one column.' };
  var dr = across ? 0 : 1, dc = across ? 1 : 0;
  var sr = Math.floor(list[0].sq / SIZE), sc = list[0].sq % SIZE, er = sr, ec = sc;
  for (i = 0; i < list.length; i++) {
    var pr = Math.floor(list[i].sq / SIZE), pc = list[i].sq % SIZE;
    if (pr < sr || pc < sc) { sr = pr; sc = pc; }
    if (pr > er || pc > ec) { er = pr; ec = pc; }
  }
  while (occupied(s.g, sr - dr, sc - dc)) { sr -= dr; sc -= dc; }
  while (occupied(s.g, er + dr, ec + dc)) { er += dr; ec += dc; }
  var text = '', r2 = sr, c2 = sc;
  while (r2 <= er && c2 <= ec) {
    var sq = r2 * SIZE + c2, at = placedAt(sel, sq);
    if (s.g[sq] !== '.') text += s.g[sq].toUpperCase();
    else if (at >= 0) text += sel.placed[at].letter ? sel.placed[at].letter.toLowerCase() : rack.charAt(sel.placed[at].i);
    else return { note: 'There is a gap in the word.' };
    r2 += dr; c2 += dc;
  }
  return { move: String.fromCharCode(97 + sc) + (sr + 1) + (across ? '>' : 'v') + text };
}

function tap(state, selection, cell, viewer) {
  var s = parse(state), sel = readSelection(selection), seat = seatOf(s, viewer);
  function reply(sel2, move) { return JSON.stringify({ selection: writeSelection(sel2), move: move || null }); }
  function clean() { return { swap: false, pick: -1, letter: '', placed: [], picks: {}, note: '' }; }
  sel.note = '';
  if (s.x !== null || seat < 0) return reply(clean());
  if (cell === '!resign') return reply(clean(), apply(state, 'resign', viewer) === null ? null : 'resign');
  if (s.t !== seat) return reply(clean());
  var rack = s.r[seat], m, i;
  if (cell === '!pass') return reply(clean(), 'pass');
  if (cell === '!swap') { var sw = clean(); sw.swap = true; return reply(sw); }
  if (cell === '!cancel') return reply(clean());
  if (cell === '!recall') { sel.placed = []; sel.pick = -1; sel.letter = ''; return reply(sel); }
  if (cell === '!doswap') {
    var letters = '';
    for (i = 0; i < rack.length; i++) if (sel.picks[i]) letters += rack.charAt(i);
    if (letters === '') return reply(sel);
    if (apply(state, 'swap ' + letters, viewer) === null) { sel.note = 'The bag has too few tiles to swap.'; return reply(sel); }
    return reply(clean(), 'swap ' + letters);
  }
  if (cell === '!play') {
    if (sel.placed.length === 0) return reply(sel);
    var built = buildPlay(s, rack, sel);
    if (built.note) { sel.note = built.note; return reply(sel); }
    if (apply(state, built.move, viewer) === null) {
      sel.note = 'That is not a play: the first word goes through the star, later ones touch a word already there, and every tile has to come from your rack.';
      return reply(sel);
    }
    return reply(clean(), built.move);
  }
  if ((m = /^r(\d)$/.exec(cell)) !== null) {
    var idx = +m[1];
    if (idx >= rack.length) return reply(sel);
    if (sel.swap) { if (sel.picks[idx]) delete sel.picks[idx]; else sel.picks[idx] = true; return reply(sel); }
    if (usedIndex(sel, idx)) return reply(sel);
    if (sel.pick === idx) { sel.pick = -1; sel.letter = ''; } else { sel.pick = idx; sel.letter = ''; }
    return reply(sel);
  }
  if ((m = /^L([A-Z])$/.exec(cell)) !== null) {
    if (sel.pick >= 0 && rack.charAt(sel.pick) === '?') sel.letter = m[1];
    return reply(sel);
  }
  if ((m = /^b(\d+)$/.exec(cell)) !== null) {
    var sq = +m[1], at = placedAt(sel, sq);
    if (at >= 0) { sel.placed.splice(at, 1); return reply(sel); }
    if (sq >= 225 || s.g[sq] !== '.' || sel.swap || sel.pick < 0) return reply(sel);
    var tile = rack.charAt(sel.pick);
    if (tile === '?' && sel.letter === '') return reply(sel);
    sel.placed.push({ sq: sq, i: sel.pick, letter: tile === '?' ? sel.letter : '' });
    sel.pick = -1;
    sel.letter = '';
    return reply(sel);
  }
  return reply(sel);
}
