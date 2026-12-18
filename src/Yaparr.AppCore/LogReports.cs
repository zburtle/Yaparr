using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Yaparr.Diagnostics;

namespace Yaparr.AppCore;

/// <summary>Why a log report was sent. The names are what the server sees (<c>docs/log-reports.md</c>).</summary>
public static class LogTrigger
{
    public const string CallEnded = "call-ended";
    public const string CallFailed = "call-failed";
    public const string ShareEnded = "share-ended";
    public const string ShareFailed = "share-failed";
    public const string WatchEnded = "watch-ended";
    public const string WatchFailed = "watch-failed";
    public const string ConnectionFailed = "connection-failed";
    public const string ConnectionDropped = "connection-dropped";
    public const string AppClosed = "app-closed";
    public const string Crash = "crash";
    public const string UserReport = "user-report";
    public const string Manual = "manual";
}

/// <summary>One report, as it is sent.</summary>
public sealed record LogReport
{
    public int Format { get; init; } = 1;
    /// <summary>Random, so that a report sent twice (the answer was lost) can be told apart from two reports.</summary>
    public string Id { get; init; } = "";
    public DateTimeOffset Created { get; init; }
    public string App { get; init; } = "";
    public string Version { get; init; } = "";
    public string System { get; init; } = "";
    /// <summary>What the person typed as their name for bug reports, or null.</summary>
    public string? Name { get; init; }
    public IReadOnlyList<string> Triggers { get; init; } = [];
    /// <summary>What the person said was wrong, for a <see cref="LogTrigger.UserReport"/>.</summary>
    public string? Comment { get; init; }
    /// <summary>A few lines to compare reports by: how long the call was, how each person was reached, what was lost.</summary>
    public IReadOnlyList<string> Summary { get; init; } = [];
    public string Log { get; init; } = "";
}

