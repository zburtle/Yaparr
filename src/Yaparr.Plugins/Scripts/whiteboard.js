// A whiteboard, as a Yaparr plugin: everyone in a room or a chat draws on the same page. It runs in the sandbox (see docs/plugins.md).
//
// It is a shared activity (Shared = true): there is no turn and no chain of moves. Every stroke counts, in the order of the times they were sent.
//
// The state is a JSON string:
//   h  the account that started it (the only one who may clear the page)
//   u  the accounts that have drawn, in the order they first did (a stroke names its account by its place in this list)
//   s  the strokes, oldest first, each [account number, colour letter, width digit, points]; the points are 4 characters each: x and y in base 36, two characters each
//      (x from 0 to 1000, y from 0 to 750)
//
// A move is "sk3" followed by points (a stroke in colour k, width 3), "undo" (takes back your last stroke) or "clear" (the one who started it only).
'use strict';

var Id = 'whiteboard';
var Title = 'Whiteboard';
var Shared = true;

var WIDTH = 1000, HEIGHT = 750, MAX_STROKES = 400, MAX_ACCOUNTS = 100;
var COLOURS = { k: '#111111', r: '#d62828', b: '#1d4ed8', g: '#16a34a', w: '#ffffff' };
var NAMES = { k: 'Black', r: 'Red', b: 'Blue', g: 'Green', w: 'Eraser' };
var WIDTHS = [2, 4, 8, 16];
var ORDER = ['k', 'r', 'b', 'g', 'w'];

function write(s) { return JSON.stringify(s); }

function begin(init, host) {
  if (init !== '') return null;
  return write({ h: host, u: [], s: [] });
}

function pointsOk(points) {
  for (var i = 0; i < points.length; i += 4) {
    var x = parseInt(points.substr(i, 2), 36), y = parseInt(points.substr(i + 2, 2), 36);
    if (x > WIDTH || y > HEIGHT) return false;
  }
  return true;
}

function apply(state, move, actor) {
  var s = JSON.parse(state), i, m;
  if (move === 'clear') {
    if (actor !== s.h || s.s.length === 0) return null;
    s.s = [];
    return write(s);
  }
  if (move === 'undo') {
    var who = s.u.indexOf(actor);
    if (who < 0) return null;
    for (i = s.s.length - 1; i >= 0; i--) {
      if (s.s[i][0] === who) { s.s.splice(i, 1); return write(s); }
    }
    return null;
  }
  m = /^s([kbrgw])([1-4])((?:[0-9a-z]{4}){1,45})$/.exec(move);
  if (m === null || !pointsOk(m[3])) return null;
  if (s.s.length >= MAX_STROKES) return null;
  var n = s.u.indexOf(actor);
  if (n < 0) {
    if (s.u.length >= MAX_ACCOUNTS) return null;
    s.u.push(actor);
    n = s.u.length - 1;
  }
  s.s.push([n, m[1], +m[2], m[3]]);
  return write(s);
}

function readSelection(text) {
  var list = JSON.parse(text || '[]'), sel = { c: 'k', w: 2 }, i, e;
  for (i = 0; i < list.length; i++) {
    e = list[i];
    if (e.charAt(0) === 'c' && e.charAt(1) === ':' && COLOURS[e.charAt(2)]) sel.c = e.charAt(2);
    else if (e.charAt(0) === 'w' && e.charAt(1) === ':' && +e.charAt(2) >= 1 && +e.charAt(2) <= 4) sel.w = +e.charAt(2);
  }
  return sel;
}

function writeSelection(sel) { return ['c:' + sel.c, 'w:' + sel.w]; }

function view(state, selection, viewer) {
  var s = JSON.parse(state), sel = readSelection(selection), strokes = [], i, j;
  for (i = 0; i < s.s.length; i++) {
    var st = s.s[i], pts = [];
    for (j = 0; j < st[3].length; j += 2) pts.push(parseInt(st[3].substr(j, 2), 36));
    strokes.push({ c: COLOURS[st[1]], w: WIDTHS[st[2] - 1], p: pts });
  }
  var buttons = [];
  for (i = 0; i < ORDER.length; i++) buttons.push({ id: '!c:' + ORDER[i], text: NAMES[ORDER[i]], color: ORDER[i] === 'w' ? '' : COLOURS[ORDER[i]], active: ORDER[i] === sel.c });
  buttons.push({ id: '!w', text: 'Pen ' + sel.w });
  buttons.push({ id: '!undo', text: 'Undo' });
  if (viewer === s.h) buttons.push({ id: '!clear', text: 'Clear' });
  var status = s.s.length === 0 ? 'Draw here. Everyone in this chat can.' : s.s.length + ' strokes, ' + s.u.length + ' ' + (s.u.length === 1 ? 'person has' : 'people have') + ' drawn.';
  if (s.s.length >= MAX_STROKES) status = 'The page is full.' + (viewer === s.h ? ' Clear it to go on.' : ' Whoever started it can clear it.');
  return JSON.stringify({
    status: status, over: false, columns: 1, cells: [], buttons: buttons,
    canvas: { width: WIDTH, height: HEIGHT, inkColor: COLOURS[sel.c], inkWidth: WIDTHS[sel.w - 1], strokes: strokes }
  });
}

function tap(state, selection, cell, viewer) {
  var sel = readSelection(selection), m;
  function reply(move) { return JSON.stringify({ selection: writeSelection(sel), move: move || null }); }
  if ((m = /^!c:([kbrgw])$/.exec(cell)) !== null) { sel.c = m[1]; return reply(); }
  if (cell === '!w') { sel.w = sel.w % 4 + 1; return reply(); }
  if (cell === '!undo') return reply(apply(state, 'undo', viewer) === null ? null : 'undo');
  if (cell === '!clear') return reply(apply(state, 'clear', viewer) === null ? null : 'clear');
  if ((m = /^stroke:((?:[0-9a-z]{4}){1,45})$/.exec(cell)) !== null) {
    var move = 's' + sel.c + sel.w + m[1];
    return reply(apply(state, move, viewer) === null ? null : move);
  }
  return reply();
}

function startWords(init, by) { return by + ' started a whiteboard. This version of Yaparr cannot draw on it.'; }
