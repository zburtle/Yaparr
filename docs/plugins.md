# Plugins

[Documentation](README.md)

A plugin adds something the people in a chat do together. The first one is **chess**. A plugin does not draw its own windows or reach the network: it is a small program that
says what a game *is* (its state, and what a move does to it), and the app does everything else (sending, keeping, catching up, drawing). That keeps a plugin safe to run, and it
keeps the game working in every way messages already work.

What is built: the shared-activity part (the message formats, the rules for which moves count, the sandbox), the chess plugin that comes with the app, and the board in the
desktop app and in the phone apps (Android, tried on an emulator; iPhone, which shares the Android screens, is built by CI but not tried, see below). What is **not** built:
installing a plugin from outside the app (only the bundled ones exist) and games in rooms from the apps (the core can do it). Jellyfin, which can also be seen as
a plugin, stays part of the app for now (it needs the screen-share pipeline and sealed storage, which a sandboxed plugin cannot have).

## How a game travels

- **The game is a message.** `room.StartActivityAsync("chess")` sends an ordinary shown message whose envelope header (`g`) names the plugin, the version of it and what it needs to
  begin. The words of the message are what a version without the plugin shows ("Ana started a game of chess. This version of Yaparr cannot play it."), so nobody is left with a
  blank. The message's key is the game's name.
