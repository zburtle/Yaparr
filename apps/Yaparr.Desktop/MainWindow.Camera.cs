using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Screen;

namespace Yaparr.Desktop;

// Video calls: your camera, sent to the voice channel you are in, and the cameras of the others there, as a grid (CameraGrid) that is watched like a shared screen: inside
// the main window over the chat, where a screen is shown, or popped out to a window of its own, with full screen and a button to hide it. The camera goes through the same
// capture, encoders and stream tree as a shared screen (ScreenSharer.StartCamera), as a stream of its own kind, so a screen and a camera can be sent at once.
public partial class MainWindow
{
    private ScreenSharer? _camera;
    private ConversationVm? _cameraConv;
    private LocalFrames? _cameraFrames;
    private readonly Dictionary<string, CameraTile> _cameraTiles = new();
    private const string MyCameraTile = "mine", CamerasWatchId = "cameras";
    private ScreenWatch? _cameraWatch;
    private CameraGrid? _cameraGrid;          // the grid while it is shown (in the main window or a window of its own); null while hidden or when there are no cameras
    private bool _camerasHidden;              // the person closed the grid (its Hide button, or its window): it stays closed until they ask for it again, or the call ends
    private bool _closingCameras;             // the grid is being closed by the app (the last camera went), not by the person
    private int _otherCameras;                // how many cameras of others are in the call

    private async void Camera_Click(object? sender, RoutedEventArgs e)
    {
        if (_camera != null) { StopCamera(); return; }
        if (_node == null || _voiceConv is not { } conv || _voice == null) return;
        if (ScreenGate.Instance.Blocked) { StatusText.Text = ScreenGate.Why; return; }
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;
        if (!await GetFfmpegLibrariesAsync()) return;
        if (Cameras.WhyNotSupported is { } why)
        {
            // Libraries from an older download are used as they are, and have no camera device: the build with it is offered, and takes effect when the app starts again (libraries that
            // are loaded stay loaded).
            if (FfmpegPackage.ForThisSystem is { } package && FfmpegInstaller.Installed(package) == null && why.Contains("camera device"))
            {
                bool yes = await Dialogs.ConfirmAsync(this, "A newer FFmpeg is needed",
                    $"The FFmpeg libraries Yaparr has are too old for cameras. Yaparr can download the newer build once ({package.SizeBytes / 1_048_576} MB) from {package.Url.Host} and keep it in its own folder. The camera works after Yaparr is started again.\n\nDownload it now?",
                    "Download", "Not now");
                if (!yes) return;
                var (path, error) = await DownloadDialog.RunAsync(this, package);
                if (path == null)
                {
                    if (error != null) { _log.Write("FFmpeg download failed: " + error); await Dialogs.MessageAsync(this, "Could not get FFmpeg", error); }
                    return;
                }
                await Dialogs.MessageAsync(this, "FFmpeg updated", "Close Yaparr and start it again, then turn the camera on.");
                return;
            }
            await Dialogs.MessageAsync(this, "No camera", why);
            return;
        }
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
        _camerasHidden = false;   // turning your camera on shows the cameras, you in them
        AddOwnCameraTile();
        UpdateBlurButton();
        _log.Write($"camera on: {camera.Description}");
    }

