using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Yaparr.Identity;

namespace Yaparr.Chat;

public static class ChannelIds
{
    public const byte Chat = 1;
    public const byte File = 3;
    public const byte FileSwarm = 4;
    public const byte Voice = 16;
    public const byte Media = 17;
    public const byte Speed = 18;
}

/// <summary>
/// Someone in a room. <see cref="Id"/> is one device; <see cref="Account"/> is the person, the same for all of their
/// devices. Group by <see cref="Account"/> to show people, and compare it with <see cref="ChatNode.AccountId"/> to
/// recognise yourself on another device.
/// </summary>
public sealed record PeerInfo(PeerId Id, string DisplayName, IPEndPoint? EndPoint, bool IsRelayed = false, PeerId? AccountId = null)
{
    /// <summary>The connection's keys were made with ML-KEM as well as ECDH (see <c>docs/post-quantum.md</c>). False for someone reached only through others.</summary>
    public bool IsPostQuantum { get; init; }

    /// <summary>What is known of their post-quantum signing key (see <c>docs/post-quantum-signatures.md</c>).</summary>
    public PostQuantumIdentity PostQuantumIdentity { get; init; }

    public PeerId Account => AccountId ?? Id;
}

public enum DeliveryState
{
    /// <summary>Sent; waiting for the other side to confirm.</summary>
    Sending,
    /// <summary>Every connected recipient confirmed receipt.</summary>
    Delivered,
    /// <summary>Some recipients confirmed, others did not within the timeout.</summary>
    PartlyDelivered,
    /// <summary>Nobody confirmed within the timeout. It is re-sent automatically when the peer reconnects, or on retry.</summary>
    NotDelivered,
    /// <summary>Nobody was connected to receive it. It is handed over when someone connects.</summary>
    Queued,
}

public sealed record DeliveryStatus(string MessageId, DeliveryState State, int Delivered, int Total, bool Final = false);

/// <summary>One device signed in as you: this one, or another that is connected to it.</summary>
public sealed record DeviceInfo(PeerId Id, bool IsThisDevice, PeerLink Link);

/// <summary>One person a message was sent to, and whether their app has confirmed it. A person with several devices is one entry.</summary>
public sealed record DeliveryRecipient(PeerId Id, string Name, bool Delivered);

/// <summary>A page of earlier history, oldest first, and whether there is more before it.</summary>
/// <param name="AtStart">There is nothing earlier here and the room's start record is held, so this is the beginning for sure (not only as far as people who are connected can say). Only a room made with a start record (see <see cref="ChatRoom.RecordStart"/>) can say so.</param>
public sealed record HistoryPage(IReadOnlyList<ChatMessage> Messages, bool HasMore, bool AtStart = false);

/// <param name="Channel">The text channel of a room message (<see cref="RoomChannels.DefaultText"/> for the first one and for messages from earlier versions); null for direct messages.</param>
public sealed record ChatMessage(PeerInfo From, string? Room, string Id, string Text, DateTimeOffset Timestamp, bool IsCatchUp = false, Attachment? Attachment = null, string? Channel = null)
{
    /// <summary>The author's post-quantum key was known when this arrived and it was not signed with it (room and direct messages).</summary>
    public bool Unverified { get; init; }

    /// <summary>The author has changed the words since this was first sent (see <see cref="ChatRoom.EditMessage"/>): <see cref="Text"/> is the latest version. The old words may still be held by anyone who saw them, so this is a courtesy, not a guarantee.</summary>
    public bool Edited { get; init; }

    /// <summary>
    /// What names this message: the same for every copy of it on every device. A reply points at it with this (see
    /// <see cref="MessageParts.ReplyTo"/>). It comes from who wrote it and the message id, so nobody else can make a message that has it.
    /// </summary>
    public string Key => KeyOf(From.Id, Id);

    /// <summary>The key of a message written by the device <paramref name="sender"/> with the id <paramref name="id"/>.</summary>
    public static string KeyOf(PeerId sender, string id) => SignedMessage.KeyOf(sender.Value, id);

    /// <summary>The file this message offers (see <c>docs/file-sharing.md</c>), or null. Nothing of it is on this device until the person chooses to download it.</summary>
    /// <summary>The room this message invites to, or null. Only a direct chat (a message with no room) can invite; in a room the same text is plain words.</summary>
    public RoomInvite? Invite => Room == null && RoomInvite.TryParse(Text, out var invite) ? invite : null;

    /// <summary>The friend request or answer this message is, or null. Only a direct chat can carry one; in a room the same text is plain words.</summary>
    public FriendMessage? Friend => Room == null && FriendMessage.TryParse(Text, out var friend) ? friend : null;

    /// <summary>The end of a call this message is (declined, or the caller gave up), or null. Only a direct chat can carry one.</summary>
    public CallMessage? CallEnd => Room == null && CallMessage.TryParse(Text, out var end) ? end : null;

