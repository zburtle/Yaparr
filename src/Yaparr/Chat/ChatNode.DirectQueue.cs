using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Chat;

// A direct message written while the other person cannot be reached is kept and sent when one of their devices connects, instead of
// being refused. It stays in the queue for as long as direct messages are kept (a week), also across a restart: only the ids are
// written down (pending.json); the message itself, with the proof of who wrote it, is the record in the direct history.
public sealed partial class ChatNode
{
    private sealed record PendingDirect(string Id, string Peer);

    private readonly object _pendingGate = new();
    private readonly Dictionary<string, PendingDirect> _pendingDirect = new();
    private readonly object _pendingSaveGate = new();

    private string? PendingDirectPath => _options.DirectHistoryDirectory is { } dir ? Path.Combine(dir, "pending.json") : null;

    private long MaxQueuedAgeMs => (long)_options.MaxHistoryAge.TotalMilliseconds;

    // Is there a conversation with this person to add to? A first message has to wait for a connection, as before.
    private bool HasDirectConversation(PeerId account) => _directHistory.Any(account.Value);

    private void QueueDirect(Outgoing outgoing, PeerId recipient)
    {
        outgoing.Queued = true;
        lock (_pendingGate) _pendingDirect[outgoing.Id] = new PendingDirect(outgoing.Id, recipient.Value);
        SavePendingDirect();
    }

    private void ForgetPendingDirect(string id)
    {
        lock (_pendingGate) if (!_pendingDirect.Remove(id)) return;
        SavePendingDirect();
    }

    private void SavePendingDirect()
    {
        if (PendingDirectPath is not { } path) return;
        // One save at a time, so that an older list is never written over a newer one.
        lock (_pendingSaveGate)
        {
            // Tried a few times: on Windows the file cannot be replaced while something else (a virus scanner, a backup) is reading it.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    PendingDirect[] all;
                    lock (_pendingGate) all = _pendingDirect.Values.ToArray();
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(all, Json));
                    File.Move(path + ".tmp", path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 10) { Thread.Sleep(20 * attempt); continue; }
                    _options.Log?.Invoke("could not save the queue of direct messages: " + ex.Message);
                    return;
                }
            }
        }
    }

    // After a restart: the messages that were still waiting are put back in the outbox, rebuilt from the history.
    private void LoadPendingDirect()
    {
        if (PendingDirectPath is not { } path || !File.Exists(path)) return;
        try
        {
            var stored = JsonSerializer.Deserialize<PendingDirect[]>(File.ReadAllBytes(path), Json) ?? Array.Empty<PendingDirect>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var p in stored.Where(p => p?.Id != null && p.Peer != null))
            {
                var record = _directHistory.Own(p.Peer, p.Id);
                if (record == null || record.Sig.Length == 0 || now - record.Ts > MaxQueuedAgeMs || !IsValidPeerId(p.Peer)) continue;
                var wire = new Wire { Type = Wire.Message, Id = record.Id, Text = record.Text, Ts = record.St > 0 ? record.St : record.Ts, Pub = record.Pub, Acct = record.Acct.Length > 0 ? record.Acct : null, Cert = record.Cert.Length > 0 ? record.Cert : null, Sig = record.Sig, Dsg = record.Pq };
                var outgoing = new Outgoing(record.Id)
                {
                    Disappears = MessageEnvelope.Parse(record.Text).DisappearAfter != null,
                    DirectPeer = new PeerId(p.Peer),
                    DirectWire = wire,
                    // How long it has waited, as a tick count, so that it expires on time.
                    SentAt = Environment.TickCount64 - (now - record.Ts),
                    Queued = true,
                };
                _outbox[record.Id] = outgoing;
                lock (_pendingGate) _pendingDirect[record.Id] = p;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not read the queue of direct messages: " + ex.Message);
        }
    }
}
