# iPhone and iPad app

`apps/Yaparr.iOS` is the start of an iPhone and iPad app, built with Avalonia like the [Android app](android-app.md) and on the same library (`Yaparr`, `Yaparr.AppCore`). It does not exist as an app yet: today it starts and shows whether the phone has an account.

There is no Mac and no Apple Developer membership behind it, so the plan is built around that.

## How it is built

The iOS workload needs Xcode, so the app can only be built on a Mac. The **iOS** workflow (`.github/workflows/ios.yml`) does that on a GitHub Mac runner, for the simulator, on every pull request that touches the app or the library. Nothing is signed, so what comes out runs in the simulator and not on a phone.

## What can be done without a membership or a Mac of our own

- The shared code (the protocol, encryption, storage, rooms and messages), the screens, the app lock with a passphrase, pictures and the Keychain, all tried in the simulator on the runner.
- Native libraries for iOS (RNNoise, FFmpeg), built on the runner.

## What needs a membership (about $99 a year) or a real phone

- Push notifications (Apple's service is the only way to wake the app; it needs a key from a paid account and a server that sends it). Without them messages arrive only while the app is open, because iOS stops network connections soon after an app goes to the background.
- Signing for a phone, TestFlight and the App Store.
- Sharing the phone's own screen (a broadcast extension that has to be signed).
- Anything that depends on real hardware: the microphone and camera, voice quality, cellular and Wi-Fi handover, behavior in the background.

## Order of work

1. A head that builds and starts in the simulator (this).
2. Move what the Android app has that is not tied to Android (the session, the chat list, the settings screens, about sixty of its files) into a library both apps use, so the phone screens exist once.
3. iOS pieces behind the Android ones: where the profile is kept, Keychain, passphrase lock, photo chooser, notifications while the app is open, QR scanning.
4. Voice and watching a shared screen (VideoToolbox decoding), with native libraries built for iOS.
5. With a membership: signing, push, TestFlight, the broadcast extension.
