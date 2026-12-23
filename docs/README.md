<p align="center"><img src="../assets/logo/yaparr-icon.svg" alt="Yaparr" width="96"></p>

# Yaparr documentation

Yaparr is a serverless chat, voice and screen sharing library for .NET with a desktop app. These pages describe how it works and how to use it. What is still to do is in the [backlog](../BACKLOG.md); the [main README](../README.md) is the short introduction.

## Using Yaparr

- [Guides](guides/README.md): short explanations of the settings, which the apps link to from "Learn more about …".
- [Getting started](getting-started.md): use the library from code and try the command line.
- [The desktop app](desktop-app.md): the chat app, its notifications, diagnostics and logs.
- [Installer and updates](installer-and-updates.md): the Windows installer (and the MSI), the .deb and how the app updates itself.
- [macOS: what it takes to match Windows](macos-parity.md): the plan for a Mac app, and the CI changes it needs (nothing is built yet).
- [Devices and accounts](devices-and-accounts.md): changing your name, linking devices, backing up.
- [Log reports](log-reports.md): sending logs to the developer, if you choose to: when, what is in them, and what the server has to accept.

## Features

- [Rooms and messages](rooms-and-messages.md): forwarding, connection limits, presence, catch-up, searching messages and delivery.
- [Pictures and GIFs](pictures-and-gifs.md)
- [File sharing](file-sharing.md)
- [Yaparr Cloud](yaparr-cloud.md): what the optional account does, what it keeps and what the server can see, in plain words.
- [Mailbox](mailbox.md): messages and pictures left on Yaparr Cloud, locked, for people who are offline (design).
- [Subscriptions](billing.md): a paid plan for Yaparr Cloud, with Polar taking the payments and the provider kept swappable (design).
- [Email](email.md): the links Yaparr Cloud emails when a person asks (choose or reset a password), and nothing else.
- [Voice channels](voice.md)
- [Companion mode](companion-mode.md): controlling a call from the phone while the computer runs the game ([what is verified and how to check the rest](companion-mode-verification.md)).
- [Soundboard](soundboard.md)
- [Plugins](plugins.md): shared activities such as chess, run by a plugin in a sandbox (the first one is built, installing others is not).
- [Sharing a screen](screen-sharing.md)
- [Moderation and blocking](moderation.md): blocks, owners, admins, bans, replacing the room secret and channels.
- [Yaparr Relay](headless.md), an always-on device: a Docker container or a Windows service linked to your account on a machine that never sleeps.

## How it works

- [How it works](architecture.md): the layers, hole punching, address records and channels.
- [Connecting across networks](connecting-across-networks.md): port mapping, STUN, TURN (including sharing a relay) and the built-in VPN.
- [Relaying](relaying.md): how members carry connections for each other.
- [Post-quantum key exchange](post-quantum.md): adding ML-KEM to each connection's keys.
- [Post-quantum signatures](post-quantum-signatures.md): an ML-DSA key beside each account's ECDSA one (stages 1 to 4 built, except on presence).
- [Streams and large rooms](streams-and-large-rooms.md): trees for video and big voice channels.
- [Security](security.md): identities, encryption, invite-only rooms and secrets on disk.
- [Known limitations](known-limitations.md)

## Working on Yaparr

- [Development](development.md): layout, tests, network tests and releases.
- [Styling guidelines](styling.md): the colours, type, corners and layers of the desktop and Android apps, and how to keep them alike.
