using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.Chat;
using Yaparr.Voice;
using Yaparr.Voice.Rnnoise;
using Yaparr.Voice.WebRtc;

namespace Yaparr.Desktop;

// Voice channels: join from a room's header, with the people already in the channel listed under the buttons.
public partial class MainWindow
{
    private VoiceSession? _voice;
    private VoiceAudio? _voiceAudio;
    private ConversationVm? _voiceConv;
    private WebRtcVoiceProcessor? _processor;
    private RnnoiseVoiceProcessor? _rnnoiseOnly;   // when WebRTC's library cannot load but RNNoise's can
    private bool _processingWarned;

    // With announce set, people arriving in or leaving the channel you are in are heard.
    private void RefreshVoice(ConversationVm conv, ChatRoom room, bool announce = true)
    {
        var existing = conv.VoiceMembers.ToDictionary(m => m.Id);
        conv.VoiceMembers.Clear();
        bool someoneJoined = false;
        var voiceChannels = room.Channels.Where(c => c.Kind == ChannelKind.Voice).ToList();
        foreach (var p in room.VoiceParticipants)
        {
            if (!existing.TryGetValue(p.Peer.Id.Value, out var old) && !p.IsSelf) someoneJoined = true;
            var vm = old;
            if (vm == null)
            {
                vm = new VoiceMemberVm(p.Peer.Id.Value, p.Peer.DisplayName, p.IsSelf);
                vm.VolumeEdited += OnPersonVolumeEdited;
            }
            vm.Name = p.Peer.DisplayName;
            vm.Account = p.Peer.Account.Value;
            double saved = _settings.PersonVolumes.TryGetValue(vm.Account, out var percent) ? percent : 100;
            vm.ShowVolume(saved);
            if (!p.IsSelf && saved != 100 && _voice is { } heard && _voiceConv == conv) heard.SetVolume(p.Peer.Id, (float)(saved / 100));
            vm.Muted = p.Muted;
            vm.SoundboardMuted = IsPersonSoundboardMuted(p.Peer.Id.Value, vm.Account);
            vm.CanKick = !p.IsSelf && room.MyRole == RoomRole.Owner && _node?.IsMyDevice(p.Peer.Id) == false;
            vm.Deafened = p.Deafened;
            vm.Where = voiceChannels.Count > 1 && voiceChannels.FirstOrDefault(c => c.Id == p.Channel)?.Name is { } where ? "\u00B7 " + where : "";
            conv.VoiceMembers.Add(vm);
        }
        UpdateVoiceChannels(conv, room);
        LinkShares(conv);
        conv.VoiceMembersChanged();
        conv.InVoiceElsewhere = !conv.InVoice && room.CanShareScreen;
        WatchConnection();
        if (conv == _selected) UpdateHeaderSubtitle();

        if (!announce || !conv.InVoice || _voiceConv != conv) return;
        var now = conv.VoiceMembers.Select(m => m.Id).ToHashSet();
        bool someoneLeft = existing.Values.Any(m => !m.IsSelf && !now.Contains(m.Id));
        if (someoneJoined) _sounds.SomeoneJoined();
        else if (someoneLeft) _sounds.SomeoneLeft();
    }

    private DispatcherTimer? _volumeSaveTimer;

