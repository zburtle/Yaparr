using System.Buffers.Binary;
using System.Collections.Concurrent;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

// Attachments: the message carries a small description, the file travels on its own channel so chat keeps flowing
// during a download. A file can come from the sender or from any room member that already has it.
public sealed partial class ChatNode
{
    private const byte FileWant = 1, FileChunk = 2, FileMissing = 3;
    private const int FileRange = 128 * 1024, FileMaxRange = 256 * 1024, FileChunkBytes = 16 * 1024;
    private static readonly TimeSpan FileStallTimeout = TimeSpan.FromSeconds(20);

    private sealed class Transfer
    {
        public required byte[] Buffer;
        public int Received;
        public int RangeEnd;
        public TaskCompletionSource<bool> Range = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long LastReported;
    }

    private readonly BlobStore _blobs;
    private readonly ConcurrentDictionary<(PeerId Peer, string Hash), Transfer> _transfers = new();
    private readonly ConcurrentDictionary<string, Task<AttachmentState>> _fetches = new();

    /// <summary>Raised as a file is downloaded, becomes available, or turns out not to be available.</summary>
    public event Action<AttachmentUpdate>? AttachmentChanged;

    /// <summary>
    /// Stores a picture so it can be sent. Put the result in a message with <see cref="Attachment.ToText"/>.
    /// Still pictures should be resized and stripped of metadata by the caller first; this only checks that the file
    /// is a picture we are willing to send and receive.
    /// </summary>
    public Attachment PrepareAttachment(byte[] data, string fileName, byte[]? thumbnail = null)
    {
        if (data.Length == 0 || data.Length > Attachment.MaxBytes)
            throw new ArgumentException($"A picture can be at most {Attachment.MaxBytes / (1024 * 1024)} MB.");
        if (!ImageSniffer.TryRead(data, out var info))
            throw new ArgumentException("That is not a picture Yaparr can send (PNG, JPEG, GIF or WebP, not too large).");
        if (thumbnail != null && !(thumbnail.Length <= Attachment.MaxThumbnailBytes && ImageSniffer.TryRead(thumbnail, out var t)
                                   && t.Frames == 1 && t.Width <= Attachment.MaxThumbnailDimension && t.Height <= Attachment.MaxThumbnailDimension))
            thumbnail = null;
        var hash = Attachment.HashOf(data);
        _blobs.Save(hash, data);
        return new Attachment(hash, Attachment.CleanName(fileName), data.Length, info.Mime, info.Width, info.Height, thumbnail);
    }

    /// <summary>
    /// Stores a picture as a custom emoji called <paramref name="name"/> so a message can use it: put the result in <see cref="MessageEnvelope.Wrap"/> with
    /// words that write <c>:name:</c>. Throws <see cref="ArgumentException"/>, with a message for the person, for a name or picture that cannot be used.
    /// </summary>
    public CustomEmoji PrepareEmoji(string name, byte[] data)
    {
        var clean = CustomEmojiRules.CleanName(name)
                    ?? throw new ArgumentException($"A name is {CustomEmojiRules.MinNameLength} to {CustomEmojiRules.MaxNameLength} letters, digits or underscores.");
        if (!CustomEmojiRules.TryRead(data, out var info, out var problem)) throw new ArgumentException(problem);
        var hash = Attachment.HashOf(data);
        _blobs.Save(hash, data);
        return new CustomEmoji(clean, hash, data.Length, info.Mime, info.Width, info.Height);
    }

    /// <summary>Downloads the picture of a custom emoji a message uses (done by itself when the message arrives; this is for asking again).</summary>
    public Task<AttachmentState> FetchEmojiAsync(ChatMessage message, CustomEmoji emoji, CancellationToken ct = default) =>
        StartFetch(message with { Attachment = emoji.AsAttachment() }, force: true, trustedOnly: false, ct);

    public bool HasAttachment(string hash) => _blobs.Has(hash);

    /// <summary>The file for an attachment that is available on this computer, or null.</summary>
    public byte[]? ReadAttachment(string hash) => _blobs.Read(hash);

