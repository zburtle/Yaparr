# macOS: what it takes to match Windows

[Documentation](README.md)

There is no macOS app yet. This page is the plan for one that does what the Windows app does, made by reading the code and the workflows on 2026-12-17. Nothing here has been built or tried on a Mac. Where a point is a guess about Apple's rules or about a library, it says so; those are the first things to check.

"Parity" here means the Windows app as it is today: what the Linux app already has (Avalonia, the same library, the deb and Flatpak) is not repeated, and Linux-only code is not a template for everything, since Linux and macOS differ most where the Windows and Linux code differ from each other (capture, global keys, tray, notifications, installers).

## Status, 2026-12-19

Everything below has run on a Mac runner in CI (the whole test suite passes there, 2,309 tests, and a set of smoke tests exercises FFmpeg, VideoToolbox, the Keychain and screen capture). No real person's Mac has run it yet.

- macOS FFmpeg libraries for both chips (release `ffmpeg-13` of Yaparr.FFmpeg), downloaded by `FfmpegInstaller`.
- RNNoise for both chips, shipped in `Yaparr.Voice.Rnnoise`.
- The key that seals the secret files is kept in the login Keychain (`MacKeychain`).
- Command and Option instead of Control and Alt in the shortcuts, tooltips and menus (`PrimaryKey`).
- New-message pop-ups through `osascript` (they show as Script Editor until the app is signed).
- `installer/build-macos.sh` makes `Yaparr.app` (single-file, ad hoc signed); the `macos-app` CI job keeps it for a week.
- Releases build the app for both chips as zips; the signed manifest lists them and a running copy replaces its own app (`Updater`, `UpdateVerifier.MacUpdateRunnerScript`). Not yet run for real.
- Sharing a whole screen (`avfoundation`, CoreGraphics screen list, Screen Recording check) or one window (`MacWindows`, `CGWindowListCreateImage`), encoded and decoded with VideoToolbox.
- A camera through `avfoundation`, listed through AVFoundation.
- Push-to-talk outside the window (`MacGlobalKeyHook`) and `yaparr://` links.
- The sound of a share (`MacProcessTap`, macOS 14.2 or newer). The CI runner could not start the tap, so it has never been heard working.

Not done: Developer ID signing and notarization (needs the Apple Developer membership; updates and first launch are ad hoc until then), the menu-bar and Dock polish (the tray icon is not a monochrome template image), native notifications with actions. Touch ID is not on the list: the desktop app lock has no biometric option on Windows either.

## What already works, or nearly

- **The library** (`src/Yaparr`: transport, chat, crypto, DHT, relaying, post-quantum, voice codec with Concentus) is managed code and runs wherever .NET does. Only `UdpMux` and `WireGuardTunnel` set a Windows socket option (guarded by `IsWindows`), which macOS does not need.
- **The window** is Avalonia 12, which has macOS support (Skia, Cocoa). Fonts and the Fluent theme come with it.
- **History** (`Yaparr.History.Sqlite`) says in its project file that its native SQLite covers macOS.
- **ONNX Runtime** (background blur) ships macOS libraries, and `PersonMask` already sets the telemetry switch for macOS.
- **Small things already there:** reveal a file in Finder (`open -R`), hide the window to the Dock on close (`MainWindow.Tray.cs`), file mode 0600/0700 for secret files (`AppData`).
- **Not built for macOS:** the native libraries listed below, the installer, and everything in the table.

## Windows features, and what macOS needs

Size: S is days, M is one to two weeks, L is several weeks. These are guesses for someone who has a Mac in front of them.