/// <summary>
/// Sends logs to the developer, unless the person turned it off. Things that happen (a call ends, a share fails, the app
/// crashed) are noted with <see cref="Note"/>; what happens close together becomes one report, made when <see cref="Flush"/> is called.
/// A report is scrubbed (<see cref="LogScrubber"/>, and the names it is told about), written compressed to a folder, and sent from there
/// by <see cref="SendAsync"/>, so one that cannot be sent now (the network is what broke) goes later. While it is turned off nothing is
/// written and nothing waiting is sent.
/// </summary>
public sealed class LogReporter
{
    public const int MaxQueued = 30;
    public const int MaxLogChars = 400_000;
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);

    /// <summary>A connection that fails is tried again and again; one report an hour says so.</summary>
    public static readonly TimeSpan ConnectionFailureEvery = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _folder;
    private readonly Func<bool> _enabled;
    private readonly Func<string?> _name;
    private readonly Func<IReadOnlyList<string>> _log;
    private readonly Func<IEnumerable<string>> _namesToHide;
    private readonly Func<IReadOnlyList<string>> _context;
    private readonly string _app, _version, _system;
    private readonly Uri? _server;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly List<string> _triggers = new();
    private readonly List<string> _summary = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private DateTimeOffset? _lastConnectionFailure;

    /// <param name="folder">Where reports wait until they are sent.</param>
    /// <param name="server">Where they go, or null when this build has nowhere to send them.</param>
    /// <param name="log">The recent log lines, oldest first.</param>
    /// <param name="namesToHide">Names of people and rooms, taken out of everything sent.</param>
    /// <param name="context">Lines about how things stand when a report is made (how people are connected), added to its summary.</param>
    public LogReporter(string folder, Uri? server, string app, string version, string system, Func<bool> enabled, Func<string?> name,
        Func<IReadOnlyList<string>> log, Func<IEnumerable<string>>? namesToHide = null, HttpClient? http = null, Func<DateTimeOffset>? now = null,
        Func<IReadOnlyList<string>>? context = null)
    {
        _folder = folder;
        _server = server;
        _app = app;
        _version = version;
        _system = system;
        _enabled = enabled;
        _name = name;
        _log = log;
        _namesToHide = namesToHide ?? (() => []);
        _context = context ?? (() => []);
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>This build has somewhere to send reports, so the setting is worth showing.</summary>
    public bool Available => _server != null;

    public bool On => Available && _enabled();

    /// <summary>Something was noted and is waiting to be made into a report.</summary>
    public event Action? Noted;

    /// <summary>Notes that something happened, to go in the next report.</summary>
    public void Note(string trigger, params string[] summary)
    {
        if (!On) return;
        lock (_gate)
        {
            if (!_triggers.Contains(trigger)) _triggers.Add(trigger);
            // The same thing is not said twice (how this computer shares goes with every share), and a runaway cannot make it grow without end.
            foreach (var line in summary)
                if (_summary.Count < 200 && !_summary.Contains(line)) _summary.Add(line);
        }
        Noted?.Invoke();
    }

    /// <summary>
    /// Looks at a line the network wrote to the log: a connection that could not be made is worth a report of its own, and one that dropped
    /// during a call is flagged on the call's report.
    /// </summary>
    public void Observe(string line, bool inCall)
    {
        if (!On) return;
        // Closed by either side is someone leaving; anything else (a timeout, say) is a drop.
        if (inCall && line.StartsWith("disconnected from ", StringComparison.Ordinal)
            && !line.EndsWith("closed locally", StringComparison.Ordinal) && !line.EndsWith("closed by the remote peer", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                // Noted without raising Noted: it goes with the report made when the call ends, not one of its own.
                if (!_triggers.Contains(LogTrigger.ConnectionDropped)) _triggers.Add(LogTrigger.ConnectionDropped);
                if (_summary.Count < 200) _summary.Add("during the call: " + line);
            }
        }
        else if (line.StartsWith("could not connect to ", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                if (_lastConnectionFailure is { } last && _now() - last < ConnectionFailureEvery) return;
                _lastConnectionFailure = _now();
            }
            Note(LogTrigger.ConnectionFailed, line);
        }
    }

    /// <summary>Makes a report of everything noted since the last one and puts it in the queue. False if there was nothing to report.</summary>
    public bool Flush(string? comment = null)
    {
        List<string> triggers, summary;
        lock (_gate)
        {
            triggers = new(_triggers);
            summary = new(_summary);
            _triggers.Clear();
            _summary.Clear();
        }
        if (!On || triggers.Count == 0) return false;

        var names = _namesToHide().Where(n => !string.IsNullOrWhiteSpace(n) && n.Trim().Length >= 3)
            .Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length).ToList();
        string Clean(string text) => Scrub(text, names);

        var log = Clean(string.Join('\n', _log()));
        // The end of the log is the part that matters.
        if (log.Length > MaxLogChars) log = log[^MaxLogChars..];
        var report = new LogReport
        {
            Id = Guid.NewGuid().ToString("N"),
            Created = _now(),
            App = _app,
            Version = _version,
            System = _system,
            Name = _name() is { } n && !string.IsNullOrWhiteSpace(n) ? n.Trim() : null,
            Triggers = triggers,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            Summary = summary.Concat(_context()).Select(Clean).ToList(),
            Log = log,
        };
        try
        {
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, $"{report.Created.UtcDateTime:yyyyMMdd-HHmmssfff}-{report.Id}.json.gz");
            using (var file = File.Create(path + ".part"))
            using (var zip = new GZipStream(file, CompressionLevel.Optimal))
                JsonSerializer.Serialize(zip, report, Json);
            File.Move(path + ".part", path);
            Tidy();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Takes out of a text what must not leave the device: keys, full ids and addresses, the user's folder and the given names.</summary>
    public static string Scrub(string text, IReadOnlyList<string> names)
    {
        text = string.Join('\n', text.Split('\n').Select(LogScrubber.Scrub));
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3) text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        var user = Environment.UserName;
        if (user.Length >= 3) text = ReplaceWord(text, user, "<user>");
        foreach (var name in names) text = ReplaceWord(text, name, "<name>");
        return text;
    }

    // Whole words only, so that someone called "Max" does not turn "Maximum" into nonsense.
    private static string ReplaceWord(string text, string word, string with) =>
        Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])", with, RegexOptions.IgnoreCase);

    /// <summary>The reports waiting to be sent, oldest first.</summary>
    public IReadOnlyList<string> Queued()
    {
        try
        {
            return Directory.Exists(_folder) ? Directory.GetFiles(_folder, "*.json.gz").Order(StringComparer.Ordinal).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Sends what is waiting, oldest first, and stops at the first that cannot be sent now. Returns how many are still waiting.
    /// A report the server says it will never take (too big, not understood) is thrown away.
    /// </summary>
    public async Task<int> SendAsync(CancellationToken ct = default)
    {
        if (!On) return Queued().Count;
        await _sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Tidy();
            foreach (var path in Queued())
            {
                if (!On) break;
                try
                {
                    var body = new ByteArrayContent(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
                    body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    body.Headers.ContentEncoding.Add("gzip");
                    using var response = await _http.PostAsync(new Uri(_server!, "v1/logs"), body, ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
                        File.Delete(path);
                    else break;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                           || ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally { _sending.Release(); }
        return Queued().Count;
    }

    /// <summary>Forgets what is noted and waiting: for when the person turns it off.</summary>
    public void Discard()
    {
        lock (_gate)
        {
            _triggers.Clear();
            _summary.Clear();
        }
        foreach (var path in Queued()) Delete(path);
    }

    private void Tidy()
    {
        var queued = Queued();
        var oldest = _now().UtcDateTime - KeepFor;
        for (int i = 0; i < queued.Count; i++)
        {
            var name = Path.GetFileName(queued[i]);
            bool old = name.Length > 18 && DateTime.TryParseExact(name[..18], "yyyyMMdd-HHmmssfff", null,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at) && at < oldest;
            if (old || i < queued.Count - MaxQueued) Delete(queued[i]);
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
