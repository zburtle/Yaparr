using System.Text.Json;

namespace Yaparr.Chat.Files;

/// <summary>Where an offer was posted: the rooms (by name) and the people (accounts) in whose chat it was. A file is only given to someone who is in one of them.</summary>
internal sealed class FileScope
{
    public HashSet<string> Rooms { get; set; } = new();
    public HashSet<string> Accounts { get; set; } = new();

    public bool IsEmpty => Rooms.Count == 0 && Accounts.Count == 0;

    /// <summary>
    /// The messages that offer this file and are still there, each by its key (<see cref="ChatMessage.Key"/>) with when it runs out (unix milliseconds, 0 for an offer without a
    /// timer). The file is on offer while one of them is live (see <see cref="FileLibrary.IsExpired"/>); a deleted message is taken out of it.
    /// </summary>
    public Dictionary<string, long> Offers { get; set; } = new();

    /// <summary>An offer of this file was seen at some time, so an empty <see cref="Offers"/> means they are all gone, not that none was noticed yet.</summary>
    public bool Noted { get; set; }
}

/// <summary>
/// What this device remembers about files, in <c>files.json</c> and <c>hashes/</c> in the files folder: the files it shares from where they are, and the downloads that are under
/// way (so that a restart picks them up again, from the pieces they have). Nothing here is the file itself.
/// </summary>
internal sealed class FileLibrary
{
    private readonly string _directory;
    private readonly object _gate = new();
    private readonly Dictionary<string, SharedFile> _shared = new();
    private readonly Dictionary<string, FileScope> _scopes = new();
    private readonly Dictionary<string, DownloadRecord> _downloads = new();

    private readonly Func<string, Stream?>? _open;

    public FileLibrary(string directory, Func<string, Stream?>? open = null)
    {
        _open = open;
        _directory = directory;
        Directory.CreateDirectory(directory);
        Load();
    }

    public string PartialDirectory(string root) => Path.Combine(_directory, "partial", root);

    /// <summary>Where a finished download waits while it is copied to a place that is not a path.</summary>
    public string FinishedPath(string root) => Path.Combine(_directory, "finished", root);

    public sealed record DownloadRecord(FileOffer Offer, string Destination, bool Paused);

    public SharedFile? Shared(string root) { lock (_gate) return _shared.GetValueOrDefault(root); }

    public IReadOnlyList<DownloadRecord> Downloads() { lock (_gate) return _downloads.Values.ToList(); }

    public FileScope ScopeOf(string root)
    {
        lock (_gate) return _scopes.TryGetValue(root, out var s) ? new FileScope { Rooms = new(s.Rooms), Accounts = new(s.Accounts) } : new FileScope();
    }

    public bool InScope(string root, Func<FileScope, bool> test)
    {
        lock (_gate) return _scopes.TryGetValue(root, out var s) && test(s);
    }

    /// <summary>The most offers of one file that are remembered.</summary>
    private const int MaxOffers = 256;

    /// <summary>
    /// Notes a message that offers a file: its key and when it runs out, or null for an offer that has no timer. A file is on offer while one of its offers is live: it has no timer,
    /// or its timer has not run out, and the message has not been deleted (<see cref="ForgetOffers"/>). Sharing it again is another offer.
    /// </summary>
    public void NoteOffer(string root, string messageKey, long? expiresAt, long nowMs = 0)
    {
        lock (_gate)
        {
            if (!_scopes.TryGetValue(root, out var scope)) _scopes[root] = scope = new FileScope();
            long until = expiresAt ?? 0;
            bool changed = !scope.Noted;
            scope.Noted = true;
            if (scope.Offers.TryGetValue(messageKey, out var had)) changed |= had != until;
            else if (scope.Offers.Count >= MaxOffers && !MakeRoom(scope, nowMs == 0 ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : nowMs, until == 0)) return;
            scope.Offers[messageKey] = until;
            changed |= true;
            if (changed && (_shared.ContainsKey(root) || _downloads.ContainsKey(root))) Save();
        }
    }

    // A file offered a great many times: what has run out goes first, then the offer that ends soonest, so an offer without a timer is never pushed out by a timed one.
    private static bool MakeRoom(FileScope scope, long nowMs, bool newIsPermanent)
    {
        foreach (var key in scope.Offers.Where(o => o.Value != 0 && o.Value <= nowMs).Select(o => o.Key).ToList()) scope.Offers.Remove(key);
        if (scope.Offers.Count < MaxOffers) return true;
        if (!newIsPermanent) return false;
        var soonest = scope.Offers.Where(o => o.Value != 0).OrderBy(o => o.Value).Select(o => o.Key).FirstOrDefault();
        if (soonest == null) return false;
        scope.Offers.Remove(soonest);
        return true;
    }

    /// <summary>The messages with these keys were deleted: they no longer offer anything. Returns the files that had one of them as an offer.</summary>
    public List<string> ForgetOffers(IReadOnlyCollection<string> messageKeys)
    {
        var roots = new List<string>();
        if (messageKeys.Count == 0) return roots;
        lock (_gate)
        {
            foreach (var (root, scope) in _scopes)
            {
                bool removed = false;
                foreach (var key in messageKeys) removed |= scope.Offers.Remove(key);
                if (!removed) continue;
                roots.Add(root);
                if (_shared.ContainsKey(root) || _downloads.ContainsKey(root)) Save();
            }
        }
        return roots;
    }

    /// <summary>Whether an offer of this file was noticed and none is live now (all had a timer that has run out, or were deleted): it is not given to anyone any more.</summary>
    public bool IsExpired(string root, long nowMs)
    {
        lock (_gate) return _scopes.TryGetValue(root, out var s) && s.Noted && !s.Offers.Any(o => o.Value == 0 || o.Value > nowMs);
    }

