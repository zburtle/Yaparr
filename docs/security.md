# Security

[Documentation](README.md)

## Security

Identity is an ECDSA P-256 key; `PeerId` = SHA-256 of the public key. The hello carries an ephemeral
ECDH key signed by the identity key; session keys come from HKDF and traffic is AES-256-GCM with replay protection.
When both ends can, ML-KEM-768 (FIPS 203) is added right after the handshake and the keys are made from both secrets, so that traffic recorded today stays
closed to a future computer that breaks the elliptic curve. A connection to an older version uses ECDH alone (see [the design](post-quantum.md)); signatures
are still ECDSA, and secrets sent earlier over ECDH-only connections are not protected by this. Each account also has an ML-DSA key that it proves on such
connections and others remember. Room control (admins, bans and deletions, channels, a new room key) is signed with it too, and refused without it from
someone whose key is remembered. Room and direct messages are signed with it, and marked when the signature is missing; sounds, GIFs, playlists and avatars are refused without it; voice state is required to be signed with it from people who have been seen doing so, and presence is not signed with it (see [the design](post-quantum-signatures.md)). A person's details say whether their key is remembered, and you can compare a security code with them to mark it verified.
**Rooms** (`JoinRoomAsync(RoomKey)`) are invite-only: a room is a random 256-bit key. The DHT topic is derived from it,
so outsiders can't find the room or its members, and each connection proves key knowledge with an HMAC bound to that
connection's session and the prover's id (not replayable or reflectable, and it reveals nothing to non-members).
Peers without the key never become members, receive introductions or see messages. Share `key.ToString()` out of
band. Anyone holding the key is in, and removing one person means making a new key. There are no open rooms that
anyone can join by name; versions before 1.4 had them, and those rooms are not found by this version.

**Links.** The desktop app shares rooms and people as `https://yaparr.com/join#<invite>` and `https://yaparr.com/chat#<peer id>`.
The secret is in the fragment, which a browser never sends to a server, so the web site and its host never see a room key. The
page only hands it on to `yaparr://join/<invite>` or `yaparr://chat/<peer id>`, which the operating system opens in the app. The app
parses a link strictly (a room key must parse as one, a peer id must be 64 hex characters, anything else is ignored) and never acts
on one without asking first, because joining a room or starting a chat shows your IP address to the other side. A copy of the app
that is already running receives the link over a pipe only the same user can use.

## Connections and replays

A hello is a signed statement that a temporary key belongs to its author. It proves who the key is for, not that the sender holds it, and anyone who ever connected to the author has a copy that can be repeated. So a hello only makes a candidate session. The connection counts as made, or the session is replaced (a peer that restarted), once a frame arrives that is sealed with that candidate's keys, which only the holder of the temporary key can make. Candidates that are not confirmed disappear after eight seconds, connections started by someone else wait in a room of 64 (at most 4, and 30 new ones in ten seconds, per address), and a repeated hello does not count as having heard from the other end.

## What is and is not protected

