# Voice channels

[Documentation](README.md)

Every room has a voice channel you can join and leave whenever you like, with no calls to place or answer. (A direct chat can be called: that makes a small room for the call and rings the other person with an invitation, then both leave the room when it ends. See [Calls](desktop-app.md#calls).) Joining announces you with a small signed statement that spreads through the room like presence (and carries your muted and deafened state); everyone in the channel then connects directly to each other and sends Opus audio (48 kHz, mono, about 32 kbps, 20 ms frames, with forward error correction) as unreliable encrypted datagrams on channel 16. The roster is visible to the whole room, whether or not you have joined.

- `room.JoinVoice()` returns a `VoiceSession`; `Leave()` or `Dispose()` leaves. `room.VoiceParticipants` and `room.VoiceChanged` show who is in the channel.
- The library does not touch audio devices: call `session.PushCapture(samples)` with microphone samples and play what `session.PullPlayback(buffer)` fills in. The Desktop app does this with SoundFlow (miniaudio) in `VoiceAudio.cs`.
- `Activation` is voice activity (with `Sensitivity`), push-to-talk (`PushToTalkHeld`) or open microphone; `Muted`, `Deafened`, `SetVolume` and `SetLocalMute` do what they say. `SpeakingChanged` drives the speaking indicators.
- Each person's audio goes through a jitter buffer that reorders packets, grows when the network is rough, and asks Opus to conceal or recover lost packets.
- Up to about eight people everyone sends to everyone. From `VoiceTreeThreshold` (9) people the channel passes the audio along a tree instead, see "Streams and large rooms".
- **Echo cancellation and background noise.** Give `session.Processor` an `IVoiceProcessor` and the session passes it every 20 ms microphone frame (to clean in place before it is encoded) and every block handed to the speakers (the reference echo cancellation needs). The library itself has no signal processing; two projects provide it. `Yaparr.Voice.WebRtc` has `WebRtcVoiceProcessor`, which uses Google's WebRTC audio processing for the echo: in a test with a made-up room it removes about 39 dB of echo once settled and keeps your voice at full level while the other side talks. `WebRtcVoiceProcessor.TryCreate` returns false instead of throwing when the native library cannot load (on Linux it needs glibc 2.38 or newer, so Ubuntu 24.04 or Debian 13 and later), and a processor that throws is switched off by the session (`ProcessorFailed`) while the microphone carries on. After the echo is taken out it runs RNNoise for the background noise, see below. The app's own sounds (a new message, someone joining, the push-to-talk tick) are played through the call's speakers while you are in a call (`session.PlayCue`; at their own level, so deafening, muted soundboards and the call's volume do not change them), so they are part of what the echo canceller is given and are taken out of the microphone like the voices; outside a call, or when the call is not playing, they play on a device of their own as before. The Desktop app turns echo cancellation and background noise removal on by default, both changeable in the voice settings. The old automatic gain control stays off (it made quiet breathing swell between words with open microphones), and the newer one, switched on through the WebRTC wrapper, was measured to change nothing; the library's own `SpeechLeveler` does the job instead, see below.

## Background noise

**Remove background noise** (`AppSettings.VoiceNoiseRemoval`, on by default on the computer and the phone) runs RNNoise 0.2, Xiph.Org's small neural network trained on speech, on every 10 ms of the microphone (`Yaparr.Voice.Rnnoise`: `RnnoiseDenoiser`, one stream each, and `RnnoiseVoiceProcessor`, RNNoise alone as the processor). On the computer it runs inside `WebRtcVoiceProcessor` after the echo is taken out (`VoiceProcessing.NoiseRemoval`); where WebRTC's library cannot load, the app uses `RnnoiseVoiceProcessor` on its own, so noise is still taken out without echo cancellation. On the phone, which has Android's own echo cancellation, `RnnoiseVoiceProcessor` runs after it. Where RNNoise cannot load, the computer falls back to WebRTC's own noise suppression (`WebRtcVoiceProcessor.RnnoiseProblem` says why) and the phone to Android's.

### Advanced noise suppression

**Advanced noise suppression** (`AppSettings.VoiceAdvancedNoiseSuppression`; until someone chooses, on for a computer and off for a phone) has DeepFilterNet3's low-delay model clean the sound in place of RNNoise and the click remover. `NoiseRemover` in `Yaparr.Voice.Rnnoise` does the switching, for both processors:

- Reading the model takes about half a second, so it happens in the background; RNNoise cleans until it is ready.
- RNNoise still says what is speech, from the cleaned sound.
- While DeepFilterNet3 runs, the processor says `RemovesClicks`, and the session leaves `ClickSuppressor` and its 22 ms out.
- When it cannot start, fails, or takes over 60% of the time there is for three seconds running, RNNoise takes over for the rest of the call. `AdvancedFailed` says why; the computer app shows it and logs it.

Measured on 48 clips of real speech (VoiceBank) with typing, mouse clicks, a vacuum cleaner, a washing machine, barking and crying (ESC-50) mixed in, as loud as the voice or 10 dB below:

| | RNNoise and the click remover | Advanced |
|---|---|---|
| Closeness to the clean voice (SI-SDR) | 9.4 dB | 16.7 dB |
| Delay from the cleaning | 42 ms | 10 ms |
| Frames with speech judged as speech | 98.8% | 97.2% |
| Crying alone that would open the microphone | 56% | 4% |
| Barking alone that would open the microphone | 19% | 0% |
| One core of a Ryzen 5 7600X | 0.5% | 13% |
| Memory during a call | a few MB | about 90 MB |

DeepFilterNet3 may have been trained on some of the same recordings, which would flatter it. It has not been measured on a phone. It reads some 40 MB of weights for every 10 ms, so what slows it down is memory: several at once on one computer slow each other a lot. The model and the libraries are described in `tools/deepfilter/README.md`.

### RNNoise and the click remover

It replaced a choice of two noise suppressors (WebRTC's, called Yaparr Custom, with four strengths, and an older RNNoise). Their settings (`VoiceNoiseSuppressor`, `VoiceNoiseSuppression`) are ignored, and everyone starts with noise removal on.

RNNoise turns typing down but lets the sharp start of a loud key or mouse button through, so the click remover is back next to it. `ClickSuppressor` (`VoiceSession.ClickSuppression`, `AppSettings.VoiceClickSuppression`, "Take out keyboard and mouse clicks" in the computer's voice settings, on by default there) runs before the processor on 1 ms blocks. It takes something for a click when the part above 3 kHz jumps, most of the sound is up there (a voice is mostly below), it stands out from the 20 ms before, and it has died down 15 ms later (a consonant runs on into its vowel); that stretch is turned down by 30 dB. Because it runs first, RNNoise and its speech judgement see the microphone with the clicks already gone. It adds 22 ms of delay to your voice while on. On recordings it was not tuned on (mouse clicks and typing from ESC-50, read speech from Mini LibriSpeech) it turned down 78% of mouse clicks and 56% of keystrokes by at least 15 dB, and clipped about 0.2% of the speech, around a dozen very short cuts a minute. Typing while someone talks has not been measured.

RNNoise also says how likely each piece is speech (`IVoiceProcessor.SpeechProbability`, the likelier of the two pieces in a frame). With voice activation, a frame is sent only when it is above the sensitivity **and**, when the processor says, at least `VoiceSession.SpeechThreshold` (0.5) likely to be speech: a loud keyboard, a cough or a door no longer opens the microphone, while the 200 ms hangover and the 40 ms sent from before the start keep the ends of words. Push-to-talk and an open microphone send whatever it says.

The libraries are built from the RNNoise 0.2 release with the model inside (about 1.5 MB each) by `tools/rnnoise` (see its README): Windows x64, Linux x64 and arm64, and Android arm64 and x64 (aligned for 16 KB pages). On x64 RNNoise picks AVX2 or SSE4.1 code as the processor allows. It costs well under one percent of a core. Measured on synthesized speech (Windows' speech synthesizer) mixed with made-up noise: a fan came down 45 dB and typing 21 dB, the speech by half a decibel; 98 to 100% of the frames with speech were taken for speech, and no more than 3% of those with noise alone. How it sounds with real voices and rooms is not measured yet. `tools/Yaparr.VoiceProbe analyze FILE` runs a recording through it and says how much of it RNNoise takes for speech (`--no-noise-removal` to compare).

## Push-to-talk

Voice settings has "Push to talk" and a key or mouse button to hold: any keyboard key, or the middle, back (button 4) or forward (button 5) button of the mouse (the left and right buttons are not offered). On Windows a low-level keyboard or mouse hook (`GlobalKeyHook`, `GlobalMouseHook`) sees it while another program is in front (not for programs running as administrator); the click or key still reaches that program. On Linux, for a keyboard key, Yaparr asks the desktop through the GlobalShortcuts portal (`PortalShortcut`), which works while another program is in front where the desktop has it (KDE Plasma, GNOME 48 or later and Hyprland are expected to; not yet tried on a real one). The desktop may ask first and may give a different key; the hint in the voice panel says which. A mouse button, or a desktop without the portal, works only while the Yaparr window is in front. "Play a short tick when the key goes down" (off by default, and independent of the Notifications sounds) plays a 35 ms tick on the speakers when the key or button goes down, so you know the microphone is open without looking.

## Volume per person

The speaker button next to a person in the voice list opens a 0 to 200% slider; it is kept by account in the settings.

## Even loudness

Two settings in the voice settings, both off by default, use `SpeechLeveler`: a slow gain that follows how loud a person talks (the RMS of the frames that have speech in them) towards -26 dBFS. It moves only while someone is talking, found by a frame being 10 dB or more above the noise floor (followed from the quietest frames, and never below -55 dBFS), and is held through pauses, so the gain is never raised on room noise (the gain it holds still applies to the noise in pauses, as it does to the voice, so a quiet microphone boosted by 10 dB has its hiss 10 dB louder too; noise removal runs first to keep that low). It rises at 12 dB a second and falls at 40 (TeamTalk's defaults), is limited to 12 dB of boost and 15 dB of cut, and a soft limiter bends peaks past 0.9 towards full scale.

- **Automatic volume for my microphone** (`VoiceSession.AutomaticVolume`) levels your own voice after echo cancellation and noise removal, before it is sent, so everyone hears a quiet microphone raised.
- **Even out how loud people are** (`VoiceSession.LevelSpeakers`) levels each person you hear separately, before their own slider (0 to 200%) is applied, and bends the mix of several people softly instead of clipping it. It also works for people on older versions or with a bad microphone, since it needs nothing from the sender. `SpeakerLevelGainDb` says how much a person is being turned up or down.

The sound of a shared screen and the soundboard are not leveled (the soundboard is matched to one level when a sound is added). The tests run the leveller on made-up speech at different loudness: voices 25 dB apart end up within 3 dB, noise alone is never boosted, and the gain holds through silence. What is not measured yet is how it sounds with real voices and rooms; see issue 115.

`tools/Yaparr.VoiceProbe` is for choosing the settings from real voices: `record` listens to your microphone for 40 seconds and saves a file on your computer (nothing is sent anywhere), and `analyze` runs a recording through the app's noise removal and the leveller with several settings, printing the loudness of your speech and pauses, how far the gain moves, how much the noise in pauses is lifted, and how a quieter or louder microphone would come out.

## Two frames to a packet

Where voice goes straight to each person and each of them takes it (their hello says `Vp`), a packet carries two 20 ms frames: half as many packets, so about 12 kbit/s less wrapping for each person you send to. It adds 20 ms before a frame leaves, and the receiver holds one more frame back, since packets arrive half as often. A lost packet loses two frames: the next one's error correction brings back the second, and the first is made up. Through the tree of a big channel it is the same once everyone in the call takes it (about 17 kbit/s of wrapping for each copy instead of 34): of those a device is not connected to, it knows from the others' links, which say `Vp` for each member. While one person in the call is on an earlier version, or it is not known, a packet carries one frame as before.

## What a packet says about the audio

A voice packet is a header (version and marker, 1 byte; room tag, 4; sequence, 2; timestamp, 4) and an Opus frame. Receivers never used the timestamp, and senders always counted it in steps of 960 from 0, so its low six bits were always zero. The low byte now holds what RFC 6464 calls the client-to-mixer audio level: bit 0 set (so a packet from an older version has none), bits 1 to 6 the loudness of the frame (RMS) in steps of 2 dB below full scale, bit 7 set when the sender takes the frame for speech (`SpeechDetector`: well above the followed noise floor). It is judged on the audio that is sent, after echo cancellation, noise suppression and automatic volume, and on every frame, including those the voice activation holds back. Older versions ignore it, so there is no new packet version and both directions keep working in a mixed call.

A receiver (`RemoteVoice`, `VoiceSession.SpeakerSignal`) keeps a short average of it for each sender. Where there are more than 8 talkers, those who say they are talking come before everyone else, the louder first, and those who say they are not come last, so a noisy microphone with big packets no longer takes a place from someone speaking quietly; a sender that says nothing is ranked by packet size as before (so in a call mixing old and new versions, people on a new version who are talking come first). Anyone who passes a packet on could read the same byte without decoding it. The level is not signed, as the packet is not, so a sender can claim to be talking; the worst that does is take one of the 8 places.

In a big call, where voice goes through a tree, a member that passes voice on has a limit on how much it forwards for others (two fifths of its measured upload, or `MediaBytesPerSecond` until it is measured). When that runs short, frames their senders call silence are the first to go: they may only use the limit while half of it is spare, so the people who are talking get through. Packets that say nothing about their audio (older versions) count as speech.

## Large calls

From nine people the audio travels along a tree, see [Streams and large rooms](streams-and-large-rooms.md). Nothing is sent directly to someone who is deafened (a tree still reaches them, since they may pass audio on), and in a call with more than 8 people only the 8 who are saying the most are decoded and mixed (judged by what their own packets say about being speech, and how loud, when they say it, otherwise by the size of their packets); someone muted, or everyone when you are deafened, is not decoded at all.

## When the connection is lost

In a call an orange bar across the top says the connection to the call is lost and Yaparr is trying again (with more after a minute), and a falling three-note sound plays; a rising one plays and the bar goes when it is back. It counts as lost when you could reach someone in the call a moment ago and now reach nobody for four seconds, and the system saying the network is gone counts at once. Next to a person in the voice list "reconnecting…" shows once they have been unreachable for five seconds. In a call everyone pings the others every couple of seconds, and someone silent for six seconds counts as unreachable if they are seen to ping that way, fourteen if not (older versions only ping every ten; a connection otherwise looks established for 35); people leaving the call, and joining one where nobody answers yet, say nothing (`ConnectionWatch`, `ChatRoom.VoiceReach`). Watching a screen, "Lost the connection to the screen. Reconnecting…" shows over the picture with the same two sounds when the stream loses its parent. Outside a call and a screen watch, the "reconnecting…" under a person's name is all there is, on purpose.

## Voice quality

A voice is sent as Opus (voice mode, 48 kHz, mono, 20 ms frames, in-band forward error correction) at **64 kbit/s** unless another is chosen: **Settings > Voice > Voice quality** offers 64 (best, the default), 48 (balanced) and 32 (least data; what Yaparr sent before). On the wire that is about 90, 70 and 55 kbit/s for each person you send to, while you are talking (the sound plus about 60 bytes of headers on each of 50 packets a second). The setting is `AppSettings.VoiceBitrateKbps` and `VoiceSession.BitrateKbps` (one of `VoiceSession.BitrateChoices`; anything else is `VoiceSession.DefaultBitrateKbps`); it can change during a call, and the encoder takes it up between two frames. Each person hears you at the quality you chose and you hear them at theirs, so nobody has to agree. The phone app uses the same setting and its default, with no choice shown yet.

**Taking orders from your other device.** Another device of the same account can mute, deafen or end the call this device is in (`ChatRoom.ControlOtherDeviceCallAsync` on the other device, and `ChatRoom.HoldToTalkOnOtherDevice` to hold push-to-talk, which `VoiceSession.RemotePushToTalkHeld` lets go of by itself after 1.5 s, `ChatNode.AllowRemoteVoiceControl` here, `ChatRoom.VoiceControlled` for the app to follow). See [Companion mode](companion-mode.md).

Orders from another device also include `Volume` and `LocalMute` for a person, `Sound`, and `Channel` (moving the call to another voice channel in the room); see [Companion mode](companion-mode.md#what-stage-4-does).
