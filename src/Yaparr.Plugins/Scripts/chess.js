// Chess, as a Yaparr plugin. It runs in the sandbox (see docs/plugins.md): it has no clock, no randomness, no files and no network, and only the functions at the bottom are called.
//
// The state is a JSON string:
//   b  the board, 64 characters from a8 to h1 (. is empty; PNBRQK are white, pnbrqk black)
//   t  whose turn it is, "w" or "b"
//   c  the castling that is still possible, as a subset of "KQkq"
//   e  the square a pawn can be taken on by en passant (an index into b), or -1
//   h  moves since a pawn moved or a piece was taken (for the fifty-move rule)
//   n  the number of the move
//   w  the account that plays white (the one who started the game)
//   k  the account that plays black, or null until someone makes the first move for black
//   r  the result: null while playing, else "1-0", "0-1" or "1/2-1/2"
//   y  why it ended: "checkmate", "resign", "stalemate", "repetition", "fifty", "material"
//   l  the last move as [from, to], or null
//   p  hashes of the positions so far (for repetition)
//
// A move is "e2e4"; a pawn that reaches the last row adds the piece ("e7e8q"); "resign" gives up.
'use strict';

var Id = 'chess';
var Title = 'Chess';

var FILES = 'abcdefgh';
var KN = [[-2, -1], [-2, 1], [-1, -2], [-1, 2], [1, -2], [1, 2], [2, -1], [2, 1]];
var KG = [[-1, -1], [-1, 0], [-1, 1], [0, -1], [0, 1], [1, -1], [1, 0], [1, 1]];
var BD = [[-1, -1], [-1, 1], [1, -1], [1, 1]];
var RD = [[-1, 0], [1, 0], [0, -1], [0, 1]];
var START = 'rnbqkbnrpppppppp................................PPPPPPPPRNBQKBNR';

function sqName(i) { return FILES.charAt(i & 7) + (8 - (i >> 3)); }
function sqIndex(n) {
  if (typeof n !== 'string' || n.length !== 2) return -1;
  var f = FILES.indexOf(n.charAt(0)), r = n.charCodeAt(1) - 48;
  return f < 0 || r < 1 || r > 8 ? -1 : (8 - r) * 8 + f;
}
function colorOf(p) { return p === '.' ? '' : (p >= 'A' && p <= 'Z' ? 'w' : 'b'); }
function other(side) { return side === 'w' ? 'b' : 'w'; }

// Whether the square sq is attacked by a piece of the side "by".
function attacked(b, sq, by) {
  var r = sq >> 3, c = sq & 7, i, rr, cc, p, d;
  var pr = by === 'w' ? r + 1 : r - 1, pawn = by === 'w' ? 'P' : 'p';
  if (pr >= 0 && pr < 8) {
    if (c > 0 && b[pr * 8 + c - 1] === pawn) return true;
    if (c < 7 && b[pr * 8 + c + 1] === pawn) return true;
  }
  var knight = by === 'w' ? 'N' : 'n', king = by === 'w' ? 'K' : 'k';
  for (i = 0; i < 8; i++) {
    rr = r + KN[i][0]; cc = c + KN[i][1];
    if (rr >= 0 && rr < 8 && cc >= 0 && cc < 8 && b[rr * 8 + cc] === knight) return true;
    rr = r + KG[i][0]; cc = c + KG[i][1];
    if (rr >= 0 && rr < 8 && cc >= 0 && cc < 8 && b[rr * 8 + cc] === king) return true;
  }
  var bishop = by === 'w' ? 'B' : 'b', rook = by === 'w' ? 'R' : 'r', queen = by === 'w' ? 'Q' : 'q';
  for (d = 0; d < 4; d++) {
    rr = r + BD[d][0]; cc = c + BD[d][1];
    while (rr >= 0 && rr < 8 && cc >= 0 && cc < 8) {
      p = b[rr * 8 + cc];
      if (p !== '.') { if (p === bishop || p === queen) return true; break; }
      rr += BD[d][0]; cc += BD[d][1];
    }
    rr = r + RD[d][0]; cc = c + RD[d][1];
    while (rr >= 0 && rr < 8 && cc >= 0 && cc < 8) {
      p = b[rr * 8 + cc];
      if (p !== '.') { if (p === rook || p === queen) return true; break; }
      rr += RD[d][0]; cc += RD[d][1];
    }
  }
  return false;
}

