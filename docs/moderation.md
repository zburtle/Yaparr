# Moderation and blocking

[Documentation](README.md)

`ChatNode.Block(peer)` is a personal block: it only changes what you see and hear. Their messages and pictures never
reach you (they are kept quietly so they are not asked for again, but not shown or downloaded), they leave your member
lists and your voice channel, your connection to them is closed and not opened again, and you stop relaying for them.
They are not told, and everyone else still sees them. `Unblock` undoes it, `BlockedPeers` and `BlockChanged` let the
app keep the list (`ChatNodeOptions.BlockedPeers` restores it on the next start). Your app still passes a room's
messages along as it always did; a block does not decide what other people get. In the Desktop app, right-click someone
in the People list or one of their messages. Blocked people stay in the People list, marked "blocked", so they can be
unblocked. Settings > Blocked people lists everyone you have blocked, by name where it is known, with an Unblock button for each; it is the way to unblock someone you knew only from a direct chat.

Blocking someone does not stop them seeing you in rooms you share, or your messages: they can only be kept out by removing their access to the room.

## Room owner and admins

A room made by this version names its owner (the account that made it) inside the invite, and the owner's devices sign statements appointing or removing admins, passed around the room like the soundboard list (`ChatNode.Roles.cs`). Only the owner appoints, so an admin cannot hand the role on and a removed admin cannot backdate a statement. The owner is fixed for the life of the room. A lost or stolen device of the owner can appoint admins for good: every linked device holds the account key itself, so it cannot be revoked, and the owner cannot be changed. This is accepted for now and the app says so when a room is made; the answer is a new room. The real fix is keeping the account key on one device (see [Devices and accounts](devices-and-accounts.md)). Rooms made by earlier versions have no owner and no admins; the way to get them is a new room.

## Bans and admin deletions

Bans, admin deletions of messages, sounds and pictures on the room's GIF shelf, and admin renames of sounds (`ChatNode.Moderation.cs`) are signed orders from the owner or an admin, passed around the room, checked by every client against the current admins, so an order lapses when its admin is removed; an admin cannot ban an admin or the owner, and the owner's word on a person beats an admin's. Anyone can delete their own messages with the same kind of order (`room.DeleteMessage(key)`): it counts only for messages their account wrote, a member can keep up to 64 of them, and it is a tombstone of the same best-effort kind: honest apps drop the message, and anyone who already has it can keep it. See [Editing and deleting your own messages](rooms-and-messages.md#editing-and-deleting-your-own-messages). A banned person leaves the member list, voice and everything sent, and their messages are hidden; they keep the room key, so this is soft. (Two orders of the owner that do not ban: see the next section.)

## Removing someone, and kicking them from voice, without banning them

Two more signed orders of the same kind (`remove` and `kickvoice`), from the **owner only** (not the admins), for when a ban is more than is meant. Neither keeps anyone out: they can come back, which is the difference from a ban.

- **Remove from the room** (`room.RemoveFromRoom(account, name)`; in the app, right-click the person in the People list, **Remove from this room…**). The person leaves everyone's list of people (and is not handed a new secret by `RotationCandidates`) until they are seen again. If they are on, their own app is told (`room.RemovedFromRoom`), leaves the room as it does when you leave it yourself (here and on their other devices), and says so; someone who is not on at the time is not touched, and so is not sent away when they come on later. They come back by opening the invite again; nothing keeps them out. Rooms made by earlier versions have no owner, so nobody can be removed from them.
- **Kick from voice** (`room.KickFromVoice(account)`; in the app, right-click the person in the voice list, **Kick from voice…**). Their call ends at once on their device (`room.VoiceKicked`; the app says so), and everyone else stops listing them in the channel. They can join again whenever they like.
- **How it holds.** The order is signed by the owner and checked like a ban, so it lapses if the signer is not the owner. It takes the person out of the lists by time: a voice state from before the order does not count (a newer one, from joining again, does), and a person in the list of people is hidden if they were last seen no more than half a minute after the order (a client that is leaving takes a moment). The person's own app acts on the order only while it is news: given in the last ten minutes, and after the room was opened here (or the call began), so a client that was away is not sent off by an old order, and someone who comes back after being removed is not removed again by the order waiting for them. The owner's clock decides what is "after": a clock more than a few seconds off can make an order miss someone who has just joined. Like a ban it is kept by honest apps: an older version, or one that ignores the order, stays (an older version does not know the orders at all). To keep someone out, ban them, and replace the secret to make the ban hold.
- **Not in the phone app yet:** the voice list there is not interactive, so the owner cannot kick from voice on a phone; **Remove from this room** is in the people list there, and a phone that is removed or kicked leaves the room or the call.

