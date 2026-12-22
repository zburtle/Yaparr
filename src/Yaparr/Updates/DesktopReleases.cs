using System.Text.Json;

namespace Yaparr.Updates;

/// <summary>
/// Finds the newest release of one computer platform among a repository's releases. Each platform is released on its own, with its own version and tags
/// (<c>v1.2.3</c> for Windows, <c>linux-v1.2.3</c>, <c>macos-v1.2.3</c>), so that a build that is late on one does not hold up the others. The list of
/// releases is read, not the latest one, because the latest belongs to Windows only by habit and nothing here depends on it.
/// </summary>
public static class DesktopReleases
{
    public const string WindowsPrefix = "v";
    public const string LinuxPrefix = "linux-v";
    public const string MacPrefix = "macos-v";

    /// <summary>The tag prefix of the system this process runs on.</summary>
    public static string PrefixForThisSystem => OperatingSystem.IsWindows() ? WindowsPrefix : OperatingSystem.IsLinux() ? LinuxPrefix : MacPrefix;

    /// <summary>
    /// The newest published release of the platform with <paramref name="prefix"/> that is newer than <paramref name="current"/>, as the JSON GitHub gave
    /// for it, or null. A draft or a pre-release is never offered.
    /// </summary>
    public static JsonElement? Newest(string json, string prefix, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        JsonElement? best = null;
        Version? bestVersion = null;
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;
            if (Flag(release, "draft") || Flag(release, "prerelease")) continue;
            if (!release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) continue;
            if (!TryParseTag(tag.GetString()!, prefix, out var version) || version <= current || (bestVersion != null && version <= bestVersion)) continue;
            best = release.Clone();
            bestVersion = version;
        }
        return best;
    }

    /// <summary>The version in a tag with the given prefix; false for any other tag (<c>v1.2.3</c> is not a <c>linux-v</c> tag, nor the other way round).</summary>
    public static bool TryParseTag(string tag, string prefix, out Version version)
    {
        version = new Version(0, 0, 0);
        if (!tag.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return AndroidReleases.TryParseVersion(tag[prefix.Length..], out version);
    }

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
