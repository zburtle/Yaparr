using Avalonia.Controls;
using System.Diagnostics;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.Chat;
using Yaparr.Screen;

namespace Yaparr.Desktop;

// Sharing a screen with a room and watching one. FFmpeg does the capture and the decoding; it is found on this computer or
// downloaded once (with a question first).
public partial class MainWindow
{
    private ScreenSharer? _sharer;
    private ConversationVm? _sharerConv;
    private SharerStatsView? _sharerStats;

    // A screen being watched. Its picture is either in the main window over the chat (only one at a time) or in a window of its
    // own; moving it does not restart the stream.
    private sealed class ScreenWatch
    {
        public required string Id { get; init; }
        public required ShareVm Share { get; init; }
        public required ConversationVm Conv { get; init; }
        public required ScreenViewControl Control { get; init; }
        public ScreenViewWindow? Window { get; set; }
        /// <summary>It was in the main window when it went full screen, so it goes back there when it comes out.</summary>
        public bool DockAfterFullScreen { get; set; }
        /// <summary>The room's playlist beside the picture, while a film's view is in a window of its own.</summary>
        public PlaylistPanel? SidePlaylist { get; set; }
    }

    private readonly Dictionary<string, ScreenWatch> _screenViews = new();
    private ScreenWatch? _inlineWatch;

    // Which shares each room had at the last look, so a new one can be told from those that were already there.
    private readonly Dictionary<ConversationVm, PresenceTracker> _shareCues = new();

    private void PrimeShareCues(ConversationVm conv, ChatRoom room) =>
        _shareCues[conv] = new PresenceTracker(room.MediaGroups.Where(g => g.Kind == "screen").Select(g => g.Id));

    private void RefreshShares(ConversationVm conv, ChatRoom room)
    {
        RefreshCameras(conv, room);   // the cameras of the call come in the same list of streams
        // A sound when someone else starts sharing in the call you are in. Every share in the room counts as seen, whichever channel it is in, so
        // joining a call or moving to another channel does not announce the shares that were already going.
        if (!_shareCues.TryGetValue(conv, out var cues)) PrimeShareCues(conv, room);
        else
        {
            var all = room.MediaGroups.Where(g => g.Kind == "screen").ToList();
            var (arrived, _) = cues.Update(all.Select(g => g.Id));
            string? myChannel = _voiceConv == conv ? _voice?.ChannelId : null;
            if (_voiceConv == conv && conv.InVoice
                && all.Any(g => arrived.Contains(g.Id) && !(_node != null && _node.IsMyDevice(g.Root)) && (g.Channel ?? RoomChannels.DefaultVoice) == myChannel))
                _sounds.ShareStarted();
        }

        // In voice, the shares are those of the voice channel you are in; otherwise all of them, so you know to join.
        string? inChannel = _voiceConv == conv ? _voice?.ChannelId : null;
        var shares = room.MediaGroups.Where(g => g.Kind == "screen" && (inChannel == null || (g.Channel ?? RoomChannels.DefaultVoice) == inChannel)).ToList();
        var watching = _screenViews.Keys.Where(id => id != CamerasWatchId).ToHashSet();   // the grid of cameras is not a share: it ends with the cameras (MainWindow.Camera.cs)
        conv.Shares.Clear();
        foreach (var g in shares)
            conv.Shares.Add(new ShareVm(g.Id, g.Name, isMine: _node != null && _node.IsMyDevice(g.Root), sharer: g.Root.Value) { Watching = watching.Contains(g.Id) });
        LinkShares(conv);
        conv.SharesChanged();

        // A share that ended stops being watched.
        foreach (var id in watching.Where(id => shares.All(g => g.Id != id)).ToList())
            if (_screenViews.TryGetValue(id, out var watch) && !watch.Control.IsEnded)
            {
                // The sharer really stopped (not this call moving to a channel where that share is not shown): the picture stays up as a black screen that
                // says so, with a sound, until it is closed.
                if (room.MediaGroups.All(g => g.Id != id)) { _sounds.ShareEnded(); watch.Control.ShowEnded(); }
                else EndWatch(watch);
            }
    }

