# Yaparr Relay

[Documentation](README.md)

Your devices catch each other up only while they are online together. A device that is always on closes that gap: one more device linked to your
account, on a home server, a NAS, a Raspberry Pi or a PC that stays on. **Yaparr Relay** is that device. It has no window. You run it as a **Docker container** or as a **Windows
service**, whichever suits the machine.

While it runs, it:

- is in your account's rooms, and joins and leaves them as you do on your other devices;
- keeps what is said there (as much and as long as the apps do) and your direct chats, and hands them to your other devices and, for a room, to
  other members;
- relays for your rooms, your friends and your other devices when it can be reached from outside (see [Relaying](relaying.md)).

It does not join calls, show notifications, mark anything as read, or sign in to Yaparr Cloud.

It links with a code, like any new device: on your computer or phone, make a code to link another device. The code works once, for ten minutes,
and the device that made it has to stay open until the new one is linked.

## Docker

The image is `ghcr.io/zburtle/yaparr-relay`, for `amd64` and `arm64` (a Raspberry Pi with a 64-bit system). Save
[compose.yml](../apps/Yaparr.Relay/compose.yml), put the code in a file named `.env` beside it, and start it:

```sh
echo "YAPARR_LINK_CODE=K7QD-M3XF-9PLR-2WTE-HV8N" > .env
docker compose up -d
docker compose logs -f
```

Without compose:

```sh
docker run -d --name yaparr --restart unless-stopped --network host -v yaparr:/data -e YAPARR_LINK_CODE=K7QD-M3XF-9PLR-2WTE-HV8N ghcr.io/zburtle/yaparr-relay
```

Use the host's network (Linux). Behind Docker's own network the device can still receive and keep messages, but others can hardly reach it, so it
relays little; Docker Desktop on Windows and macOS is behind such a network whatever is asked for.

Once it is linked the code is no longer used. If it was wrong or too old, a new one can be given without starting over (it is taken up within two
minutes):

```sh
docker exec yaparr sh -c 'echo K7QD-M3XF-9PLR-2WTE-HV8N > /data/link-code.txt'
```

(With compose the container has a name of its own: `docker compose exec yaparr sh -c '...'`.)

To build the image yourself, from the root of the repository: `docker build -f apps/Yaparr.Relay/Dockerfile -t yaparr-relay .`

## Windows service

Download `YaparrRelay-<version>-x64.zip` from the [releases](https://github.com/zburtle/Yaparr/releases), unzip it and open the installer in it. It
asks for the link code, installs the program to `C:\Program Files\Yaparr Relay`, adds the service `YaparrRelay` (it starts with Windows, runs as
Local Service and is restarted if it stops) and a firewall rule so that others can reach it. The installer is not signed, so Windows warns first.

Without the window, from a terminal opened as administrator:

```powershell
msiexec /i YaparrRelay-<version>-x64.msi /qn LINKCODE=K7QD-M3XF-9PLR-2WTE-HV8N
```

The profile and the log (`logs\relay.log`) are in `C:\ProgramData\Yaparr.Relay`, which only the service and administrators can open. If the code
was left out or did not work, put one in `link-code.txt` in that folder.

To update, run the newer installer. To remove it, use Windows' list of installed apps; the profile is left.

It is separate from the desktop app: the two can run on one computer, as two devices of yours.

## Behind a reverse proxy

A reverse proxy that forwards **raw UDP**, such as [Pangolin](https://docs.pangolin.net/manage/resources/public/raw-resources), can give Yaparr Relay
a public address without opening a port on the router where it runs. A proxy that only carries web traffic (HTTP and HTTPS) cannot: Yaparr is UDP.

Yaparr Relay cannot find the proxy's address by itself, so give it the name and port the proxy forwards from. It then listens on that port (or on
`--port` / `YAPARR_PORT`, if the proxy sends to another), publishes the address for your devices and offers it to your friends.

- Docker: `YAPARR_ADDRESS=relay.example.com:41000` in `.env` or with `-e`.
- Windows: the installer's "Public address" field, or `msiexec ... PUBLICADDRESS=relay.example.com:41000`. To change it later, edit
  `C:\ProgramData\Yaparr.Relay\address.txt` and restart the service.

With Pangolin (your own server; on Pangolin Cloud raw resources need a remote node), taking port 41000:

1. In `config/config.yml`, allow raw resources:

   ```yaml
   flags:
     allow_raw_resources: true
   ```

2. In `docker-compose.yml`, publish the port from `gerbil` (`- 41000:41000/udp`), and open it in the server's firewall.
3. In `config/traefik/traefik_config.yml`, add an entry point:

   ```yaml
   entryPoints:
     udp-41000:
       address: ":41000/udp"
   ```

4. Restart the stack, then add a raw UDP resource on public port 41000 whose target is port 41000 of the machine running Yaparr Relay.

Traefik's timeout for a quiet UDP caller, 3 seconds unless changed, can stay as it is: Yaparr Relay pings every second on connections that come
through the proxy (from a local address, as the proxy's end of its tunnel is), and the other end answers.

The proxy takes no part in who may connect: the resource is open to the internet, as a forwarded port would be, and Yaparr's own encryption and
identities do the rest. Everything that comes through the proxy uses the server's bandwidth.

## The profile

It holds your account key and your history. On Windows the key is sealed to the service's account. In a container there is no keyring, so it is only
protected by who can read the volume: use a machine you trust. If it is lost, remove the device from your account on another one (see
[Devices and accounts](devices-and-accounts.md)).

`--data <folder>` (or `YAPARR_DATA`) puts the profile elsewhere; `--verbose` (or `YAPARR_VERBOSE=1`) writes the full log to the console.
