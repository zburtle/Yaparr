# Relaying

[Documentation](README.md)

If two room members can't punch through to each other (typically both behind symmetric NATs) but a
third member can reach both, then after `RelayFallbackDelay` (8 s) they open a connection *through* that member.
The whole connection (handshake, identity check, encryption, reliable channels) still runs end to end between the
two peers; the relay only forwards opaque datagrams and cannot read or alter them. It only forwards between two
members of a room it shares with both, and only over direct connections (no relay chains). Both sides keep
trying direct, and a direct path replaces a relayed one as soon as it works. `PeerInfo.IsRelayed` tells you which
you have. Relayed paths add latency and spend the relay's bandwidth. Disable with `EnableRelaying = false`.

Relaying for others is on by default and can be turned off (Settings > Network > Relaying, "Help others connect",
on the computer and the phone; `ChatNode.RelayForOthers`), which is meant for a connection with a data cap. Turned
off, a device neither relays connections nor passes streams on to others, but is still relayed itself when it needs
to be. A phone does the same by itself while its network is metered (mobile data, a hotspot) or battery saver is on,
and starts again afterwards; the setting stays as it is. Otherwise a node relays when its network allows it (a public address, an open port mapping, or a
router that keeps the same public port for every destination: `ChatNode.IsRelayCapable`) and refuses otherwise,
so members behind strict routers never carry anyone's traffic. Members announce this to the people they are
connected to (`Rly` in the hello, and a `caps` message when it changes), and a peer only asks members that can
relay. A relay's work is capped (`PeerNetworkOptions.RelayBytesPerSecond`, `RelayBytesPerSender` and
`MaxRelayedPairs`, about 2 Mbit/s in total and 750 kbit/s from one sender by default) and `ChatNode.RelayStats` shows what it has passed on.
Once its upload has been measured, the total is a fifth of it instead, between about 0.5 and 34 Mbit/s, and one sender gets the same share of it as before (at least 260 kbit/s).

A shared screen or camera needs far more than that, so while someone shares one with a room, what a member relays
**from the sharer** to another person in that room comes out of what the member gives to passing streams on (two fifths
of its measured upload, at least 128 KB/s; 384 KB/s until measured), shared with any forwarding it does as a viewer.
The caps above stay free for everyone else. It ends when the share does, and nothing else is let through faster: not
the other direction, not people who share no stream, not voice channels. A member of the room who announces a share
only to use it gets no more than that same slice of your upload; blocking them stops relaying for them. If a
connection ends up on the shared TURN server and a capable member can carry it instead, it moves to that member
and the server is left alone.

Someone you reach through a member also keeps a **standby path** through a second capable member (opened a few
seconds after the first, and refreshed with the same 4 s keep-alives). If the member in use disappears, the standby
takes over at once: same person, same state, no new handshake and no disconnect/connect events
(`PeerNetwork.ConnectionPromoted`); anything not yet confirmed is sent again on it. Room references depend on the
connection's session, so both sessions are understood while the switch settles. A direct connection, when one works,
replaces a relayed one and its standby is closed.

**Beside a direct connection** a standby is kept too, in a small group: while you are connected to no more than six people, so that the spares (one pair each on the member
that carries it, of its 24) cannot crowd out people who need relaying. The one of the two with the lower id opens it, once the
connection has lasted 15 seconds, and it is given up if the group grows past that. It is kept on neither a phone nor anything else that is not
relaying for others just then. While it is there the direct connection is checked like a relayed one (a ping every 4 s, given up after 15 s of silence instead of 35 s).
If the direct path is lost the standby takes over, and the direct address is tried again (after 2 s, then 1, 5 and 15 minutes), since a member carries less than a direct
path does. A connection that is ended, by either side, is not taken over. An older version keeps no standby beside a direct connection and does not answer the offer, so
it is made less and less often.

If the member carrying a connection leaves and there is no standby, both ends move to another capable member
straight away, without the usual `RelayFallbackDelay`. Any member who says it is connected to the other person can take over, not only the one
who introduced them. A member that leaves without saying goodbye is noticed within about 15 s on a relayed path
(4 s keep-alives, 15 s idle limit, against 10 s and 35 s on direct ones). Messages not yet confirmed are sent again
on the new path.

## Friends and your own devices relay for each other

Friends (see the friends list in the apps), and the devices of one account, carry each other's connections even when they share no room, which the
rules above do not allow. Below, "friend" means either. An [always-on device](headless.md) at home is the best relay a person has: their own devices
are listed before their friends. It is on by
default: "Relay for friends" (`ChatNode.RelayForFriends`; a choice of each device, and paused on a phone like relaying for others). Both sides need a
version that knows about it.

- The app tells the node who the friends are (`ChatNode.SetFriends`), and friends stay connected, looked for again at growing intervals up to ten minutes.
- A friend that a stranger can dial (a public address or a mapped port; a router that only keeps the same port is not enough) tells its friends the address
  (`frl` in the hello and in a `caps` message).
- A device behind a strict router that is connected to such a friend lists up to two of them in its address record, with a signature of their own that older
  versions ignore. A device that others can reach directly lists nobody.
- Someone who cannot connect to that device, and has no room member to go through, reads the record, dials the friend and connects through them
  (`ConnectVia`). The listed friend comes before the shared TURN server: a connection on the server moves to them.
- The friend forwards between any two people connected to it directly when one of them is its friend. The other end accepts it only from a friend whose offer
  it took, and the handshake still proves who is calling.

The friend cannot read or change anything, but it sees who is talking to whom, their addresses and how much is sent, and the other person sees the friend's
address. **The address record is public to anyone who knows your id**, so someone looking for a friend of yours behind a strict router can learn your id and
address and link the two of you. Turning the switch off stops the forwarding at once and takes the listing down.