    // A share is watched with the button on the row of the person who shares it, in the list of who is in the call. Those that have no row there (the sharer left the call and the share
    // goes on) stay in a list beside it, so that nothing that is shared cannot be watched.
    internal static void LinkShares(ConversationVm conv)
    {
        var linked = new HashSet<string>();
        foreach (var member in conv.VoiceMembers)
        {
            var share = conv.InVoice ? conv.Shares.FirstOrDefault(s => s.CanWatch && s.Sharer == member.Id) : null;
            member.Share = share;
            if (share != null) linked.Add(share.Id);
        }
        conv.UnlinkedShares.Clear();
        foreach (var share in conv.Shares.Where(s => s.CanWatch && !linked.Contains(s.Id))) conv.UnlinkedShares.Add(share);
    }

    // FFmpeg's libraries, which capture, encode and decode a screen inside this program: found here, or downloaded after asking (Yaparr's FFmpeg package has
    // them). False if they are not there.
    private async Task<bool> GetFfmpegLibrariesAsync()
    {
        if (ScreenViewer.CanDecode(out var why)) return true;
        var package = FfmpegPackage.ForThisSystem;
        if (package == null)
        {
            _log.Write("cannot decode a screen: " + why);
            await Dialogs.MessageAsync(this, "FFmpeg is needed", why);
            return false;
        }
        bool yes = await Dialogs.ConfirmAsync(this, "FFmpeg is needed",
            $"Sharing and watching a screen need FFmpeg's libraries, free video software. Yaparr can download them once ({package.SizeBytes / 1_048_576} MB) from {package.Url.Host} and keep them in its own folder.\n\nDownload them now?",
            "Download", "Not now");
        if (!yes) return false;
        var (path, error) = await DownloadDialog.RunAsync(this, package);
        if (path == null)
        {
            if (error != null) { _log.Write("FFmpeg download failed: " + error); await Dialogs.MessageAsync(this, "Could not get FFmpeg", error); }
            return false;
        }
        FfmpegLibraries.LookAgain();
        if (ScreenViewer.CanDecode(out why)) { ReportDecodableFormats(); return true; }
        _log.Write("cannot decode a screen after the download: " + why);
        await Dialogs.MessageAsync(this, "Could not use FFmpeg", why);
        return false;
    }