| Windows feature | Where in the code | What macOS needs | Size |
|---|---|---|---|
| Build for `osx-arm64` and `osx-x64` | `Yaparr.Desktop.csproj` (WinExe, Windows toast and Velopack parts) | Publish self-contained for both; decide universal or two builds; `.app` bundle layout; `.icns` icon from `assets/logo` | M |
| Secrets sealed with DPAPI (Linux: keyring) | `SecretStore.cs`, `SystemKeyring.cs`, `LibSecretKeyring` | A Keychain-backed `IKeyring` (Security framework, `SecItemAdd`/`SecItemCopyMatching` through P/Invoke, no command-line `security`), plugged in where `s_linux` is. The file-keychain works for an unsandboxed app; the data-protection keychain needs entitlements and a provisioning profile, which is more than is wanted. Update the docs and the "what it does not do" paragraph | M |
| Unlock with the app lock | `AppLock.cs` | Works as is (path comparison is case-insensitive on Windows only; macOS volumes are usually case-insensitive too, so check `PathComparer`). Touch ID for the lock would be the macOS version of the Android fingerprint unlock (LocalAuthentication) | S, then M |
| Single copy per data folder, hand-over of links | `ProfileLock`, `LinkChannel` | The lock is a file lock and the channel a named pipe, which .NET makes a Unix socket on macOS: the length of the socket path is limited (104 bytes), so `LinkChannel`'s pipe name must stay short. Check | S |
| `yaparr://` links | `Updater`/Velopack hooks register them on Windows; `.desktop` files on Linux | `CFBundleURLTypes` in `Info.plist`; Avalonia's activation event delivers the URL to a running copy | S |
| Tray icon, close to the tray | `MainWindow.Tray.cs` (Windows only) | A menu-bar icon (Avalonia `TrayIcon` works on macOS) with the same menu; Dock icon keeps showing; the app keeps running when the window closes, as Mac apps do. Decide whether to offer "no Dock icon" | M |
| Custom title bar | `MainWindow.TitleBar.cs` (Windows only) | Use the native title bar and traffic-light buttons; check the layout under them | S |
| Taskbar flash on a new message | `Notifier.cs` (Windows `FlashWindowEx`; Linux window-manager hint) | Dock badge with the unread count and a bounce (`NSApplication.dockTile`, `requestUserAttention`): needs a small native call, or the Avalonia/ObjC bridge | S |
| Notifications, with a box to type a reply | `WindowsToast.cs`, `WindowsPopups.cs`, `Yaparr.WindowsToast`; plain pop-up elsewhere | `UNUserNotificationCenter` with a text-input action (needs a native bridge, and the app must be a signed bundle for the system to deliver notifications at all). Until then the plain in-app pop-up is what other systems get | L |
| Global push-to-talk (keyboard and mouse) | `GlobalKeyHook`, `GlobalMouseHook` (Windows); portal shortcut (Linux) | A `CGEventTap` or `NSEvent` global monitor, which macOS only allows after the user grants Input Monitoring (and for some uses Accessibility) in System Settings: the app has to ask, explain, and say what to do when it is refused. Until then "while Yaparr is in front" | L |
| Microphone and camera | SoundFlow (miniaudio) for audio; FFmpeg `dshow`/`video4linux2` for cameras (`Cameras.cs`) | CoreAudio works through miniaudio. Usage strings in `Info.plist` (`NSMicrophoneUsageDescription`, `NSCameraUsageDescription`) and the audio-input and camera entitlements under the hardened runtime, or the system never asks and the device stays silent. Cameras through FFmpeg `avfoundation`, and the device list | M |
| Echo cancellation | `Yaparr.Voice.WebRtc` with `SoundFlow.Extensions.WebRtc.Apm` | Checked on 2026-12-18: the package (1.4.2) already ships `osx-arm64` and `osx-x64` natives (`libwebrtc-apm.dylib`), and `WebRtcVoiceProcessorTests` pass on a Mac runner. Nothing to build. What is left is judging the sound with a headset on a Mac | S |
| Noise removal (RNNoise) | `Yaparr.Voice.Rnnoise`, `tools/rnnoise` | `RnnoiseDenoiser` already looks for `librnnoise.dylib` under `osx`. Build it for both architectures (`build.sh` on a Mac, or cross-compile), add to `Rnnoise.Native.targets` and the README table | S |
| Screen and window capture | Windows Graphics Capture through Yaparr's own FFmpeg (`InProcessCapture`, `ShareWindows`, `Displays`); Linux X11 and the portal | The share dialog and `ScreenCapture.WhyNotSupported` say not supported. Needs: a display list and a window list (CoreGraphics `CGWindowListCopyWindowInfo`), capture (FFmpeg `avfoundation`, or ScreenCaptureKit through a native shim for per-window capture and system audio), and the Screen Recording permission, which the system asks for the first time and again after an update in some versions | L |
| Sound of the shared window or screen | `ProcessLoopback` (Windows), `PulseAppCapture` (Linux) | macOS has no loopback of its own: ScreenCaptureKit (macOS 13 and up) can give an application's audio; older systems would need a virtual audio device the user installs, which is not worth offering | L |
| Hardware encoding and decoding | `HardwareEncoders` (NVENC, AMF, QSV, VA-API), `InProcessEncoder/Decoder` (D3D11/12, CUDA, VA-API) | VideoToolbox: `h264_videotoolbox`, `hevc_videotoolbox`; decode through the VideoToolbox hwaccel. Needs the FFmpeg build to include them. AV1 hardware decode exists only on newer chips (check at run time). `GraphicsAdapters`, `ThreadCpuTime` and `ProcessPower` need macOS answers (IOKit or `system_profiler`, `thread_info`) | L |
| FFmpeg builds | `FfmpegInstaller.cs`, repository `Yaparr.FFmpeg`, `tools/Get-FfmpegLibs.ps1` | A macOS arm64 and x64 build of the same pinned commit with `avfoundation`, VideoToolbox and the same trimmed LGPL set, published as release assets with hashes, then listed in `FfmpegPackage.ForThisSystem`. The libraries are downloaded by the app, so they are not in the signed bundle: they must be signed (ad hoc is enough on Apple silicon for the system to load them), and the hardened runtime must allow loading them (`com.apple.security.cs.disable-library-validation`) or they must be shipped inside the bundle | L |
| Background blur | `PersonMask`, ONNX Runtime | Likely works (check the EP list; CoreML is optional) | S |
| Installer and in-place updates | Velopack on Windows (`installer/build.ps1`), MSI, deb, Flatpak; `Updater.cs` | Velopack also packs for macOS (`vpk` makes a `.app` in a `.zip`/`.pkg` and a release list for `osx`); `Updater` has `IsVelopack` logic written for Windows (extension `-full.nupkg`, `releases.win.json`): generalise to `releases.osx-arm64.json`, and pick the right package for the processor. Add to the signed update manifest (`tools/Yaparr.ReleaseSign`). A `.dmg` for the first download | L |
| Code signing | SignPath for Windows; the update manifest is signed by Yaparr's own key | An Apple Developer ID certificate (paid membership), the hardened runtime with the entitlements above, and notarization with `notarytool`, stapled to the bundle. Without them Gatekeeper refuses the download or makes people open System Settings to allow it | M |
| Run on sign-in, power events, machine id | `SystemEvents.PowerModeChanged` (Windows), `MachineId` | Sleep and wake from `NSWorkspace` notifications (or a timer gap check); machine id from `IOPlatformUUID` | S |
| Yaparr Relay (headless) | `apps/Yaparr.Relay`, `Relay.wxs`, Docker | Not needed for a first Mac app; the Docker image already runs on Mac | none |
| Command line tools | `apps/Yaparr.Cli`, `NetAgent` | Build for `osx` as a convenience; the network test tool uses ssh and runs on Mac | S |
| Menus and keys | Ctrl shortcuts everywhere | Cmd instead of Ctrl, the application menu (About, Settings with Cmd+,, Quit with Cmd+Q, Hide), Window and Help menus. Check every `KeyGesture` | M |
| Website and docs | yaparr.com offers the Windows installer to Windows visitors | Offer the Mac download to Mac visitors, say which chips, update `docs/installer-and-updates.md`, `security.md`, `screen-sharing.md`, `voice.md` | S |