function kingSquare(b, side) {
  var k = side === 'w' ? 'K' : 'k';
  for (var i = 0; i < 64; i++) if (b[i] === k) return i;
  return -1;
}

function inCheck(b, side) {
  var k = kingSquare(b, side);
  return k >= 0 && attacked(b, k, other(side));
}

// Every move the side to move could make if it did not matter whether its king is left in check.
function pseudo(s) {
  var b = s.b, side = s.t, out = [], sq, p, lower, r, c, i, t, d, rr, cc, q;
  function pawnMove(f, to) {
    var last = side === 'w' ? 0 : 7;
    if ((to >> 3) === last) { out.push({ f: f, t: to, pr: 'q' }); out.push({ f: f, t: to, pr: 'r' }); out.push({ f: f, t: to, pr: 'b' }); out.push({ f: f, t: to, pr: 'n' }); }
    else out.push({ f: f, t: to, pr: '' });
  }
  for (sq = 0; sq < 64; sq++) {
    p = b[sq];
    if (p === '.' || colorOf(p) !== side) continue;
    lower = p.toLowerCase(); r = sq >> 3; c = sq & 7;
    if (lower === 'p') {
      var dir = side === 'w' ? -1 : 1, startRow = side === 'w' ? 6 : 1, r1 = r + dir;
      if (r1 >= 0 && r1 < 8) {
        if (b[r1 * 8 + c] === '.') {
          pawnMove(sq, r1 * 8 + c);
          if (r === startRow && b[(r + 2 * dir) * 8 + c] === '.') out.push({ f: sq, t: (r + 2 * dir) * 8 + c, pr: '', dbl: true });
        }
        for (i = -1; i <= 1; i += 2) {
          cc = c + i;
          if (cc < 0 || cc > 7) continue;
          t = r1 * 8 + cc;
          if (b[t] !== '.' && colorOf(b[t]) !== side) pawnMove(sq, t);
          else if (t === s.e && b[t] === '.') out.push({ f: sq, t: t, pr: '', ep: true });
        }
      }
    } else if (lower === 'n' || lower === 'k') {
      var steps = lower === 'n' ? KN : KG;
      for (i = 0; i < 8; i++) {
        rr = r + steps[i][0]; cc = c + steps[i][1];
        if (rr < 0 || rr > 7 || cc < 0 || cc > 7) continue;
        t = rr * 8 + cc;
        if (b[t] === '.' || colorOf(b[t]) !== side) out.push({ f: sq, t: t, pr: '' });
      }
    } else {
      for (d = 0; d < 4; d++) {
        for (q = 0; q < 2; q++) {
          if (q === 0 && lower === 'r') continue;       // a rook goes straight only
          if (q === 1 && lower === 'b') continue;       // a bishop goes diagonally only
          var dirs = q === 0 ? BD : RD;
          rr = r + dirs[d][0]; cc = c + dirs[d][1];
          while (rr >= 0 && rr < 8 && cc >= 0 && cc < 8) {
            t = rr * 8 + cc;
            if (b[t] === '.') out.push({ f: sq, t: t, pr: '' });
            else { if (colorOf(b[t]) !== side) out.push({ f: sq, t: t, pr: '' }); break; }
            rr += dirs[d][0]; cc += dirs[d][1];
          }
        }
      }
    }
  }
  // Castling: the king and rook have not moved, nothing is between them, and the king does not start in, cross or end on an attacked square.
  var foe = other(side);
  if (side === 'w' && b[60] === 'K') {
    if (s.c.indexOf('K') >= 0 && b[63] === 'R' && b[61] === '.' && b[62] === '.' && !attacked(b, 60, foe) && !attacked(b, 61, foe) && !attacked(b, 62, foe)) out.push({ f: 60, t: 62, pr: '', cs: 'K' });
    if (s.c.indexOf('Q') >= 0 && b[56] === 'R' && b[57] === '.' && b[58] === '.' && b[59] === '.' && !attacked(b, 60, foe) && !attacked(b, 59, foe) && !attacked(b, 58, foe)) out.push({ f: 60, t: 58, pr: '', cs: 'Q' });
  } else if (side === 'b' && b[4] === 'k') {
    if (s.c.indexOf('k') >= 0 && b[7] === 'r' && b[5] === '.' && b[6] === '.' && !attacked(b, 4, foe) && !attacked(b, 5, foe) && !attacked(b, 6, foe)) out.push({ f: 4, t: 6, pr: '', cs: 'K' });
    if (s.c.indexOf('q') >= 0 && b[0] === 'r' && b[1] === '.' && b[2] === '.' && b[3] === '.' && !attacked(b, 4, foe) && !attacked(b, 3, foe) && !attacked(b, 2, foe)) out.push({ f: 4, t: 2, pr: '', cs: 'Q' });
  }
  return out;
}