    /// <summary>The call this message rings for (an invitation to a call), or null.</summary>
    public RoomInvite? Ring => Invite is { Call: true } call ? call : null;

    public Yaparr.Chat.Files.FileOffer? File => Yaparr.Chat.Files.FileOffer.TryParse(Text, out var offer, out _) ? offer : null;

    /// <summary>The words that go with an offered file.</summary>
    public string FileCaption => Yaparr.Chat.Files.FileOffer.TryParse(Text, out _, out var caption) ? caption : "";

    /// <summary>The words, which message this answers and whom it names. <see cref="Text"/> is the same thing as it was sent.</summary>
    public MessageParts Parts => Attachment != null ? new MessageParts(Text, Attachment.ReplyTo, Array.Empty<Mention>(), DisappearAfter: Attachment.DisappearAfter)
        : File != null ? new MessageParts(FileCaption, null, Array.Empty<Mention>(), DisappearAfter: File.DisappearAfter) : MessageEnvelope.Parse(Text);

    /// <summary>The words of the message, without the part that says what it answers or whom it names.</summary>
    public string Body => Parts.Body;
}

public static class Topics
{
    public static byte[] ForPeer(PeerId id) =>
        SHA1.HashData(Encoding.UTF8.GetBytes("yaparr/peer/v1/" + id.Value));
}

internal sealed class Wire
{
    [JsonPropertyName("t")] public string Type { get; set; } = "";
    public string? Name { get; set; }
    public WirePqProof[]? Pq { get; set; }
    public string[]? PqK { get; set; }   // the ML-DSA keys the records in this message are signed with
    public bool? Sg { get; set; }   // in a hello: takes post-quantum signatures on messages
    public int? Dec { get; set; }   // in a hello or caps: the video formats this device can play beyond H.264 and VP8 (VideoFormats)
    public PqSignature[]? Dsg { get; set; }   // those of a direct message
    public const string PqIdentity = "pqid";
    public const string ControlGet = "ctlget";   // send what runs our rooms again
    public string[]? Rooms { get; set; }
    public string? Room { get; set; }
    public string? Id { get; set; }
    public string? Text { get; set; }
    public long Ts { get; set; }
    public WirePeer[]? Peers { get; set; }
    public StoredMessage[]? Msgs { get; set; }
    public string[]? Have { get; set; }
    public StoredPresence[]? Pres { get; set; }
    public StoredVoice[]? Vox { get; set; }
    public StoredVoiceBeat[]? Beats { get; set; }

    /// <summary>In a hello: this device takes <see cref="VoiceBeat"/>. Absent from older versions.</summary>
    public bool? Vb { get; set; }

    /// <summary>In a hello: this device reads messages compressed with Brotli (see <see cref="ChatNode"/>). Absent from older versions, who are sent them as they were.</summary>
    public bool? Zp { get; set; }

    /// <summary>In a hello: takes two voice frames in one packet (see <see cref="Yaparr.Voice.VoicePacket"/>).</summary>
    public bool? Vp { get; set; }
    public int Deg { get; set; }

    /// <summary>Whether the sender's connection is good enough to relay for the other members of a room. Absent from older versions.</summary>
    public bool? Rly { get; set; }

    /// <summary>The sender's router gives a new public port for every destination (symmetric NAT), so others reach it only if they guess the port. Absent from older versions.</summary>
    public bool? Sym { get; set; }

    /// <summary>With <see cref="Wire.Punch"/>: "req|round", or "inf|round|address|next port|step" (or "inf|round" alone when the sender cannot say), see <c>ChatNode.Punch.cs</c>.</summary>
    [JsonPropertyName("pm")] public string? Pm { get; set; }

    /// <summary>Where to ask for the sender's phone to be woken (a wake address), in a hello or when it changes; empty says there is none. Absent from older versions.</summary>
    public string? Wake { get; set; }

    /// <summary>In a hello: this device can show a call it holds to another device of the same account (companion mode, <c>docs/companion-mode.md</c>). Absent from older versions.</summary>
    public bool? Cmp { get; set; }

    /// <summary>In a hello: this device takes orders for its call from another device of the same account (<see cref="Wire.VoiceCommand"/>). Absent from older versions.</summary>
    public bool? Ctl { get; set; }

    /// <summary>In a hello or caps to a friend: we will relay for you, and strangers can dial us at this address (empty takes it back). See <c>ChatNode.RelayForFriends</c>.</summary>
    [JsonPropertyName("frl")] public string? Fr { get; set; }

    /// <summary>With <see cref="Wire.VoiceCommand"/>: what the order is about (a person's device id, a sound's id or a voice channel's id), and a number for it (a volume in percent).</summary>
    public string? Arg { get; set; }
    public int? Num { get; set; }

