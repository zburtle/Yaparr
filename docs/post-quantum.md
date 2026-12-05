# Design: hybrid post-quantum key exchange

**Status: built** (`PeerConnection`, `MlKem`, and a [second mailbox secret](mailbox.md#direct-messages) for direct conversations).

## Why

Each connection's keys come from ECDH on P-256 (see [Security](security.md)). Someone who records the traffic today could decrypt it later with a large enough
quantum computer. No such computer is known to exist, and nothing published breaks P-256 today. This is insurance against recording now and decrypting later.

## Goal

Make a connection's keys depend on **both** ECDH P-256 and ML-KEM-768 (FIPS 203). An attacker must break both, so a weakness in ML-KEM or in lattice
cryptography leaves a connection no weaker than it is now.

Not in scope:

- **Signatures** (identity, rooms, records). A separate design, [Post-quantum signatures](post-quantum-signatures.md), adds ML-DSA beside ECDSA without changing identities.
- **Symmetric encryption** (AES-256-GCM, HKDF, HMAC room proofs, backups, sync, mailboxes). No change needed.
- **TLS** to Yaparr Cloud and GitHub, which comes from the platform.
- **The built-in WireGuard client**, which has its own protocol.

## Design: upgrade after the handshake

The hello does not change. ML-KEM runs over the connection that ECDH has just made, before the app is told the connection exists.

### Saying that you can

The first sealed frame each side sends is already a ping. A new version adds one byte to it:

    ping = FramePing | flags        flags bit 0: can do ML-KEM-768

Older versions accept a ping of any length and ignore the byte. The byte is inside AES-GCM, so someone without the session keys cannot remove or add it.

### The exchange

The side whose ephemeral public key sorts lower (`low` in `DeriveSession`) is **A**, the other **B**.

    A -> B   ping(flags)                 classical keys
    B -> A   ping(flags)                 classical keys
    A -> B   KemOffer  (ML-KEM public key, 1184 bytes)    classical keys
    B -> A   KemReply  (ciphertext, 1088 bytes)           classical keys
    A -> B   ping                        hybrid keys      (B switches on receiving it)
    B -> A   ping                        hybrid keys      (A is done on receiving it)

Hybrid keys:

    transcript = SHA-256(lowEph || highEph || kemPublicKey || kemCiphertext)
    keys       = HKDF-SHA256(ikm = ecdhSecret || kemSecret, salt = transcript, info = "yaparr/v2/transport-hybrid", 64 bytes)
    SessionId  = transcript

Both secrets are fixed length (32 bytes each), so joining them is unambiguous. `SessionId` is set before `Connected` is raised, so room proofs and
room references bind to the hybrid session and need no change.

Switching keys reuses the rule that exists for candidates: new keys count once a frame sealed with them arrives. Counters restart with the new keys.
The ML-KEM key pair is made fresh for each connection and thrown away afterwards, as the ECDH one is.

### Frames and loss

Two new frame types, `FrameKemOffer = 6` and `FrameKemReply = 7`, each sent in two parts:

    type | part (0 or 1) | up to 1000 bytes

A relayed connection carries these inside another connection's unreliable payload (at most 1100 bytes, 33 of which are the relay header), so 1000 bytes of
content fits, the same as `ReliableChannel.MaxSegment`. This is also why ML-KEM cannot simply go into the hello: a hello with a 1184-byte key would not fit through a relay.

A repeats the offer every `HelloInterval` until it has the reply. B answers a repeated offer with the **same** ciphertext, kept from the first time.
Parts may arrive in any order. A different offer on the same session throws that session away.

### Compatibility and downgrade

| Other side | What happens |
|---|---|
| Older version (ping with no flags) | Classical keys, as today. No added delay. |
| New version | Hybrid. `Connected` waits about one more round trip. |
| New version, KEM frames never arrive | The connection times out and is retried. It does **not** fall back. |

A new version sends no application data before the upgrade. So if the first frame that opens is a data frame, the other side is old; if it is a KEM frame
(the ping was lost), the other side is new.

An on-path attacker cannot force a classical connection between two new versions without holding the session keys: dropping KEM packets only stops the connection.
Someone who can break P-256 *during* a live handshake is not covered: the handshake is still signed with ECDSA only. [Post-quantum signatures](post-quantum-signatures.md)
cover what is stored and passed on, and an account's ML-DSA key proved after the connection is made, but a connection without that proof is not refused.

An older version remains classical, so a conversation is protected only between two updated devices, and only on the connections between them. A room
message relayed through an old member crosses at least one classical connection.

The apps warn over a room or direct chat when someone connected in it has not updated (`ChatNode.GetNotUpdated`). It goes only by the connections of this
device at that moment, so no warning does not mean that everything in a chat is protected.

### Changes to `PeerConnection`

- A state between "candidate confirmed" and `Established`. It must not trip the "did not prove it holds its key" timeout, and it must still count against
  the limits for provisional connections until it finishes.
- A peer that restarts makes a new candidate while the old session is established. The old session stays until the new one has finished its upgrade.
- ML-KEM work happens only after a peer has proved it holds its keys, so it adds no cost an unproven sender can trigger.
- `PeerInfo` and `ConnectionPaths` say which connections are protected; Copy diagnostics shows how many.

## Library

Use BouncyCastle, which the project already references (2.7.0), on every platform. .NET 10 has its own `MLKem`, but it depends on the operating system's
cryptography and cannot be relied on for Android and older systems. One code path is simpler to test.

Measured on one Windows desktop with BouncyCastle 2.7.0: public key 1184 bytes, ciphertext 1088, shared secret 32, and about 0.7 ms for key generation,
encapsulation and decapsulation together. A phone has not been measured.

## Cost

- About 2.3 KB more per connection, once.
- About one round trip more before a connection between new versions is ready (more through a relay or on a lossy link).
- Nothing per message: the data path is AES-256-GCM as before.

## What was already sent classically

Hybrid keys protect traffic from then on. Secrets sent earlier over classical connections would be exposed along with a recording:

- room secrets sent by a room key rotation (`Wire.Rekey`), and anything a person's devices sync between themselves;
- the secret of each direct-message mailbox (`Wire.DmKey`), which locks the copies left on a Cloud server.

Updated devices replace the mailbox secret with one sent only over post-quantum connections (see [Mailbox](mailbox.md#direct-messages)). What was locked with the old one before that stays exposed.

Follow-up, separate from this design: advice to room owners to rotate the room key once members have updated.

## Tests

- ML-KEM-768 agrees both ways with .NET's own implementation, where the system has one. The published FIPS 203 vectors are not tested here.
- New to new: hybrid, same keys both ways, `SessionId` equal.
- New to old, and old to new: classical, connects without delay.
- Offer and reply parts lost, repeated and reordered.
- KEM frames always dropped: no connection, and no classical fallback.
- Through a relay: every packet fits.
- A peer restarting while connected.
- Room proofs and standby paths with the new `SessionId`.
- Android: connect to desktop, and time the exchange on a phone. Not done yet.

## Order of work

1. The upgrade in `PeerConnection`, with its tests. Done.
2. Diagnostics (`IsPostQuantum`) and the update to [Security](security.md). Done.
3. Replacing direct-message mailbox secrets. Done, except for notes to yourself.

## Open questions

1. ML-KEM-768 or 1024? 768 is proposed. 1024 gives a larger margin for about 800 more bytes per connection, and each key or ciphertext still fits in two parts.
2. Should there ever be a setting, or a version floor, that refuses classical connections? Proposed: no, until old versions are rare.

## Requiring it

A person can turn on "Only connect with post-quantum encryption" (off unless turned on). A session without ML-KEM is then turned away, the person's own other devices included, and the chat says who has to update. It covers connections only: what an older version wrote can still arrive through members who have updated, or through a mailbox.