- **Protected:** what is said in a room (encrypted between members, signed by its author, readable only with the room key), who may join one (the key), and updates (on the computer, from this repository's releases and only when [signed by the project](installer-and-updates.md#signed-updates); on Android, checked against GitHub's published SHA-256 and Android's own signing key).
- **Not hidden:** that you use Yaparr Cloud. A device that is signed in to a server says so to the people it connects to, and the apps show a small cloud outline next to that person's name. It is what the device says about itself, not a proof, and it unlocks nothing. Your IP address: Members of a room see it, because they connect to you directly. The BitTorrent DHT sees it too, and so do the STUN servers used to find your public address (Google's and Cloudflare's by default; the list is in `network.json`). A TURN relay, when one is set up, sees the addresses and timing of what it forwards, never the content.
- **Messages left for people who are away:** with a Yaparr Cloud account, when someone you know is away, a locked copy of a room message or direct message, and of a picture, is also left on the server for up to 7 days (nothing is left when everyone known is connected, and you can turn it off), sealed (AES-256-GCM) with a key that only the room's members, or the two people of a direct chat, have, and which the server never has. The server cannot read it or change it unnoticed, but it sees that an account left or fetched something, when, how big, and an opaque mailbox id (see [Mailbox](mailbox.md)). Nothing is left there without a Yaparr Cloud sign-in.
- **The gateway for networks that block UDP:** when UDP does not get out of your network and you are signed in, the apps send their UDP traffic to your Yaparr Cloud server inside a WebSocket (messages and voice; not screens). What the devices say to each other is locked between them as always; the server sees that your account used it, when and how much, and the IP addresses and ports your traffic went to and came from. See [Yaparr Cloud](yaparr-cloud.md) and [Connecting across networks](connecting-across-networks.md).
- **What the app contacts:** the DHT bootstrap nodes (`router.bittorrent.com`, `dht.transmissionbt.com`, `router.utorrent.com`, `dht.libtorrent.org`), the STUN servers, the TURN relay you set up, other members, Cloudflare's speed test (`speed.cloudflare.com`: a device that can relay uploads a few megabytes of random bytes shortly after starting and every six hours, to know how much it can pass on; not while Yaparr's VPN or gateway is on), and GitHub: the update check at start and every six hours while the app is open (`api.github.com`; when it finds something newer, or in a Flatpak, also the release's signed manifest on `github.com`, for [security fixes](installer-and-updates.md#security-updates)) and, the first time you share or watch a screen on a computer that has no copy, the FFmpeg download (`github.com`). There is no account and no analytics; [logs are sent to the developer](log-reports.md) (to cloud.yaparr.com) unless you turn that off in Settings > About. (ONNX Runtime, which runs the person model of background blur, would report its use to Microsoft by default; Yaparr turns that off before it starts, and takes its reporting provider out of the Android app: see [desktop-app.md](desktop-app.md#video-calls).) The update check at start can be switched off (Settings > About > "Look for new versions when Yaparr starts and every few hours" on the computer, the same choice in the phone app's settings); Help > Check for updates always works, and in a Flatpak (which updates itself) there is no check.
- **Not independently reviewed:** the protocol, the room proofs and the built-in WireGuard client. The WireGuard client is experimental.
- **Pictures and screens from other members** are decoded by native libraries (SkiaSharp for pictures, FFmpeg, trimmed to the VP8 and H.264 decoders, for screens). Headers are checked first, and FFmpeg runs as a separate process, but a flaw in a decoder is a flaw that a member could reach, so keep Yaparr up to date.

## Secrets on disk