## The list of people

The list of a room's people (`room.People`) is everyone this device has seen in the room, on or off. The Desktop app's list shows the people who are on, and those who are off with when they were last on, but **a person who has not been on for two weeks is no longer listed** (`PeopleListRules`; they are listed again as soon as they are on). The owner and the admins stay listed however long they have been away, and people who are banned or blocked keep lines of their own so that they can be unbanned or unblocked. This only decides what the list shows: the device still remembers everyone it has seen (up to 512, for a year) so that a new secret can be handed to people who come back. The phone app lists only the people who are on.

## Replacing the room secret

Replacing the room secret (`ChatNode.Rekey.cs`) makes a ban hold: the owner (only) gives the room a new secret and hands it to the accounts in the room now, the other members pass it on over their encrypted connections to listed people only, and everyone else, banned people and new identities made to sneak in included, never sees it and can no longer find the room or answer its proofs. The room stays the same room (its first topic is its permanent id, which history, admins, bans and channels are tied to, and a rotated invite carries it with a count of replacements). People who are away when the key is replaced are not locked out: the list is everyone this device has seen in the room (kept in a roster, up to 256, most recent first), members keep the old places in the DHT up for 30 days and, when someone on the list turns up still holding an old key, hand them the new one over the encrypted connection (the connection proves their account; anyone not listed gets nothing).

Known gaps: someone away for more than 30 days, or never seen by the owner's device, needs the new invite from the owner; a member that joined after the key was replaced cannot recognise holders of keys older than the one it joined with, so only longer-standing members can hand over; only the owner can replace the key, so a lost owner device can still do it; if the owner replaces it from two devices at once the lower package hash wins, which can briefly split the room; everyone seen in the room is on the list, so a new identity that slipped in before a ban is given the key unless it is banned first; the dialogs have not been run by hand. An order that arrives before the statement making its signer an admin is dropped and only comes back when the peer next joins (there is no periodic resend); a person banned under one device id whose certificate we have not seen yet can still get through that device until we have.

## Channels

Every room has a first text and a first voice channel, and the owner and admins add, rename, move and remove more. Everyone can use every channel; this is organisation, not a lock, since everybody still gets every message (private channels would need a key per channel, a redesign). A message carries its channel and is signed with it; the history limit is per channel; a voice session is in one voice channel at a time, each with its own tree; a screen share belongs to the voice channel its sharer is in.

- **Order.** `room.MoveChannel(id, up)` moves a channel up or down among the channels of its kind. It is the same signed statement as a rename (every statement already carries the place of its channel, and every version sorts by it), so older versions follow the new order too. The first text channel and the first voice channel always stay first and cannot be moved. In the app: right-click a channel, **Move up** or **Move down**.
- **A removed voice channel.** If the voice channel you are in is removed, by you, by an admin, or because the admin who made it lost the role, your voice session ends and `room.VoiceChannelRemoved` says which channel it was; nothing keeps running in a channel that no longer exists.
- **In the app,** the text channel on show in each room comes back the next time, and what was unread when the app was closed is still unread when it is opened (for each text channel the app remembers the time up to which you have seen it).

Not done: the desktop buttons and menus have not been run by hand.
