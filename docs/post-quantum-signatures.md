# Design: post-quantum signatures

**Status: stages 1 to 4 built** (keys, proof on connections, remembering them, signatures on what is stored and passed on, and showing who is verified),
except presence beacons, which are still signed with ECDSA only. Follows [the key exchange](post-quantum.md).

## Goal and scope

Signatures today are ECDSA P-256, which a large enough quantum computer could forge. The aim is that everything stored and passed on (messages, polls,
reactions, direct messages, room control, sounds, GIFs, playlists, avatars and voice state) also carries an ML-DSA signature (FIPS 204), and that
a forger who has only broken ECDSA cannot pass something off as theirs.

Everyone keeps their id: it stays the hash of the ECDSA key, and the ECDSA signature stays on everything so older versions go on working.

Not covered: media packets (a signature is larger than a datagram), DHT records (BEP 44 fixes Ed25519), the built-in VPN, TLS to servers, and update checks (desktop updates have signatures of their own: see [Signed updates](installer-and-updates.md#signed-updates)).

## Measured

BouncyCastle 2.7.0 on one Windows desktop. No phone was measured.

| | Public key | Signature | Sign | Verify |
|---|---|---|---|---|
| ECDSA P-256 (today) | 91 bytes | 64 bytes | | |
| ML-DSA-44 | 1312 | 2420 | 0.6 ms | 0.12 ms |
| ML-DSA-65 | 1952 | 3309 | 0.5 ms | 0.13 ms |

ML-DSA-65 is proposed. In base64 its signature is about 4.4 KB, so 1000 messages grow by about 4.4 MB. ML-DSA-44 would be about a quarter smaller.

## Keys

- Each **account** gets one ML-DSA-65 key from its own random 32-byte seed. It is not derived from the ECDSA private key: whoever worked that one out from the
  public key would have this one too.
- The seed is an entry of the account (`pqs:`), kept with its other secrets, so it reaches the person's devices, a linked device, backups and the cloud copy
  with no new file. It is only sent to another device over a connection with post-quantum keys. A link code takes it along, the QR code too (which grows a
  little denser).
- There are no separate device keys: every device already holds the account's keys.
- Two devices that each make a seed before hearing of each other leave two. Both are kept and both are proved, so people learn both.

## Trust: remembered from first contact

Because ids do not change, an id does not vouch for an ML-DSA key. Instead:

- After a connection has its [hybrid keys](post-quantum.md), each end sends its ML-DSA public key with that key's signature over the session id, both
  device ids and the account id.
- The other end remembers account → hash of the key (`pqt:` entries, shared between its devices). A key first seen by any of the person's devices is
  trusted. A new key proved together with a remembered one is remembered too.
- A different key later is **not** remembered. The connection stays, the person is marked `Changed`, and `ChatNode.TrustNewPostQuantumKey` accepts the new
  key (for someone who kept their id and lost this one). Both apps offer it (see below).
- A person who shows no key is `Unproven`, **even if a key is remembered for them**. Stage 1 refuses nothing: a forger who connects as an older version
  gets no warning. That is what stages 2 and 3 are for.

This protects only people first met before a quantum computer can forge ECDSA. It does not help someone you meet for the first time after that. Downgrading
to an older version of Yaparr drops these entries.

## Records

- Each signed record gets an optional field, `Pq`: the ML-DSA signature over the same bytes as `Sig`. The public key is not repeated; it comes from the pin,
  or travels once with the room (signed by the account key) for an author never met directly.
- Older versions ignore the field. They also **drop it** when they pass a record on, so an updated device can receive a record without `Pq` from someone
  who did sign it.
- Storage: new columns in the SQLite history (schema migration), the file store, direct history, sync pieces.

## Limits that must change

| Where | Today | Problem |
|---|---|---|
| A reliable message | 4 MB | A history reply must be split by bytes, not only by count |
| A mailbox item on Yaparr Cloud | 32 KB | A long message plus its signature comes closer; test the largest, and raise the server's limit first if needed |
| Peer rate limits | 1 MB/s, 8 MB burst | Check that catching up does not get an honest peer disconnected |

## What is required of a record

Carrying a second signature protects nothing unless its absence matters. Proposed:

- **Room control** (roles, bans and other orders, channels, room key replacement): once an author is pinned, an order without a good `Pq` is **refused**.
  This is where a forgery does the most damage. The cost: an owner or admin's orders passed on by an older version are ignored by updated devices.
- **Content** (messages): a record without `Pq` from a pinned author is **kept and marked** as not verified. Content with nowhere to show a mark (sounds,
  GIFs, playlists, avatars) is refused instead. Refusing it would lose real history,
  and anything passed on by an older version. A forger could choose an old timestamp, so a date cut-off would not help.
- A `Pq` that is present and wrong is always refused.

## Room control as built (stage 2)

Admin appointments, bans, deletions and the other orders, channels and room key replacement (`ChatNode.PostQuantumControl.cs`).

- `Pq` is a list of (SHA-256 of the key, signature), over the same bytes as `Sig`: one for each seed the author's account has, usually one.
- The public keys travel beside the records (`PqK` in the same message) and are kept in one list (`signing-keys.json`), so they can be passed on. They are
  not signed: only a key whose hash is remembered counts. Keys are never remembered from records, only from a connection.
- From someone whose key is remembered, an order without a good signature by it is refused. A signature that does not check out is refused from anyone.
- Your own account counts as known: its seeds are the ones required.
- What a device already holds is kept, signed or not.
- A device signs its own account's earlier orders when it next sends them, and those holding the unsigned copy take the signature. A copy that gained its
  signature is not passed on at once; others get it when they connect to someone who has it.

What follows from the rule:

- Orders given from an older version, or passed on by one, are ignored by people who know the author's key. That includes your own other devices, and a
  member deleting their own message.
- Someone who keeps their id but loses their key (a backup from before they had one, or an older version in between, which drops it) shows a new one:
  their orders are ignored by those who remember the old one until each of them trusts the new one. A room's owner cannot be changed, so this matters
  most for owners. (Starting again with no backup at all makes a new id, so a new person.)
- Someone who has never met the author takes unsigned orders as before.
- A signature and key add about 4.4 KB to a record and 2.6 KB to a message of records. A room at its limits (1024 orders) is several megabytes to someone
  joining, which is near what one peer may send at once (`PeerLimits.BytesBurst`). That has not been measured.

## A changed key

Both apps warn over a room or direct chat when someone in it, or its owner or an admin, has proved a key that is not the one remembered
(`ChatNode.GetChangedKeys`), with a button to trust it. Each person decides for themselves, after checking some other way; their own devices share the answer.
Trusting asks everyone connected to send what runs the shared rooms again (`Wire.ControlGet`), since what was refused was not kept. Older versions ignore
that. The warning needs a connection with the person since the app started, and a second device of yours gets what it refused when it next connects.

## Room messages as built (stage 3, first part)

Messages, which includes polls, reactions and poll votes.

- Every message sent is signed (`StoredMessage.Pq`), and the signature is kept with it (SQLite schema 4).
- Signatures and keys are only sent to those whose hello says they take them (`Sg`): they are large, and earlier versions drop them.
- A message from someone whose key is known that arrives without a good signature by it is kept and shown as **Not verified**. This is decided when it
  arrives: what a device already held is not marked, nor is anything from before the key was known.
- A signature that does not check out drops the message. A good signature by a key other than the remembered one marks it; trusting that key takes the mark
  away when the chat is next read.
- A signed copy of a marked message that arrives later takes the mark away.
- Reactions are checked and stored but show no mark.
- A message from a person's linked device is only checked while this device knows whose it is, which it learns by connecting to it.
- History kept in sync carries the mark but not the signatures. A device that got its history from sync passes those messages on unsigned, so someone
  new to them sees them marked.
- A message too long for a Cloud mailbox item with its signature is left without it, and arrives marked.
- A signature adds about 4.5 KB to a message, in the history database too: about 4.5 MB for each 1000 messages.
- The default limit on what one peer may send went up to 24 MB at once and 2 MB a second.
- History replies were not split by size: they go 20 messages at a time, far below the 4 MB limit.

## Direct messages as built (stage 3, second part)

The same rules as room messages, including notes to self. What differs:

- The signature is over the same bytes as the other one (recipient, device, id, time, text), kept in `DirectRecord.Pq` (SQLite schema 5) and sent as
  `Dsg` beside a message, or inside the record between your own devices and when older messages are asked for.
- A mailbox item brings the public key as well as the signature, since its reader may be a new or restored device that remembers the key but has not got
  it. A long message leaves out the key first, then the signature too.
- A message waiting for its reader is now sent after their hello, not before it: only the hello says that they take signatures.
- A key proved on a connection is now kept itself, not only its hash.
- Messages that another device of yours, or the other person, hands over later are checked like new ones: those from before this version have no
  signature and are marked on a device that receives them now.

A room message left in a mailbox still comes without its key, so a device that remembers the key but has never received it marks it until it does.

## Sounds, GIFs, playlists and avatars as built (stage 3, third part)

Soundboard entries and plays of them, GIF shelf and custom emoji entries, the watch playlist and requests about it, and profile pictures
(`ChatNode.PostQuantumContent.cs`). There is nowhere to show that one is unverified, so the room control rule applies and not the message one:

- From someone whose key is remembered, one without a good signature by it is refused. A signature that does not check out is refused from anyone.
- What a device already holds is kept, signed or not.
- A device signs its own account's earlier entries when it next sends them, and those holding the unsigned copy take the signature.
- Trusting a changed key asks for these again, with room control.

What follows from the rule:

- Changes made on an older version, or passed on by one, are ignored by people who know the author's key: a new sound, a removal, a new picture. That
  includes your own other devices.
- Entries by someone who has not updated or come online since are refused by those who know their key and have not got them.
- Someone who has never met the author takes unsigned ones as before.
- A play of a sound, a few hundred bytes before, is about 4.5 KB to each member.
- A signature adds about 4.5 KB to each entry, in the lists on disk and to someone joining: about 2 MB for 500 GIFs.

## Voice state as built (stage 3, fourth part)

Voice states (`ChatNode.PostQuantumState.cs`). The released versions before this one already prove a key and do not sign these, so requiring them from
everyone whose key is remembered would have dropped those people from calls. The rule is looser than the others:

- Unsigned ones are taken from a person until one signed with their remembered key has been seen. From then on they are required. That this person signs
  them is kept as an account entry (`pqv:`), so your other devices and a backup require it too.
- A signature that does not check out is refused from anyone.
- Every voice state is signed, once the account has a key; none is made for this alone.

What follows from the rule:

- It does not protect against a forger posing as someone whose signed states you have not seen: someone who has not updated, or has not been in a call in
  a room of yours since.
- Once someone has signed them, their devices on an earlier version are missing from calls for those who saw it. So are your own earlier devices, once one
  is updated.
- An earlier version that passes one on drops the signature, so those who require it do not take it from that path.
- While nothing changes, a state is not said again: a short "still as I said" (`Wire.VoiceBeat`, about 300 bytes) takes its place, referring to the
  signed state by its time and signed with ECDSA only. Someone who has broken ECDSA could use it to keep a person who left listed, but not to say
  that they joined, muted or unmuted. It is used only when everyone in the room takes it; with anyone on an earlier version the full state goes as
  before. The full state also goes on every change, to whoever asks for it, and every two minutes. Someone who connects is told who is in the call and as of when, and asks for what they lack.
- A signed state is about 5 KB where it was 400 bytes, plus 2.6 KB for the key beside it (a state every 10 seconds). The key goes over a
  connection at most once in 30 seconds; a receiver keeps keys, and it goes again in case the first one was not kept.
- The bytes come in a burst when many people join a call at once, since states are passed on before it is known who is connected to whom. In a test with
  10 members in one process, two of them started a voice tree each before they heard of one another more often than before, and they took up to about
  5 seconds to settle on one. This has not been measured between real machines.

**Presence beacons are not signed.** It was tried: at about 8 KB with the key, and passed on to everyone as people join, they made streams that start soon
after fail in tests (3 or 4 runs of 8, against none without). So a forger who has broken ECDSA can still make up that a person is present, under any name.

## Who is verified (stage 4)

A person's details say what is known of their key: a tooltip in the desktop People list, and the sheet you get by tapping someone on Android (for a
direct chat, its menu). Nothing is said of someone whose key is not known.

- **Quantum-safe identity**: their key is remembered from the first time they showed it. Nobody has checked that it is theirs.
- **Quantum-safe identity · verified by you**: you compared security codes with them and said they matched.
- **Security key changed**: they have shown a different key that has not been trusted.

The security code is thirty digits made from both people's account ids and post-quantum keys (`ChatNode.GetSecurityCode`), so both see the same one. It
only means something if it is compared out of the app's reach: in person, or on a call where you know the voice. The mark is yours alone: the other
person is not told, and marks you separately. It is an account entry (`pqc:`), so your devices and backups have it, and it lapses when the keys
remembered for them change. A changed key of your own changes the code but leaves your marks of others in place.

The two sides can briefly see different codes, when one of you has two devices that each made a key and have not yet shared them. Connecting those
devices, and then the other person to them, settles it. Older versions show no code.

## Stages

1. Keys, their storage, backups and linking; proof on connections; remembering them. Done.
2. `Pq` on room control, required from pinned authors. Done.
3. `Pq` on everything else, storage changes, limits, the "not verified" mark. Done, except presence beacons (see above).
4. What the apps show: a changed key and who is verified. Done.

Each stage is its own pull request.

## Open questions

1. The rule above (refuse control, mark content), or something stricter or looser?
2. ML-DSA-65 or the smaller 44?