On Windows the identity, settings (private room keys), account settings, the WireGuard config, the TURN password and the history key are sealed with DPAPI, so only that Windows user on that PC can read them. On Linux the desktop app does the same with a random key kept in the system keyring (GNOME Keyring or KWallet through libsecret; in a Flatpak, through the desktop's secret portal), which the desktop usually opens when you sign in; see [the Linux keyring](#the-linux-keyring). Room and direct message history, each room's list of sounds (their names and who added them), and the pictures, GIFs and sounds, are encrypted with AES-GCM under that key (each line or 64 KB piece is tied to its file and place, so pieces cannot be moved, swapped, cut off or changed; files from earlier versions are sealed at the next start, a list of sounds sealed with another key is kept aside as `.unreadable` and fetched again from the room). Profile export writes the sealed files unsealed (with the history key) so a backup opens elsewhere, and importing seals them again, so keep the export zip safe.

**If Windows cannot open them.** An administrator resetting your Windows password, or copying the data folder to another computer or account, leaves DPAPI unable to open the files. Yaparr then does not start: it says so and leaves them as they are, rather than making a new account beside them. Putting the old password back often lets Windows open them again; otherwise choose **Move it aside** in the message Yaparr shows (`StartupFailure.MoveAside`: the folder is renamed to `<folder>.unreadable-<date>` next to where it was, nothing is deleted, and the next start is a first one), then restore a backup or link the device again. The same button is offered when the Linux keyring was reset. A single damaged file is still repaired from its copy.

**Not covered:** pictures' small previews and other content are in plain form in memory while Yaparr runs, as anything shown on screen has to be.

### The Linux keyring

- **Turning on.** It needs no setting. At the first start with a working keyring the key is made and stored, and the identity, settings, account settings, history key and Yaparr Cloud sign-in are sealed then; other secret files are sealed when they are next written. With no keyring (a bare window manager, or a Flatpak on a desktop without the secret portal) the files stay as before, private to their owner, and the log says so. A keyring that does not answer is given up on after 30 seconds.
- **A keyring that cannot be opened.** Once files are sealed, Yaparr does not start without the key: it says so and leaves the files as they are. Unlock the keyring and start it again. This can happen with automatic sign-in, where the desktop asks for the keyring's password itself, or in a session without a keyring (over SSH).
- **Moving or restoring.** Copying the data folder to another computer or account no longer works, and neither does keeping it after the keyring is reset. Use a profile export, a backup or device linking.
- **Older versions** of Yaparr cannot read sealed files, and set them aside as damaged, so export your profile before going back to one.
- **What it does not do.** A program running as you can ask an open keyring for the key, as it can use DPAPI on Windows. What the keyring protects against is a copy of the folder. macOS is not covered.

## App lock

**Settings > Privacy & security > App lock** (on the phone too) sets what Yaparr asks for each time it starts (`AppLock`): a passphrase of its own, of at least six characters, or, on a device signed in to Yaparr Cloud, your Sync key. To choose the Sync key you type it, which shows you have it; if the Sync key is later replaced on that device, the lock takes the new one. The Sync key is long and random, so it cannot be guessed, but anyone who has it and your Yaparr Cloud sign-in can already restore your account. Everything `SecretStore` writes in the data folder (the list above, sign-ins, sync state and the copies kept for repair) is then encrypted with a random key before the Windows or keyring sealing, and that key is stored in `applock.json`, sealed with AES-GCM under a key made from the passphrase with Argon2id (64 MiB, three passes). Since the history key is one of those files, message history and pictures cannot be read either. It works the same on Windows, Linux and Android.

**Fingerprint or face on Android (10 and up).** With the lock on, **Unlock with fingerprint or face** keeps the lock's random key in a second place: sealed (AES-GCM, `BiometricUnlock`) with a key in the phone's hardware keystore that can only be used right after a strong biometric check, and that the phone destroys when a fingerprint or face is added or the screen lock is removed. The sealed key is `applock-bio.dat` in the data folder and is useless on any other phone or copy of the folder; the passphrase is not stored anywhere and still always works. Yaparr asks for the biometric when it opens locked, with the passphrase box beside it. Turning the lock off or on again takes the file away, as does a biometric that no longer works (the person is told and uses the passphrase). Someone who can unlock the phone with a fingerprint or face that is set up on it can open Yaparr, so this is as strong as the phone's biometric; whoever has only a copy of the folder gets nothing from it. The prompt is Android's own (`BiometricPrompt`, with the `USE_BIOMETRIC` permission, granted at install): no library and no Google services.

What it does not do:
- It does not lock a running app. While Yaparr runs, in the notification area or in the background on a phone, the key is in memory and opening the window asks for nothing.
- A phone that restarts, or a push that wakes an ended app, gets nothing until Yaparr is opened and unlocked.
- There is no recovery from a forgotten passphrase (a lock on the Sync key opens with your saved copy of it). Link the device again, or restore a backup (a backup is not covered by the passphrase; it has its own). To start over, delete the data folder, or clear the app's data on Android.
- Guessing is slowed, not limited: a short or common passphrase can still be found by someone with a copy of the folder.
- The list of peer addresses, logs, the TURN password in `network.json`, and what was on the disk before it was turned on are not covered.

## Limits on what a peer can do

Each connection has allowances for frames, bytes, messages, sound plays and sound lists, and a peer that keeps going past them is disconnected (`PeerLimits`) and refused when it connects again: for a minute the first time, twice as long each time it floods again soon after the ban ended (up to an hour), starting over once it has stayed away for as long as the last ban (`FloodBans`; `PeerLimits.BanFirst` and `BanLongest`, zero turns it off). It is the device that is refused, only while the program runs, and your own devices are never banned; someone who comes back with a new identity starts fresh, as before. A reliable message is capped at 4 MB, a connection at 16 channels, 256 connections are kept, and silent connections are closed.

Voice and stream packets, DHT questions and relaying have limits too. These drop what is over and do nothing else: nobody is disconnected for them, so a limit that turns out too tight cannot cut a call off.

- **Voice** sent straight to you: 200 packets a second from a connection (a speaker sends about 50), 500 at once.
- **Streams**: from one neighbour in a stream's tree, four times the bitrate the stream was announced with, and never less than 2 MB/s and 8,000 packets a second, with two seconds' worth at once. What is over is dropped before its signature is checked or it is passed on.
- **DHT**, when this device answers others: 20 questions a second from one address (60 at once) and 200 from all of them together (400 at once). What is over gets no answer.
- **Relaying** grows and shrinks with the measured upload (see [Relaying](relaying.md)).

Updates are checked before they are installed; see [Installer and updates](installer-and-updates.md). What is still open is in the [backlog](../BACKLOG.md).
