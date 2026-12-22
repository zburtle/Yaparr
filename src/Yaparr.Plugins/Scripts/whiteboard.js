// A whiteboard, as a Yaparr plugin: everyone in a room or a chat draws, writes and puts pictures on the same page. It runs in the sandbox (see docs/plugins.md).
//
// It is a shared activity (Shared = true): there is no turn and no chain of moves. Every move counts, in the order of the times they were sent.
//
// The state is a line of JSON, a line break, and then the items of the page, one to a line, oldest first. A move only adds a line (or takes the last one off), so a page of
// thousands of items costs no more to add to than a small one.
//   header    h  the account that started it (the only one who may clear the page)
//             u  the accounts that have added something, in the order they first did (an item names its account by its place in this list)
//             n  the number of lines below
//             i  the number of pictures put on the page since it was last cleared
//   a stroke  s<account>,<colour letter><width digit>,<points>      the points are 4 characters each: x and y in base 36, two characters each (x 0 to 1000, y 0 to 750)
//   a text    t<account>,<colour letter><size digit>,<x>,<y>,<words>
//   a picture i<account>,<x>,<y>,<width>,<bytes>,<hash>             the picture is a file sent on its own, not through the chat; the hash says which
//   a move    m<account>,<line>,<x>,<y>                             puts the text or picture on that line (counting from 0) somewhere else
//   an undo   u<account>                                            cancels that account's latest item that is still there
//
// A move is "sk3" followed by points (a stroke in colour k, width 3), "tk2" and two characters each for x and y and then the words, "i" and two characters each for x, y and
// width then ":bytes:hash" (a picture), "m" and three characters for the line then two each for x and y (moves words or a picture), "undo" (takes back your latest item) or "clear" (the one who started it only).
'use strict';

var Id = 'whiteboard';
var Title = 'Whiteboard';
var Shared = true;

var WIDTH = 1000, HEIGHT = 750, MAX_LINES = 5000, MAX_ACCOUNTS = 100, MAX_PICTURES = 30, MAX_PICTURE_BYTES = 8388608, MAX_WORDS = 120;
var COLOURS = { k: '#111111', r: '#d62828', b: '#1d4ed8', g: '#16a34a', w: '#ffffff' };
var NAMES = { k: 'Black', r: 'Red', b: 'Blue', g: 'Green', w: 'Eraser' };
var WIDTHS = [2, 4, 8, 16];
var TEXT_SIZES = [26, 44, 70];
var ORDER = ['k', 'r', 'b', 'g', 'w'];

function begin(init, host) {
  if (init !== '') return null;
  return pack({ h: host, u: [], n: 0, i: 0 }, '');
}

function pack(header, body) { return JSON.stringify(header) + '\n' + body; }

function unpack(state) {
  var at = state.indexOf('\n');
  return { head: JSON.parse(state.substr(0, at)), body: state.substr(at + 1) };
}

function add(p, line) {
  p.head.n++;
  return pack(p.head, p.body === '' ? line : p.body + '\n' + line);
}

function enc2(n) {
  var s = Math.max(0, Math.round(n)).toString(36);
  return s.length < 2 ? '0' + s : s;
}

function pointsOk(points) {
  for (var i = 0; i < points.length; i += 4) {
    var x = parseInt(points.substr(i, 2), 36), y = parseInt(points.substr(i + 2, 2), 36);
    if (x > WIDTH || y > HEIGHT) return false;
  }
  return true;
}

// The account number a line belongs to: the digits after its first character, up to the comma (or the end, for an undo).
function accountOf(line) {
  var comma = line.indexOf(',');
  return +(comma < 0 ? line.substr(1) : line.substr(1, comma - 1));
}

// Where the latest item of an account that is still there starts and ends in the body, from the end back; null when it has none.
function latestOf(body, who) {
  var pending = 0, end = body.length, start, line;
  while (end >= 0) {
    start = body.lastIndexOf('\n', end - 1) + 1;
    line = body.substring(start, end);
    if (line !== '' && accountOf(line) === who) {
      if (line.charAt(0) === 'u') pending++;
      else if (pending > 0) pending--;
      else return { start: start, end: end };
    }
    end = start - 1;
  }
  return null;
}