function dropRights(c, letters) {
  var out = '';
  for (var i = 0; i < c.length; i++) if (letters.indexOf(c.charAt(i)) < 0) out += c.charAt(i);
  return out;
}

// The position after a move (the state it is made on is not changed).
function make(s, m) {
  var b = s.b.slice(), p = b[m.f], taken = b[m.t], side = s.t, c = s.c;
  b[m.t] = p; b[m.f] = '.';
  if (m.ep) { b[m.t + (side === 'w' ? 8 : -8)] = '.'; taken = 'x'; }
  if (m.pr) b[m.t] = side === 'w' ? m.pr.toUpperCase() : m.pr;
  if (m.cs === 'K') { if (side === 'w') { b[63] = '.'; b[61] = 'R'; } else { b[7] = '.'; b[5] = 'r'; } }
  if (m.cs === 'Q') { if (side === 'w') { b[56] = '.'; b[59] = 'R'; } else { b[0] = '.'; b[3] = 'r'; } }
  if (p === 'K') c = dropRights(c, 'KQ');
  if (p === 'k') c = dropRights(c, 'kq');
  if (m.f === 63 || m.t === 63) c = dropRights(c, 'K');
  if (m.f === 56 || m.t === 56) c = dropRights(c, 'Q');
  if (m.f === 7 || m.t === 7) c = dropRights(c, 'k');
  if (m.f === 0 || m.t === 0) c = dropRights(c, 'q');
  return {
    b: b, t: other(side), c: c, e: m.dbl ? (m.f + m.t) >> 1 : -1,
    h: (p === 'P' || p === 'p' || taken !== '.') ? 0 : s.h + 1, n: side === 'b' ? s.n + 1 : s.n,
    w: s.w, k: s.k, r: null, y: '', l: [m.f, m.t], p: s.p
  };
}

function legal(s) {
  var all = pseudo(s), out = [];
  for (var i = 0; i < all.length; i++) {
    var next = make(s, all[i]);
    if (!inCheck(next.b, s.t)) out.push(all[i]);
  }
  return out;
}

// What counts for repetition: the pieces, whose turn, the castling and an en passant capture that could really be made.
function hash(s) {
  var text = s.b.join('') + s.t + s.c, ep = -1;
  if (s.e >= 0) {
    var r = s.e >> 3, c = s.e & 7, pawn = s.t === 'w' ? 'P' : 'p', row = s.t === 'w' ? r + 1 : r - 1;
    if (row >= 0 && row < 8 && ((c > 0 && s.b[row * 8 + c - 1] === pawn) || (c < 7 && s.b[row * 8 + c + 1] === pawn))) ep = s.e;
  }
  text += ep;
  var h = 2166136261;
  for (var i = 0; i < text.length; i++) { h ^= text.charCodeAt(i); h = (h * 16777619) >>> 0; }
  return h.toString(16);
}

function insufficient(b) {
  var minors = 0;
  for (var i = 0; i < 64; i++) {
    var p = b[i];
    if (p === '.' || p === 'K' || p === 'k') continue;
    if (p === 'N' || p === 'n' || p === 'B' || p === 'b') minors++;
    else return false;
  }
  return minors <= 1;
}

// Says how the game stands after a move was made: it may have ended.
function judge(s) {
  var moves = legal(s);
  if (moves.length === 0) {
    if (inCheck(s.b, s.t)) { s.r = s.t === 'w' ? '0-1' : '1-0'; s.y = 'checkmate'; }
    else { s.r = '1/2-1/2'; s.y = 'stalemate'; }
  } else if (insufficient(s.b)) { s.r = '1/2-1/2'; s.y = 'material'; }
  else if (s.h >= 100) { s.r = '1/2-1/2'; s.y = 'fifty'; }
  else {
    var now = s.p[s.p.length - 1], seen = 0;
    for (var i = 0; i < s.p.length; i++) if (s.p[i] === now) seen++;
    if (seen >= 3) { s.r = '1/2-1/2'; s.y = 'repetition'; }
  }
  return s;
}