    private async void ShareScreen_Click(object? sender, RoutedEventArgs e)
    {
        _jellyfin = _data.LoadJellyfin();   // the sign-in is read here, not only when the settings are opened
        if (_node == null || _selected is not { IsRoom: true } conv || _sharer != null || _film != null) return;
        if (ScreenGate.Instance.Blocked) { StatusText.Text = ScreenGate.Why; return; }
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;
        // From this device when it is in the call, or when another of your devices is; with none of them in voice there is nothing to share into.
        if (!room.CanShareScreen) { StatusText.Text = "Join the voice channel on one of your devices first."; return; }

        if (!await GetFfmpegLibrariesAsync()) return;

        var dialog = new ShareDialog(_node.MeasuredUploadBytesPerSecond);
        dialog.PreferAv1(_settings.ScreenShareAv1);
        dialog.PreferH265(_settings.ScreenShareH265);
        dialog.PreferAdaptQuality(_settings.ScreenShareAdaptQuality);
        // With a Jellyfin server signed in, a film or an episode from it can be shared too (it needs the libraries that can read a film's sound).
        if (_jellyfin.SignedIn && AacDecoder.IsAvailable && Uri.TryCreate(_jellyfin.Url, UriKind.Absolute, out var jellyfin))
            dialog.OfferFilm(new JellyfinOffer(() => new JellyfinClient(jellyfin, JellyfinDeviceId(), _jellyfin.Token, _jellyfin.UserId), _jellyfin.ServerName, _node.MeasuredUploadBytesPerSecond ?? 0));
        if (!await dialog.ShowCardAsync<bool>(this)) return;
        if (dialog.Film is { } film) { await StartFilmAsync(conv, room, film); return; }
        if (dialog.Result == null) return;
        var options = dialog.Result;
        if (_settings.ScreenShareAv1 != dialog.Av1Picked || _settings.ScreenShareH265 != dialog.H265Picked || _settings.ScreenShareAdaptQuality != dialog.AdaptPicked)
        {
            _settings.ScreenShareAv1 = dialog.Av1Picked;
            _settings.ScreenShareH265 = dialog.H265Picked;
            _settings.ScreenShareAdaptQuality = dialog.AdaptPicked;
            _data.SaveSettings(_settings);
        }

        // Under Wayland the desktop's own picker decides what is shared (and under X11 when a window chosen in it was asked for).
        if (ScreenCapture.UsesPortal || dialog.PortalWindow)
        {
            var portal = await AskDesktopWhatToShareAsync(dialog.PortalWindow);
            if (portal == null) return;
            options = options.Retarget(portal);
        }

        try
        {
            var what = options.Portal?.IsWindow ?? options.WindowHandle != null ? "window" : "screen";
            var sharer = ScreenSharer.Start(_node, room, $"{_settings.DisplayName}'s {what}", options);
            sharer.PauseWhenUnwatched = true;   // one picture a second while nobody watches and no preview is open
            sharer.LongKeysWhenStill = true;
            sharer.AimForQuality = true;
            sharer.RestWhenStill = true;
            _log.Write($"sharing your {what}: {options.Fps} fps, {options.Kbps} kbit/s, up to {options.MaxWidth}x{options.MaxHeight}, a key frame every {options.KeyFrameSeconds:0.##} s, "
                       + $"asked for: {options.Codec}{(options.Encoder is { } asked ? " on " + asked : "")}{(options.CaptureOnCard ? ", pictures kept on the card where the encoder can read them there" : ", pictures copied to memory")}, "
                       + $"{(options.ShareSound ? "with sound" : "no sound")}, {(options.ShowCursor ? "with" : "without")} the pointer, FFmpeg's libraries {FfmpegLibraries.Describe()}");
            _log.Write($"key frames are sent at {Yaparr.Chat.ChatNode.FramePaceMultiple:0.##} times the bitrate{(Yaparr.Screen.ProcessPower.KeepResponsive() is { } power ? "; " + power : "")}");
            if (options.Portal == null)
                _log.Write(options.WindowHandle != null ? "what is shared: a window" : options.Display is { Width: > 0 } shown ? $"what is shared: a monitor of {shown.Width}x{shown.Height} at {shown.X},{shown.Y}{(shown.Primary ? ", the primary one" : "")}" : "what is shared: a monitor");
            if (options.Encoder is null or Yaparr.Screen.HardwareEncoder.Nvenc)
                _ = Task.Run(async () => { if (await NvidiaSmi.InfoAsync() is { } card) _log.Write("graphics card: " + card); });
            if (options.CaptureOnCard && !options.InProcessAsked && !InProcessGuard.Allowed)
                _log.Write($"the pictures are not kept on the graphics card: the program ended in the middle of a share {InProcessGuard.UncleanEndings} times in a row (see {InProcessGuard.MarkFile}); they are copied to memory until a share ends well, or YAPARR_INPROCESS=capture asks for the card.");
            // Which encoder is really in use (not only which was asked for), or the next one after a failure.
            sharer.EncoderStarted += () =>
            {
                if (sharer.CompatibilityNote is { } leftOut) _log.Write("screen sharing: " + leftOut);
                _log.Write($"screen sharing encoder: {ScreenCodecs.Describe(sharer.Codec, sharer.Encoder)}{(sharer.FallbackReason is { } reason ? $" (not used: {reason})" : "")}");
                _log.Write("screen sharing encoder set up as: " + sharer.EncoderDetails);
            };
            sharer.QualityDecided += text => _log.Write(text);
            sharer.Note += text => _log.Write("screen sharing: " + text);
            if (sharer.Low is { } lowStream)
                lowStream.StartedChanged += started => _log.Write(started
                    ? "screen sharing: a viewer's connection could not keep up, so a lower-quality stream was started for it"
                    : "screen sharing: the lower-quality stream was stopped (nobody needed it for a minute)");
            sharer.KeyFrameAnswered += (ms, bytes) => _log.Write($"screen sharing: made a key frame {ms} ms after one was asked for ({bytes / 1024} KB)");
            sharer.Ended += ex => UI(() =>
            {
                if (_sharer != sharer) return;
                _log.Write("screen sharing ended: " + SharingSummary(sharer));
                StopSharingCore(writeSummary: false);
                if (ex != null)
                {
                    _log.Write($"screen sharing stopped: {ex.Message} ({ex.GetType().Name})" + (sharer.LastErrors.Length > 0 ? " | the capture said: " + sharer.LastErrors : ""));
                    NoteSharing(LogTrigger.ShareFailed, $"the share stopped: {ex.Message}{(sharer.LastErrors.Length > 0 ? " | the capture said: " + sharer.LastErrors : "")}");
                    StatusText.Text = "Screen sharing stopped: " + ex.Message;
                }
            });
            sharer.SoundFailed += ex => UI(() =>
            {
                if (_sharer != sharer) return;
                _log.Write("the shared sound stopped: " + ex);
                conv.Add(MessageVm.System("The sound stopped: " + ex.Message + " The picture is still shared."));
            });
            _sharer = sharer;
            LookUpSharingSystem();
            // While a share runs, the garbage collector avoids full collections that stop every thread (it does its full collections in the background
            // unless memory runs short): 1.77.0's log had minutes with a second of pauses, which shows as frames sent late.
            if (_latencyBeforeShare == null) { _latencyBeforeShare = System.Runtime.GCSettings.LatencyMode; System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; }
            _shareStartedTicks = Stopwatch.GetTimestamp();
            using (var me = Process.GetCurrentProcess()) _shareAppCpu = me.TotalProcessorTime;
            _sharerConv = conv;
            GuardSharingWithoutVoice(sharer, conv, room);
            _sharerStats = new SharerStatsView(sharer, options.Fps, room);
            _sharerStats.IsMine = d => _node != null && _node.IsMyDevice(d);
            _sharerStats.ViewersChanged += (came, went) => { if (came > 0) _sounds.ViewerJoined(); else if (went > 0) _sounds.ViewerLeft(); };
            _sharerStats.StopRequested += () => StopSharingCore();
            _sharerStats.ChangeRequested += () => _ = ChangeSharedAsync(sharer, conv);
            SharerPanel.Child = _sharerStats;
            SharePreview.Attach(sharer, wholeMonitor: what == "screen");
            UpdateSharerPanel();
            conv.IsSharing = true;
            conv.Add(MessageVm.System(conv.InVoice
                ? $"You are sharing your {what}. Everyone in the room can watch it."
                : $"You are sharing your {what} in the call on your other device. Everyone in the room can watch it. It stops when none of your devices is in the call."));
            if (options.ShareSound)
                conv.Add(MessageVm.System(sharer.SharingSound
                    ? (options.WindowHandle != null && options.Portal == null ? "The sound of that window is shared too." : "The sound of your computer is shared too, except Yaparr's own, so the voice chat does not go round.")
                    : "The sound could not be shared, so only the picture is: " + sharer.SoundProblem));
        }
        catch (Exception ex)
        {
            options.Portal?.Dispose();
            _log.Write("could not start screen sharing: " + ex.Message);
            LookUpSharingSystem();
            NoteSharing(LogTrigger.ShareFailed, "could not start sharing: " + ex.Message);
            StatusText.Text = "Could not share the screen: " + ex.Message;
        }
    }