- **A move is a message that is not shown.** `room.MoveAsync(gameKey, "e2e4")` sends a signed message filed under the game, exactly as a reaction or an edit is
  (`MessageEnvelope.WrapMove`, header `a`: the game's key, the key of the move it follows, and the move as text of at most 200 characters). So history, catch-up, mailboxes, backups
  and the window handed to newcomers carry the moves with no code of their own, a move is never shown, announced or counted as unread, and the search leaves it out.
- **Order comes from what each move follows, not from clocks.** Every move names the move before it (the game's own key for the first). The tally (`ActivityTally`) starts at
  the game and follows the chain: the move after the current one is the one the plugin accepts; if two people moved at once from the same place, the one with the lowest key wins on
  every device, and the other never counts. Clocks differ between computers, so ordering by time would sometimes put black's answer before white's move.
- **Who made a move** is the account that signed it, as for reactions and edits (a linked device counts as its account). Moves from people you blocked or the room banned do not
  count. A move that does not follow anything, names another game, or that the plugin refuses, never counts, whoever sent it.
- **The game and the moves are worked out, not kept.** `room.GetActivity(gameKey)` replays the moves through the plugin: the state, the moves that counted and the key the next
  move should follow (`ActivityGame`). Work already done is reused (`ActivityTally` keeps what each step came to), so a long game is not played again from the start whenever
  it is looked at. `room.ActivityChanged` (the game's key) is raised when a move arrives or is made.
- **Making a move** first asks the plugin whether you may make it now, and throws instead of sending when it would not count (`InvalidOperationException`), so a move that cannot
  count is never sent.

## The sandbox

A plugin that comes with the app is JavaScript, run by Jint, a JavaScript interpreter written in C# (no native code and no JIT, so it behaves the same on Windows, Linux,
macOS, Android and iOS). `ScriptActivityPlugin` gives it nothing but the language:

- no .NET types, no file system, no network, no clock the plugin may rely on, no importing of modules, no way to reach the app or other plugins;
- one call may run for 3 seconds, hold 64 MB, run 20 million statements and recurse 256 deep, and may give back at most 64 KB of text. A script that goes past any of these is
  stopped and counted as refusing the move. After any failure the interpreter is thrown away and made again from the script, so a bad call leaves nothing behind;
- what a plugin draws is held to limits too (at most 256 cells, 8 buttons, 16 columns, a status line of 200 characters);
- the app calls the plugin with text and gets text back, so what comes out is parsed like anything else that comes from outside.

A plugin must give the same answer to the same arguments on every device (every device replays the same moves and must reach the same game), so it has **no randomness and no
clock**. The sandbox does not enforce that (the language has `Math.random` and `Date`), the plugin's author has to keep to it.

## What a plugin is

A script that defines `Id` and `Title` and these functions. State, selections and what is drawn are JSON text.

| Function | Gives |
|---|---|
| `startWords(init, by)` | the words a version without the plugin shows |
| `begin(init, host)` | the state at the start (text), or `null` when `init` is not good; `host` is the account that started the game |
| `apply(state, move, actor)` | the state after `actor` (an account) makes `move`, or `null` when that is not allowed now |
| `view(state, selection, viewer)` | what to draw for `viewer`: `{status, over, columns, cells:[{id, text, shade, ink, selected, tappable}], buttons:[{id, text}]}` |
| `tap(state, selection, cell, viewer)` | what a tap means: `{selection: [...], move: null or "text", start: null or "text"}`; the selection is kept on this device only, and `start` asks the app to begin a new activity of the plugin with that `init` for the one who tapped (a rematch) |

The app draws the grid, the status line and the buttons (`ActivityBoard`), knows nothing about chess, and tells the plugin which cell was tapped. `shade` is `light`, `dark`,
`hint` (a place a piece can go) or `last` (what just moved). A button is told to `tap` as a cell with its id.

## Chess

The bundled script is `src/Yaparr.Plugins/Scripts/chess.js` (about 350 lines). The host of the game plays white. Black is whoever not the host makes the first move for black
(the first one to move takes the seat; anyone else is watching). A move is `e2e4`, with the piece appended for a promotion (`e7e8q`), or `resign`.

- **Rules:** all the legal moves, check, checkmate, stalemate, castling (not out of, through or into check), en passant, promotion, the fifty-move rule, the same position
  three times, and too few pieces to win. The tests check it against the standard move counts (perft) of the starting position and four well-known test positions
  (`ChessRulesTests`), which catch nearly every mistake in a move generator.
- **In the desktop app:** the **+** button beside the message box has **Chess** (in direct chats). The board is drawn inside the message; click a piece, then a square (the squares it can go
  to are marked); **Resign** is under the board, and once the game is over **Rematch** takes its place for the two players: it starts a new game in which the sides are swapped (the plugin asks for it with `start`; `begin` then takes `{"w": account}`, the account that plays white, the one who starts playing black). Black sees the board from their side. A person whose version has no chess sees the words of the message.
- **On the phone:** the **+** sheet has **Chess** in direct chats, and the board is drawn in the message with smaller squares (`ActivityBoard.CellSize`). Tap a piece, then a square.
  The Android app uses the same sandbox and the same script; the board is `Yaparr.Plugins.Avalonia`, one control used by the desktop, Android and iOS apps. On the iPhone the
  screens are the Android ones compiled again, so it gets the same code; what is **not** checked is Jint under iOS's ahead-of-time compiler (it is plain managed code, but
  nothing has run it there yet) and the chess symbols' font on iOS.
- **Direct chats only, for now.** The game is offered in a direct chat (two people, so there is no question who plays black). The core also supports rooms (`room.StartActivityAsync`:
  the host plays white and the first other member to move takes black, and everyone else only watches), but no screen offers it there, because in a big room anyone could take the
  second seat before the person it was meant for. In a direct chat the message and its moves are named by the key of the device that wrote them (the same on both sides, as
  edits are), and `DirectChat.ActivityChanged` is raised when a move arrives or is made.
- **Record against an opponent.** A plugin may also have an `outcome(state)` function (who played and who won, or a draw). In a direct chat `DirectChat.GetRecord("chess")` adds
  up the finished games held on this device (won, lost, drawn; a game nobody has finished, or where black never moved, is not counted), and both apps show it under the board
  ("Against Ana, all time: 3 won, 1 lost, 2 drawn"). It is worked out from the messages, not stored, so it is the same on your devices and the other person's, and it only
  counts what history is still held (a deleted chat or a disappearing message takes its games with it).
- **Scrabble** (`scrabble.js`) is the second bundled plugin, for two players in a direct chat. It has the standard board, the 100 tiles and their values, double and triple
  letter and word squares, blanks, the 50-point bonus for using all seven tiles, words made across a new tile scored too, swapping, passing, resigning, and the usual ends (someone
  uses their last tile; six turns in a row with no points; the tiles left count against each player). A move is `h8>HELLO` (across from square h8; the letters of the whole word,
  those already on the board included; a lower case letter is a blank) or `h8vHELLO` (down), `swap ABC`, `pass` or `resign`. On the screen you tap a tile of your rack and then a
  square, **Play** sends the word, **Recall** takes the tiles back, **Swap** picks tiles to exchange, and a blank asks which letter it stands for.
  - **No word list.** Nothing checks that what is played is a word, as at a table with friends; a dictionary would have to be downloaded and kept. The rules around the words
    (tiles from your rack, a first word through the star, later words touching one already there) are checked.
  - **The racks are not secret.** The game is replayed from public moves, so the racks and the order of the bag are in the state on both devices; the app only draws your own. It
    is a friendly game, not one that is safe against someone who changed their app. The bag is shuffled from a seed that the person who starts the game puts in the message
    (`init`), so the same game is the same on every device.
  - **Limits worked into the screens:** 15 columns need small squares, so `ActivityBoard.MaxBoardWidth` shrinks the cells to fit a phone (about 22 points a side).
  - **Not done:** challenges (there is nothing to judge them), choosing the first player, a clock, and a count of the tiles left in the other rack.
- **One to a chat.** A chat (a direct chat, or a channel of a room) has one activity of each plugin: `OpenActivityAsync` goes to the newest one if it is not over (`FindActivity` finds it, newest first, looking back up to 5,000 messages), and starts a new one only when there is none or the last game is finished. Both apps' + menus use it, so choosing Whiteboard again opens the page that is there (a sheet on a phone, a jump to the message on the desktop). It is not enforced across devices: two people starting one in the same moment end up with two.
- **Whiteboard** (`whiteboard.js`) is the first **shared** activity (`Shared = true` in the script): everyone in a room or a direct chat draws on one page at the same time, so it is
  offered in rooms as well as in direct chats (the games are direct chats only).
  - **No chain of moves.** A game takes turns, so its moves follow each other and a clash is settled by the lowest key. On a whiteboard that would throw strokes away, so every
    move the plugin accepts counts, in the order of the time the sender signed it (then the move's key, so every device has the same order). `ActivityTally.BuildShared` keeps what
    it worked out and only plays the new strokes unless an older one turns up late.
  - **A stroke** is one move of at most 45 points: `sk3` (colour k, pen 3) and then four characters a point (x and y, base 36, on a page 1000 by 750). A long drag is sent as several
    strokes that follow on.
  - **Words** are `t` + colour + size (1 to 3) + x and y + up to 120 characters; **a picture** is `i` + x, y and width (base 36) + `:bytes:hash`. A page holds 5,000 things
    (strokes, words and pictures together) and 30 pictures. **Move** (the arrows button, on your device only until you press it again) lets a drag take words or a picture, from anyone, to another place: a line `m<account>,<line>,<x>,<y>` that the page draws as the item's latest position, so **Undo** takes a move back like anything else. **Undo** takes back your own last thing of any kind (or, when someone else has added since, hides it with a marker
    line); only whoever started the page can **Clear** it. The state is a header line and then one line a thing, so adding is cheap and a full page of 5,000 full-length strokes
    takes about 2.5 s to play through once (0.4 s to draw), on a PC; a phone is slower the first time a page is opened.
  - **Pictures are not messages.** The plugin only holds the file's hash and size. The app stores the picture (shrunk and stripped of its details like any picture) as a file, and
    the other people fetch it by hash from the people in the chat (`ChatNode.FetchActivityPictureAsync`; from someone not known, or a big one, only after a tap on the placeholder).
    `ActivityPictures` in `Yaparr.Plugins.Avalonia` is the app's way to read, fetch and be told of a file. The picture is not in a message, so it is not in a backup, and somebody
    can only get it while someone who has it is connected.
  - **The page** is `ActivityView.Canvas` (strokes, words and pictures, in the plugin's units), drawn by `StrokeCanvas` in `Yaparr.Plugins.Avalonia`, which turns a drag into the text of a stroke (the
    cell `stroke:...` is what the plugin is told). On a phone it holds back the list's touch scrolling while a finger is down on it, or the drag would scroll the chat.
  - The pen colour and width are on your device only (the plugin keeps them in the selection, which is not cleared when someone draws, as a game's is).
  - Raised for this: `MaxResult` 256 KB, up to 12 buttons, `IActivityPlugin.Shared` and `KeepsScore`.
  - **Not done:** shapes, resizing what is placed, a pointer showing where others are drawing, saving the page as a picture, and taking a stroke back from someone else.
- **Not done:** draw offers, takebacks, clocks, choosing the piece for a promotion (a pawn becomes a queen), choosing a side, and a way to invite a chosen person in a room.
  A game never carries a disappearing-message timer.

## Writing another plugin

Copy `chess.js`, change what a state is and what a move does, register it (`ChatNode.Plugins.Register(new ScriptActivityPlugin(script))`) and test it the way
`PluginTests.cs` tests chess. Only plugins that come with the app can be used today. Installing one from outside needs more than a way to load a file: a person has to
be able to see what a plugin is and who made it, the plugin's id has to be claimed by one author, and a malicious one has to be unable to ruin a room for everyone
(for instance by being slow, which the limits above bound but do not remove). That is for later.