function parse(text) {
  var s = JSON.parse(text);
  if (typeof s.b === 'string') s.b = s.b.split('');
  return s;
}
function write(s) {
  return JSON.stringify({ b: s.b.join(''), t: s.t, c: s.c, e: s.e, h: s.h, n: s.n, w: s.w, k: s.k, r: s.r, y: s.y, l: s.l, p: s.p });
}

// init is empty (the one who starts plays white) or {"w": account}: that account plays white and the one who starts plays black (a rematch, with the sides swapped).
function begin(init, host) {
  var white = host, black = null;
  if (init !== '' && init !== '{}') {
    var o;
    try { o = JSON.parse(init); } catch (e) { return null; }
    if (!o || typeof o.w !== 'string' || o.w === '' || o.w === host || o.w.length > 200) return null;
    white = o.w; black = host;
  }
  var s = { b: START.split(''), t: 'w', c: 'KQkq', e: -1, h: 0, n: 1, w: white, k: black, r: null, y: '', l: null, p: [] };
  s.p.push(hash(s));
  return write(s);
}

function apply(state, move, actor) {
  var s = parse(state);
  if (s.r) return null;
  if (move === 'resign') {
    if (actor === s.w) { s.r = '0-1'; s.y = 'resign'; }
    else if (actor === s.k) { s.r = '1-0'; s.y = 'resign'; }
    else return null;
    return write(s);
  }
  var claims = false;
  if (s.t === 'w') { if (actor !== s.w) return null; }
  else if (s.k === null) { if (actor === s.w) return null; claims = true; }
  else if (actor !== s.k) return null;
  if (!/^[a-h][1-8][a-h][1-8][qrbn]?$/.test(move)) return null;
  var from = sqIndex(move.substr(0, 2)), to = sqIndex(move.substr(2, 2)), pr = move.length === 5 ? move.charAt(4) : '', moves = legal(s), found = null;
  for (var i = 0; i < moves.length; i++) {
    var m = moves[i];
    if (m.f === from && m.t === to && (m.pr === pr || (pr === '' && m.pr === 'q'))) { found = m; break; }
  }
  if (!found) return null;
  var next = make(s, found);
  if (claims) next.k = actor;
  next.p = s.p.concat([hash(next)]);
  return write(judge(next));
}

// White is drawn hollow and black solid, so the two read apart on both colours of square.
var GLYPH_W = { k: '\u2654', q: '\u2655', r: '\u2656', b: '\u2657', n: '\u2658', p: '\u2659' };
var GLYPH_B = { k: '\u265A', q: '\u265B', r: '\u265C', b: '\u265D', n: '\u265E', p: '\u265F' };

function myTurn(s, viewer) {
  if (s.r) return false;
  if (s.t === 'w') return viewer === s.w;
  return s.k === null ? viewer !== s.w : viewer === s.k;
}

function words(s, viewer) {
  var side = viewer === s.w ? 'White' : (viewer === s.k ? 'Black' : '');
  if (s.r) {
    var who = s.r === '1-0' ? 'White' : 'Black';
    if (s.y === 'checkmate') return 'Checkmate - ' + who + ' wins';
    if (s.y === 'resign') return (s.r === '1-0' ? 'Black' : 'White') + ' resigned - ' + who + ' wins';
    if (s.y === 'stalemate') return 'Stalemate - a draw';
    if (s.y === 'repetition') return 'The same position three times - a draw';
    if (s.y === 'fifty') return 'Fifty moves with no capture or pawn move - a draw';
    return 'Not enough pieces left to win - a draw';
  }
  var text = inCheck(s.b, s.t) ? 'Check. ' : '';
  if (myTurn(s, viewer)) text += s.t === 'b' && s.k === null ? 'Your move - you take the black pieces' : 'Your move';
  else text += (s.t === 'w' ? 'White' : 'Black') + ' to move';
  if (side !== '') text += ' (you play ' + side.toLowerCase() + ')';
  else if (s.k === null) text += ' (waiting for a second player)';
  else text += ' (watching)';
  return text;
}

