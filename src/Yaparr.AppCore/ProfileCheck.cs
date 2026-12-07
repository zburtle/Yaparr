using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yaparr.Chat;
using Yaparr.History.Sqlite;
using Yaparr.Identity;
using Yaparr.Vpn;

namespace Yaparr.AppCore;

/// <summary>What the check at startup found and did.</summary>
public sealed class ProfileReport
{
    /// <summary>Everything that was done, for the log.</summary>
    public List<string> Log { get; } = new();

    /// <summary>What the person should be told: something of theirs was damaged. Empty when there is nothing to say.</summary>
    public List<string> Notices { get; } = new();

    /// <summary>The notices as one text for a message box, or null when there are none.</summary>
    public string? Message => Notices.Count == 0 ? null
        : string.Join("\n\n", Notices) + "\n\nThe damaged files were kept in Yaparr's data folder, with \".damaged\" in their names.";
}

/// <summary>
/// Looks over the files Yaparr cannot start without (or would lose things without) before they are read, and repairs what it can. A good copy of each
/// important file is kept beside it (<c>name.good</c>); a damaged file is set aside (<c>name.damaged</c>), never deleted, and the good copy takes its place.
/// A file that merely cannot be read right now (another program holds it open) is left alone.
/// </summary>
public static class ProfileCheck
{
    internal const string GoodSuffix = ".good";
    private const string DamagedSuffix = ".damaged";

    /// <summary>The files a good copy is kept of.</summary>
    internal static readonly string[] CopiedFiles = { "settings.json", "identity.key", "history.key", "account.json", "network.json", "vpn.conf" };

    private enum State { Missing, Good, Damaged, Busy }

    public static ProfileReport Run(AppData data)
    {
        var report = new ProfileReport();
        // The profile is about to be removed: nothing in it is to be brought back.
        if (data.LogOutPending) return report;
        var dir = data.Directory;

        Guard(report, "identity.key", () => CheckFile(report, dir, "identity.key", IsIdentity, restoreMissing: true,
            restored: "Your identity file was damaged. It was restored from a copy.",
            lost: "Your identity file is damaged and there is no good copy, so this device starts with a new identity. Restore a backup or link it to your account again."));
        Guard(report, "history.key", () => CheckFile(report, dir, "history.key", path => SecretStore.ReadAllBytes(path).Length == 32, restoreMissing: true,
            restored: "The key to your message history was damaged. It was restored from a copy.",
            lost: "The key to your message history is damaged and there is no good copy, so the old messages on this device cannot be read."));
        Guard(report, "history.db", () => CheckHistory(report, data));
        Guard(report, "settings.json", () => CheckSettings(report, dir));
        Guard(report, "account.json", () => CheckAccount(report, dir));
        Guard(report, "network.json", () => CheckFile(report, dir, "network.json", path => JsonNode.Parse(File.ReadAllText(path)) is JsonObject, restoreMissing: false,
            restored: "Your network settings file was damaged. It was restored from a copy.",
            lost: "Your network settings file was damaged, so the usual network settings are used."));
        // Removing a VPN configuration deletes the file, so a missing one is never brought back.
        Guard(report, "vpn.conf", () => CheckFile(report, dir, "vpn.conf", path => WireGuardConfig.Parse(SecretStore.ReadAllText(path)) != null, restoreMissing: false,
            restored: "Your VPN configuration was damaged. It was restored from a copy.",
            lost: "Your VPN configuration is damaged, so Yaparr is running without the VPN. Import it again."));

        // These are only memories of where people were and how their clocks run; they are collected again.
        Guard(report, "peers.json", () => CheckCache(report, dir, "peers.json", root => root is JsonObject o && o.All(p => p.Value is JsonArray a && a.All(e => e is JsonObject))));
        Guard(report, "clocks.json", () => CheckCache(report, dir, "clocks.json", root => root is JsonObject o && o.All(p => p.Value is JsonValue v && v.TryGetValue<long>(out _))));
        Guard(report, "wake-peers.json", () => CheckCache(report, dir, "wake-peers.json", root => root is JsonArray a && a.All(e => e is JsonObject)));
        return report;
    }

