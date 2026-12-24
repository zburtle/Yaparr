# Streams and large rooms

[Documentation](README.md)

Something that many people take part in cannot be sent to each person from one machine: a screen is about 1 Mbit/s per
viewer, and a voice channel of 20 is 19 streams each way. So such a stream travels along a **tree**. The sharer (the
root) sends to a few members, and each of those passes it on to a few more. Only members of the room take part, and
the stream is announced like a voice beacon, signed by the sharer.

- **Where you attach.** A newcomer asks the root, which answers with the shallowest member who has a free place (or
  itself). The newcomer connects there and asks to attach; if that member has since filled up it says no and the
  newcomer asks the root again. Because the root decides, the tree has no loops and stays shallow. A member sends to at
  most `MediaFanout` (3) others, the sharer to `MediaRootFanout` (3), and only members whose connection can relay
  (`IsRelayCapable`) are ever used as parents. A parent the newcomer is directly connected to is
  preferred, over the sharer too when the newcomer only reaches the sharer through a member, since a relayed connection
  carries only what that member can spare ([Relaying](relaying.md)). A stream's packets are small enough to be relayed
  (`PeerConnection.MaxRelayablePayload`). If the sharer's places are all held by members who cannot pass the stream
  on, one of them steps aside for one who can.
- **Checking the tree.** The root learns who sits under whom from reports that travel up the tree, so it does not just trust them. Every `MediaAuditInterval` (10 s) it asks up to eight members it is connected to who their parent is, and what a member says about itself replaces what the root was told. A member that says it is not attached, or that sits under itself, is taken off the root's picture, and so is anyone put directly under the sharer who the sharer never took on. The next join is then placed by the corrected picture.
- **When someone leaves.** Neighbours ping each other every maintenance interval. A member whose parent goes silent
  (`MediaEdgeTimeout`, 3 s) or whose connection closes asks the root again and is placed elsewhere, with its own
  children still attached to it. A newcomer is given the packets since the last key straight away by whoever it
  attaches to, so it does not wait for the sharer to produce another. The sharer may notice a little later than the
  member below did, and still count the lost one's place as taken: a member told there is no room asks again at once
  for a few seconds, still ruling out the one it lost. Someone placed under a member that does not answer within
  `MediaEdgeTimeout` gives up on it and asks again.
- **What is protected.** Packets are encrypted hop by hop like everything else. In a `signed` stream a member passing it on
  cannot change it or add to it: everything is checked against the sharer's signature, by each member before it uses a packet
  or passes it on.
- **One signature for many packets.** A frame of several packets goes as a list, signed by the sharer, followed by the
  packets without signatures: the list gives each one's fingerprint (half its SHA-256) under its number, so each is still
  checked on its own. A packet that comes before its list waits for it (512 at most, for two seconds), and a lost list is
  asked for like any lost packet. A list holds up to about sixty; the sound of a screen and other single packets are signed
  one by one as before. Signing and checking a 6 Mbit/s share at 60 frames a second went from about 11% and 9% of a
  processor core (Ryzen 5 7600X) to under 1% each.
- **Earlier versions cannot watch.** Such a stream is announced under a signature of its own (`Lists`, context
  `yaparr-media-v3`), which a version from before cannot check, so it does not show the share at all, and does not pass the
  announcement on. This version still watches what an earlier one shares. Forwarders see the content, as they
  are viewers themselves. Each member forwards at most `MediaBytesPerSecond` (about 3 Mbit/s) for others.
- **Using it.** `node.StartMedia(room, kind, name, kbps: 1000)` returns a `MediaSource`; `room.MediaGroups` lists what is
  shared; `node.WatchMedia(room, id)` returns a `MediaView`. For small things use `Send` and the `Received` event, one
  packet each. For video use `await source.SendFrameAsync(frame, isKey)` (a frame can be up to 4 MB) and the
  `FrameReceived` event. The library does not capture or encode a screen.
