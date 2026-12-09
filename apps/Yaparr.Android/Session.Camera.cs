using Android.Content;
using Android.Views;
using Yaparr.AppCore;
using Yaparr.Screen;

namespace Yaparr.AndroidApp;

// The phone's camera in a video call: sent to the voice channel this phone is in, as a stream of the camera kind (ScreenSharer.CameraKind) that the computer and
// other phones show as a tile. Your own picture is a tile too, drawn by the camera job itself (mirrored).
public sealed partial class Session
{
    private CameraJob? _cameraJob;
    private Chat? _cameraChat;
    private bool _cameraFront = true;

    /// <summary>The id of your own tile among a chat's <see cref="Chat.Cameras"/>.</summary>
    internal const string MyCameraId = "mine";

    /// <summary>
    /// Turns the camera on in the call this phone is in. The camera permission must have been granted. Throws <see cref="InvalidOperationException"/> when it cannot:
    /// not in the call, video is off while Yaparr Cloud is the gateway, or the camera would not open.
    /// </summary>
    internal void StartCamera(Chat chat, Context context)
    {
        if (_node == null || chat.Room is not { } room || _cameraJob != null) return;
        if (_callChat != chat || chat.VoiceChannelId is not { } channel) throw new InvalidOperationException("Join the call on this phone first.");
        if (ScreenGate.Instance.Blocked) throw new InvalidOperationException(ScreenGate.Why);
        var source = _node.StartMedia(room, ScreenSharer.CameraKind, $"{_node.DisplayName}'s camera", signed: true, upstream: false, kbps: 1200, channel: channel);
        var job = new CameraJob(context, source, _cameraFront) { BlurBackground = _settings.BlurBackground };
        job.Note += text => UI(() => Notice?.Invoke(text));
        job.Ended += reason => UI(() =>
        {
            if (_cameraJob != job) return;
            StopCamera();
            if (reason != null) Notice?.Invoke(reason);
        });
        _cameraJob = job;
        _cameraChat = chat;
        chat.CameraOn = true;
        try { job.Start(); }
        catch (Exception ex) when (ex is InvalidOperationException or Java.Lang.Exception)
        {
            StopCamera();
            throw new InvalidOperationException("The camera would not start: " + ex.Message, ex);
        }
        RefreshShares(chat);
    }

    /// <summary>Turns the camera off (the person's choice, the call ended, or the camera stopped).</summary>
    public void StopCamera()
    {
        var job = _cameraJob;
        var chat = _cameraChat;
        _cameraJob = null;
        _cameraChat = null;
        if (chat != null) { chat.CameraOn = false; RefreshShares(chat); }
        try { job?.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Android.Util.Log.Warn("Yaparr", "stopping the camera: " + ex.Message); }
    }

    /// <summary>Turns background blur on or off: remembered by this phone, and changed at once when the camera is on.</summary>
    internal void SetBlurBackground(bool on)
    {
        _settings.BlurBackground = on;
        Chat.BlurSetting = on;
        _data.SaveSettings(_settings);
        if (_cameraJob != null) _cameraJob.BlurBackground = on;
    }

    /// <summary>Moves to the phone's other camera (front or back): the camera is started again with it, as a new stream.</summary>
    internal void SwitchCamera(Context context)
    {
        if (_cameraJob == null || _cameraChat is not { } chat) return;
        _cameraFront = !_cameraFront;
        StopCamera();
        StartCamera(chat, context);
    }

    /// <summary>Draws your own camera on <paramref name="surface"/> (your tile); dispose what this gives to stop. Null when the camera is off.</summary>
    internal IDisposable? ShowOwnCamera(Surface surface)
    {
        var job = _cameraJob;
        if (job == null) return null;
        job.SetPreview(surface);
        return new Undo(() => job.SetPreview(null));
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() { Interlocked.Exchange(ref _undo, null)?.Invoke(); }
    }

    // Your own tile first, while your camera is on in this chat's call.
    private IEnumerable<ShareItem> OwnCameraTile(Chat chat) =>
        _cameraJob != null && _cameraChat == chat ? [new ShareItem(MyCameraId, "You", true)] : [];
}