    /// <summary>Takes a copy of a file that was just written or found good. Failing to is not worth stopping for.</summary>
    internal static void KeepCopy(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var copy = path + GoodSuffix;
            var bytes = File.ReadAllBytes(path);
            if (File.Exists(copy) && File.ReadAllBytes(copy).AsSpan().SequenceEqual(bytes)) return;
            File.Copy(path, copy + ".tmp", overwrite: true);
            File.Move(copy + ".tmp", copy, overwrite: true);
            AppData.MakePrivate(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // One file that cannot be looked at must not keep the app from starting, or keep the others from being checked.
    private static void Guard(ProfileReport report, string name, Action check)
    {
        try { check(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { report.Log.Add($"could not check {name}: {ex.Message}"); }
    }

    private static State Look(string path, Func<string, bool> isGood)
    {
        if (!File.Exists(path)) return State.Missing;
        try { return isGood(path) ? State.Good : State.Damaged; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return State.Busy; }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException or InvalidOperationException) { return State.Damaged; }
    }

    private static bool IsIdentity(string path)
    {
        using var identity = PeerIdentity.Import(SecretStore.ReadAllBytes(path));
        return true;
    }

    private static string SetAside(string path)
    {
        var aside = path + DamagedSuffix;
        if (File.Exists(aside)) aside = $"{path}.{DateTime.UtcNow:yyyyMMddHHmmssfff}{DamagedSuffix}";
        File.Move(path, aside);
        return aside;
    }

    private static void Restore(string path)
    {
        File.Copy(path + GoodSuffix, path, overwrite: true);
        AppData.MakePrivate(path);
    }

    private static void CheckFile(ProfileReport report, string dir, string name, Func<string, bool> isGood, bool restoreMissing, string restored, string lost)
    {
        var path = Path.Combine(dir, name);
        var state = Look(path, isGood);
        if (state == State.Good) { KeepCopy(path); return; }
        if (state == State.Busy) { report.Log.Add($"{name} could not be read just now; leaving it alone"); return; }
        if (state == State.Missing && !restoreMissing) return;

        bool haveCopy = Look(path + GoodSuffix, isGood) == State.Good;
        if (state == State.Missing && !haveCopy) return;
        if (state == State.Damaged) report.Log.Add($"{name} is damaged; kept as {Path.GetFileName(SetAside(path))}");
        if (haveCopy)
        {
            Restore(path);
            report.Log.Add($"{name} was restored from its copy");
            report.Notices.Add(restored);
        }
        else report.Notices.Add(lost);
    }

    // ---- message history ----

    // Reading all of the database takes a while when it is large, so it is looked over now and then, and at the next start after something went wrong.
    private static readonly TimeSpan HistoryCheckEvery = TimeSpan.FromDays(7);

    private static string HistoryCheckedPath(string dir) => Path.Combine(dir, "history-checked.txt");
    private static string HistoryCheckWantedPath(string dir) => Path.Combine(dir, "history-check.wanted");

    /// <summary>Has the history database looked over at the next start, whenever it was looked over last.</summary>
    public static void WantHistoryCheck(string dir)
    {
        try { File.WriteAllText(HistoryCheckWantedPath(dir), ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void CheckHistory(ProfileReport report, AppData data)
    {
        var dir = data.Directory;
        var database = data.HistoryDatabasePath;
        var keyPath = Path.Combine(dir, "history.key");
        if (!File.Exists(database) || !File.Exists(keyPath)) return;
        var checkedAt = HistoryCheckedPath(dir);
        if (!File.Exists(HistoryCheckWantedPath(dir)) && File.Exists(checkedAt) && DateTime.UtcNow - File.GetLastWriteTimeUtc(checkedAt) < HistoryCheckEvery) return;

        byte[] key;
        try { key = new HistoryCipher(SecretStore.ReadAllBytes(keyPath)).DatabaseKey(); }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException) { return; }     // no usable key: said already

        var result = HistoryHealth.CheckAndRepair(database, key, line => report.Log.Add(line));
        if (result.State == HistoryState.NotChecked) return;      // asked again at the next start
        File.WriteAllText(checkedAt, DateTime.UtcNow.ToString("O"));
        File.Delete(HistoryCheckWantedPath(dir));
        if (result.State == HistoryState.Salvaged)
            report.Notices.Add($"Your message history was damaged. {result.Saved} saved item(s) could be read and were kept; some may be missing. Messages that others still have come back when you connect to them.");
    }

    // ---- settings ----

    private static void CheckSettings(ProfileReport report, string dir)
    {
        var path = Path.Combine(dir, "settings.json");
        AppSettings? settings = null;
        JsonObject? root = null;
        var state = Look(path, p => (root = JsonNode.Parse(SecretStore.ReadAllText(p)) as JsonObject) != null);
        if (state == State.Busy) { report.Log.Add("settings.json could not be read just now; leaving it alone"); return; }

        int repairs = 0;
        if (state == State.Good)
        {
            settings = SettingsRepair.Read(root!, out repairs);
            if (repairs == 0) { KeepCopy(path); return; }
        }

        AppSettings? copy = null;
        JsonObject? copyRoot = null;
        if (Look(path + GoodSuffix, p => (copyRoot = JsonNode.Parse(SecretStore.ReadAllText(p)) as JsonObject) != null) == State.Good)
            copy = SettingsRepair.Read(copyRoot!, out _);

        if (state == State.Missing)
        {
            if (copy == null) return;       // a first start
            Restore(path);
            report.Log.Add("settings.json was missing; restored from its copy");
            report.Notices.Add("Your settings file was missing. It was restored from a copy.");
            return;
        }

        report.Log.Add($"settings.json is damaged; kept as {Path.GetFileName(SetAside(path))}");
        if (settings != null)
        {
            // Most of it reads: keep that, and take the parts that do not from the copy.
            if (copy != null) SettingsRepair.FillFrom(settings, copy, root!);
            Write(path, settings);
            report.Log.Add($"settings.json was repaired ({repairs} value(s) could not be used)");
            report.Notices.Add("Some of your settings were damaged and have been repaired. Check that your settings and rooms look right.");
        }
        else if (copy != null)
        {
            Write(path, copy);
            report.Log.Add("settings.json was restored from its copy");
            report.Notices.Add("Your settings file was damaged. It was restored from a copy.");
        }
        else
        {
            report.Log.Add("there is no copy of settings.json; starting with the usual settings");
            report.Notices.Add("Your settings file was damaged and there is no good copy, so the usual settings are used. Rooms saved with your account come back by themselves; join any others again.");
        }
    }

    private static void Write(string path, AppSettings settings)
    {
        SecretStore.WriteAllText(path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        AppData.MakePrivate(path);
        KeepCopy(path);
    }

    // ---- account ----

    private static void CheckAccount(ProfileReport report, string dir)
    {
        const string name = "account.json";
        var path = Path.Combine(dir, name);
        // A null among the entries would stop the app while it loads them.
        bool IsAccount(string p) => JsonSerializer.Deserialize<AccountEntry?[]>(SecretStore.ReadAllBytes(p), new JsonSerializerOptions(JsonSerializerDefaults.Web)) is { } entries
                                    && entries.All(e => e?.Key != null);
        CheckFile(report, dir, name, IsAccount, restoreMissing: true,
            restored: "The file holding your account's saved rooms and blocks was damaged. It was restored from a copy.",
            lost: "The file holding your account's saved rooms and blocks was damaged and there is no good copy. What your other devices have comes back when they connect.");
    }

    // ---- caches ----

    private static void CheckCache(ProfileReport report, string dir, string name, Func<JsonNode?, bool> isGood)
    {
        var path = Path.Combine(dir, name);
        if (Look(path, p => isGood(JsonNode.Parse(File.ReadAllText(p)))) != State.Damaged) return;
        report.Log.Add($"{name} is damaged; kept as {Path.GetFileName(SetAside(path))}, and it is made again");
    }
}

/// <summary>Reads settings one value at a time, so that one bad value costs that value and not all of them.</summary>
internal static class SettingsRepair
{
    public static AppSettings Read(JsonObject root, out int repairs)
    {
        var settings = new AppSettings();
        repairs = 0;
        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!root.TryGetPropertyValue(property.Name, out var node)) continue;
            var type = property.PropertyType;
            if (node == null)
            {
                // Null is a fine value for the settings that are unset until chosen (a nullable number among them, like the sidebar's width).
                if (property.GetValue(settings) != null || (type.IsValueType && Nullable.GetUnderlyingType(type) == null)) repairs++;
                continue;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                if (node is not JsonArray array) { repairs++; continue; }
                var list = (IList)property.GetValue(settings)!;
                foreach (var element in array)
                    if (TryRead(element, type.GetGenericArguments()[0], out var item)) list.Add(item); else repairs++;
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                if (node is not JsonObject map) { repairs++; continue; }
                var dictionary = (IDictionary)property.GetValue(settings)!;
                foreach (var (key, element) in map)
                    if (TryRead(element, type.GetGenericArguments()[1], out var item)) dictionary[key] = item; else repairs++;
            }
            else if (TryRead(node, type, out var value)) property.SetValue(settings, value);
            else repairs++;
        }
        repairs += Tidy(settings);
        return settings;
    }

    private static bool TryRead(JsonNode? node, Type type, out object? value)
    {
        value = null;
        if (node == null) return false;
        try { value = node.Deserialize(type); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException) { return false; }
        return value != null;
    }

    // Values that read, but that the app cannot use. A room key that is not understood is kept: a newer version may have written it.
    private static int Tidy(AppSettings s)
    {
        int repairs = 0;
        repairs += s.PrivateRooms.RemoveAll(r => string.IsNullOrWhiteSpace(r.Key));
        foreach (var room in s.PrivateRooms.Where(r => r.Label == null)) { room.Label = ""; repairs++; }
        foreach (var people in new[] { s.KnownPeers, s.BlockedPeers })
        {
            repairs += people.RemoveAll(p => string.IsNullOrWhiteSpace(p.Id));
            foreach (var person in people.Where(p => p.Name == null)) { person.Name = ""; repairs++; }
        }
        // An empty key of the soundboard is "", and the place of each key matters, so a null is blanked rather than taken out.
        foreach (var slots in s.SoundboardSlots.Values)
            for (int i = 0; i < slots.Count; i++)
                if (slots[i] == null) { slots[i] = ""; repairs++; }

        int Within(int value, int min, int max)
        {
            if (value >= min && value <= max) return value;
            repairs++;
            return Math.Clamp(value, min, max);
        }
        s.VoiceSensitivity = Within(s.VoiceSensitivity, 0, 100);
        s.VoiceOutputVolume = Within(s.VoiceOutputVolume, 0, 300);
        s.SoundboardVolume = Within(s.SoundboardVolume, 0, 200);
        foreach (var person in s.PersonVolumes.Keys.ToList()) s.PersonVolumes[person] = Within(s.PersonVolumes[person], 0, 200);
        return repairs;
    }

    /// <summary>For each setting that <paramref name="root"/> held but that could not be used whole, takes the copy's.</summary>
    public static void FillFrom(AppSettings repaired, AppSettings copy, JsonObject root)
    {
        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!root.TryGetPropertyValue(property.Name, out var node)) continue;
            var one = new JsonObject { [property.Name] = node?.DeepClone() };
            Read(one, out int bad);
            if (bad > 0) property.SetValue(repaired, property.GetValue(copy));
        }
    }
}