function apply(state, move, actor) {
  var p = unpack(state), head = p.head, m, n;
  if (move === 'clear') {
    if (actor !== head.h || head.n === 0) return null;
    head.n = 0;
    head.i = 0;
    return pack(head, '');
  }
  n = head.u.indexOf(actor);
  if (move === 'undo') {
    if (n < 0) return null;
    var last = latestOf(p.body, n);
    if (last === null) return null;
    // The item is the last line of the page: take it off. Otherwise a line that cancels it is added.
    if (last.end === p.body.length) {
      head.n--;
      return pack(head, last.start === 0 ? '' : p.body.substr(0, last.start - 1));
    }
    if (head.n >= MAX_LINES) return null;
    return add(p, 'u' + n);
  }
  if (head.n >= MAX_LINES) return null;
  var line;
  if ((m = /^m([0-9a-z]{3})([0-9a-z]{2})([0-9a-z]{2})$/.exec(move)) !== null) {
    var ref = parseInt(m[1], 36), mx = parseInt(m[2], 36), my = parseInt(m[3], 36), target = p.body.split('\n')[ref];
    if (target === undefined || ref >= head.n || (target.charAt(0) !== 't' && target.charAt(0) !== 'i') || mx > WIDTH || my > HEIGHT) return null;
    line = ',' + ref + ',' + mx + ',' + my;
  } else if ((m = /^s([kbrgw])([1-4])((?:[0-9a-z]{4}){1,45})$/.exec(move)) !== null) {
    if (!pointsOk(m[3])) return null;
    line = ',' + m[1] + m[2] + ',' + m[3];
  } else if ((m = /^t([kbrg])([1-3])([0-9a-z]{2})([0-9a-z]{2})(.{1,120})$/.exec(move)) !== null) {
    var tx = parseInt(m[3], 36), ty = parseInt(m[4], 36);
    if (tx > WIDTH || ty > HEIGHT || /^\s*$/.test(m[5])) return null;
    line = ',' + m[1] + m[2] + ',' + tx + ',' + ty + ',' + m[5];
  } else if ((m = /^i([0-9a-z]{2})([0-9a-z]{2})([0-9a-z]{2}):([0-9]{1,8}):([0-9a-f]{64})$/.exec(move)) !== null) {
    var ix = parseInt(m[1], 36), iy = parseInt(m[2], 36), iw = parseInt(m[3], 36), bytes = +m[4];
    if (ix > WIDTH || iy > HEIGHT || iw < 20 || iw > WIDTH || bytes < 1 || bytes > MAX_PICTURE_BYTES || head.i >= MAX_PICTURES) return null;
    head.i++;
    line = ',' + ix + ',' + iy + ',' + iw + ',' + bytes + ',' + m[5];
  } else return null;
  if (n < 0) {
    if (head.u.length >= MAX_ACCOUNTS) return null;
    head.u.push(actor);
    n = head.u.length - 1;
  }
  return add(p, move.charAt(0) + n + line);
}

function readSelection(text) {
  var list = JSON.parse(text || '[]'), sel = { c: 'k', w: 2, m: false }, i, e;
  for (i = 0; i < list.length; i++) {
    e = list[i];
    if (e.charAt(0) === 'c' && e.charAt(1) === ':' && COLOURS[e.charAt(2)]) sel.c = e.charAt(2);
    else if (e.charAt(0) === 'w' && e.charAt(1) === ':' && +e.charAt(2) >= 1 && +e.charAt(2) <= 4) sel.w = +e.charAt(2);
    else if (e === 'm:1') sel.m = true;
  }
  return sel;
}

function writeSelection(sel) { return sel.m ? ['c:' + sel.c, 'w:' + sel.w, 'm:1'] : ['c:' + sel.c, 'w:' + sel.w]; }