    // The camera button's right-click menu: background blur, on or off (remembered by this computer, and changed at once when the camera is on).
    private void CameraMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is ContextMenu menu)
            foreach (var item in menu.Items.OfType<MenuItem>()) item.IsChecked = _camera?.BlurBackground ?? _settings.BlurBackground;
    }

    private async void BlurBackground_Click(object? sender, RoutedEventArgs e) => await SetBlurAsync(!(_camera?.BlurBackground ?? _settings.BlurBackground));

    // The grid's Blur background switch is there while your camera is on, and shows whether it is blurred.
    private void UpdateBlurButton() => _cameraWatch?.Control.ShowBlurButton(_camera != null, _camera?.BlurBackground ?? _settings.BlurBackground);

    private async Task SetBlurAsync(bool blur)
    {
        if (blur && PersonMask.WhyNotSupported is { } why) { await Dialogs.MessageAsync(this, "Background blur", why); return; }
        _settings.BlurBackground = blur;
        _data.SaveSettings(_settings);
        if (_camera == null) { StatusText.Text = blur ? "Your background will be blurred when you turn on your camera." : "Background blur is off."; return; }
        try { _camera.BlurBackground = blur; }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException) { await Dialogs.MessageAsync(this, "Background blur", ex.Message); UpdateBlurButton(); return; }
        _log.Write("camera: background blur " + (blur ? "on" : "off"));
        UpdateBlurButton();
    }

    private void StopCamera()
    {
        var camera = _camera;
        _camera = null;
        _cameraFrames = null;
        UpdateBlurButton();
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
        _otherCameras = wanted.Count;
        if (_camerasHidden) { UpdateShowCameras(); return; }
        foreach (var id in _cameraTiles.Keys.Where(id => id != MyCameraTile && wanted.All(g => g.Id != id)).ToList()) RemoveCameraTile(id);
        foreach (var g in wanted.Where(g => !_cameraTiles.ContainsKey(g.Id)))
        {
            if (!ScreenViewer.CanDecode(out _)) break;   // without FFmpeg's libraries there is nothing to show them with (they are asked for when a camera or a screen is used)
            try { AddCameraTile(new CameraTile(g.Id, g.Name, _node.WatchMedia(room, g.Id), mine: false), first: false); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { _log.Write($"watching a camera ({g.Name}): {ex.Message}"); }
        }
        UpdateShowCameras();
    }

    // The button that brings the grid back shows while it is hidden and there is a camera in the call (yours or another's).
    private void UpdateShowCameras()
    {
        if (_voiceConv is { } conv) conv.CanShowCameras = _camerasHidden && (_camera != null || _otherCameras > 0);
    }

    private void ShowCameras_Click(object? sender, RoutedEventArgs e)
    {
        if (!_camerasHidden || _voiceConv is not { } conv || _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key is not { } room) return;
        _camerasHidden = false;
        AddOwnCameraTile();
        RefreshCameras(conv, room);
        UpdateShowCameras();
    }

    private void AddOwnCameraTile()
    {
        if (_camera == null || _cameraFrames == null || _cameraTiles.ContainsKey(MyCameraTile)) return;
        AddCameraTile(new CameraTile(MyCameraTile, "You", _cameraFrames, mine: true), first: true);
        _camera.RequestKeyFrame();   // the view starts decoding at a key frame
    }

    // Closes the grid because the call ended, the last camera went, or video was switched off by the network: not the person's choice, so it opens again when there is a camera.
    private void StopAllCameraTiles()
    {
        _camerasHidden = false;
        CloseCameraGrid();
        UpdateShowCameras();
    }

    private void CloseCameraGrid()
    {
        if (_cameraWatch is not { } watch) return;
        _closingCameras = true;
        try { EndWatch(watch); }
        finally { _closingCameras = false; }
    }

    // Makes the grid if it is not there: a view like a screen's, in the main window or in a window, as it was last left. It does not take the place over the chat from a screen being
    // watched there (a screen matters more); it opens in a window then, and the person can move it in.
    private bool EnsureCameraGrid()
    {
        if (_cameraGrid != null) return true;
        if (_camerasHidden || ScreenGate.Instance.Blocked || _voiceConv is not { } conv) return false;
        var grid = new CameraGrid();
        var control = new ScreenViewControl("Cameras", grid, grid.DisposeTiles);
        grid.TilesChanged += () => control.CaptionBlock.Text = grid.Count == 1 ? "1 camera" : $"{grid.Count} cameras";
        control.Stopped += () =>
        {
            bool byApp = _closingCameras;   // read now: the rest runs on the UI thread a moment later
            UI(() =>
            {
                if (_cameraGrid != grid) return;
                _cameraGrid = null;
                _cameraWatch = null;
                _cameraTiles.Clear();   // the tiles were stopped with the grid
                if (!byApp) _camerasHidden = true;
                UpdateShowCameras();
            });
        };
        _cameraGrid = grid;
        control.BlurToggled += on => _ = SetBlurAsync(on);
        ShowWatch(new ShareVm(CamerasWatchId, "Cameras", isMine: false), conv, control,
            inWindow: _settings.WatchCamerasInWindow || _inlineWatch != null, remember: inWindow => _settings.WatchCamerasInWindow = inWindow);
        _cameraWatch = _screenViews.GetValueOrDefault(CamerasWatchId);
        UpdateBlurButton();
        return true;
    }

    private void AddCameraTile(CameraTile tile, bool first)
    {
        if (!EnsureCameraGrid()) { tile.Stop(); return; }
        _cameraTiles[tile.Id] = tile;
        _cameraGrid!.Add(tile, first);
    }

    private void RemoveCameraTile(string id)
    {
        if (!_cameraTiles.Remove(id, out var tile)) return;
        if (_cameraGrid is not { } grid) { tile.Stop(); return; }
        grid.Remove(tile);
        if (grid.Count == 0) CloseCameraGrid();   // nothing left to show: the grid goes, and comes back with the next camera
    }
}
