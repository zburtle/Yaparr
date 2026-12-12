using Android.Views;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Screen;

namespace Yaparr.AndroidApp;

// Watching the screens other people share with a room. Like the computer, a share is seen from the voice channel it was started in, so this is for a
// phone that is in the call.
public sealed partial class Session
{
    private ScreenWatch? _watch;
    private Chat? _watchChat;

    /// <summary>The screen being watched ended or was stopped (the sharer stopped, or this phone left the call).</summary>
    public event Action? WatchEnded;

    /// <summary>The screen being watched, or null.</summary>
    internal ScreenWatch? Watching => _watch;

    /// <summary>Lists the screens shared in the voice channel this phone is in (none when it is not in a call), yours marked so that they are not offered back to you.</summary>
    private void RefreshShares(Chat chat)
    {
        if (chat.Room is not { } room || _node == null) return;
        string? inChannel = _callChat == chat ? chat.VoiceChannelId : null;
        var shares = inChannel == null
            ? new List<ShareItem>()
            : room.MediaGroups.Where(g => g.Kind == "screen" && (g.Channel ?? RoomChannels.DefaultVoice) == inChannel)
                .Select(g => new ShareItem(g.Id, g.Name, _node.IsMyDevice(g.Root))).ToList();
        chat.SetShares(shares);
        NotifyShares(chat, shares);
        chat.SetCameras(inChannel == null || Yaparr.AppCore.ScreenGate.Instance.Blocked
            ? new List<ShareItem>()
            : OwnCameraTile(chat).Concat(room.MediaGroups.Where(g => g.Kind == ScreenSharer.CameraKind && !_node.IsMyDevice(g.Root) && (g.Channel ?? RoomChannels.DefaultVoice) == inChannel)
                .Select(g => new ShareItem(g.Id, g.Name, false))).ToList());
        // A share that ended stops being watched.
        if (_watch != null && _watchChat == chat && shares.All(s => s.Id != _watch.Share.Id)) StopWatching();
    }

    private readonly Dictionary<string, Chat> _knownShares = new();

    // A share that starts while you are in the call but looking elsewhere is worth a notification; one that ends takes its notification with it.
    private void NotifyShares(Chat chat, IReadOnlyList<ShareItem> shares)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var context = Android.App.Application.Context;
        foreach (var (id, of) in _knownShares.ToList())
        {
            if (of != chat || shares.Any(s => s.Id == id)) continue;
            _knownShares.Remove(id);
            Notifier.SharingEnded(context, id);
        }
        foreach (var share in shares)
        {
            if (!_knownShares.TryAdd(share.Id, chat) || share.IsMine || AppHost.InForeground) continue;
            if (_settings.NotifyMessages && _node is not { DoNotDisturb: true } && !IsMuted(chat)) Notifier.Sharing(context, KeyOf(chat), share.Id, chat.Title, share.Name);
        }
    }

    /// <summary>Starts watching a share, drawing on <paramref name="surface"/>. Throws <see cref="InvalidOperationException"/> if it cannot be watched.</summary>
    internal ScreenWatch StartWatching(Chat chat, ShareItem share, Surface surface)
    {
        if (_node == null || chat.Room is not { } room) throw new InvalidOperationException("Yaparr is still starting.");
        StopWatching();
        var watch = new ScreenWatch(_node, room, share, surface);
        _watch = watch;
        _watchChat = chat;
        return watch;
    }

    /// <summary>
    /// Shows someone's camera (a stream of the kind <see cref="ScreenSharer.CameraKind"/>) on <paramref name="surface"/>, a tile of its own: several are shown at once,
    /// each with its own decoder. Dispose what this gives to stop; null when the room is gone.
    /// </summary>
    internal IDisposable? WatchCamera(Chat chat, ShareItem camera, Surface surface, Action<int, int>? pictureSize = null)
    {
        if (camera.IsMine) return ShowOwnCamera(surface);
        if (_node == null || chat.Room is not { } room || Yaparr.AppCore.ScreenGate.Instance.Blocked) return null;
        var view = _node.WatchMedia(room, camera.Id);
        var decoder = new ScreenDecoder(view, surface);
        if (pictureSize != null) decoder.PictureSize += pictureSize;
        return new CameraWatch(decoder, view);
    }

    private sealed class CameraWatch(ScreenDecoder decoder, MediaView view) : IDisposable
    {
        public void Dispose() { decoder.Dispose(); view.Dispose(); }
    }

    public void StopWatching()
    {
        var watch = _watch;
        _watch = null;
        _watchChat = null;
        if (watch == null) return;
        var (shown, dropped) = watch.Stats;
        NoteForReport(LogTrigger.WatchEnded, $"watched a screen: {shown} pictures drawn, {dropped} dropped");
        OfferReport();
        try { watch.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Android.Util.Log.Warn("Yaparr", "stopping the screen: " + ex.Message); }
        WatchEnded?.Invoke();
    }
}