    /// <summary>In a <see cref="Wire.VoiceFeed"/>: how the device in the call has set people apart from the default, as <c>device id|percent|m</c> (<c>m</c> when silenced for itself), at most 64.</summary>
    public string[]? Mix { get; set; }

    /// <summary>In a <see cref="Wire.VoiceFeed"/>: the device in the call is set to push-to-talk, so a hold ordered from another device would be heard.</summary>
    public bool? Ptt { get; set; }

    /// <summary>With <see cref="Wire.VoiceWatch"/>: true to start watching the call, false to stop. With <see cref="Wire.VoiceCommand"/>: the value to set.</summary>
    public bool? On { get; set; }

    /// <summary>True when the sender is signed in to a Yaparr Cloud server (in a hello and in a <c>cld</c> message); said about itself, not a proof.</summary>
    public bool? Cld { get; set; }

    /// <summary>Settings passed between a person's own devices.</summary>
    public AccountEntry[]? Entries { get; set; }

    /// <summary>Announcements of shared streams (a screen, a large voice channel), passed around the room.</summary>
    public StoredMedia[]? Ann { get; set; }

    /// <summary>Entries of a room's soundboard.</summary>
    public StoredSound[]? Snd { get; set; }

    /// <summary>Entries of a room's GIF shelf.</summary>
    public StoredGif[]? Gf { get; set; }

    /// <summary>Entries of a room's pinned messages.</summary>
    public StoredPin[]? Pn { get; set; }

    /// <summary>The owner's statements appointing or removing admins of a room.</summary>
    public StoredRole[]? Rol { get; set; }

    /// <summary>The streamer's watch playlist of a room (the whole list, signed), a request to the streamer (<see cref="Ask"/>), and where it or its answer is going and how many steps it may still be passed on.</summary>
    public StoredPlaylist[]? Pls { get; set; }
    public StoredAsk? Ask { get; set; }
    public string? To { get; set; }
    public int Ttl { get; set; }

    /// <summary>The owner's order to replace the room's secret, with the new secret for the people it is for.</summary>
    public StoredRekey? Rk { get; set; }

    /// <summary>Who has been in a room, passed between the owner's own devices (<c>Id</c> is the room's permanent id).</summary>
    public RosterRow[]? Ros { get; set; }
    public const string Roster = "roster";

    /// <summary>The owner's and admins' statements about the room's channels.</summary>
    public StoredChannel[]? Chn { get; set; }

    /// <summary>Orders by the owner or an admin: bans, and deleted messages and sounds.</summary>
    public StoredMod[]? Mod { get; set; }

    /// <summary>Someone played a sound.</summary>
    public StoredPlay? Pl { get; set; }

    /// <summary>A control message between neighbours in a stream's tree.</summary>
    public WireMedia? Mx { get; set; }

    /// <summary>A message of the upload test between two members.</summary>
    public WireSpeed? Spd { get; set; }

    /// <summary>Linking a device with a one-time code (see <c>ChatNode.OfferLink</c>).</summary>
    public WireLink? Lnk { get; set; }
    public const string Link = "link";

    /// <summary>Who wrote a direct message: the device's key, the account's key and its certificate for the device (if linked), and the signature. Absent from older versions.</summary>
    public string? Pub { get; set; }
    public string? Acct { get; set; }
    public string? Cert { get; set; }
    public string? Sig { get; set; }

    /// <summary>Direct messages passed between a person's own devices, and what they already have of them.</summary>
    public DirectRecord[]? Dm { get; set; }

    /// <summary>Set when <see cref="Dm"/> holds older messages being caught up on rather than a new one.</summary>
    public bool? Cu { get; set; }

    /// <summary>Claims of which profile picture a person uses, a request for pictures by their hashes, and pictures in answer.</summary>
    public StoredAvatar[]? Avs { get; set; }
    public string[]? AvIds { get; set; }
    public AvatarBlob[]? AvBlobs { get; set; }

    public const string Avatar = "av", AvatarGet = "avget", AvatarData = "avdata";

    /// <summary>Signed profile statements (bio and links), see <see cref="StoredProfile"/>.</summary>
    public StoredProfile[]? Pfs { get; set; }
    public StoredRevocation[]? Rvs { get; set; }

    public const string Profile = "pf";
    public const string Revocation = "rv";

    public const string Direct = "dm", DirectSync = "dmsync", DmKey = "dmkey", DmKey2 = "dmkey2", DmKey2Taken = "dmkey2ok", Cloud = "cld";

    /// <summary>Notes you deleted, passed to your other devices so they are gone from all of them (<c>Have</c> holds the keys, see <see cref="DirectHistory.Key"/>).</summary>
    public const string NotesRemoved = "dmdel";

