using System.Text.Json;

namespace Yaparr.AppCore;

/// <summary>One device of your account that this one knows about: connected now or not.</summary>
public sealed record KnownDevice(string Id, string Name, string Kind, DateTimeOffset? Seen);

/// <summary>
/// The devices of your account, remembered: each has a name (its own to begin with, yours to change) and the last time it said it was there. A device only
/// connects while it is on, so without this the list of devices forgot every one that was off. Each device writes its own entry; the list is one of the settings
/// kept the same on every device (see <see cref="SettingsSync"/>), so a device that was off is still named on the others. Taking one off the list only forgets it:
/// a linked device holds the account key, and no list can take that away.
/// </summary>
public static class DeviceList
{
    public const int Max = 50, MaxName = 40;
    public const string Computer = "computer", Phone = "phone";

    /// <summary>What a person is asked before a device is removed from their account (see <c>ChatNode.RevokeDevice</c>).</summary>
    public const string RemoveWarning =
        "Use this for a lost or stolen device. It is disconnected, and your devices and the people you talk to stop taking connections from it. This cannot be undone; a device you get back can be linked again as a new one.\n\n" +
        "It stops someone using Yaparr on that device as it is. It does not stop someone who takes your account key out of it, and it keeps what is already on it. If it is signed in to Yaparr Cloud, remove it under Storage and devices too.";

    /// <summary>What a device says once another of your devices has removed it.</summary>
    public const string RemovedNotice = "This device was removed from your account on another of your devices. Yaparr no longer connects to anyone from it.";

    /// <summary>A device writes "seen" about itself at most this often, so that being on does not keep sending settings around.</summary>
    public static readonly TimeSpan SeenEvery = TimeSpan.FromHours(6);

    private sealed record Entry(string? N, string? K, long S);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static Entry? Read(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return JsonSerializer.Deserialize<Entry>(value, Json); }
        catch (JsonException) { return null; }
    }

    private static string Write(string name, string kind, long seen) => JsonSerializer.Serialize(new Entry(name, kind, seen), Json);

    private static string CleanName(string? name)
    {
        var text = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length > MaxName ? text[..MaxName].TrimEnd() : text;
    }

    /// <summary>
    /// This device says it is there: it is listed, under <paramref name="defaultName"/> if it has no name yet, and its last-seen time is brought up to date (when it
    /// is older than <see cref="SeenEvery"/>). Returns true if the list changed, which is when to save the settings.
    /// </summary>
    public static bool Touch(AppSettings s, string device, string defaultName, string kind, DateTimeOffset now)
    {
        if (device.Length == 0) return false;
        var had = s.Devices.TryGetValue(device, out var raw) ? Read(raw) : null;
        if (had == null && s.Devices.Count >= Max) return false;
        var name = CleanName(had?.N) is { Length: > 0 } own ? own : CleanName(defaultName);
        if (name.Length == 0) name = kind == Phone ? "Phone" : "Computer";
        long seen = had?.S ?? 0;
        bool stale = now.ToUnixTimeSeconds() - seen >= (long)SeenEvery.TotalSeconds;
        if (had != null && !stale && had.N == name && had.K == kind) return false;
        s.Devices[device] = Write(name, kind, stale ? now.ToUnixTimeSeconds() : seen);
        return true;
    }

    /// <summary>Gives a device a name of your choice. Returns true if it changed.</summary>
    public static bool Rename(AppSettings s, string device, string name)
    {
        name = CleanName(name);
        if (name.Length == 0 || !s.Devices.TryGetValue(device, out var raw) || Read(raw) is not { } had || had.N == name) return false;
        s.Devices[device] = Write(name, had.K ?? Computer, had.S);
        return true;
    }

    /// <summary>Takes a device off the list. It is listed again the next time it says it is there.</summary>
    public static bool Forget(AppSettings s, string device) => s.Devices.Remove(device);

    /// <summary>The name of a device, or null if it is not on the list.</summary>
    public static string? NameOf(AppSettings s, string device) => s.Devices.TryGetValue(device, out var raw) && Read(raw) is { N.Length: > 0 } e ? e.N : null;

    /// <summary>Every device on the list, the ones seen most recently first.</summary>
    public static IReadOnlyList<KnownDevice> All(AppSettings s) =>
        s.Devices.Select(p => (Id: p.Key, Entry: Read(p.Value))).Where(p => p.Entry != null)
            .Select(p => new KnownDevice(p.Id, CleanName(p.Entry!.N) is { Length: > 0 } n ? n : p.Id[..Math.Min(8, p.Id.Length)], p.Entry.K == Phone ? Phone : Computer,
                p.Entry.S > 0 ? DateTimeOffset.FromUnixTimeSeconds(p.Entry.S) : null))
            .OrderByDescending(d => d.Seen ?? DateTimeOffset.MinValue).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>A change from another of your devices (see <see cref="SettingsSync"/>): <paramref name="value"/> null removes the device.</summary>
    public static bool Apply(AppSettings s, string device, string? value)
    {
        if (device.Length != 64 || !device.All(Uri.IsHexDigit)) return false;
        if (value == null) return s.Devices.Remove(device);
        if (Read(value) == null) return false;
        if (s.Devices.TryGetValue(device, out var had) && had == value) return false;
        if (had == null && s.Devices.Count >= Max) return false;
        s.Devices[device] = value;
        return true;
    }

    /// <summary>"just now", "3 hours ago", "2 days ago": how long ago a device was last seen.</summary>
    public static string SeenText(DateTimeOffset? seen, DateTimeOffset now)
    {
        if (seen is not { } at) return "not seen yet";
        var ago = now - at;
        if (ago < TimeSpan.FromMinutes(2)) return "seen just now";
        if (ago < TimeSpan.FromHours(1)) return $"seen {(int)ago.TotalMinutes} minutes ago";
        if (ago < TimeSpan.FromDays(1)) return $"seen {(int)ago.TotalHours} hour{((int)ago.TotalHours == 1 ? "" : "s")} ago";
        int days = (int)ago.TotalDays;
        return days == 1 ? "seen yesterday" : $"seen {days} days ago";
    }
}
