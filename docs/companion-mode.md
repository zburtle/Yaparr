# Companion mode (design)

[Documentation](README.md)

**Status:** stages 1 (the mirror), 2 (mute, deafen and leave), 3 (hold to talk) and 4 (the rest) are built, in the library, the computer app and the Android app: see [What stage 1 does](#what-stage-1-does), [What stage 2 does](#what-stage-2-does) and [What stage 3 does](#what-stage-3-does) and [What stage 4 does](#what-stage-4-does). The Android part has not been built or tried on a phone (the environment it was written in could not reach the Android SDK), so it is covered by the repository's Android build and needs trying on a real phone and computer; the library part has tests (`CompanionFeedTests`, `CompanionControlTests`, `CompanionTalkTests`, `CompanionMixTests`).

The idea: while the computer runs a game and holds the voice call, the phone (Android) shows who is in the call and who is talking, and controls the call: mute, deafen, leave, push-to-talk, volumes, the soundboard, switching channel. It does this from the same network as the computer or from anywhere else. It also covers the other way of using two devices, the phone as the voice device while the computer runs the game, which already works (below) and only needs to be easier to start.

This was chosen over a game overlay (a window drawn over the game): an overlay does not show over exclusive-fullscreen games, can be raised or lowered by other windows, and the only way past that, hooking the game's graphics, is what anti-cheat watches for. A companion needs none of it.

## What is already there

- **The phone and the computer are siblings.** Devices of one account find each other on the account's topic, connect directly (or by the usual relay and TURN paths, see [Relaying](relaying.md) and [Connecting across networks](connecting-across-networks.md)) and can prove with the account certificate that they are the same person (`ChatNode.IsSibling`). Some wire messages are accepted only from siblings (`Wire.Takeover`, the direct-message copies, account entries).
- **Voice on the phone already takes over.** Joining voice on one device sends `Wire.Takeover` to the others, which leave (`ChatNode.OnVoiceTakeover`). So "phone for voice, computer for the game" works today, by joining on the phone.
- **The phone already sees the roster.** The signed voice announcements (`SignedVoice`, `ChatNode.PublishVoiceState`) reach every device in the room, so the phone has `room.VoiceParticipants` with muted and deafened state, and Android already has `InVoiceElsewhere` for a call held by another of your devices (`Session.cs`).
- **Android can stay connected.** `ConnectionService` is a foreground service of the remote-messaging kind (plus the microphone during a call), run when "Stay connected in the background" is on or a call is going.
- **The controls exist.** `VoiceSession` has `Muted`, `Deafened`, `PushToTalkHeld`, `SetVolume`, `SetLocalMute`, and the session lives in the library (`ChatRoom.ActiveVoice`), so a command handler can sit beside `OnVoiceTakeover` instead of in the desktop app.
- **The phone can already watch screen shares** (`ScreenWatch`), which the companion screen can reuse.

## What is missing

1. **A speaking feed.** Who is speaking is worked out from audio on the device in the call, so the phone cannot know it. The computer would send changes to its siblings.
2. **Commands from the phone** to the device holding the call.
3. **Hold-to-talk that cannot get stuck.**
4. **An Android companion screen and quick actions**, and a way to find the call when you are away from home.

## Design

### Two new sibling-only wire messages

Both are accepted only from `IsSibling` peers, in the same style as `Wire.Takeover` (a `case ... when IsSibling(peer)` branch in `ChatNode`), and dropped when this device has no active voice session for the room.

- **`vfeed`, computer to phone (live only, nothing replayed).** Sent to siblings that have asked for it (see subscribing below). Carries the room, the voice channel (empty once the call has ended) and **the whole set of who is speaking now** (device ids), not changes: it is sent when someone starts or stops speaking and again every 5 seconds, so a lost one is put right by the next, and a phone that was away needs nothing earlier. The roster itself and everyone's mute state stay on the existing signed voice announcements, so there is one source for those. (The first draft of this page said `vstate` with changes; a snapshot is simpler and heals itself.) The device's own activation mode comes with the controls, in stage 2.
- **`vcmd`, phone to computer.** One message per action, each with a command id so the answer can be matched. Commands: `mute`, `deafen`, `leave`, `ptt` (down or up), `volume` (person, gain), `localmute` (person, flag), `sound` (play a sound by id), `channel` (switch). The device answers with `vack` (the id and whether it was applied) and the state change goes out through the usual `PublishVoiceState`, so the phone also sees the result the way everyone else does.

**Subscribing.** The phone sends `vwatch` for a room when its companion screen opens and `vwatch` off when it closes, and again every 30 s while open (and to a device it has only just met). The computer sends `vfeed` only to siblings that asked in the last 90 s, so nothing is sent while the phone is in a pocket. A request made while the computer is not in a call is remembered, so the call shows as soon as it starts.

**Capability.** A device says `Cmp` (companion capable) in its hello (not in a later `caps` message: it never changes while connected), so the phone shows the remote screen only when the device holding the call can answer, and an older desktop shows "update Yaparr on your computer" and not a dead button. Unknown wire types appear to be ignored by the switch in `ChatNode` and not disconnected; a test should pin that down before the first release carries the messages.

### Hold-to-talk

The hard part, and the reason it has its own rules:

- The phone sends `ptt down`, then **`ptt hold` every 500 ms** while the button is held, then `ptt up`.
- The computer holds `PushToTalkHeld` true only while the last `ptt` is less than **1.5 s** old, and releases on its own after that. A phone that loses its connection, goes to sleep, crashes or runs out of battery therefore cannot leave the microphone open for more than 1.5 s.
- `ptt` is also released when the call ends, when the phone's connection is lost (the existing keep-alive and idle limits, see [Relaying](relaying.md)), when the phone sends `vwatch` off, and when the computer's own push-to-talk key is pressed (the local key wins).
- It only has an effect while the computer's activation mode is push-to-talk; in voice-activity or open-microphone mode the phone's button says so and is disabled. Whether the phone should be able to switch the mode is an open question (below).
- Every press is audible to the whole call, so a short delay is the cost and not a bug. The target is a press that feels instant on the same network; across the internet it adds a round trip (tens of milliseconds direct, more through a relay). Nothing else in the design needs this speed, so only push-to-talk shows the connection kind and warns when the path is relayed.

### Away from the home network

Siblings meet on the account topic and use the same path selection as every other connection, so a phone on mobile data should reach the computer by hole punching, then by a member relay, then by TURN if one is set up. The phone is itself a sibling of the computer and has no rooms in common requirement ("Finding each other", [Devices and accounts](devices-and-accounts.md)). What changes for companion mode:

- **Show the path.** The companion screen shows how it is connected (direct, through a member, through the TURN server) from `ChatNode.GetConnectionPaths()`, so a laggy remote is explained.
- **Stay connected.** A phone away from home needs the connection service on. The companion screen offers to turn on "Stay connected in the background" the first time it is used, with the reason.
- **Reconnect.** When the phone changes network, the existing handshake and standby paths apply; the screen shows "reconnecting" and disables the buttons until the sibling is back, and a command sent into a gap is not queued (a mute that arrives ten seconds late is worse than one that was refused).
- **If the computer is unreachable** the screen says so, and offers to join the call from the phone itself (`Takeover`), which is the fallback that always works.

### Phone as the voice device

Already works: join voice on the phone and the computer leaves. What to add is small:

- **A "Move voice to this phone" button** on the companion screen, shown when another of your devices holds the call, instead of finding the room's voice channel and joining it again.
- **A "Move back to my computer" request** is *not* proposed: the computer can only join with its own audio devices and settings, and a remote join with no one at the computer is surprising. The phone's menu says to join from the computer.

### Android screens

- **Remote screen**, shown when `InVoiceElsewhere` is true and the device holding the call is companion capable: the people in the channel with a ring on who is speaking and icons for muted and deafened; large **Mute**, **Deafen** and **Leave** buttons; **Hold to talk** (when the computer is in push-to-talk mode); a per-person sheet for volume and local mute; the soundboard; and the channel list to switch.
- **Ongoing notification** with **Mute** and **Deafen** actions while a call is held elsewhere or here (the existing foreground notification gets two actions), so the phone can control the call with the screen off. A quick-settings tile for mute is possible after that.
- **Screen shares** in the room listed under the people, with the existing Watch.

### Computer side

The desktop app needs almost nothing: the library handles `vcmd` and sets `Muted`, `Deafened`, `PushToTalkHeld` and the rest on `ChatRoom.ActiveVoice`, and the apps already react to those changing. A small "controlled from <phone>" line in the voice bar shows that a command came from a device of the account. Settings has one switch, **Let my other devices control my calls**, on by default for linked devices and always off for anything that is not a sibling.

## Security

- Siblings already hold the account key, so a command channel between them gives a device nothing it could not already do (any linked device can join the call itself). The messages are carried inside the existing authenticated, encrypted connection; there is no extra key.
- Accepted only from `IsSibling` peers whose certificate was checked, only for the session that is active, rate limited like the other wire messages (`rate.Admit…`), and with sizes bounded (a person's id, a sound id, one number).
- `sound` plays only sounds the room already has, by the existing id; `channel` is limited to channels the person may join; `leave` and `mute` change nothing the person cannot change on the computer.
- A lost phone is the same problem as any lost linked device (see the limit in [Devices and accounts](devices-and-accounts.md)); the switch above lets someone turn remote control off on the computer.
- The speaking feed leaks nothing the phone could not hear in the call, and it goes only to your own devices.

## What stage 1 does

- **Library.** `ChatRoom.OtherDeviceCall` (the call another of your devices holds in the room: which device, which channel, `CanMirror` for "that device is connected and says it can show it", `Live` for "it has said who is speaking recently"), `ChatRoom.OtherDeviceSpeaking` (device ids), `ChatRoom.WatchOtherDeviceCall(bool)` and the event `OtherDeviceCallChanged`. The messages are `Wire.VoiceWatch` (`vwatch`) and `Wire.VoiceFeed` (`vfeed`) in `ChatNode.CompanionFeed.cs`. Both are accepted only from `IsSibling` peers; a `vfeed` is taken only for a room being watched; at most 64 ids; what a device said counts for 15 seconds without a newer one, and a device that has gone counts for nothing, so a speaker is never left lit.
- **Android.** While a room is open and the app is in front, the phone watches it (`Session.RefreshWatch`, which the activity calls on resume and pause). When another of your devices is in the room's call and this phone is not, the voice bar lists the people in that channel as the usual chips, with muted and deafened state from the signed announcements and a lit chip for whoever the other device says is speaking, under a line that says which of three states it is in (`CompanionText`: live, finding out, can't be shown).
- **Not yet:** nothing on the phone changes the call (stage 2), the desktop app shows nothing new, and the phone does not keep watching with the screen off.
- **Older versions.** A device that does not know the messages ignores them (a test sends a message of an unknown kind and checks that the connection and the chat carry on), so a new phone with an old computer shows the roster and the line "who is speaking can't be shown".

## What stage 2 does

- **Library.** `ChatRoom.ControlOtherDeviceCallAsync(CallCommand, value)` (`Mute`, `Deafen`, `Leave`) on the device that is not in the call; it returns a `CallControlResult`: `Done`, `NotAllowed` (turned off on the other device), `NotInCall`, `Unreachable` (not connected: nothing is sent or kept), `NeedsUpdate` (an older version) or `TimedOut` (no answer in 5 seconds; it may have happened, and the call's state says). The messages are `Wire.VoiceCommand` (`vcmd`: an order number in `Id`, `mute`, `deafen` or `leave` in `Text`, the value in `On`) and `Wire.VoiceAck` (`vack`: the order's number and `ok`, `off`, `nocall` or `unknown`). A device says `Ctl` in its hello when it understands orders (`OtherDeviceCall.CanControl`).
- **The computer.** Orders are accepted only from `IsSibling` peers, at most 20 in five seconds (past that nothing is answered), only while the device is in a call in that room, and only while `ChatNode.AllowRemoteVoiceControl` is on (the setting **Let my other devices mute, deafen and end my call** in Settings > Voice, on by default, for this computer only and not synced). It sets `Muted` or `Deafened` on the session, or ends it as a takeover does (`session.Leave()`), then raises `ChatRoom.VoiceControlled` so the app's own buttons and screen follow; the usual signed voice announcement then tells everyone. An answer is believed only when it comes from the device the order was given to.
- **Android.** When another of your devices is in the call, can be controlled and this phone is not in a call, the voice panel shows **Mute / Unmute**, **Deafen / Undeafen** and **Leave there**, showing that device's state (from its signed announcements, so the label changes when the computer has really done it, not when the button was pressed). A refusal, an update needed, no connection or no answer is said in a message (`CompanionText`). While Yaparr stays connected in the background, the ongoing notification has the same three buttons, for the call on this phone or else for the one on your other device (Android shows three at most), and is made again when the state changes. With "Stay connected in the background" off there is no notification outside a call on this phone, so none for the other device's call either.
- **Not yet:** push-to-talk, volumes, the soundboard and switching channel (stages 3 and 4), a way to turn remote control off from the phone (it is turned off on the computer), and the phone cannot take over the call except by joining it.

## What stage 3 does

- **Library.** `ChatRoom.HoldToTalkOnOtherDevice()` returns a `RemoteTalk`, held until disposed. While held it says `ptt` (an order, `On` true) every 500 ms; disposing says `ptt` with `On` false, once. `RemoteTalk.Ended` is raised (on any thread) if the other device refuses (`NotAllowed`, `NotPushToTalk`, `NotInCall`, `NeedsUpdate`, `Unreachable`) or stops answering (three beats in a row without an answer in 1.5 s, so about three seconds). The same call that gives the other orders carries it, with a shorter wait.
- **The computer lets go by itself.** `VoiceSession.RemotePushToTalkHeld` is true for 1.5 seconds (`VoiceSession.RemoteHoldMilliseconds`) after each `ptt` and sending in push-to-talk mode counts it like the key, so a phone that drops, sleeps, loses its connection or crashes with the button down cannot leave the microphone open for longer than that, with nothing to do on the computer (no timer: the time is looked at each 20 ms frame). It also ends when the call does (there is no session to send with), when the screen that was watching the call stops (`vwatch` off), and when the computer's own push-to-talk key goes down (the person at the computer wins; a phone whose button is still down takes the hold again with its next beat). It is only taken in push-to-talk mode: otherwise the answer is `notptt` and nothing is held. Orders to hold are counted apart from the others (40 in five seconds, against 20) since they repeat twice a second.
- **What the phone knows.** The speaking feed (`vfeed`) also says whether the computer is set to push-to-talk (`Ptt`), and the phone knows whether the connection goes through another device, so `OtherDeviceCall` has `PushToTalk` and `Relayed`. The feed says it again every 5 seconds and when someone starts or stops talking, so a change of mode reaches the phone within a few seconds.
- **Android.** Under the buttons for the other device there is a **Hold to talk** area (a plain area, not a button, which would take the press and the release for itself): the finger down starts the hold, up or a touch taken away lets go, and it lights up and says "Talking…" while held. It is dimmed unless the computer is set to push-to-talk, with a line saying so; a line also says when the connection goes through another device, which can make the voice start a moment late. The hold is let go when the screen leaves the room, when Yaparr leaves the front, and when the other device refuses or stops answering (and the person is told why).
- **Not yet:** the phone does not play the little click when the hold starts, the computer shows nothing while it is held from the phone, and the notification has no talk button (a notification button cannot be held).

## What stage 4 does

- **Orders.** `vcmd` gains `volume` (`Arg` the person, `Num` 0 to 200), `localmute`, `sound` (`Arg` the sound id), and `channel` (`Text` the voice channel to move the call to). The answers add `nofound` (no such person, sound or voice channel) and `unknown` for a channel that is not there. Volume and local mute are the computer's own per-person settings, so they change what the person hears at the computer, and the computer's app saves them like a slider moved there.
- **The mix in the feed.** `vfeed` carries `Mix`, each person's volume and whether they are silenced (`id|percent[|m]`, at most 64), so the phone's sliders start where the computer's are. `ChatRoom.OtherDeviceMix`, `SetOtherDeviceVolumeAsync`, `MuteOnOtherDeviceAsync`, `PlaySoundOnOtherDeviceAsync` and `SwitchOtherDeviceChannelAsync` are the calls.
- **Computer.** Follows a switch of channel the way it follows a click on the channel, and shows a volume set from the phone on that person's slider.
- **Android.** Pressing a person in the call opens a panel with a volume slider (sent after a 300 ms pause) and a silence box. The soundboard plays on the other device while the call is there. Each voice channel row has **Switch there** when the call is on the computer, and **Move voice to this phone** joins the same channel here (the computer's end is left by the phone's own join taking the call over, as when another device joins). A **Mute** quick-settings tile mutes and unmutes the call here or on the other device, and is greyed out when there is no call.
- **Not yet:** the tile does not know whether the other device is muted (it shows the phone's own state, or "not muted" for a call elsewhere).

## Stages

1. **Mirror (small, built).** `vwatch`, `vstate`, the `Cmp` capability, the speaking feed, and the remote screen with people, rings, muted and deafened. Includes the test that unknown wire types are ignored. Delivers the "second screen" use on its own.
2. **Controls (small to medium, built).** `vcmd` and `vack` for mute, deafen and leave; the remote screen's buttons; the ongoing notification's Mute and Deafen actions; the switch on the computer.
3. **Hold-to-talk (medium, built).** The heartbeat and the 1.5 s release rule on the computer, the button, the path indicator, and tests for the release cases (phone vanishes, call ends, local key pressed, network change).
4. **The rest (medium, built).** Volume and local mute, the soundboard, channel switching, "Move voice to this phone", and a quick-settings tile.

Each stage can ship alone. Stage 1 on its own is a useful, safe release; stage 3 carries the most risk and the most tests.

## Tests

- Library: the sibling-only checks (a message from a peer of another account, or from a sibling with no active session, does nothing); rate limits; `vwatch` expiry stops `vstate`; the 1.5 s release; every release case for `ptt`; command ids matched to acks; an unknown wire type does not break an older node. These can be run on loopback like the existing voice and takeover tests.
- Across networks: not covered by loopback tests; it needs a real phone on mobile data against a computer behind a typical home router, and the same with a relay and with TURN, with the round trip for a mute and for a push-to-talk press written down for each path.
- Android: the notification actions with the screen off, and the connection service staying up through doze with a call held elsewhere (to be tried on real devices; not checked here).

## Open questions

- **Can the phone change the computer's activation mode** (push-to-talk, voice activity, open)? Easier to use if so; riskier, because an open microphone could be left on from a pocket. A middle way: allow switching *to* push-to-talk but not away from it.
- **Is the battery cost of the connection service acceptable** as the default when a call is held elsewhere, or should it be asked each time?
- **Should the companion also work for a call the phone itself is in,** showing the same controls on a second phone or a watch? Out of scope for now.
- **iOS:** there is no iOS app, so this is Android only.
- **Games with a second voice program** (the computer in a call somewhere else): the companion controls only Yaparr's call.