    public void AddScope(string root, string? room, string? account)
    {
        lock (_gate)
        {
            if (!_scopes.TryGetValue(root, out var scope)) _scopes[root] = scope = new FileScope();
            bool changed = room != null && scope.Rooms.Add(room);
            changed |= account != null && scope.Accounts.Add(account);
            if (changed && (_shared.ContainsKey(root) || _downloads.ContainsKey(root))) Save();
        }
    }

    public void AddShared(string path, FileOffer offer, byte[] hashes)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.Combine(_directory, "hashes"));
            File.WriteAllBytes(Path.Combine(_directory, "hashes", offer.Root), hashes);
            _shared[offer.Root] = new SharedFile(path, offer, hashes, _open);
            Save();
        }
    }

    public void RemoveShared(string root)
    {
        lock (_gate)
        {
            if (_shared.Remove(root)) Save();
        }
    }

    public void SetDownload(FileOffer offer, string destination, bool paused)
    {
        lock (_gate)
        {
            _downloads[offer.Root] = new DownloadRecord(offer, destination, paused);
            Save();
        }
    }

    public void ForgetDownload(string root)
    {
        lock (_gate)
        {
            if (_downloads.Remove(root)) Save();
        }
    }

    private void Load()
    {
        try
        {
            var path = Path.Combine(_directory, "files.json");
            if (!File.Exists(path) || JsonSerializer.Deserialize<Dto>(File.ReadAllText(path)) is not { } dto) return;
            foreach (var e in (dto.Shared ?? new()).Where(e => e != null))
            {
                var offer = new FileOffer(e.Root ?? "", FileOffer.CleanName(e.Name), e.Size, e.PieceSize);
                if (!FileOffer.IsRoot(offer.Root) || !FileOffer.IsValid(offer.Size, offer.PieceSize) || e.Path == null) continue;
                try
                {
                    using (var source = SharedFile.OpenSource(e.Path, _open))
                        if (source == null || source.Length != offer.Size) continue;
                    var hashes = File.ReadAllBytes(Path.Combine(_directory, "hashes", offer.Root));
                    if (!PieceHashes.Matches(offer, hashes)) continue;
                    _shared[offer.Root] = new SharedFile(e.Path, offer, hashes, _open);
                    _scopes[offer.Root] = new FileScope { Rooms = new(e.Rooms ?? new()), Accounts = new(e.Accounts ?? new()), Offers = OffersOf(e), Noted = e.Noted || e.TimedUntil > 0 || e.Permanent };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var e in (dto.Downloads ?? new()).Where(e => e != null))
            {
                var offer = new FileOffer(e.Root ?? "", FileOffer.CleanName(e.Name), e.Size, e.PieceSize);
                if (!FileOffer.IsRoot(offer.Root) || !FileOffer.IsValid(offer.Size, offer.PieceSize) || string.IsNullOrEmpty(e.Destination)) continue;
                _downloads[offer.Root] = new DownloadRecord(offer, e.Destination, e.Paused);
                _scopes[offer.Root] = new FileScope { Rooms = new(e.Rooms ?? new()), Accounts = new(e.Accounts ?? new()), Offers = OffersOf(e), Noted = e.Noted || e.TimedUntil > 0 || e.Permanent };
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    // The offers as they were kept. An earlier version kept only whether one had no timer and when the last timer ran out: those become offers of their own, so what was on offer stays so.
    private static Dictionary<string, long> OffersOf(EntryDto e)
    {
        var offers = e.Offers != null ? new Dictionary<string, long>(e.Offers) : new Dictionary<string, long>();
        if (e.Permanent) offers["before-offers"] = 0;
        else if (e.TimedUntil > 0) offers["before-offers-timed"] = e.TimedUntil;
        return offers;
    }

    private void Save()
    {
        try
        {
            var dto = new Dto
            {
                Shared = _shared.Values.Select(s => Entry(s.Offer, s.Path, null, false)).ToList(),
                Downloads = _downloads.Values.Select(d => Entry(d.Offer, null, d.Destination, d.Paused)).ToList(),
            };
            var temp = Path.Combine(_directory, "files.json.tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(dto));
            File.Move(temp, Path.Combine(_directory, "files.json"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private EntryDto Entry(FileOffer offer, string? path, string? destination, bool paused)
    {
        _scopes.TryGetValue(offer.Root, out var scope);
        return new EntryDto
        {
            Root = offer.Root, Name = offer.Name, Size = offer.Size, PieceSize = offer.PieceSize, Path = path, Destination = destination, Paused = paused,
            Rooms = scope?.Rooms.ToList(), Accounts = scope?.Accounts.ToList(), Offers = scope is { Offers.Count: > 0 } ? new Dictionary<string, long>(scope.Offers) : null, Noted = scope?.Noted ?? false,
        };
    }

    private sealed class Dto
    {
        public List<EntryDto>? Shared { get; set; }
        public List<EntryDto>? Downloads { get; set; }
    }

    private sealed class EntryDto
    {
        public string? Root { get; set; }
        public string? Name { get; set; }
        public long Size { get; set; }
        public int PieceSize { get; set; }
        public string? Path { get; set; }
        public string? Destination { get; set; }
        public bool Paused { get; set; }
        public List<string>? Rooms { get; set; }
        public List<string>? Accounts { get; set; }
        public Dictionary<string, long>? Offers { get; set; }
        public bool Noted { get; set; }
        // What an earlier version kept instead of the offers (see OffersOf).
        public long TimedUntil { get; set; }
        public bool Permanent { get; set; }
    }
}