- **Frames and loss.** A frame is cut into packets, spread out over time (at about four times its declared bitrate, so a
  big key frame does not arrive as one burst) and put back together by the viewer, who gets frames in order and without
  gaps. Every member keeps the last 600 or so packets. A member that sees a gap asks its parent for the missing
  packets, every 80 ms until it comes, so one lost packet costs a round trip and not a key frame; after the last frame, two tiny
  probe packets show what was missing at the end. A frame that is still incomplete after 0.4 seconds counts as
  lost: the viewer drops everything until the next key frame and asks for one. The request goes up the tree, and the
  first member whose copy runs without a hole from the key to now replays it (paced; the receiver is told which numbers to expect and asks for any that do not come, while the replay is still
  arriving);
  only if nobody has one, the sharer gets `KeyFrameRequested` (at most once a second) and should send a key frame. A
  viewer that joins late is given the same copy at once. A replay starts again from the key, so the viewer is handed
  every frame since it, quickly; it is a catch-up, not a jump to the present.
- **The shared server.** The TURN server's bandwidth is limited, so a stream that declares more than
  `MaxMeteredStreamKbps` (128) is not carried over a connection that runs through it. A member who can only reach the tree
  that way is not attached; `MediaStatus.OverServer` says so, and it tries again every ten seconds. Voice (declared at
  64) is carried as before. A stream sent without a declared bitrate is taken to be 1000.
- **Voice.** When a voice channel reaches `VoiceTreeThreshold` people, the member who suits best and can relay starts
  a tree. Each member says in its voice announcement how well it can relay (nothing if it cannot, otherwise 1 plus its
  measured upload in megabits a second, at most 255); members who say they cannot are not counted, those who say
  nothing (older versions) come after, and equals go by id. The others wait a little longer for each member in front
  of them, so only one starts, and members who cannot relay do not make anyone wait. When a tree is seen to be gone, its root
  is left out for a while (its place in the call lingers if it dropped without saying so), so the next in line, whom everyone
  already knows, starts at once and does not wait behind it. The figure is not signed (so that
  older versions still accept the announcement); a member passing it on could change it, which costs the next in line a wait. Everybody joins it and sends
  their audio up it; the root and the other members pass it on. The root sends to `VoiceRootFanout` (6) members. Until
  a member is attached, and whenever there is no tree, audio goes straight to each person as before. If the root
  disappears, the next one in line starts a new tree; the gap is a few seconds. When the channel shrinks to half the
  threshold the root ends the tree. Voice trees are not signed (each packet would nearly double in size), so a member in
  the tree could pass off audio as someone else's.
- **Upload speed.** A member that can relay measures it 30 seconds after starting. The apps upload random bytes to Cloudflare's speed test (`speed.cloudflare.com`, `WebUploadTest`: 1 MB, then up to 10 MB more on a fast line; an upload that is not answered within 12 seconds is tried once more) and measure again six hours later. If that fails, or while Yaparr's own VPN or gateway is on (a web upload would go round it) or a call or stream is on, it asks members instead, every 30 minutes: it sends a burst of 120 packets (about 130 KB) to a directly connected peer outside its own network, and the peer reports how closely together they arrived; that gives the speed of the narrowest link (`ChatNode.Speed.cs`, the best of two peers). Either result is blended with the last one. From it a member passes on two fifths of its upload (at least 128 KB/s, instead of a fixed 384 KB/s) and serves as many members as fit the stream's bitrate (1 to 6 instead of a fixed 3). Until it is measured nothing changes. The sharer's own places follow its upload in the same way (`UploadPlan.RootFanout`): fewer than `MediaRootFanout` when its line cannot carry that many copies (a sharer on a slow upload sends to one or two members and the rest watch through them), and more, up to 6, when the number was left to the default and its line can carry them (a fast line sends a small room's screen to everyone directly, so nobody watches through a friend's weaker upload) (counting at most 8 MB/s of its upload). The share dialog says how many people the measured upload suits for the quality chosen and starts at the best of the three that suits three.
