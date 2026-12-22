using Avalonia.Media.Imaging;
using Yaparr.Chat;

namespace Yaparr.Plugins.Avalonia;

/// <summary>
/// The pictures on a whiteboard (<see cref="ActivityPicture"/>) are files kept by the app, not drawn by the plugin: the app says here how to read one and how to fetch one that is
/// not on this device yet, and tells when one has arrived. A file is looked at (<see cref="ImageSniffer"/>) before anything decodes it, as every picture from another device is.
/// </summary>
public static class ActivityPictures
{
    /// <summary>The bytes of the file with this hash, or null when this device does not have it.</summary>
    public static Func<string, byte[]?>? Reader { get; set; }

    /// <summary>Fetches a file (hash, length, and whether to fetch it even when it is big or from someone not known) and says how that went.</summary>
    public static Func<string, long, bool, Task<AttachmentState>>? Fetcher { get; set; }

    /// <summary>Raised (on any thread) by the app when a file has been fetched.</summary>
    public static event Action<string>? Arrived;

    public static void NotifyArrived(string hash)
    {
        lock (Cache) { Missing.Remove(hash); }
        Arrived?.Invoke(hash);
    }

    private const int MaxCached = 40;
    private const int DecodeWidth = 1000;
    private static readonly Dictionary<string, Picture> Cache = new();
    private static readonly HashSet<string> Missing = new();

    /// <summary>A picture ready to draw: the decoded image and the width and height of the original.</summary>
    public sealed record Picture(Bitmap Image, int Width, int Height);

    /// <summary>The picture with this hash, decoded, or null when it is not here (or not a picture). Call it from the UI thread.</summary>
    public static Picture? Get(string hash)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(hash, out var found)) return found;
            if (Missing.Contains(hash)) return null;
        }
        var bytes = Reader?.Invoke(hash);
        if (bytes == null) return null;
        Picture? picture = null;
        if (ImageSniffer.TryRead(bytes, out var info) && info.Frames >= 1)
        {
            try
            {
                using var stream = new MemoryStream(bytes);
                picture = new Picture(info.Width > DecodeWidth ? Bitmap.DecodeToWidth(stream, DecodeWidth) : new Bitmap(stream), info.Width, info.Height);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { picture = null; }
        }
        lock (Cache)
        {
            if (picture == null) { Missing.Add(hash); return null; }
            if (Cache.Count >= MaxCached) Cache.Clear();
            Cache[hash] = picture;
        }
        return picture;
    }
}