    /// <summary>
    /// Downloads an attachment from the sender or any other connected room member that has it. A file that is too big
    /// to fetch automatically over this connection is only fetched when <paramref name="force"/> is set.
    /// </summary>
    public Task<AttachmentState> FetchAttachmentAsync(ChatMessage message, bool force = false, CancellationToken ct = default) =>
        StartFetch(message, force, trustedOnly: false, ct);

    private Task<AttachmentState> StartFetch(ChatMessage message, bool force, bool trustedOnly, CancellationToken ct, bool joined = false)
    {
        if (message.Attachment is not { } a) return Task.FromResult(AttachmentState.Unavailable);
        if (_blobs.Has(a.Hash)) return Task.FromResult(AttachmentState.Ready);
        lock (_fetches)
        {
            if (_fetches.TryGetValue(a.Hash, out var running) && !running.IsCompleted)
                return joined ? running : RetryIfNotReadyAsync(running, message, force, trustedOnly, ct);
            var task = Task.Run(() => FetchCoreAsync(message, a, force, trustedOnly, ct));
            _fetches[a.Hash] = task;
            return task;
        }
    }

    /// <summary>
    /// Fetches a picture that is on a whiteboard (see <see cref="ActivityPicture"/>) and is not in a message of the chat: from the other people in the room, or the other person's
    /// devices and ours in a direct chat. Without <paramref name="force"/> it is only fetched from people we know and when it is not too big; otherwise it waits for a click
    /// (the state says so). The file is checked against the hash before it is kept, but it is not looked at: whoever reads it must check what it is (<see cref="ImageSniffer"/>).
    /// </summary>
    public Task<AttachmentState> FetchActivityPictureAsync(string hash, long size, ChatRoom? room, PeerId? direct, bool force = false, CancellationToken ct = default)
    {
        if (_blobs.Has(hash)) return Task.FromResult(AttachmentState.Ready);
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit) || size is < 1 or > Attachment.MaxBytes || (room == null) == (direct == null)) return Task.FromResult(AttachmentState.Unavailable);
        hash = hash.ToLowerInvariant();
        lock (_fetches)
        {
            if (_fetches.TryGetValue(hash, out var running) && !running.IsCompleted) return running;
            var a = new Attachment(hash, "picture", size, "image/png", 1, 1);
            IReadOnlyList<PeerState> holders = room != null
                ? room.MemberStates.Values.ToList()
                : DevicesOf(direct!.Value).Concat(_peers.Values.Where(IsSibling)).DistinctBy(p => p.Id).ToList();
            var task = Task.Run(() => FetchCoreAsync(null, a, force, trustedOnly: !force, ct, holders));
            _fetches[hash] = task;
            return task;
        }
    }

    // A request for a file that is already being fetched shares that attempt. The attempt may have started before this request, and so
    // before something it needs happened: it asked our other device for the file before that device had it, for instance. So when it
    // ends without the file, the request looks again, once, with what is known now.
    private async Task<AttachmentState> RetryIfNotReadyAsync(Task<AttachmentState> running, ChatMessage message, bool force, bool trustedOnly, CancellationToken ct)
    {
        var state = await running.ConfigureAwait(false);
        if (state == AttachmentState.Ready || ct.IsCancellationRequested) return state;
        return await StartFetch(message, force, trustedOnly, ct, joined: true).ConfigureAwait(false);
    }

    // A picture from someone we do not know is only fetched from people we know who already have it (our own devices, our
    // contacts). Otherwise it waits for a click, as it does when it is too big.
    private void AutoFetch(ChatMessage message, bool trustedOnly = false)
    {
        NoteFileOffer(message);
        if (message.Attachment != null && !_blobs.Has(message.Attachment.Hash)) _ = StartFetch(message, force: false, trustedOnly, CancellationToken.None);
        // The custom emoji a message uses are small pictures, fetched the same way, so the words show them as soon as they can.
        else if (message.Attachment == null && message.Parts.Emoji is { } emoji)
            foreach (var e in emoji.Where(e => !_blobs.Has(e.Hash)))
                _ = StartFetch(message with { Attachment = e.AsAttachment() }, force: false, trustedOnly, CancellationToken.None);
        // The custom emoji someone put on a message as a reaction is fetched the same way, so the reaction shows its picture as soon as it can.
        else if (message.Attachment == null && message.Parts.Reaction?.Custom is { } reacted && !_blobs.Has(reacted.Hash))
            _ = StartFetch(message with { Attachment = reacted.AsAttachment() }, force: false, trustedOnly, CancellationToken.None);
    }

    // Files that no message shows any more (their messages were deleted) are removed, unless another message, a sound or a GIF still uses the same file.
    private void ReleasePictureFiles(IReadOnlyCollection<string> hashes)
    {
        if (hashes.Count == 0) return;
        var live = LiveSoundHashes();
        foreach (var hash in hashes)
        {
            if (live.Contains(hash) || HistoryMentions(hash)) continue;
            _blobs.Delete(hash);
        }
    }

    // A store answers for every room and conversation it keeps, so the one they share is asked once. Without one, each has its own, in memory.
    private bool HistoryMentions(string text) =>
        _options.HistoryStore is { } store
            ? store.Mentions(text) || (store is not IDirectHistoryStore && _directHistory.Mentions(text))
            : _directHistory.Mentions(text) || _histories.Values.Any(h => h.Mentions(text));

    private void RaiseAttachment(string hash, AttachmentState state, long received, long total) =>
        AttachmentChanged?.Invoke(new AttachmentUpdate(hash, state, received, total));

    // Traffic that our own TURN relay is carrying costs the relay's bandwidth, so big files wait for a click there.
    private bool IsMetered(PeerConnection conn) => _turn is { } turn && !conn.IsRelayed && turn.UsesRelayFor(conn.RemoteEndPoint);

    private List<PeerState> Holders(ChatMessage message)
    {
        var list = new List<PeerState>();
        if (_peers.TryGetValue(message.From.Id, out var sender)) list.Add(sender);
        // A direct message can have come to one of our other devices, or be our own from another; they hold the file too.
        if (message.Room == null)
        {
            list.AddRange(_peers.Values.Where(p => IsSibling(p) && p.Id != message.From.Id));
            if (!IsMyDevice(message.From.Id)) list.AddRange(DevicesOf(message.From.Account).Where(p => p.Id != message.From.Id));
        }
        if (message.Room != null && _rooms.Values.FirstOrDefault(r => r.Name == message.Room) is { } room)
            list.AddRange(room.MemberStates.Values.Where(m => m.Id != message.From.Id));
        return list.OrderBy(p => IsMetered(p.Connection)).ToList();
    }

    // Our own devices and our contacts. Anyone else holding the file is a stranger as far as the automatic fetch goes.
    private bool IsTrustedHolder(PeerState peer) => IsSibling(peer) || IsAcquaintance(peer);

    private async Task<AttachmentState> FetchCoreAsync(ChatMessage? message, Attachment a, bool force, bool trustedOnly, CancellationToken ct, IReadOnlyList<PeerState>? holders = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        // With trusted holders only, no trusted holder having the file means it waits for a click.
        bool deferred = trustedOnly;
        foreach (var holder in holders ?? Holders(message!))
        {
            if (trustedOnly && !IsTrustedHolder(holder)) continue;
            long limit = IsMetered(holder.Connection) ? _options.MaxMeteredAutoFetchBytes : _options.MaxAutoFetchBytes;
            if (!force && a.Size > limit) { deferred = true; continue; }

            RaiseAttachment(a.Hash, AttachmentState.Fetching, 0, a.Size);
            byte[]? data = null;
            try { data = await FetchFromAsync(holder, a, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            if (data == null) continue;

            _blobs.Save(a.Hash, data);
            RaiseAttachment(a.Hash, AttachmentState.Ready, a.Size, a.Size);
            return AttachmentState.Ready;
        }
        // Nobody who is connected has it: it may be waiting, locked, on the server the sender left it on.
        if (a.Relay != null && BlobRelay != null)
        {
            if (trustedOnly || (!force && a.Size > _options.MaxAutoFetchBytes)) deferred = true;
            else
            {
                RaiseAttachment(a.Hash, AttachmentState.Fetching, 0, a.Size);
                if (await FetchFromRelayAsync(a, linked.Token).ConfigureAwait(false))
                {
                    RaiseAttachment(a.Hash, AttachmentState.Ready, a.Size, a.Size);
                    return AttachmentState.Ready;
                }
            }
        }
        var state = deferred ? AttachmentState.NeedsConfirmation : AttachmentState.Unavailable;
        RaiseAttachment(a.Hash, state, 0, a.Size);
        return state;
    }

    private async Task<byte[]?> FetchFromAsync(PeerState peer, Attachment a, CancellationToken ct)
    {
        var transfer = new Transfer { Buffer = new byte[a.Size] };
        var key = (peer.Id, a.Hash);
        if (!_transfers.TryAdd(key, transfer)) return null;
        try
        {
            var hash = Convert.FromHexString(a.Hash);
            while (transfer.Received < a.Size)
            {
                int offset, length;
                Task<bool> range;
                lock (transfer)
                {
                    offset = transfer.Received;
                    length = (int)Math.Min(FileRange, a.Size - offset);
                    transfer.RangeEnd = offset + length;
                    transfer.Range = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    range = transfer.Range.Task;
                }
                var want = new byte[41];
                want[0] = FileWant;
                hash.CopyTo(want, 1);
                BinaryPrimitives.WriteUInt32BigEndian(want.AsSpan(33), (uint)offset);
                BinaryPrimitives.WriteUInt32BigEndian(want.AsSpan(37), (uint)length);
                SendFile(peer.Connection, want);

                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(FileStallTimeout);
                try { if (!await range.WaitAsync(stall.Token).ConfigureAwait(false)) return null; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _options.Log?.Invoke($"download from {peer.Id.Short} stalled");
                    return null;
                }
            }
            if (Attachment.HashOf(transfer.Buffer) == a.Hash) return transfer.Buffer;
            _options.Log?.Invoke($"a picture from {peer.Id.Short} did not match its hash and was discarded");
            return null;
        }
        finally { _transfers.TryRemove(key, out _); }
    }

    private void SendFile(PeerConnection conn, byte[] frame)
    {
        try { conn.SendReliable(ChannelIds.File, frame); }
        catch (InvalidOperationException ex) { _options.Log?.Invoke($"could not send a file to {conn.RemoteId?.Short}: {ex.Message}"); }
    }

    private void OnFileData(PeerConnection conn, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (!reliable || conn.RemoteId is not { } id || !_peers.ContainsKey(id) || data.Length < 33) return;
        var span = data.Span;
        string hash = Convert.ToHexString(span.Slice(1, 32)).ToLowerInvariant();

        switch (span[0])
        {
            case FileWant when span.Length == 41:
                int offset = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(span[33..]), int.MaxValue);
                int length = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(span[37..]), int.MaxValue);
                if (length <= 0 || length > FileMaxRange) return;
                var bytes = _blobs.ReadRange(hash, offset, length);
                if (bytes == null || bytes.Length == 0)
                {
                    var missing = new byte[33];
                    missing[0] = FileMissing;
                    span.Slice(1, 32).CopyTo(missing.AsSpan(1));
                    SendFile(conn, missing);
                    return;
                }
                for (int sent = 0; sent < bytes.Length; sent += FileChunkBytes)
                {
                    int n = Math.Min(FileChunkBytes, bytes.Length - sent);
                    var chunk = new byte[37 + n];
                    chunk[0] = FileChunk;
                    span.Slice(1, 32).CopyTo(chunk.AsSpan(1));
                    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(33), (uint)(offset + sent));
                    bytes.AsSpan(sent, n).CopyTo(chunk.AsSpan(37));
                    SendFile(conn, chunk);
                }
                break;

            case FileChunk when span.Length > 37 && _transfers.TryGetValue((id, hash), out var t):
                long report = 0;
                lock (t)
                {
                    int at = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(span[33..]), int.MaxValue);
                    int n = span.Length - 37;
                    if (at != t.Received || t.Received + n > t.RangeEnd) return;
                    span[37..].CopyTo(t.Buffer.AsSpan(t.Received));
                    t.Received += n;
                    if (t.Received == t.RangeEnd) t.Range.TrySetResult(true);
                    long now = Environment.TickCount64;
                    if (now - t.LastReported >= 100) { t.LastReported = now; report = t.Received; }
                }
                if (report > 0) RaiseAttachment(hash, AttachmentState.Fetching, report, t.Buffer.Length);
                break;

            case FileMissing when _transfers.TryGetValue((id, hash), out var gone):
                lock (gone) gone.Range.TrySetResult(false);
                break;
        }
    }
}
