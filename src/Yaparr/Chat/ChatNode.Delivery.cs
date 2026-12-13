using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Chat;

// What became of your own messages, written down so that it can still be told after the ten minutes a message is tracked, and after a restart. It holds
// no message text: an id, the conversation, and who the message was for. It is kept as long as messages are, sealed like the history when there is a key.
public sealed partial class ChatNode
{
    private const int MaxKeptDeliveries = 2000;
    private const string DeliveryContext = "delivery";

    private sealed record KeptRecipient(string Account, string Name, bool Delivered);

    private sealed record KeptDelivery(string Id, string Chat, long At, DeliveryState State, KeptRecipient[] To);

    private readonly object _keptGate = new(), _keptSaveGate = new(), _keptOrder = new();
    private readonly Dictionary<string, KeptDelivery> _kept = new();
    private bool _keptChanged;

    private static string RoomScope(ChatRoom room) => "room:" + room.RoomId;

    /// <summary>
    /// What became of a message of yours, by its id: as it stands while it is tracked (about ten minutes after sending, or as long as it waits for someone
    /// to connect), and after that as it was last known, marked <see cref="DeliveryStatus.Final"/>. Null if nothing is known of it.
    /// </summary>
    public DeliveryStatus? GetDelivery(string messageId)
    {
        if (_outbox.TryGetValue(messageId, out var o)) lock (o) return o.Last;
        lock (_keptGate)
        {
            if (!_kept.TryGetValue(messageId, out var k)) return null;
            int delivered = k.To.Count(r => r.Delivered);
            // Written while it was still under way, by a run that ended before it was settled.
            var state = k.State is DeliveryState.Sending or DeliveryState.Queued
                ? delivered > 0 ? delivered == k.To.Length ? DeliveryState.Delivered : DeliveryState.PartlyDelivered : DeliveryState.NotDelivered
                : k.State;
            return new DeliveryStatus(k.Id, state, delivered, k.To.Length, Final: true);
        }
    }

    private IReadOnlyList<DeliveryRecipient> KeptDeliveryDetails(string messageId)
    {
        lock (_keptGate)
            return _kept.TryGetValue(messageId, out var k)
                ? k.To.Where(r => IsValidPeerId(r.Account)).Select(r => new DeliveryRecipient(new PeerId(r.Account), r.Name, r.Delivered)).ToList()
                : Array.Empty<DeliveryRecipient>();
    }

    private void KeepDelivery(Outgoing o)
    {
        if (_options.DeliveryPath == null || o.Disappears) return;
        // One at a time, reading what stands now: confirmations arrive on several threads, and an older picture must not be written over a newer one.
        lock (_keptOrder)
            KeepDeliveryNow(o);
    }

    private void KeepDeliveryNow(Outgoing o)
    {
        DeliveryState state;
        lock (o)
        {
            if (o.Last is not { } last) return;
            state = last.State;
        }
        var to = DeliveryRecipients(o).Select(r => new KeptRecipient(r.Id.Value, r.Name, r.Delivered)).ToArray();
        var scope = o.Room is { } room ? RoomScope(room) : AccountOf(o.DirectPeer!.Value).Value;
        lock (_keptGate)
        {
            _kept[o.Id] = new KeptDelivery(o.Id, scope, _kept.TryGetValue(o.Id, out var had) ? had.At : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), state, to);
            if (_kept.Count > MaxKeptDeliveries)
                foreach (var old in _kept.Values.OrderBy(k => k.At).Take(_kept.Count - MaxKeptDeliveries).ToList()) _kept.Remove(old.Id);
            _keptChanged = true;
        }
    }

    // A deleted chat or a room that was left takes what was written about it along.
    private void ForgetDeliveries(string scope)
    {
        lock (_keptGate)
        {
            var gone = _kept.Values.Where(k => k.Chat == scope).Select(k => k.Id).ToList();
            if (gone.Count == 0) return;
            foreach (var id in gone) _kept.Remove(id);
            _keptChanged = true;
        }
        SaveDeliveries();
    }

    private long OldestKeptDelivery => DateTimeOffset.UtcNow.Subtract(_options.MaxHistoryAge).ToUnixTimeMilliseconds();

    private void LoadDeliveries()
    {
        if (_options.DeliveryPath is not { } path || !File.Exists(path)) return;
        try
        {
            var text = File.ReadAllText(path);
            if (_options.HistoryCipher is { } cipher) text = cipher.Open(text, DeliveryContext, out _) ?? (text.StartsWith('[') ? text : "[]");
            var oldest = OldestKeptDelivery;
            lock (_keptGate)
                foreach (var k in JsonSerializer.Deserialize<KeptDelivery[]>(text, Json) ?? [])
                    if (k is { Id: not null, Chat: not null, To: not null } && k.At >= oldest) _kept[k.Id] = k;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not read the delivery details: " + ex.Message);
        }
    }

    private void SaveDeliveries()
    {
        if (_options.DeliveryPath is not { } path) return;
        // One save at a time, so that an older list is never written over a newer one.
        lock (_keptSaveGate)
        {
            KeptDelivery[] all;
            var oldest = OldestKeptDelivery;
            lock (_keptGate)
            {
                if (!_keptChanged) return;
                _keptChanged = false;
                foreach (var old in _kept.Values.Where(k => k.At < oldest).Select(k => k.Id).ToList()) _kept.Remove(old);
                all = _kept.Values.ToArray();
            }
            try
            {
                var text = JsonSerializer.Serialize(all, Json);
                if (_options.HistoryCipher is { } cipher) text = cipher.Seal(text, DeliveryContext);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.WriteAllText(path + ".tmp", text);
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_keptGate) _keptChanged = true;     // tried again at the next tick
                _options.Log?.Invoke("could not save the delivery details: " + ex.Message);
            }
        }
    }
}