    // The slider next to a person in the voice list: they are heard at that level now, and the level is kept for next time.
    private void OnPersonVolumeEdited(VoiceMemberVm edited)
    {
        if (edited.Account.Length == 0) return;
        if (edited.Volume == 100) _settings.PersonVolumes.Remove(edited.Account);
        else _settings.PersonVolumes[edited.Account] = (int)edited.Volume;

        // The same person on another device of theirs, or in another room, sounds the same.
        foreach (var conv in _roomConversations.Values)
            foreach (var other in conv.VoiceMembers.Where(m => m != edited && m.Account == edited.Account)) other.ShowVolume(edited.Volume);
        if (_voice is { } session && _voiceConv != null)
            foreach (var member in _voiceConv.VoiceMembers.Where(m => !m.IsSelf && m.Account == edited.Account))
                session.SetVolume(new Yaparr.Identity.PeerId(member.Id), (float)(edited.Volume / 100));

        // A slider makes many changes a second; the settings are written once it stops.
        _volumeSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _volumeSaveTimer.Tick -= SaveVolumes;
        _volumeSaveTimer.Tick += SaveVolumes;
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    private void SaveVolumes(object? sender, EventArgs e)
    {
        _volumeSaveTimer?.Stop();
        _data.SaveSettings(_settings);
    }

    private void ResetVolume_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control { DataContext: VoiceMemberVm member }) member.Volume = 100;
    }

    // Under the room's name: who is around, and who is in voice.
    private void UpdateHeaderSubtitle()
    {
        if (_selected is not { } conv) return;
        if (!conv.IsRoom) { HeaderSubtitle.Text = conv.Subtitle; return; }
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(conv.MembersText)) parts.Add(conv.MembersText);
        if (conv.InVoice) parts.Add("you're in voice");
        else if (conv.VoiceMembers.Count > 0) parts.Add($"{conv.VoiceMembers.Count} in voice");
        HeaderSubtitle.Text = parts.Count > 0 ? string.Join(" · ", parts) : conv.Subtitle;
    }

    private void OnSpeaking(ConversationVm conv, Yaparr.Identity.PeerId id, bool speaking)
    {
        var member = conv.VoiceMembers.FirstOrDefault(m => m.Id == id.Value);
        if (member != null) member.Speaking = speaking;
    }

    private void ApplyVoiceSettings(VoiceSession session)
    {
        session.Activation = PushToTalk != null ? VoiceActivation.PushToTalk : _settings.VoiceAlwaysOn ? VoiceActivation.Open : VoiceActivation.VoiceActivity;
        session.Sensitivity = _settings.VoiceSensitivity / 1000f;
        session.OutputGain = Math.Clamp(_settings.VoiceOutputVolume, 0, 300) / 100f;
        session.AutomaticVolume = _settings.VoiceAutomaticVolume;
        session.BitrateKbps = _settings.VoiceBitrateKbps;
        session.ClickSuppression = _settings.VoiceClickSuppression;
        session.LevelSpeakers = _settings.VoiceLevelSpeakers;
    }

    // ---- push to talk ---------------------------------------------------------------------------

    private IDisposable? _pushToTalkHook;

    // Linux: a key the desktop watches for us (PortalShortcut). The window goes on watching its own keys too, since the desktop may give another key or none.
    private PortalShortcut? _portalShortcut;
    private int _pushToTalkRound;
    private CancellationTokenSource? _portalAsking;

    private PushToTalkTrigger? PushToTalk => _settings.VoicePushToTalk ? PushToTalkTrigger.Parse(_settings.VoicePushToTalkKey) : null;

    // The key or mouse button went down or up. The tick on going down is a setting of its own.
    private void SetPushToTalkHeld(bool down)
    {
        if (_voice is not { } session) return;
        if (down && !session.PushToTalkHeld && _settings.VoicePushToTalkSound) _sounds.PushToTalk();
        session.PushToTalkHeld = down;
    }

    // Listens for the chosen key or mouse button while you are in voice: anywhere in Windows when that is allowed, otherwise while this window is in front.
    private void ApplyPushToTalk()
    {
        DropPushToTalkHooks();
        if (_voice is not { } session || _voiceConv is not { } conv) return;
        session.PushToTalkHeld = false;
        if (PushToTalk is not { } trigger) { conv.PushToTalkHint = ""; return; }

        string hint = $"Hold {trigger.Description} to talk";
        if (OperatingSystem.IsWindows())
        {
            try
            {
                Action<bool> changed = down => UI(() => SetPushToTalkHeld(down));
                _pushToTalkHook = trigger.IsMouse
                    ? new GlobalMouseHook(trigger.MouseButton, changed)
                    : new GlobalKeyHook((uint)Avalonia.Win32.Input.KeyInterop.VirtualKeyFromKey(trigger.Key), changed);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                _log.Write("push to talk works only while Yaparr is in front: " + ex.Message);
                hint += " (while Yaparr is in front)";
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            try { _pushToTalkHook = new MacGlobalKeyHook(trigger, down => UI(() => SetPushToTalkHeld(down))); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                _log.Write("push to talk works only while Yaparr is in front: " + ex.Message);
                hint += " (while Yaparr is in front)";
            }
        }
        else
        {
            hint += " (while Yaparr is in front)";
            if (OperatingSystem.IsLinux() && !trigger.IsMouse) _ = UseDesktopShortcutAsync(trigger, conv, _pushToTalkRound);
        }
        conv.PushToTalkHint = hint;
    }

    private void DropPushToTalkHooks()
    {
        _pushToTalkRound++;
        _portalAsking?.Cancel();   // a dialog of the desktop's still open is no longer wanted
        _portalAsking = null;
        _pushToTalkHook?.Dispose();
        _pushToTalkHook = null;
        _portalShortcut?.Dispose();
        _portalShortcut = null;
    }

    // The desktop may ask the person first, so this can take a while; by then the settings or the call may have changed.
    private async Task UseDesktopShortcutAsync(PushToTalkTrigger trigger, ConversationVm conv, int round)
    {
        var asking = _portalAsking = new CancellationTokenSource();
        var shortcut = await PortalShortcut.StartAsync(trigger.Key, down => UI(() => { if (round == _pushToTalkRound) SetPushToTalkHeld(down); }), _log.Write, ct: asking.Token);
        if (shortcut == null) return;
        if (round != _pushToTalkRound || shortcut.Trigger.Length == 0) { shortcut.Dispose(); return; }
        _portalShortcut = shortcut;
        conv.PushToTalkHint = $"Push to talk anywhere: {shortcut.Trigger}";
    }

    // The same key seen by this window, which is all that works where the system gives no global key events.
    private void OnPushToTalkKey(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (_voice == null || _pushToTalkHook != null || PushToTalk is not { IsMouse: false } trigger || trigger.Key != e.Key) return;
        SetPushToTalkHeld(e.RoutedEvent == Avalonia.Input.InputElement.KeyDownEvent);
    }

    // The same for a mouse button.
    private void OnPushToTalkPointer(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (_voice == null || _pushToTalkHook != null || PushToTalk is not { IsMouse: true } trigger) return;
        var properties = e.GetCurrentPoint(this).Properties;
        if (PushToTalkTrigger.ButtonOf(properties) != trigger.MouseButton) return;
        SetPushToTalkHeld(e is Avalonia.Input.PointerPressedEventArgs);
    }

    private VoiceProcessing ProcessingSettings => new(_settings.VoiceEchoCancellation, _settings.VoiceNoiseRemoval, _settings.UsesAdvancedNoiseSuppression);

    // Echo cancellation and noise removal on the microphone. If WebRTC's library cannot load here (on Linux it needs glibc 2.38 or newer),
    // RNNoise still takes the noise out on its own; if neither can, voice works without them.
    private void ApplyProcessing(VoiceSession session)
    {
        var wanted = ProcessingSettings;
        if (wanted.IsOff)
        {
            session.Processor = null;
            DisposeProcessors();
            return;
        }
        if (_processor != null)
        {
            _processor.Reconfigure(wanted);
            session.Processor = _processor;
            WarnIfRnnoiseMissing(_processor);
            return;
        }
        if (WebRtcVoiceProcessor.TryCreate(wanted, out var processor, out var error))
        {
            _processor = processor;
            processor!.AdvancedFailed += OnAdvancedNoiseFailed;
            session.Processor = processor;
            WarnIfRnnoiseMissing(processor);
            return;
        }
        if (!_processingWarned)
        {
            _processingWarned = true;
            _log.Write("echo cancellation is not available: " + error);
        }
        if (!wanted.NoiseRemoval)
        {
            session.Processor = null;
            _rnnoiseOnly?.Dispose();
            _rnnoiseOnly = null;
            StatusText.Text = "Echo cancellation is not available on this system, so your microphone is sent as it is.";
            return;
        }
        if (_rnnoiseOnly == null)
        {
            if (!RnnoiseVoiceProcessor.TryCreate(out _rnnoiseOnly, out var rnnoiseError))
            {
                session.Processor = null;
                _log.Write("RNNoise is not available: " + rnnoiseError);
                StatusText.Text = "Echo cancellation and noise removal are not available on this system, so your microphone is sent as it is.";
                return;
            }
            _rnnoiseOnly!.AdvancedFailed += OnAdvancedNoiseFailed;
        }
        _rnnoiseOnly.Advanced = wanted.Advanced;
        session.Processor = _rnnoiseOnly;
    }

    private void DisposeProcessors()
    {
        _processor?.Dispose();
        _processor = null;
        _rnnoiseOnly?.Dispose();
        _rnnoiseOnly = null;
    }

    // RNNoise cannot load here; WebRTC's noise suppression is used instead, and the person is told once.
    private void WarnIfRnnoiseMissing(WebRtcVoiceProcessor processor)
    {
        if (processor.RnnoiseProblem is not { } problem || _rnnoiseWarned) return;
        _rnnoiseWarned = true;
        _log.Write("RNNoise is not available: " + problem);
        StatusText.Text = "RNNoise is not available on this system, so a simpler noise suppression is used instead.";
    }

    private bool _rnnoiseWarned;

    // DeepFilterNet cannot start, broke or is too slow here: the call goes on with RNNoise, and the log says why.
    private void OnAdvancedNoiseFailed(string why) => Dispatcher.UIThread.Post(() =>
    {
        _log.Write("advanced noise suppression is not used: " + why);
        StatusText.Text = "Advanced noise suppression is off for this call: " + why + ". The simpler noise removal is used instead.";
    });

    private void JoinVoice_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null || _selected is not { IsRoom: true } conv) return;
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;
        JoinVoiceIn(conv, room, RoomChannels.DefaultVoice);
    }

    // Joins a voice channel of the room, leaving the one you are in (in this room or another).
    private void JoinVoiceIn(ConversationVm conv, ChatRoom room, string channelId)
    {
        if (_node == null) return;
        if (_voice != null && _voiceConv == conv && _voice.ChannelId == channelId) return;
        LeaveVoiceCore();
        VoiceSession session;
        try { session = room.JoinVoice(channelId); }
        catch (InvalidOperationException ex) { StatusText.Text = ex.Message; return; }
        ApplyVoiceSettings(session);
        ApplyProcessing(session);
        ApplySoundboardSettings(session);
        session.ProcessorFailed += ex => UI(() =>
        {
            _log.Write("voice processing stopped: " + ex.Message);
            DisposeProcessors();
            StatusText.Text = "Echo cancellation and noise removal stopped working, so your microphone is sent as it is.";
        });
        try
        {
            _voiceAudio = new VoiceAudio(session, _settings.VoiceInput, _settings.VoiceOutput);
        }
        catch (Exception ex)
        {
            // The audio layer reports a missing or busy device in several ways; all of them mean we cannot join.
            session.Leave();
            StatusText.Text = $"Couldn't open your microphone or speakers: {ex.Message}";
            _log.Write("could not join voice: " + ex.Message);
            _reports?.Note(LogTrigger.CallFailed, "could not open the microphone or speakers: " + ex.Message);
            return;
        }
        session.SpeakingChanged += (id, speaking) => UI(() => OnSpeaking(conv, id, speaking));
        _voice = session;
        _voiceConv = conv;
        _callStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        ApplyPushToTalk();
        conv.InVoice = true;
        conv.Muted = conv.Deafened = false;
        RefreshVoice(conv, room, announce: false);
        RefreshShares(conv, room);
        _sounds.YouJoined();
    }

    private void LeaveVoice_Click(object? sender, RoutedEventArgs e) => LeaveVoiceCore();

    private void LeaveVoiceCore()
    {
        var session = _voice;
        var conv = _voiceConv;
        // Before the call is taken apart, while its figures can still be read.
        if (session != null) NoteCallEnded(session);
        _voice = null;
        _voiceConv = null;
        DropPushToTalkHooks();
        if (conv != null) conv.PushToTalkHint = "";
        StopWatchingCall();
        // Sharing a screen and watching one go with being in voice.
        if (_sharer != null && _sharerConv == conv) StopSharingCore();
        StopCamera();
        StopAllCameraTiles();
        if (_film != null && _filmConv == conv) StopFilm();
        StopAllWatches();
        CloseSoundboard();
        _voiceAudio?.Dispose();
        _voiceAudio = null;
        session?.Leave();
        DisposeProcessors();
        if (conv != null)
        {
            conv.InVoice = false;
            conv.Muted = conv.Deafened = false;
            var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
            if (room != null) { RefreshVoice(conv, room, announce: false); RefreshShares(conv, room); }
            _sounds.YouLeft();
        }
    }

    private void MuteVoice_Click(object? sender, RoutedEventArgs e)
    {
        if (_voice == null || _voiceConv == null) return;
        _voice.Muted = !_voice.Muted;
        _voiceConv.Muted = _voice.Muted;
    }

    private void DeafenVoice_Click(object? sender, RoutedEventArgs e)
    {
        if (_voice == null || _voiceConv == null) return;
        _voice.Deafened = !_voice.Deafened;
        _voiceConv.Deafened = _voice.Deafened;
    }

    // The voice settings are in the settings window; the room's menu opens them there.
    private void VoiceSettings_Click(object? sender, RoutedEventArgs e) => ShowSettings("voice");

    // A voice setting was changed in the settings window: keep it, and apply it to the call you are in.
    private void OnVoiceSettingChanged(bool devicesChanged)
    {
        _data.SaveSettings(_settings);
        if (_node != null) _node.AllowRemoteVoiceControl = _settings.AllowRemoteVoiceControl;
        if (_voice == null) return;

        ApplyVoiceSettings(_voice);
        ApplyPushToTalk();
        ApplyProcessing(_voice);
        if (!devicesChanged) return;
        _voiceAudio?.Dispose();
        _voiceAudio = null;
        try { _voiceAudio = new VoiceAudio(_voice, _settings.VoiceInput, _settings.VoiceOutput); }
        catch (Exception ex) { StatusText.Text = $"Couldn't open your microphone or speakers: {ex.Message}"; LeaveVoiceCore(); }
    }
}
