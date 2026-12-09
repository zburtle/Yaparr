using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Screen;

namespace Yaparr.Desktop;

// Video calls: your camera, sent to the voice channel you are in, and the cameras of the others there, as tiles above the chat. The camera goes through the same
// capture, encoders and stream tree as a shared screen (ScreenSharer.StartCamera), as a stream of its own kind, so a screen and a camera can be sent at once.
public partial class MainWindow
{
    private ScreenSharer? _camera;
    private ConversationVm? _cameraConv;
    private LocalFrames? _cameraFrames;
    private readonly Dictionary<string, CameraTile> _cameraTiles = new();
    private const string MyCameraTile = "mine";

    private async void Camera_Click(object? sender, RoutedEventArgs e)
    {
        if (_camera != null) { StopCamera(); return; }
        if (_node == null || _voiceConv is not { } conv || _voice == null) return;
        if (ScreenGate.Instance.Blocked) { StatusText.Text = ScreenGate.Why; return; }
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;
        if (!await GetFfmpegLibrariesAsync()) return;
        if (Cameras.WhyNotSupported is { } why) { await Dialogs.MessageAsync(this, "No camera", why); return; }
        var cameras = Cameras.List();
        if (cameras.Count == 0) { await Dialogs.MessageAsync(this, "No camera", "No camera was found on this computer. Plug one in and try again."); return; }
        var camera = cameras.FirstOrDefault(c => c.Name == _settings.Camera) ?? cameras[0];
        if (cameras.Count > 1)
        {
            var names = cameras.Select(c => c.Description).ToList();
            int? picked = await Dialogs.PickAsync(this, "Camera", "Which camera?", names, "Turn on");
            if (picked is not int index) return;
            camera = cameras[index];
        }
        if (_voiceConv != conv || _camera != null) return;   // the call ended, or the camera was turned on, while the question was open
        _settings.Camera = camera.Name;
        _data.SaveSettings(_settings);
        var options = new ScreenOptions
        {
            Camera = camera, Fps = 24, MaxWidth = 1280, MaxHeight = 720, Kbps = 1200,
            AdaptQuality = true, BlurBackground = _settings.BlurBackground,
        };
        try { _camera = ScreenSharer.StartCamera(_node, room, $"{_node.DisplayName}'s camera", options); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write("the camera did not start: " + ex.Message);
            await Dialogs.MessageAsync(this, "Could not turn on the camera", ex.Message);
            return;
        }
        _cameraConv = conv;
        conv.CameraOn = true;
        var sharer = _camera;
        sharer.Note += text => _log.Write("camera: " + text);
        sharer.Ended += ex => UI(() =>
        {
            if (_camera != sharer) return;
            StopCamera();
            if (ex == null) return;
            _log.Write($"the camera stopped: {ex.Message}" + (sharer.LastErrors.Length > 0 ? " | the capture said: " + sharer.LastErrors : ""));
            StatusText.Text = "The camera stopped: " + ex.Message;
        });
        // Your own picture is what is being sent, decoded here like the others.
        _cameraFrames = new LocalFrames();
        var frames = _cameraFrames;
        sharer.FrameEncoded += (frame, key) => frames.Push(frame, key);
        AddCameraTile(new CameraTile(MyCameraTile, "You", frames, mine: true), first: true);
        _log.Write($"camera on: {camera.Description}");
    }

    // The camera button's right-click menu: background blur, on or off (remembered by this computer, and changed at once when the camera is on).
    private void CameraMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is ContextMenu menu)
            foreach (var item in menu.Items.OfType<MenuItem>()) item.IsChecked = _camera?.BlurBackground ?? _settings.BlurBackground;
    }

    private async void BlurBackground_Click(object? sender, RoutedEventArgs e)
    {
        bool blur = !(_camera?.BlurBackground ?? _settings.BlurBackground);
        if (blur && PersonMask.WhyNotSupported is { } why) { await Dialogs.MessageAsync(this, "Background blur", why); return; }
        _settings.BlurBackground = blur;
        _data.SaveSettings(_settings);
        if (_camera == null) { StatusText.Text = blur ? "Your background will be blurred when you turn on your camera." : "Background blur is off."; return; }
        try { _camera.BlurBackground = blur; }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException) { await Dialogs.MessageAsync(this, "Background blur", ex.Message); return; }
        _log.Write("camera: background blur " + (blur ? "on" : "off"));
    }

    private void StopCamera()
    {
        var camera = _camera;
        _camera = null;
        _cameraFrames = null;
        if (_cameraConv != null) _cameraConv.CameraOn = false;
        _cameraConv = null;
        RemoveCameraTile(MyCameraTile);
        try { camera?.Dispose(); }
        catch (Exception ex) { _log.Write("stopping the camera: " + ex.Message); }
    }

    // The cameras of the others in the voice channel this device is in: a tile for each, while you are there (and screens may be watched).
    private void RefreshCameras(ConversationVm conv, ChatRoom room)
    {
        if (_node == null || conv != _voiceConv) return;
        string? channel = _voice?.ChannelId;
        var wanted = ScreenGate.Instance.Blocked || channel == null ? [] : room.MediaGroups
            .Where(g => g.Kind == ScreenSharer.CameraKind && !_node.IsMyDevice(g.Root) && (g.Channel ?? RoomChannels.DefaultVoice) == channel)
            .ToList();
        foreach (var id in _cameraTiles.Keys.Where(id => id != MyCameraTile && wanted.All(g => g.Id != id)).ToList()) RemoveCameraTile(id);
        foreach (var g in wanted.Where(g => !_cameraTiles.ContainsKey(g.Id)))
        {
            if (!ScreenViewer.CanDecode(out _)) break;   // without FFmpeg's libraries there is nothing to show them with (they are asked for when a camera or a screen is used)
            try { AddCameraTile(new CameraTile(g.Id, g.Name, _node.WatchMedia(room, g.Id), mine: false), first: false); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { _log.Write($"watching a camera ({g.Name}): {ex.Message}"); }
        }
    }

    private void StopAllCameraTiles()
    {
        foreach (var id in _cameraTiles.Keys.Where(id => id != MyCameraTile).ToList()) RemoveCameraTile(id);
    }

    private void AddCameraTile(CameraTile tile, bool first)
    {
        _cameraTiles[tile.Id] = tile;
        if (first) CameraTiles.Children.Insert(0, tile); else CameraTiles.Children.Add(tile);
        CameraTilesPanel.IsVisible = true;
    }

    private void RemoveCameraTile(string id)
    {
        if (!_cameraTiles.Remove(id, out var tile)) return;
        tile.Stop();
        CameraTiles.Children.Remove(tile);
        CameraTilesPanel.IsVisible = CameraTiles.Children.Count > 0;
    }
}
