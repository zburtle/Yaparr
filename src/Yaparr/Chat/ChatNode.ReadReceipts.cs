using System.Collections.Concurrent;
using Yaparr.Identity;

namespace Yaparr.Chat;

// Read receipts in direct chats. Off unless a person turns them on, as a setting of the account (setting:read-receipts), so all their devices agree. With it on, each of
// their devices tells the other person's connected devices how far the chat has been read: the time of the newest message from them that was read (the account's
// read:<person> entry, which already travels between their devices). Like a typing beacon it is small, unsigned, never stored by the receiver past this run and never
// passed on; it is sent again when the two connect, so it catches up after either was away. What someone sent is shown only when this account has the setting on as
// well: they are seen only by people who show theirs. Turning it off sends a last receipt that takes back what was shown.
public sealed partial class ChatNode
{
    private const string ReadReceiptsSetting = "read-receipts";

    // How far each person (by account) said they have read the chat with this account, as the time of the newest message of ours they read, in Unix ms.
    private readonly ConcurrentDictionary<PeerId, long> _theyRead = new();

    /// <summary>Whether this account sends read receipts in direct chats and shows the ones it gets (off unless turned on; the same on all your devices).</summary>
    public bool ReadReceipts
    {
        get { lock (_acctGate) return _acct.TryGetValue(SettingPrefix + ReadReceiptsSetting, out var e) && !e.Deleted && e.Value == "1"; }
    }

    /// <summary>Turns read receipts on or off for the account. On: every direct chat's reading is told to the other person at once. Off: they are told to stop showing it.</summary>
    public void SetReadReceipts(bool on)
    {
        if (ReadReceipts == on) return;
        SetAccountSetting(ReadReceiptsSetting, on ? "1" : null);
        ReadReceiptsTurned(on);
    }

    /// <summary>A change of the setting, here or from another of your devices.</summary>
    private void ReadReceiptsTurned(bool on)
    {
        if (on)
        {
            foreach (var person in _directChats.Keys) SendReadReceipt(person);
            // What people already said while it was off is not kept; they say it again on the next connection, or when they read more.
            return;
        }
        foreach (var person in _directChats.Keys)
            if (!IsNotesChat(person))
                foreach (var device in DevicesOf(person)) Send(device.Connection, new Wire { Type = Wire.ReadReceipt, On = false });
        var shown = _theyRead.Keys.ToList();
        _theyRead.Clear();
        foreach (var person in shown)
            if (_directChats.TryGetValue(person, out var chat)) chat.RaiseTheyRead();
    }

    /// <summary>Tells the other person's connected devices how far this account has read the chat with them, when the setting is on.</summary>
    private void SendReadReceipt(PeerId person, PeerState? only = null)
    {
        if (IsNotesChat(person) || !ReadReceipts || DirectReadUpTo(person) is not { } upTo) return;
        var wire = new Wire { Type = Wire.ReadReceipt, Ts = upTo.ToUnixTimeMilliseconds(), On = true };
        if (only != null) { Send(only.Connection, wire); return; }
        foreach (var device in DevicesOf(person)) Send(device.Connection, wire);
    }

    // A device of someone else connected: it hears how far the chat with them is read (nothing when there is no chat, or it is unread).
    private void SendReadReceiptOnConnect(PeerState peer)
    {
        if (IsSibling(peer) || !_directChats.ContainsKey(peer.AccountId)) return;
        SendReadReceipt(peer.AccountId, peer);
    }

    private void OnReadReceipt(PeerState peer, Wire wire)
    {
        // Your own devices share what is read through the account; a receipt is only ever from the other person of a chat that is here.
        if (IsSibling(peer) || IsBlocked(peer.Id) || !_directChats.TryGetValue(peer.AccountId, out var chat)) return;
        bool changed = false;
        if (wire.On != true || wire.Ts <= 0) changed = _theyRead.TryRemove(peer.AccountId, out _);
        else
            // Never back: two of their devices may say it a moment apart, the later one with the older time.
            _theyRead.AddOrUpdate(peer.AccountId, _ => { changed = true; return wire.Ts; }, (_, held) => { changed = wire.Ts > held; return Math.Max(held, wire.Ts); });
        if (changed && ReadReceipts) chat.RaiseTheyRead();
    }

    /// <summary>How far the other person of a direct chat has read it (the time of the newest of your messages they read), when both of you have read receipts on.</summary>
    internal DateTimeOffset? TheyReadUpTo(PeerId person) =>
        ReadReceipts && _theyRead.TryGetValue(person, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}