    // Asks the desktop's ScreenCast portal (Wayland), which shows its own picker. Null if the user cancels or it cannot be done;
    // the reason goes to the status line.
    private async Task<PortalScreenCast?> AskDesktopWhatToShareAsync(bool window)
    {
        try
        {
            // Better to say so before the desktop asks the user to choose than after.
            if (await Task.Run(PortalPipeline.Missing) is { } missing)
            {
                _log.Write("screen sharing on Wayland is not possible: " + missing);
                NoteSharing(LogTrigger.ShareFailed, "sharing on Wayland is not possible: " + missing);
                StatusText.Text = "Could not share the screen: " + missing;
                return null;
            }
            StatusText.Text = "Choose what to share in the window the desktop shows...";
            var portal = await PortalScreenCast.StartAsync(window, showCursor: true);
            StatusText.Text = "";
            return portal;
        }
        catch (OperationCanceledException) { StatusText.Text = ""; return null; }
        catch (Exception ex)
        {
            _log.Write("the desktop would not share the screen: " + ex.Message);
            NoteSharing(LogTrigger.ShareFailed, "the desktop would not share the screen: " + ex.Message);
            StatusText.Text = "Could not share the screen: " + ex.Message;
            return null;
        }
    }

    private void StopSharing_Click(object? sender, RoutedEventArgs e) => StopSharingCore();

