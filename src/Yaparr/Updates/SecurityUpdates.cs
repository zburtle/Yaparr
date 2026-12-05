namespace Yaparr.Updates;

/// <summary>
/// Which security fixes a version has, so that an older one can say that it should be updated. Nothing is ever switched off by this: it is only a notice.
/// See "Security updates" in <c>docs/installer-and-updates.md</c>.
/// </summary>
public static class SecurityUpdates
{
    /// <summary>
    /// Raised by one in a change that fixes a security problem (a <c>fix:</c> commit, so that both apps are released). A release's signed manifest carries
    /// the number it was built with, and an app with a lower one shows the notice.
    /// </summary>
    public const int Level = 0;

    /// <summary>Whether a version built with <paramref name="own"/> is missing a fix that a published release has.</summary>
    public static bool Behind(int published, int own = Level) => published > own;

    /// <summary>The number in a signed manifest, or null when the signatures are not good.</summary>
    public static int? LevelIn(byte[] signed, UpdatePublicKey? key) => key is null ? null : UpdateSignature.Read(signed, key)?.SecurityLevel;

    /// <summary>
    /// The number the repository's latest release was signed with, or null when it cannot be had (no manifest, a bad signature, an answer that is not the
    /// file). Throws as <see cref="HttpClient"/> does when there is no network.
    /// </summary>
    public static async Task<int?> LatestAsync(HttpClient http, string repository, CancellationToken cancel = default)
    {
        var url = $"https://github.com/{repository}/releases/latest/download/{UpdateSignature.AssetName}";
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        var buffer = new byte[UpdateSignature.MaxLength + 1];
        var length = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancel).ConfigureAwait(false);
        return length > UpdateSignature.MaxLength ? null : LevelIn(buffer[..length], UpdateSignature.ReleaseKey);
    }
}
