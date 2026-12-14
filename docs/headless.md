# An always-on device

[Documentation](README.md)

Your devices catch each other up only while they are online together. A device that is always on closes that gap: one more device linked to your
account, on a home server, a NAS, a Raspberry Pi or a PC that stays on. It has no window. You run it as a **Docker container** or as a **Windows
service**, whichever suits the machine.

While it runs, it:

- is in your account's rooms, and joins and leaves them as you do on your other devices;
- keeps what is said there (as much and as long as the apps do) and your direct chats, and hands them to your other devices and, for a room, to
  other members;
- relays for your rooms and your friends when it can be reached from outside (see [Relaying](relaying.md)).

It does not join calls, show notifications, mark anything as read, or sign in to Yaparr Cloud. Friend relaying is for your friends, not for your
own other devices.

It links with a code, like any new device: on your computer or phone, make a code to link another device. The code works once, for ten minutes,
and the device that made it has to stay open until the new one is linked.

## Docker

The image is `ghcr.io/zburtle/yaparr-device`, for `amd64` and `arm64` (a Raspberry Pi with a 64-bit system). Save
[compose.yml](../apps/Yaparr.Device/compose.yml), put the code in a file named `.env` beside it, and start it:

```sh
echo "YAPARR_LINK_CODE=K7QD-M3XF-9PLR-2WTE-HV8N" > .env
docker compose up -d
docker compose logs -f
```

Without compose:

```sh
docker run -d --name yaparr --restart unless-stopped --network host -v yaparr:/data -e YAPARR_LINK_CODE=K7QD-M3XF-9PLR-2WTE-HV8N ghcr.io/zburtle/yaparr-device
```

Use the host's network (Linux). Behind Docker's own network the device can still receive and keep messages, but others can hardly reach it, so it
relays little; Docker Desktop on Windows and macOS is behind such a network whatever is asked for.

Once it is linked the code is no longer used. If it was wrong or too old, a new one can be given without starting over (it is taken up within two
minutes):

```sh
docker exec yaparr sh -c 'echo K7QD-M3XF-9PLR-2WTE-HV8N > /data/link-code.txt'
```

(With compose the container has a name of its own: `docker compose exec yaparr sh -c '...'`.)

To build the image yourself, from the root of the repository: `docker build -f apps/Yaparr.Device/Dockerfile -t yaparr-device .`

## Windows service

Download `Yaparr-device-<version>-windows-x64.zip` from the [releases](https://github.com/zburtle/Yaparr/releases), unzip it, and in a terminal
**opened as administrator**:

```powershell
.\Yaparr.Device.exe install --code K7QD-M3XF-9PLR-2WTE-HV8N
```

This copies the program to `C:\Program Files\Yaparr Device`, adds the service `YaparrDevice` (it starts with Windows, runs as Local Service and is
restarted if it stops), and a firewall rule so that others can reach it. The profile and the log (`logs\device.log`) are in
`C:\ProgramData\Yaparr.Device`, which only the service and administrators can open. Without `--code`, or with one that did not work, put a code in
`link-code.txt` in that folder.

To update, run `install` again from the new download. `.\Yaparr.Device.exe uninstall` removes the service and the program, and leaves the profile.

It is separate from the desktop app: the two can run on one computer, as two devices of yours.

## The profile

It holds your account key and your history. On Windows the key is sealed to the service's account. In a container there is no keyring, so it is only
protected by who can read the volume: use a machine you trust. If it is lost, remove the device from your account on another one (see
[Devices and accounts](devices-and-accounts.md)).

`--data <folder>` (or `YAPARR_DATA`) puts the profile elsewhere; `--verbose` (or `YAPARR_VERBOSE=1`) writes the full log to the console.