function view(state, selection, viewer) {
  var p = unpack(state), head = p.head, sel = readSelection(selection), lines = p.body === '' ? [] : p.body.split('\n'), live = [], pending = [], items = [], i, j, line, who;
  // From the end back, an undo cancels the account's latest item before it.
  for (i = lines.length - 1; i >= 0; i--) {
    line = lines[i];
    who = accountOf(line);
    if (line.charAt(0) === 'u') { pending[who] = (pending[who] || 0) + 1; live[i] = false; }
    else if (pending[who] > 0) { pending[who]--; live[i] = false; }
    else live[i] = true;
  }
  var strokes = 0, texts = 0, pictures = 0, people = {}, count = 0, byLine = {};
  for (i = 0; i < lines.length; i++) {
    if (!live[i]) continue;
    line = lines[i];
    var kind = line.charAt(0), a = line.indexOf(','), b = line.indexOf(',', a + 1), c;
    people[accountOf(line)] = true;
    count++;
    if (kind === 's') {
      c = line.substring(a + 1, b);
      var pts = [], text = line.substr(b + 1);
      for (j = 0; j < text.length; j += 2) pts.push(parseInt(text.substr(j, 2), 36));
      items.push({ k: 's', c: COLOURS[c.charAt(0)], w: WIDTHS[c.charAt(1) - 1], p: pts });
      strokes++;
    } else if (kind === 't') {
      c = line.substring(a + 1, b);
      var x = line.indexOf(',', b + 1), y = line.indexOf(',', x + 1);
      byLine[i] = { k: 't', r: i, c: COLOURS[c.charAt(0)], z: TEXT_SIZES[c.charAt(1) - 1], x: +line.substring(b + 1, x), y: +line.substring(x + 1, y), t: line.substr(y + 1) };
      items.push(byLine[i]);
      texts++;
    } else if (kind === 'm') {
      // Somebody moved words or a picture: it is drawn where it was put last.
      var target = byLine[+line.substring(a + 1, b)], where = line.substr(b + 1).split(',');
      if (target) { target.x = +where[0]; target.y = +where[1]; }
      count--;
    } else {
      var parts = line.substr(a + 1).split(',');
      byLine[i] = { k: 'i', r: i, x: +parts[0], y: +parts[1], w: +parts[2], s: +parts[3], h: parts[4] };
      items.push(byLine[i]);
      pictures++;
    }
  }
  var buttons = [];
  // Two rows: the colours on their own, then the tools (eraser, pen width, words, picture, undo, clear).
  for (i = 0; i < ORDER.length; i++) {
    var isRubber = ORDER[i] === 'w';
    buttons.push({ id: '!c:' + ORDER[i], text: NAMES[ORDER[i]], color: isRubber ? '' : COLOURS[ORDER[i]], icon: isRubber ? 'eraser' : '', active: ORDER[i] === sel.c, group: isRubber ? 'tools' : 'colour' });
  }
  buttons.push({ id: '!w', text: 'Pen width ' + sel.w, icon: 'pen' + sel.w, group: 'tools' });
  buttons.push({ id: '!move', text: 'Move words and pictures', icon: 'move', active: sel.m, group: 'tools' });
  buttons.push({ id: '!text', text: 'Add words', icon: 'text', group: 'tools' });
  buttons.push({ id: '!image', text: 'Add a picture', icon: 'image', group: 'tools' });
  buttons.push({ id: '!undo', text: 'Undo', icon: 'undo', group: 'tools' });
  if (viewer === head.h) buttons.push({ id: '!clear', text: 'Clear the page', icon: 'trash', group: 'tools' });
  // No counts: the page speaks for itself. Only a hint on an empty page, and a word when it is full.
  var status = count === 0 ? 'Draw here. Everyone in this chat can.' : '';
  if (head.n >= MAX_LINES) status = 'The page is full.' + (viewer === head.h ? ' Clear it to go on.' : ' Whoever started it can clear it.');
  return JSON.stringify({
    status: status, over: false, columns: 1, cells: [], buttons: buttons,
    canvas: { width: WIDTH, height: HEIGHT, inkColor: COLOURS[sel.c], inkWidth: WIDTHS[sel.w - 1], moving: sel.m, items: items }
  });
}

function tap(state, selection, cell, viewer) {
  var sel = readSelection(selection), m;
  function reply(move) { return JSON.stringify({ selection: writeSelection(sel), move: move || null }); }
  function ok(move) { return reply(apply(state, move, viewer) === null ? null : move); }
  if ((m = /^!c:([kbrgw])$/.exec(cell)) !== null) { sel.c = m[1]; return reply(); }
  if (cell === '!w') { sel.w = sel.w % 4 + 1; return reply(); }
  if (cell === '!move') { sel.m = !sel.m; return reply(); }
  // A drag of words or a picture in move mode: move:line:x:y.
  if ((m = /^move:(\d{1,5}):(\d{1,4}):(\d{1,4})$/.exec(cell)) !== null)
    return ok('m' + ('00' + (+m[1]).toString(36)).slice(-3) + enc2(Math.min(+m[2], WIDTH)) + enc2(Math.min(+m[3], HEIGHT)));
  if (cell === '!undo') return ok('undo');
  if (cell === '!clear') return ok('clear');
  if ((m = /^stroke:((?:[0-9a-z]{4}){1,45})$/.exec(cell)) !== null) return ok('s' + sel.c + sel.w + m[1]);
  // Words put on the page where the person tapped: text:x:y:words (the eraser's white cannot be written in, so black is used).
  if ((m = /^text:(\d{1,4}):(\d{1,4}):(.+)$/.exec(cell)) !== null) {
    var words = m[3].replace(/[\r\n\t]+/g, ' ').replace(/^\s+|\s+$/g, '');
    if (words === '' || words.length > MAX_WORDS) return reply();
    return ok('t' + (sel.c === 'w' ? 'k' : sel.c) + Math.min(sel.w, 3) + enc2(Math.min(+m[1], WIDTH)) + enc2(Math.min(+m[2], HEIGHT)) + words);
  }
  // A picture: image:x:y:width:bytes:hash.
  if ((m = /^image:(\d{1,4}):(\d{1,4}):(\d{1,4}):(\d{1,8}):([0-9a-f]{64})$/.exec(cell)) !== null)
    return ok('i' + enc2(Math.min(+m[1], WIDTH)) + enc2(Math.min(+m[2], HEIGHT)) + enc2(Math.min(+m[3], WIDTH)) + ':' + m[4] + ':' + m[5]);
  return reply();
}

function startWords(init, by) { return by + ' started a whiteboard. This version of Yaparr cannot draw on it.'; }