function view(state, selection, viewer) {
  var s = parse(state), sel = JSON.parse(selection || '[]'), cells = [], i, j;
  var flip = viewer === s.k;
  var mine = myTurn(s, viewer), moves = mine ? legal(s) : [], from = sel.length === 1 ? sqIndex(sel[0]) : -1;
  var origins = {}, targets = {};
  for (i = 0; i < moves.length; i++) {
    origins[moves[i].f] = true;
    if (moves[i].f === from) targets[moves[i].t] = true;
  }
  for (j = 0; j < 64; j++) {
    i = flip ? 63 - j : j;
    var p = s.b[i], light = (((i >> 3) + (i & 7)) & 1) === 0, shade = light ? 'light' : 'dark';
    if (s.l && (s.l[0] === i || s.l[1] === i)) shade = 'last';
    if (targets[i]) shade = 'hint';
    cells.push({
      id: sqName(i), text: p === '.' ? '' : (colorOf(p) === 'w' ? GLYPH_W : GLYPH_B)[p.toLowerCase()] + '\uFE0E', shade: shade, ink: '',
      selected: i === from, tappable: mine && (origins[i] === true || targets[i] === true)
    });
  }
  var buttons = [];
  if (!s.r && (viewer === s.w || viewer === s.k)) buttons.push({ id: '!resign', text: 'Resign' });
  if (s.r && s.w && s.k && (viewer === s.w || viewer === s.k)) buttons.push({ id: '!rematch', text: 'Rematch' });
  return JSON.stringify({ status: words(s, viewer), over: !!s.r, columns: 8, cells: cells, buttons: buttons });
}

// How it ended, for the record against an opponent; the players are not known until black has moved.
function outcome(state) {
  var s = parse(state);
  return JSON.stringify({ over: !!s.r, players: [s.w, s.k], winner: s.r === '1-0' ? s.w : (s.r === '0-1' ? s.k : null) });
}

function tap(state, selection, cell, viewer) {
  var s = parse(state), sel = JSON.parse(selection || '[]');
  // A rematch, with the sides swapped: the one who started (white now) is black next, so whoever taps starts a game in which the other plays white.
  if (cell === '!rematch') {
    if (!s.r || !s.w || !s.k || (viewer !== s.w && viewer !== s.k)) return JSON.stringify({ selection: [], move: null });
    return JSON.stringify({ selection: [], move: null, start: viewer === s.k ? '' : JSON.stringify({ w: s.k }) });
  }
  if (cell === '!resign') return JSON.stringify({ selection: [], move: apply(state, 'resign', viewer) === null ? null : 'resign' });
  if (!myTurn(s, viewer)) return JSON.stringify({ selection: [], move: null });
  var sq = sqIndex(cell), moves = legal(s), i, own = false;
  if (sq < 0) return JSON.stringify({ selection: [], move: null });
  for (i = 0; i < moves.length; i++) if (moves[i].f === sq) own = true;
  if (sel.length === 1) {
    var from = sqIndex(sel[0]);
    if (sq === from) return JSON.stringify({ selection: [], move: null });
    for (i = 0; i < moves.length; i++) {
      if (moves[i].f === from && moves[i].t === sq) {
        return JSON.stringify({ selection: [], move: sqName(from) + sqName(sq) + (moves[i].pr === '' ? '' : 'q') });
      }
    }
  }
  return JSON.stringify({ selection: own ? [cell] : [], move: null });
}

function startWords(init, by) { return '\u265F ' + by + ' started a game of chess. This version of Yaparr cannot play it.'; }

// For the tests: the number of positions that can be reached in depth moves from a position written the way FEN writes it.
function perft(fen, depth) {
  var parts = fen.split(' '), rows = parts[0].split('/'), b = [], i;
  for (i = 0; i < 8; i++) for (var k = 0; k < rows[i].length; k++) {
    var ch = rows[i].charAt(k);
    if (ch >= '1' && ch <= '8') for (var z = 0; z < +ch; z++) b.push('.'); else b.push(ch);
  }
  var s = { b: b, t: parts[1], c: parts[2] === '-' ? '' : parts[2], e: parts[3] === '-' ? -1 : sqIndex(parts[3]), h: 0, n: 1, w: 'a', k: 'b', r: null, y: '', l: null, p: [] };
  return count(s, depth);
}
function count(s, depth) {
  if (depth === 0) return 1;
  var moves = legal(s), total = 0;
  if (depth === 1) return moves.length;
  for (var i = 0; i < moves.length; i++) total += count(make(s, moves[i]), depth - 1);
  return total;
}