    // A share belongs to a call. This device may share while another of your devices is the one in the call, so the share ends when no device of
    // yours is in that channel any more. The announcements of the call come every few seconds and can be late, so it takes a short silence.
    private void GuardSharingWithoutVoice(ScreenSharer sharer, ConversationVm conv, ChatRoom room)
    {
        var channel = sharer.Source.Info.Channel ?? RoomChannels.DefaultVoice;
        int missed = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            if (_sharer != sharer) { timer.Stop(); return; }
            missed = room.ScreenShareChannel == channel ? 0 : missed + 1;
            if (missed < 3) return;
            timer.Stop();
            _log.Write("screen sharing ended: none of your devices is in the voice channel any more");
            StopSharingCore();
            conv.Add(MessageVm.System("Screen sharing stopped: none of your devices is in the call any more."));
        };
        timer.Start();
    }

    // What the last share looked like when it ended, for "Copy sharing diagnostics".
    private string? _lastSharingReport;

    // How the last few watches went, kept after the picture is closed (the sharing diagnostics are often copied afterwards).
    private readonly List<string> _lastWatchReports = new();

    // Tells the people connected what this computer can play, so that nobody sharing sends it a format it cannot show. Off the UI thread: the first
    // look loads FFmpeg's libraries.
    private void ReportDecodableFormats()
    {
        if (_node is not { } node) return;
        _ = Task.Run(() => node.ScreenDecodes = ScreenViewer.DecodableFormats());
    }

    /// <summary>What a share did, in one line for the log: the encoder, the frames and key frames, the encoder's timings and the capture's processor time.</summary>
    // When the share began and what this program had used by then, so that the totals can say what the share cost this program (a share too short for
    // the per-minute line, or one the line missed, still says it).
    private long _shareStartedTicks;
    private TimeSpan _shareAppCpu;

    private System.Runtime.GCLatencyMode? _latencyBeforeShare;

    private string SharingSummary(ScreenSharer sharer)
    {
        double seconds = _shareStartedTicks == 0 ? 0 : Stopwatch.GetElapsedTime(_shareStartedTicks).TotalSeconds;
        TimeSpan used;
        using (var me = Process.GetCurrentProcess()) used = me.TotalProcessorTime - _shareAppCpu;
        string program = seconds >= 1 ? $", this program used {used.TotalSeconds:0.0} s of processor time over {seconds:0} s ({used.TotalSeconds / seconds * 100:0}% of a core)" : "";
        var figures = sharer.Figures();
        return $"{ScreenCodecs.Describe(sharer.Codec, sharer.Encoder)}{(sharer.FallbackReason is { } why ? $" (not used: {why})" : "")}, "
               + $"{sharer.Frames} frames sent; {figures.DescribeKeys()}{(figures.Encodes > 0 ? "; " + figures.DescribeEncoding(sharer.FrameBudgetMs) : "")}; "
               + (sharer.Options.Portal != null ? $"capture by GStreamer, restarted {figures.Restarts} times" : sharer.CaptureOnCard ? "pictures kept on the card" : "pictures copied to memory") + program + ", "
               + $"the preview's decoder {SharePreview.DecoderCpu.TotalSeconds:0.0} s{(SharePreview.DecoderKind is { } kind ? " (" + kind + ")" : "")}";
    }

    // The totals go to the log when a share stops (the ended handler writes its own, with the reason, and asks not to).
    private void StopSharingCore(bool writeSummary = true)
    {
        var sharer = _sharer;
        if (sharer != null) _lastSharingReport = sharer.Describe();
        if (sharer != null && writeSummary) _log.Write("screen sharing stopped: " + SharingSummary(sharer));
        var conv = _sharerConv;
        if (sharer != null)
        {
            NoteSharing(LogTrigger.ShareEnded, "your share: " + SharingSummary(sharer));
            OfferToSayWhatWasWrong();
        }
        _sharer = null;
        if (_latencyBeforeShare is { } latency) { System.Runtime.GCSettings.LatencyMode = latency; _latencyBeforeShare = null; }
        _sharerConv = null;
        _sharerStats = null;
        SharerPanel.Child = null;
        SharerPanel.IsVisible = false;
        SharePreview.Detach();
        if (conv != null)
        {
            conv.IsSharing = false;
        }
        try { sharer?.Dispose(); }
        catch (Exception ex) { _log.Write("stopping the screen share: " + ex.Message); }
    }

    private async void WatchScreen_Click(object? sender, RoutedEventArgs e)
    {
        // The button is on a person's row (its data is that person) or beside the list of the shares that have no row (its data is the share).
        var share = (sender as Button)?.DataContext switch { VoiceMemberVm member => member.Share, ShareVm shared => shared, _ => null };
        if (_node == null || _selected is not { IsRoom: true, InVoice: true } conv || share == null) return;
        if (ScreenGate.Instance.Blocked) { StatusText.Text = ScreenGate.Why; return; }
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;

        if (_screenViews.TryGetValue(share.Id, out var open)) { EndWatch(open); return; }

        if (!await GetFfmpegLibrariesAsync()) return;

        try
        {
            _log.Write($"watching the screen {share.Name}");
            LookUpSharingSystem();
            var view = _node.WatchMedia(room, share.Id);
            // The share's lower stream, while it has one (issue #254): the sharer starts it when a viewer is in trouble; a stream named after the share.
            MediaGroupInfo? LowGroup() => room.MediaGroups.FirstOrDefault(g => g.Kind == LowStream.Kind && g.Name == LowStream.NameFor(share.Id));
            var control = new ScreenViewControl(share.Name, view,
                openLow: () => LowGroup() is { } low && _node != null ? _node.WatchMedia(room, low.Id) : null,
                openMain: () => _node!.WatchMedia(room, share.Id),
                lowAvailable: () => LowGroup() != null);
            control.StreamChanged += (stream, why) => _log.Write(stream == WatchedStream.Low
                ? $"the screen {share.Name} moved to its lower stream: {why}"
                : $"the screen {share.Name} moved back to its full stream: {why}");
            control.DecoderFailed += message =>
            {
                _log.Write($"the picture of the screen {share.Name} stopped: {message}");
                NoteSharing(LogTrigger.WatchFailed, "the picture of a watched screen stopped: " + message);
            };
            // The sound, if the sharer shares it, is a stream of its own that names this share.
            if (room.MediaGroups.FirstOrDefault(g => g.Kind == ScreenSharer.SoundKind && g.Name == ScreenSharer.SoundNameFor(share.Id)) is { } sound)
            {
                try { control.AttachSound(_node.WatchMedia(room, sound.Id), _settings.VoiceOutput); }
                catch (Exception ex) { _log.Write("could not watch the sound of the screen: " + ex.Message); }
            }
            // A film played from Jellyfin has a status stream that names the share too: what it is, how far it is, whether it is paused.
            if (room.MediaGroups.FirstOrDefault(g => g.Kind == FilmStatus.Kind && g.Name == FilmStatus.NameFor(share.Id)) is { } filmStatus)
            {
                try
                {
                    control.AttachFilmStatus(_node.WatchMedia(room, filmStatus.Id));
                    // The room's playlist goes with the film, for everyone who watches it.
                    if (share.Sharer.Length > 0) EnablePlaylistUi(control, room, isHost: false, new Yaparr.Identity.PeerId(share.Sharer));
                }
                catch (Exception ex) { _log.Write("could not watch the status of the film: " + ex.Message); }
            }
            control.ConnectionLost += () => { _log.Write($"lost the connection to the screen {share.Name}"); _sounds.ConnectionLost(); };
            control.ConnectionRestored += () => { _log.Write($"connection to the screen {share.Name} restored"); _sounds.ConnectionBack(); };
            control.StreamInterrupted += seconds => _log.Write($"the picture of the screen {share.Name} has stopped for {seconds:0.0} s, the viewer says it is reconnecting");
            control.OnlyOneStrugglingChanged += lone => _log.Write(lone
                ? $"the picture of the screen {share.Name} has been struggling for this viewer alone for 15 s while the room is fine and the sharer's own link has no trouble: told so"
                : $"the picture of the screen {share.Name} is no longer struggling for this viewer alone");
            control.StreamResumed += seconds => _log.Write($"the picture of the screen {share.Name} is back after {seconds:0.0} s");
            ShowWatch(share, conv, control);
        }
        catch (Exception ex)
        {
            _log.Write("could not watch the screen: " + ex.Message);
            NoteSharing(LogTrigger.WatchFailed, "could not watch a screen: " + ex.Message);
            StatusText.Text = "Could not watch the screen: " + ex.Message;
        }
    }

    // Puts a view of a screen where it opens: in a window of its own, or in the app over the chat, as it was last put.
    // <paramref name="inWindow"/> and <paramref name="remember"/> are for a view that has its own choice of place (the grid of cameras); a screen follows WatchScreensInWindow.
    private void ShowWatch(ShareVm share, ConversationVm conv, ScreenViewControl control, bool? inWindow = null, Action<bool>? remember = null)
    {
        var watch = new ScreenWatch { Id = share.Id, Share = share, Conv = conv, Control = control };
        _screenViews[share.Id] = watch;
        share.Watching = true;
        control.Stopped += () => UI(() => WatchEnded(watch));
        control.StopRequested += () => EndWatch(watch);
        control.FullScreenToggleRequested += () => ToggleFullScreen(watch);
        control.DockToggleRequested += () =>
        {
            if (watch.Window == null) PopOut(watch); else DockIn(watch);
            // The next one opens where this one was left.
            if (remember != null) remember(watch.Window != null); else _settings.WatchScreensInWindow = watch.Window != null;
            try { _data.SaveSettings(_settings); }
            catch (Exception ex) { _log.Write("could not save the screen view choice: " + ex.Message); }
        };
        if (inWindow ?? _settings.WatchScreensInWindow) PopOut(watch); else DockIn(watch);
    }

    // The film you play into the room is seen and heard by you too, from the frames and the sound as they are sent. It opens by itself when the film starts and cannot be set aside:
    // closing it ends the film.
    private void WatchOwnFilm(ShareVm share, ConversationVm conv)
    {
        if (_film is not { } film || _screenViews.ContainsKey(share.Id)) return;
        try
        {
            var frames = new LocalFrames();
            Action<byte[], bool> feed = (frame, key) => frames.Push(frame, key);
            film.FrameSent += feed;
            var control = new ScreenViewControl(share.Name, frames);
            control.PauseToggleRequested += ToggleFilmPause;
            control.Stopped += () =>
            {
                film.FrameSent -= feed;
                film.LocalSound = null;
                UI(() =>
                {
                    if (_film != film) return;   // the film ended first, and closed the view
                    var title = _filmTitle;
                    StopFilm();
                    conv.Add(MessageVm.System($"You stopped “{title}”."));
                });
            };
            var sound = new Yaparr.Voice.LocalSound();
            film.LocalSound = sound;
            control.AttachLocalSound(sound, _settings.VoiceOutput);
            _log.Write($"watching the film {share.Name} you play");
            ShowWatch(share, conv, control);
        }
        catch (Exception ex)
        {
            _log.Write("could not show the film: " + ex.Message);
            StatusText.Text = "Could not show the film: " + ex.Message;
        }
    }

    // Ends the watching, wherever the picture is.
    private void EndWatch(ScreenWatch watch)
    {
        if (watch.Window is { } window) window.Close();   // its Closed handler stops the control
        else watch.Control.StopWatching();
    }

    private void StopAllWatches()
    {
        foreach (var watch in _screenViews.Values.ToList()) EndWatch(watch);
    }

    private void WatchEnded(ScreenWatch watch)
    {
        if (watch.Control.LastReport is { } report)
        {
            _lastWatchReports.Add("(ended) " + report);
            while (_lastWatchReports.Count > 3) _lastWatchReports.RemoveAt(0);
            NoteSharing(LogTrigger.WatchEnded, "watched a screen: " + report);
            OfferToSayWhatWasWrong();
        }
        _screenViews.Remove(watch.Id);
        watch.Share.Watching = false;
        foreach (var s in watch.Conv.Shares.Where(s => s.Id == watch.Id)) s.Watching = false;
        if (_inlineWatch == watch)
        {
            _inlineWatch = null;
            ScreenHost.Child = null;
        }
        watch.Window = null;   // a window it was in is closed already, or is closing
        watch.SidePlaylist?.Release();
        watch.SidePlaylist = null;
        UpdateInlineScreen();
    }

    private void PopOut(ScreenWatch watch)
    {
        if (watch.Window != null) return;
        if (_inlineWatch == watch)
        {
            _inlineWatch = null;
            ScreenHost.Child = null;
        }
        var window = new ScreenViewWindow(watch.Control);
        watch.Window = window;
        // Out of full screen, however that happened: a picture that was in the main window before goes back there.
        window.FullScreenChanged += full =>
        {
            if (full || !watch.DockAfterFullScreen) return;
            watch.DockAfterFullScreen = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (watch.Window == window) DockIn(watch); });
        };
        watch.Control.Docked = false;
        // The window has no owner, on every system. A window with an owner is kept above it (Windows, and Linux desktops, where it is "transient for" its owner), so in full
        // screen Alt+Tab to the main window changed nothing: the stream stayed on top of it, and both seemed to show the stream. Standing alone it goes behind the main
        // window like any other. It opens near the main window. (Closing the main window still closes it: see Shutdown.)
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new Avalonia.PixelPoint(Position.X + 48, Position.Y + 48);
        window.Show();
        UpdateInlineScreen();
        RefreshPlaylistPlacement();
    }

    // Full screen is a window of its own made to fill the screen: a picture in the main window moves to one first, and comes back when it leaves full screen.
    private void ToggleFullScreen(ScreenWatch watch)
    {
        if (watch.Window is { WindowState: WindowState.FullScreen } full)
        {
            full.WindowState = WindowState.Normal;   // FullScreenChanged takes it back into the main window if it came from there
            return;
        }
        if (watch.Window == null)
        {
            watch.DockAfterFullScreen = true;
            PopOut(watch);
        }
        if (watch.Window is { } window)
        {
            window.WindowState = WindowState.FullScreen;
            window.Activate();
        }
    }

    private void DockIn(ScreenWatch watch)
    {
        // The place over the chat holds one picture; a screen that was there moves out to a window of its own.
        if (_inlineWatch is { } other && other != watch)
        {
            if (other.Control.IsEnded) EndWatch(other);   // nothing left to show: it closes instead of opening a window for a notice
            else PopOut(other);
        }
        if (watch.Window is { } window)
        {
            watch.Window = null;
            window.ReleaseView();
            window.Close();
        }
        _inlineWatch = watch;
        watch.Control.Docked = true;
        ScreenHost.Child = watch.Control;
        UpdateInlineScreen();
        RefreshPlaylistPlacement();
    }

    // The picture over the chat shows while you are looking at the room it belongs to; it keeps playing when you look elsewhere.
    private void UpdateInlineScreen() => ScreenOverlay.IsVisible = _inlineWatch is { } watch && _selected == watch.Conv;

    // Moves a running share to another monitor or window; watchers stay connected.
    private async Task ChangeSharedAsync(ScreenSharer sharer, ConversationVm conv)
    {
        var dialog = new ShareDialog(sharer.Options);
        if (!await dialog.ShowCardAsync<bool>(this) || dialog.Result == null || _sharer != sharer) return;
        var next = dialog.Result;
        if (ScreenCapture.UsesPortal || dialog.PortalWindow)
        {
            var portal = await AskDesktopWhatToShareAsync(dialog.PortalWindow);
            if (portal == null || _sharer != sharer) { portal?.Dispose(); return; }
            next = next.Retarget(portal);
        }
        try
        {
            sharer.Change(next);
            var what = next.Portal?.IsWindow ?? next.WindowHandle != null ? "a window" : "a monitor";
            _log.Write($"screen sharing changed to {what}");
            SharePreview.SetKind(wholeMonitor: !(next.Portal?.IsWindow ?? next.WindowHandle != null));
            conv.Add(MessageVm.System($"You are now sharing {what}."));
        }
        catch (Exception ex)
        {
            _log.Write("could not change what is shared: " + ex.Message);
            StatusText.Text = "Could not change what is shared: " + ex.Message;
        }
    }

    // The readout of your own share shows in the room you share to.
    private void UpdateSharerPanel()
    {
        SharePreview.IsVisible = _sharerStats != null && _selected == _sharerConv;
        SharerPanel.IsVisible = SharePreview.IsVisible || (_filmPanel != null && _selected == _filmConv);
    }

    private void CloseScreens()
    {
        StopSharingCore();
        StopFilm();
        StopAllWatches();
    }
}
