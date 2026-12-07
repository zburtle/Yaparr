# Companion mode: what is verified and how to verify the rest

Companion mode (see [companion-mode.md](companion-mode.md)) was built in four stages on branch `ccr-9dbea49f-8lydpx` in an environment that had no Android SDK. This page says what was checked, what was not, and a step-by-step way to check the rest on a machine that can build the Android app.

## What was checked

| Part | How | Result |
| --- | --- | --- |
| Library (`src/Yaparr`, `src/Yaparr.AppCore`) | 42 companion tests: `dotnet test tests/Yaparr.Tests --filter "FullyQualifiedName~Companion"` (`CompanionFeedTests`, `CompanionTextTests`, `CompanionControlTests`, `CompanionTalkTests`, `CompanionMixTests`) | Pass |
| Rest of the test suite | Full run on the branch merged with master (2026-12-06) | 2073 of 2073 pass. (The first run, on the older base, had 6 unrelated failures.) |
| Desktop app (`apps/Yaparr.Desktop`) | Builds with the library; the handlers were written against the library's events | Compiled, not tried by hand with a real phone |
| Android app (`apps/Yaparr.Android`) | Debug and clean Release builds (2026-12-06), both started on an API 36 emulator without a crash; the Mute tile is registered in the package. Pull request CI builds it too | Compiles and starts. The controls were not tried (they need a computer in a call) |

## What was not checked

- **Android compile (done 2026-12-06: it compiles, in Debug and Release).** Every Android file changed in stages 1 to 4 (`Session.cs`, `Chat.cs`, `VoiceChannelVm.cs`, `MainView.axaml(.cs)`, `ConnectionService.cs`, `MainActivity.cs`, `AppHost.cs`, `MuteTileService.cs`). Likeliest trouble: an axaml property or event name, a `Slider` value-changed hook, `DispatcherTimer` use for the 300 ms volume pause, and the `[Service]`/`[IntentFilter]` attributes on the tile.
- **Behaviour on real devices:** the round trip across networks (mobile data against a computer behind a home router, then with a relay and with TURN), hold-to-talk release when the phone sleeps or loses its connection, notification buttons with the screen off, the connection service through doze, and the tile.
- **Desktop with a real phone:** the computer following a volume, channel switch or leave sent from the phone.

## Why the build failed here

The container had .NET 10 and the Android workload, but no Android SDK, and the installer's licence step was not run (it needs the SDK licences accepted, which only you can decide). Hosts needed: `dl.google.com` (and `aka.ms` for the workload installer).

## How to verify

On a machine with a JDK 21, .NET 10 and the Android SDK (or just let CI do it):

1. **Library tests**
   ```
   dotnet test tests/Yaparr.Tests --filter "FullyQualifiedName~Companion"
   dotnet test tests/Yaparr.Tests --filter "FullyQualifiedName~Voice|FullyQualifiedName~Device"
   ```
2. **Android build** (the same as `.github/workflows/android.yml`; opening a pull request runs it):
   ```
   dotnet workload install android
   dotnet build apps/Yaparr.Android -t:InstallAndroidDependencies -p:AndroidSdkDirectory="$ANDROID_HOME" -p:AcceptAndroidSDKLicenses=true
   dotnet build apps/Yaparr.Android -c Release
   ```
   Fix any compile errors; they are the first thing to expect. Warnings are errors in this repo.
3. **Install** the APK on a phone signed in to the same account as a computer running the desktop app, both in one room.
4. **Walk through by stage** (computer in a voice channel, phone not):
   1. Mirror: the phone's voice panel lists the channel's people, rings whoever speaks, shows muted and deafened.
   2. Controls: Mute, Deafen and Leave on the phone act on the computer; the notification's Mute/Deafen/Leave do too. Untick "Let my other devices mute, deafen and end my call" on the computer: the phone should say it is not allowed.
   3. Hold to talk: set the computer to push-to-talk; hold the area, speak, release. Put the phone in airplane mode while holding: the computer's microphone must close within about 1.5 seconds. Press the computer's own key: it takes over.
   4. The rest: press a person on the phone and move the slider (the computer's slider for them follows and the setting is kept); tick silence; play a sound; **Switch there** to move the call; **Move voice to this phone**; add the **Mute** tile in quick settings, check it greys out with no call and toggles mute in one.
5. **Away from home**: repeat 4.2 and 4.3 with the phone on mobile data, and note the round trip for a mute and for a press on each path (direct, relay, TURN).

## Known gaps to decide on

- The tile cannot see whether the *other* device is muted, so for a call elsewhere it shows "not muted".
- No click sound when a hold starts, nothing shown on the computer while it is held, and no talk button in the notification (a notification button cannot be held).
- Open questions are listed in [companion-mode.md](companion-mode.md#open-questions).

## Environment notes (for whoever picks this up)

- In the cloud environment used, .NET 10 was installed with `apt-get install dotnet-sdk-10.0` because `builds.dotnet.microsoft.com` was blocked.
- Commits `e96c85b` (library and computer, stage 4) and `cbdf1c8` (Android stage 4 and docs) are the latest. No pull request was opened.