    /// <summary>A request for the direct messages before a time (<c>Text</c> is the other person's account, <c>Ts</c> the time, <c>N</c> how many), and the answer (<c>Dm</c>, in the order of the asker's side of the conversation).</summary>
    public const string DirectBack = "dmback";

    /// <summary>A shallow copy, to change what one peer is sent without changing what the others are.</summary>
    public Wire Copy() => (Wire)MemberwiseClone();

    /// <summary>The watch playlist; a request to the streamer about it; and the answer to a question about their library.</summary>
    public const string Playlist = "plist", PlaylistAsk = "plask", PlaylistAnswer = "plans";

    /// <summary>Companion mode, between a person's own devices only: a request to watch the call the other device is in (<c>Room</c>, <c>On</c>), and the call as it is shown to a watcher (<c>Room</c>, the voice channel in <c>Text</c>, empty once the call has ended, and who is speaking, as device ids, in <c>Have</c>).</summary>
    public const string VoiceWatch = "vwatch", VoiceFeed = "vfeed";

    /// <summary>Companion mode, stage 2, between a person's own devices only: an order for the call the other device is in (<c>Room</c>, a number for the order in <c>Id</c>, <c>mute</c>, <c>deafen</c>, <c>leave</c>, <c>ptt</c>, <c>volume</c>, <c>localmute</c>, <c>sound</c> or <c>channel</c> in <c>Text</c>, the value in <c>On</c> and what it is about in <c>Arg</c> and <c>Num</c>), and the answer to it (<c>Id</c> of the order, and <c>ok</c>, <c>off</c> (the person turned this off on that device), <c>nocall</c>, <c>notptt</c> (a hold for a device not set to push-to-talk), <c>nofound</c> (no such person, sound or channel) or <c>unknown</c> in <c>Text</c>). The order <c>ptt</c> holds push-to-talk for that device while <c>On</c> is true, said again every half second, and lets go when it is false or has not been said for 1.5 seconds.</summary>
    public const string VoiceCommand = "vcmd", VoiceAck = "vack";

    public const string Caps = "caps", Rename = "name", Account = "acct", Media = "media", Sound = "snd", Gif = "gif", Pin = "pin", Play = "play", Roles = "roles", Moderate = "mod", Channels = "chan", Rekey = "rekey", Takeover = "takeover", Speed = "speed", View = "view";

    /// <summary>With <see cref="Wire.Back"/>: how many earlier messages are asked for.</summary>
    public int N { get; set; }

    /// <summary>A request for the messages before one: the room's <c>Room</c>, the channel in <c>Text</c> (empty for the first), the message's time in <c>Ts</c>, its key in <c>Id</c> and how many in <c>N</c>. Answered with <see cref="History"/>.</summary>
    public const string Back = "back";

    public const string Ack = "ack", Hello = "hi", Join = "join", Leave = "leave", Message = "msg", Introduce = "peers", Sync = "sync", Want = "want", History = "hist", Links = "links", Presence = "pres", Voice = "voice";

    /// <summary>"Still in the call, as last stated" (<see cref="Beats"/>), and asking for a statement one of those names that we lack (<see cref="Have"/>: who).</summary>
    public const string VoiceBeat = "vbeat", VoiceAsk = "vask";

    /// <summary>Who is in the call and as of when, for someone who has just connected (<see cref="Have"/>: each "device id:time of their statement"). They ask for those they lack.</summary>
    public const string VoiceHave = "vhave";

    /// <summary>A person is typing: unsigned, never kept, never passed on. In a room <c>Room</c> says which; without it, it is a direct chat with the sender.</summary>
    public const string Typing = "typ";

    /// <summary>Two members behind strict routers, reached through a member, say which ports their routers will give next so that they can meet (<c>Pm</c>). Unsigned, never kept, never passed on.</summary>
    public const string Punch = "pnch";

    /// <summary>How far the sender has read the direct chat with you (<c>Ts</c>, the time of the newest of your messages they read), or, with <c>On</c> false, that they stopped saying so. Unsigned, never passed on; sent only with read receipts on.</summary>
    public const string ReadReceipt = "rr";
}

internal sealed class WirePeer
{
    public string Id { get; set; } = "";
    public string EndPoint { get; set; } = "";
    public string? Name { get; set; }
    public bool? Cld { get; set; }
    /// <summary>In links: this member takes <see cref="Wire.VoiceBeat"/> (see <see cref="Wire.Vb"/>).</summary>
    public bool? Vb { get; set; }
    /// <summary>In links: this member takes two voice frames in a packet (see <see cref="Wire.Vp"/>).</summary>
    public bool? Vp { get; set; }
    /// <summary>The peer's router is strict (see <see cref="Wire.Sym"/>), as it told the member that introduces it.</summary>
    public bool? Sym { get; set; }
}