The relay cannot tell a screen share from anything else, so what it passes on to or from a friend who is in none of its rooms may use the larger allowance for
shared screens described above, on top of the ordinary caps. A stranger who is let in over the connection limit to reach a friend stays only if something is
passed on for them.

## Meeting through two strict routers

A router of the strict kind gives a new public port to every destination, so two members behind such routers cannot guess each other's ports from far away (`PeerNetwork.GuessPorts` tries the ports around the one they were told, and only works when nothing else was sent in between). While they are connected through a member or the shared server, they try again, and measure first (`ChatNode.Punch.cs`, `PortPunch.cs`):

1. The one with the lower id sends `pnch` `req|round` over the path they have. The other asks two STUN servers it has not just used (new destinations, so the router gives each a new port) and sees how its router counts: the step between the two ports (1 to 16) and the next port (`PortPrediction`). A router that picks random ports gives a jump, and nothing is tried.
2. It answers `inf|round|address|next port|step`. The asker measures the same way, answers the same, and at once sends one hello to each of the other's next 24 ports, in order. The other does the same when it hears it. Each hello is a new destination, so the i-th one leaves from the port the other side aims its i-th at, and the two meet if the routers gave no port to anyone else in between.
3. If a hello is answered from the port that was aimed at, the connection is direct, and replaces the relayed one as any direct connection does; otherwise the attempt is closed after 4 s. Up to five tries 6 s apart, then 15 minutes' rest.

Only to an address we already know for that person (a candidate or their direct address), so the message cannot make us send packets to someone else. The numbers are `ChatNode.PunchCounts` and "strict routers tried to meet" in the diagnostics. It is not tried unless both are strict (a member says so in its hello, `Sym`), and `ChatNodeOptions.PunchPorts` turns it off. A port given to anyone else between the measurement and the sending (a DHT query to a new address, a new person dialled) spoils one try, which is why it is tried again; a router that picks random ports is not helped. It has been tested against a model of such routers and between two nodes on one computer, not against real ones yet.

## How connections end up

`ChatNode.GetConnectionPaths()` says how the people you are connected to are reached right now (directly, through a member, or through the shared TURN server) and counts, since the node started, the connections made each way, the connections moved off the shared server onto a member, and the times a standby path took over from one that was lost. They are the numbers to look at to see how much load the members take off the server, and what a standby for every connection would have cost.

The network check (Settings > Network) shows them under "Connected to N people", in "Some connections use the shared server" (only when there are any, with a note that its bandwidth is limited) and "Connections since Yaparr started"; the relay counters of the member relay ("You help others connect") are in the same list. Settings > Diagnostics > Copy diagnostics has the same figures in one line.


## Network health (why can't I hear them?)

`ChatNode.GetNetworkHealth()` gives, for each person you are connected to, how they are reached (`PeerLink`: direct, through a member, through the shared server, not responding), the member carrying the connection (`Via`), whether they say they relay (`RelaysForOthers`), the round trip, the share of packets lost when something measured it, and a plain-language diagnosis from `HealthDiagnoser.Diagnose` (for example "Audio goes through Alex because your router is strict."). A diagnosis has a level (the same `CheckLevel` as the network check) and a suggested fix (`HealthFix`): ask a member to relay, set up or turn on a TURN relay, wait (Yaparr is already retrying or looking for a member), or ask them to check their network. Loss above 5 % and a round trip above 300 ms make a connection a warning.

`ChatNode.GetRoomGraph(roomId)` says who in a room is connected to whom: this device's own connections plus the connections each member reports to us. `RoomGraph.Groups` splits the members by who can reach whom, and `IsSplit` / `Describe()` tell an owner when the room has fallen into groups that cannot reach each other. A link between two other members only shows once one of them has reported it, so a room can look split for a moment after someone joins.

Settings > Diagnostics > Copy diagnostics also has a "Network health" section with the same diagnoses and any split rooms.

**Settings > Network** in the Desktop app shows it as the Network Health panel (`NetworkHealthView`), under the connection check: a row for each person with the diagnosis and a button for the fix (the TURN buttons open Settings > TURN relay), and for each room a small graph of who is connected to whom, with members cut off from you drawn in orange and a warning when the room has split. It refreshes every few seconds while it is showing.

**Round trip.** `PeerConnection.RoundTripMs` is smoothed from how long the other end takes to confirm reliable data (the confirmations already exist, so nothing new goes on the wire). A segment that had to be sent again is left out, since the confirmation could be for either copy. It is empty until something has been confirmed, and it can read high while a connection is busy sending a lot, because confirmations then queue behind the data.

**Asking a member to relay.** People our rooms know of but that we are not connected to are listed too (they come from the members we are connected to, and from the room's own list), together with the connected members that could carry a connection to them (`PeerHealth.RelayOptions`). `ChatNode.RequestRelayAsync(person, via)` opens a path through a member at once, without the wait of `RelayFallbackDelay`, and says how it ended (`RelayRequestResult`). It is local: no new message is sent. The member still decides, as for any relayed connection: it refuses when its own network cannot relay, and its limits apply. The same request is offered on a connection that runs through the shared server, to move it onto a member. In the apps it is the "Ask <member> to relay" button.

The Android app shows the same list under Settings > Connection check ("People"), with the relay button, and the same room graph for each room.

**Loss without a call.** For someone you are not in a call with, the loss figure is `PeerConnection.LossRate`: the share of the reliable segments we sent lately (roughly the last few hundred) that had to be sent again. It is empty until 30 segments have gone out, it only covers what we send and not what we receive, and a segment the other end was merely slow to confirm counts as well, so a busy or slow line reads as somewhat lossy. A figure from a call (`VoiceSession.Quality`) is used instead when there is one, since it counts the voice packets themselves.