## CI and release changes

What is there now (`.github/workflows`): `test.yml` runs tests and builds the desktop app on `windows-latest` (twice: `test` and `test-alone`), plus a Linux screen-sharing job; `release-windows.yml` builds the Windows installer (MSI and Velopack) and the Relay installer, `release-linux.yml` the `.deb` and Flatpak for both architectures, `release-macos.yml` the Mac app, each signing its own update manifest in `publish`; `release-all.yml` calls them with the Android release; `flatpak.yml`, `codeql.yml`, `network-tests.yml`, `nuget.yml`, `android.yml`, `relay.yml`, `pr-title.yml`.

To add:

1. **`test.yml`: a macOS job** on `macos-latest` (Apple silicon) that builds the desktop app and runs the tests, as `test` does. Add an Intel runner (`macos-15-intel`, check the current label, since Apple's Intel runners are being retired) only if Intel Macs are supported. Tests that assume Windows (paths, case, sockets, DPAPI) will fail first; mark them or fix them. The runners have no microphone, camera or screen, so capture and push-to-talk tests need fakes, as the Linux job already does with a virtual X server.
2. **`release-macos.yml`: a `macos` job** (arm64 and x64 in a matrix) that: restores the pinned `vpk`, publishes self-contained for the RID, builds the `.app`, imports the Developer ID certificate into a temporary keychain (secrets in the `release` environment, like the update signing key), signs with the hardened runtime and entitlements, notarizes with `xcrun notarytool` and staples, packs with Velopack and makes the `.dmg`, and uploads the artifacts. The `publish` job takes them into the signed manifest.
3. **Secrets (new):** the Developer ID certificate and its password, and either an App Store Connect API key or an Apple ID with an app-specific password, for notarization. Only `release` environment, only `master`, as for the update key.
4. **`codeql.yml`:** nothing for C# (it builds on Linux); the workflow's `swift` option is not needed unless native Swift code is added for the bridges. If a Swift or Objective-C shim is added (notifications, ScreenCaptureKit, Touch ID), it needs its own build step on a Mac runner and a CodeQL entry.
5. **`network-tests.yml`:** no change; the test rig is Linux machines. Real Mac behaviour needs a Mac.
6. **Native libraries:** a workflow (or a documented script like `tools/rnnoise/build.sh`) that builds the RNNoise and WebRTC audio processing libraries for macOS on a Mac runner and checks in or releases the results with hashes, as is done for Windows and Linux. The FFmpeg builds live in the separate `Yaparr.FFmpeg` repository and need a macOS build there.
7. **`pr-title.yml`, versioning (`semantic-release`):** no change.

## Order

1. **Make it run** (M0): publish for `osx-arm64`, start it, chat works between a Mac and a Windows or Linux copy (the library is the same). macOS test job in CI. Plain notifications, native title bar, Cmd keys, `.app` bundle with icon. Secrets still private to the owner only (the same as Linux without a keyring), said in the docs.
2. **Calls** (M1): microphone and speakers, RNNoise, an answer for echo cancellation, permissions and their strings. This decides whether the app is usable, and needs a Mac with a headset to judge.
3. **Distribution** (M2): signing, notarization, Velopack for macOS, the `.dmg`, the manifest, the website. After this the app can be released to others. The Keychain seal should land with it, since security docs promise it (issue 33 was closed on that promise).
4. **Screen sharing** (M3): FFmpeg macOS builds, display and window lists, capture, Screen Recording permission, VideoToolbox, then the sound of what is shared.
5. **Native polish** (M4): menu-bar icon, Dock badge, reply notifications, global push-to-talk with the Input Monitoring prompt, Touch ID for the app lock, Cmd menus.

## Things to decide or get first

- **A Mac to test on.** Hosted runners have no microphone, camera, screen or user session, so permissions, calls and sharing cannot be checked in CI. A Mac mini (Apple silicon) is the usual answer; a rented one (cloud Macs are billed by the day) works for a trial.
- **Apple Developer Program membership** (paid, yearly) for Developer ID signing and notarization.
- **Which Macs:** Apple silicon only, or Intel too (a second runner, a second FFmpeg and native library build, and a universal or double package). Which macOS versions (ScreenCaptureKit audio needs 13).
- **Echo cancellation approach:** WebRTC's processing built for macOS, or the system's. Prototype before the rest of the voice work.
- **Where FFmpeg lives:** downloaded by the app (as now, with the signing and library-validation consequences above) or inside the bundle (bigger download, simpler trust).
- **A tracking issue.** The old macOS issue (92) is closed; the Mac work needs a new one, with this page as its plan.

## Not on the list

Features the Windows app does not have either, such as Windows-only service installation for the Relay, are not in the plan. The phone app's features (Android push, biometric unlock) are the model for Touch ID and notifications, not requirements.
