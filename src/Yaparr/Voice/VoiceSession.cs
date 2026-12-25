using System.Collections.Concurrent;
using System.Threading.Channels;
using Concentus;
using Concentus.Enums;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Voice;

/// <summary>How the microphone decides when to send.</summary>
public enum VoiceActivation
{
    /// <summary>Sends while you are talking: the input is above <see cref="VoiceSession.Sensitivity"/> and, when the processor judges it (<see cref="IVoiceProcessor.SpeechProbability"/>), sounds like speech.</summary>
    VoiceActivity,
    /// <summary>Sends only while <see cref="VoiceSession.PushToTalkHeld"/> is true, or another of the person's devices holds it for this one (<see cref="VoiceSession.RemotePushToTalkHeld"/>).</summary>
    PushToTalk,
    /// <summary>Always sends.</summary>
    Open,
}

/// <summary>
/// Your presence in a room's voice channel. Audio devices are not part of the library: feed microphone samples to
/// <see cref="PushCapture"/> and play what <see cref="PullPlayback"/> returns (48 kHz, mono, float).
/// </summary>
/// <summary>How the audio from one person has been arriving (see <see cref="VoiceSession.Quality"/>).</summary>
public readonly record struct VoiceQuality(int Received, int Lost, int Underruns, int BufferMs)
{
    /// <summary>The share of packets that had to be made up, 0 to 1.</summary>
    public double LossRate => Received + Lost == 0 ? 0 : (double)Lost / (Received + Lost);
}

public sealed class VoiceSession : IDisposable
{
    public const int SampleRate = 48000;
    public const int FrameSamples = RemoteVoice.FrameSamples;

    /// <summary>The bitrates a voice can be sent at, in kilobits a second: the least data, a middle, and the fullest sound.</summary>
    public static readonly int[] BitrateChoices = { 32, 48, 64 };

    /// <summary>The bitrate used unless another is chosen. It was 32 until 64 was made the default.</summary>
    public const int DefaultBitrateKbps = 64;

    /// <summary>A bitrate from the settings made into one of <see cref="BitrateChoices"/>; the default for anything else.</summary>
    public static int NormalizeBitrate(int kbps) => Array.IndexOf(BitrateChoices, kbps) >= 0 ? kbps : DefaultBitrateKbps;
    private const int PreRollFrames = 2, HangoverFrames = 10;

    /// <summary>How likely a frame must be speech (<see cref="IVoiceProcessor.SpeechProbability"/>) for voice activation to send it, when the processor says.</summary>
    public const float SpeechThreshold = 0.5f;

    private readonly ChatNode _node;
    private readonly ChatRoom _room;
    private readonly uint _tag;

    /// <summary>When this session started, on the tick clock; two of your devices that join at the same moment use it to settle which one stays.</summary>
    internal long JoinedAt { get; } = Environment.TickCount64;

    /// <summary>When this session began, as unix time: an order of the owner to kick you from voice only counts if it is newer than this.</summary>
    internal long JoinedAtUnixMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<CapturedFrame> _capture = Channel.CreateBounded<CapturedFrame>(new BoundedChannelOptions(10) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly IOpusEncoder _encoder;
    private readonly ConcurrentDictionary<PeerId, RemoteVoice> _remotes = new();
    private readonly ConcurrentDictionary<PeerId, CancellationTokenSource> _dials = new();
    private readonly float[] _frame = new float[FrameSamples];
    private int _frameFill;
    private readonly Queue<CapturedFrame> _preRoll = new();
    private readonly SpeechDetector _speechDetector = new();
    private byte _levelByte;

    // A microphone frame with what the packet will say about it (see VoicePacket), and how likely it is speech (null when the processor does not say).
    private readonly record struct CapturedFrame(float[] Samples, byte Level, float? Speech);
    private float? _speechProbability;   // only on the microphone's thread
    private int _hangover;
    private ushort _seq;
    private uint _timestamp;
    private bool _sending;
    private float _level;
    private readonly float[] _mix = new float[FrameSamples];
    private readonly float[] _tmp = new float[FrameSamples];
    private readonly float[] _cueMix = new float[FrameSamples];
    private readonly float[] _ring = new float[FrameSamples * 4];
    private int _ringStart, _ringCount;
    private readonly object _playLock = new();
    private volatile bool _disposed;

    internal VoiceSession(ChatNode node, ChatRoom room, string channel = RoomChannels.DefaultVoice)
    {
        _node = node;
        _room = room;
        ChannelId = channel;
        // The first voice channel keeps the tag it always had; another one gets its own, so a packet for one never plays in the other.
        _tag = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(channel == RoomChannels.DefaultVoice
            ? Convert.FromHexString(room.Key)
            : System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(room.Key + channel)));
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        _encoder.Bitrate = DefaultBitrateKbps * 1000;
        _appliedBitrateKbps = DefaultBitrateKbps;
        _encoder.Complexity = 6;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 10;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        _ = Task.Run(EncodeLoopAsync);
    }

    public ChatRoom Room => _room;

    /// <summary>The voice channel of the room this session is in.</summary>
    public string ChannelId { get; }

    public VoiceActivation Activation { get; set; } = VoiceActivation.VoiceActivity;

    /// <summary>The loudness (0 to 1, as RMS) above which voice activation starts sending.</summary>
    public float Sensitivity { get; set; } = 0.012f;

    private volatile bool _pushToTalkHeld;
    private long _remoteHoldUntil;

    /// <summary>
    /// How long a hold ordered from another of the person's devices lasts without being ordered again (<see cref="HoldPushToTalkRemotely"/>). The other device says again
    /// every half second while its button is down, so one that stops, for any reason (it dropped, slept, crashed), lets go of the microphone within this time.
    /// </summary>
    public const long RemoteHoldMilliseconds = 1500;

    /// <summary>The push-to-talk key (or button) of this device is down. When it goes down it also ends a hold ordered from another device: the person at this device wins.</summary>
    public bool PushToTalkHeld
    {
        get => _pushToTalkHeld;
        set
        {
            _pushToTalkHeld = value;
            if (value) Volatile.Write(ref _remoteHoldUntil, 0);
        }
    }

    /// <summary>Another of the person's devices is holding push-to-talk for this one, and said so recently enough (see <see cref="RemoteHoldMilliseconds"/>).</summary>
    public bool RemotePushToTalkHeld => Environment.TickCount64 < Volatile.Read(ref _remoteHoldUntil);

    internal void HoldPushToTalkRemotely() => Volatile.Write(ref _remoteHoldUntil, Environment.TickCount64 + RemoteHoldMilliseconds);

    internal void ReleaseRemotePushToTalk() => Volatile.Write(ref _remoteHoldUntil, 0);

    private volatile IVoiceProcessor? _processor;

    /// <summary>
    /// Cleans the microphone before it is sent, and is told what the speakers play. The session does not own it:
    /// whoever created it disposes it. Set to null to send the microphone as it is.
    /// </summary>
    public IVoiceProcessor? Processor
    {
        get => _processor;
        set => _processor = value;
    }

    /// <summary>The processor threw an error and was switched off; the microphone carries on unprocessed.</summary>
    public event Action<Exception>? ProcessorFailed;

    private bool _muted, _deafened;

    /// <summary>Stops sending your microphone. Others see the muted state.</summary>
    public bool Muted
    {
        get => _muted;
        set { if (_muted == value) return; _muted = value; _node.PublishVoiceState(_room, active: true, _muted, _deafened); }
    }

    /// <summary>Stops playing other people (and mutes you too, as in most voice chats).</summary>
    public bool Deafened
    {
        get => _deafened;
        set { if (_deafened == value) return; _deafened = value; _node.PublishVoiceState(_room, active: true, _muted, _deafened); }
    }

    /// <summary>Smoothed loudness of your microphone, 0 to 1.</summary>
    public float InputLevel => _level;

    /// <summary>True while your own microphone is being sent.</summary>
    public bool IsSending => _sending;

    /// <summary>Raised when someone (possibly you, with your own id) starts or stops talking.</summary>
    public event Action<PeerId, bool>? SpeakingChanged;

    public IReadOnlyCollection<PeerId> Speaking => _remotes.Values.Where(r => r.Speaking).Select(r => r.Id).ToList();

    private volatile bool _automaticVolume, _levelSpeakers, _clickSuppression;
    private volatile int _bitrateKbps = DefaultBitrateKbps;
    private int _appliedBitrateKbps;   // only on the encoding thread

    /// <summary>
    /// How much data your voice takes, in kilobits a second (one of <see cref="BitrateChoices"/>; anything else becomes <see cref="DefaultBitrateKbps"/>). More sounds
    /// fuller and costs more upload while you talk, a copy for each person you send to; what you hear from others is whatever they chose. Can change during a call.
    /// </summary>
    public int BitrateKbps
    {
        get => _bitrateKbps;
        set => _bitrateKbps = NormalizeBitrate(value);
    }
    private readonly SpeechLeveler _micLeveler = new();
    private ClickSuppressor? _clicks;   // only on the microphone's thread

    /// <summary>
    /// Takes short, sharp clicks (keyboard and mouse) out of your microphone before the processor (echo cancellation and RNNoise)
    /// sees them; see <see cref="ClickSuppressor"/>. It adds 22 ms of delay to your voice while it is on. Left out while the processor takes
    /// clicks out itself (<see cref="IVoiceProcessor.RemovesClicks"/>). Off unless set.
    /// </summary>
    public bool ClickSuppression
    {
        get => _clickSuppression;
        set => _clickSuppression = value;
    }

    /// <summary>
    /// Automatic volume for your microphone: a quiet one is raised and a loud one lowered towards a normal speaking level (see
    /// <see cref="SpeechLeveler"/>). The gain changes only while you talk and is held in pauses, so it is never raised on the noise of the room. Off by default.
    /// </summary>
    public bool AutomaticVolume
    {
        get => _automaticVolume;
        set { if (!value) _micLeveler.Reset(); _automaticVolume = value; }
    }

    /// <summary>
    /// Brings everyone you hear to a similar loudness, on top of each person's own volume, and keeps the mix of several people
    /// talking from clipping. Off by default.
    /// </summary>
    public bool LevelSpeakers
    {
        get => _levelSpeakers;
        set { _levelSpeakers = value; if (!value) foreach (var r in _remotes.Values) r.ResetLevel(); }
    }

    /// <summary>What a person's packets say about how loud they are and whether they are talking; null for someone on an older version, who does not say.</summary>
    public SenderSignal? SpeakerSignal(PeerId peer) => _remotes.TryGetValue(peer, out var r) ? r.Signal : null;

    /// <summary>How much the leveller is turning a person up (or down, negative), in dB; 0 when it is off.</summary>
    public float SpeakerLevelGainDb(PeerId peer) => _remotes.TryGetValue(peer, out var r) ? r.LevelGainDb : 0f;

    private volatile float _outputGain = 1f;

    /// <summary>How loud everything you hear is, 0 to 4 (1 is as received). Loud peaks are rounded off rather than cut.</summary>
    public float OutputGain
    {
        get => _outputGain;
        set => _outputGain = Math.Clamp(value, 0f, 4f);
    }

    public void SetVolume(PeerId peer, float gain) => Remote(peer).Gain = Math.Clamp(gain, 0f, 2f);

    public void SetLocalMute(PeerId peer, bool muted) => Remote(peer).LocalMute = muted;

    /// <summary>How loud <paramref name="peer"/> is made for you, as a factor (1 is as received), and whether you silenced them for yourself. Only people set apart from the default are listed.</summary>
    public IReadOnlyList<(PeerId Peer, float Gain, bool LocalMute)> Mix =>
        _remotes.Values.Where(r => r.Gain != 1f || r.LocalMute).Select(r => (r.Id, r.Gain, r.LocalMute)).ToList();

    /// <summary>How loud <paramref name="peer"/> is made for you now: 1 is as received.</summary>
    public float GetVolume(PeerId peer) => _remotes.TryGetValue(peer, out var r) ? r.Gain : 1f;

    private readonly ConcurrentDictionary<PeerId, bool> _soundboardMuted = new();
    private readonly List<SoundPlayback> _sounds = new();
    private volatile bool _allSoundboardsMuted;

    /// <summary>
    /// Silences one person's soundboard sounds without muting their voice. It is the person who is muted, not the device: <paramref name="peer"/> may be any
    /// of their devices (or their account), and the sounds of all their devices are silenced, including devices that are linked to the account later.
    /// </summary>
    public void SetSoundboardMute(PeerId peer, bool muted)
    {
        if (muted) _soundboardMuted[peer] = true;
        else foreach (var key in _soundboardMuted.Keys.Where(k => SamePerson(k, peer)).ToList()) _soundboardMuted.TryRemove(key, out _);
        if (muted) lock (_playLock) _sounds.RemoveAll(s => SamePerson(s.By, peer));
    }

    public bool IsSoundboardMuted(PeerId peer) => IsMutedPerson(peer);

    // The account of a device is what makes it one person with their other devices; a device that is on no account is its own person.
    private bool SamePerson(PeerId a, PeerId b) => a == b || _node.AccountOf(a) == _node.AccountOf(b);

    private bool IsMutedPerson(PeerId peer)
    {
        // What you play yourself is never muted by muting another device of yours.
        if (_soundboardMuted.IsEmpty || peer == _node.Id) return false;
        if (_soundboardMuted.ContainsKey(peer)) return true;
        var person = _node.AccountOf(peer);
        return _soundboardMuted.Keys.Any(k => _node.AccountOf(k) == person);
    }

    /// <summary>Silences everybody's soundboard sounds (and yours) but not voices.</summary>
    public bool SoundboardsMuted
    {
        get => _allSoundboardsMuted;
        set { _allSoundboardsMuted = value; if (value) lock (_playLock) _sounds.Clear(); }
    }

    /// <summary>How loud soundboard sounds are against voices, 0 to 2.</summary>
    public float SoundboardVolume { get; set; } = 0.8f;

    // The app's own sounds (a new message, someone joining) played through the call's speakers, so that they are part of what the echo canceller is
    // given to remove; played on a device of their own they would come back through the microphone as something it knows nothing about.
    private sealed class Cue { public float[] Samples = Array.Empty<float>(); public int Position; }
    private readonly List<Cue> _cues = new();
    private long _lastPulledAt;
    private const int MaxCues = 8, MaxCueSamples = SampleRate * 4;

    /// <summary>
    /// Plays one of the app's own sounds (mono, 48 kHz) through the call's speakers, at its own level: it is not held back by deafening, by muting
    /// soundboards or by the volume of the call. Returns false, and plays nothing, when the call is not playing (it has ended, or the speakers are
    /// not being fed); play it some other way then.
    /// </summary>
    public bool PlayCue(float[] samples)
    {
        if (_disposed || samples.Length == 0 || samples.Length > MaxCueSamples) return false;
        if (Environment.TickCount64 - Interlocked.Read(ref _lastPulledAt) > 500) return false;
        lock (_playLock)
        {
            if (_cues.Count >= MaxCues) return false;
            _cues.Add(new Cue { Samples = samples });
        }
        return true;
    }

    /// <summary>How many soundboard sounds are playing right now.</summary>
    internal int SoundsPlaying { get { lock (_playLock) return _sounds.Count; } }

    /// <summary>Plays a sound. Different sounds play at the same time, but a person who plays a sound that is still going starts it over instead of stacking a second copy.</summary>
    internal void PlaySound(PeerId by, string soundId, SoundClip clip)
    {
        if (_disposed || _deafened || _allSoundboardsMuted || IsMutedPerson(by)) return;
        var playback = new SoundPlayback(by, soundId, clip);
        lock (_playLock)
        {
            int running = _sounds.FindIndex(s => s.By == by && s.SoundId == soundId);
            if (running >= 0) _sounds[running] = playback; else _sounds.Add(playback);
        }
    }

    /// <summary>How many frames of a person were decoded; one that was not among the loudest, or was muted, costs nothing.</summary>
    internal int DecodedFrames(PeerId peer) => _remotes.TryGetValue(peer, out var r) ? r.Decoded : 0;

    /// <summary>The tag at the start of this channel's packets (for tests that make packets of their own).</summary>
    internal uint Tag => _tag;

    /// <summary>How many packets we got from a person, how many had to be concealed and how often we ran dry.</summary>
    public (int Received, int Lost, int Underruns) Stats(PeerId peer) =>
        _remotes.TryGetValue(peer, out var r) ? (r.Received, r.Lost, r.Underruns) : (0, 0, 0);

    /// <summary>Everyone whose audio has arrived in this session so far.</summary>
    public IReadOnlyList<PeerId> HeardFrom => _remotes.Keys.ToList();

    /// <summary>How the audio from a person has been arriving: packets, how many had to be made up, how often the buffer ran dry, and how much is held back now.</summary>
    public VoiceQuality Quality(PeerId peer) =>
        _remotes.TryGetValue(peer, out var r) ? new VoiceQuality(r.Received, r.Lost, r.Underruns, r.BufferMs) : new VoiceQuality(0, 0, 0, 0);

    private RemoteVoice Remote(PeerId peer) => _remotes.GetOrAdd(peer, id =>
    {
        var remote = new RemoteVoice(id);
        remote.SpeakingChanged += speaking => SpeakingChanged?.Invoke(id, speaking);
        return remote;
    });

    // ---- microphone side --------------------------------------------------------------------

    /// <summary>Gives the session microphone samples (mono, 48 kHz, -1 to 1) in chunks of any size.</summary>
    public void PushCapture(ReadOnlySpan<float> samples)
    {
        if (_disposed) return;
        while (!samples.IsEmpty)
        {
            int n = Math.Min(samples.Length, FrameSamples - _frameFill);
            samples[..n].CopyTo(_frame.AsSpan(_frameFill));
            _frameFill += n;
            samples = samples[n..];
            if (_frameFill == FrameSamples)
            {
                CleanCapture(_frame);
                _capture.Writer.TryWrite(new CapturedFrame((float[])_frame.Clone(), _levelByte, _speechProbability));
                _frameFill = 0;
            }
        }
    }

    // A processor that breaks must not stop the microphone: switch it off and carry on.
    private void CleanCapture(float[] frame)
    {
        _speechProbability = null;
        // Before the processor, so that the clicks are gone before noise removal, echo cancellation and the speech judgement see them.
        if (_clickSuppression && _processor?.RemovesClicks != true) (_clicks ??= new ClickSuppressor()).Process(frame);
        else _clicks = null;
        if (_processor is { } processor)
        {
            try
            {
                processor.ProcessCapture(frame);
                _speechProbability = processor.SpeechProbability;
            }
            catch (Exception ex) { Fail(processor, ex); }
        }
        // After the cleaning, so that the noise that was taken out is not what the level is judged by.
        if (_automaticVolume) _micLeveler.Process(frame);
        // What goes in the packet: how loud this frame is and whether it is speech, judged on every frame in order (also those that are not sent).
        _levelByte = VoicePacket.EncodeLevel(_speechDetector.Update(frame, out bool speech), speech);
    }

    private void Fail(IVoiceProcessor processor, Exception ex)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _processor, null, processor), processor)) return;
        ProcessorFailed?.Invoke(ex);
    }

    private async Task EncodeLoopAsync()
    {
        var buffer = new byte[VoicePacket.HeaderSize + 2 + 800];
        var opus = new byte[400];
        try
        {
            await foreach (var captured in _capture.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                var frame = captured.Samples;
                float level = Rms(frame);
                _level = Math.Max(level, _level * 0.9f);

                bool gate = !_muted && !_deafened && Activation switch
                {
                    VoiceActivation.Open => true,
                    VoiceActivation.PushToTalk => _pushToTalkHeld || RemotePushToTalkHeld,
                    // Loud enough, and speech when the processor can tell: a keyboard, a cough or a door is loud but not speech.
                    _ => level >= Sensitivity && (captured.Speech is not { } speech || speech >= SpeechThreshold),
                };
                if (gate) _hangover = HangoverFrames;
                bool transmit = gate || (_hangover > 0 && !_muted && !_deafened);
                if (!gate && _hangover > 0) _hangover--;

                if (!transmit)
                {
                    Flush(buffer);
                    if (_sending) { _sending = false; SpeakingChanged?.Invoke(_node.Id, false); }
                    _preRoll.Enqueue(captured);
                    while (_preRoll.Count > PreRollFrames) _preRoll.Dequeue();
                    continue;
                }

                if (!_sending)
                {
                    _sending = true;
                    SpeakingChanged?.Invoke(_node.Id, true);
                    bool first = true;
                    while (_preRoll.Count > 0) { Send(_preRoll.Dequeue(), first, buffer, opus); first = false; }
                    Send(captured, first, buffer, opus);
                }
                else Send(captured, false, buffer, opus);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Send(CapturedFrame captured, bool marker, byte[] buffer, byte[] opus)
    {
        // A change of bitrate is taken up here, on the encoding thread, between two frames.
        int wanted = _bitrateKbps;
        if (wanted != _appliedBitrateKbps) { _encoder.Bitrate = wanted * 1000; _appliedBitrateKbps = wanted; }
        int length = _encoder.Encode(captured.Samples, FrameSamples, opus, opus.Length);
        // Someone who takes only single frames may have come since the first was held: it goes on its own then.
        bool pair = _node.VoiceMayPair(_room);
        if (!pair) Flush(buffer);
        if (_held is { } held)
        {
            _held = null;
            // The pair says it is speech when either frame is, and as loud as the louder.
            int total = VoicePacket.WritePair(buffer, _tag, _seq, _timestamp, held.Marker, held.Opus, opus.AsSpan(0, length), Louder(held.Level, captured.Level));
            _seq += 2;
            _timestamp += FrameSamples * 2;
            _node.SendVoicePacket(_room, buffer.AsSpan(0, total));
        }
        else if (pair) _held = new Held(opus.AsSpan(0, length).ToArray(), marker, captured.Level);
        else SendOne(buffer, opus.AsSpan(0, length), marker, captured.Level);
    }

    // The frame waiting for a second one to share its packet goes alone when no more is coming (only on the encoding thread).
    private void Flush(byte[] buffer)
    {
        if (_held is not { } held) return;
        _held = null;
        SendOne(buffer, held.Opus, held.Marker, held.Level);
    }

    private void SendOne(byte[] buffer, ReadOnlySpan<byte> opus, bool marker, byte level)
    {
        int total = VoicePacket.Write(buffer, _tag, _seq++, _timestamp, marker, opus, level);
        _timestamp += FrameSamples;
        _node.SendVoicePacket(_room, buffer.AsSpan(0, total));
    }

    private sealed record Held(byte[] Opus, bool Marker, byte Level);
    private Held? _held;

    private static byte Louder(byte a, byte b)
    {
        bool sa = VoicePacket.TryDecodeLevel(a, out float da, out bool pa), sb = VoicePacket.TryDecodeLevel(b, out float db, out bool pb);
        return sa && sb ? VoicePacket.EncodeLevel(Math.Max(da, db), pa || pb) : sa ? a : b;
    }

    private static float Rms(float[] frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += s * s;
        return (float)Math.Sqrt(sum / frame.Length);
    }

    // ---- speaker side -----------------------------------------------------------------------

    internal void OnPacket(PeerId from, ReadOnlySpan<byte> packet)
    {
        if (_disposed || !VoicePacket.TryParse(packet, out var tag, out var seq, out _, out var timestamp, out var opus) || tag != _tag) return;
        bool signal = VoicePacket.TryDecodeLevel(timestamp, out float dbfs, out bool speech);
        var remote = Remote(from);
        if (!VoicePacket.IsPair(packet))
        {
            remote.Paired = false;
            remote.Enqueue(seq, opus, signal, dbfs, speech);
        }
        else if (VoicePacket.TrySplit(packet, opus, out var first, out var second))
        {
            remote.Paired = true;
            remote.Enqueue(seq, first, signal, dbfs, speech);
            remote.Enqueue((ushort)(seq + 1), second, signal, dbfs, speech);
        }
    }

    /// <summary>Fills <paramref name="output"/> with what everyone else is saying (mono, 48 kHz). Silence when nobody is.</summary>
    public void PullPlayback(Span<float> output)
    {
        var whole = output;
        Interlocked.Exchange(ref _lastPulledAt, Environment.TickCount64);
        lock (_playLock)
        {
            while (!output.IsEmpty)
            {
                if (_ringCount == 0) MixFrame();
                int n = Math.Min(output.Length, _ringCount);
                for (int i = 0; i < n; i++) output[i] = _ring[(_ringStart + i) % _ring.Length];
                _ringStart = (_ringStart + n) % _ring.Length;
                _ringCount -= n;
                output = output[n..];
            }
        }
        if (_processor is { } processor)
        {
            try { processor.ProcessPlayback(whole); }
            catch (Exception ex) { Fail(processor, ex); }
        }
    }

    /// <summary>In a big call only this many people are decoded and mixed at a time; more than that talking at once is noise anyway.</summary>
    internal const int MaxDecoded = 8;

    private void MixFrame()
    {
        Array.Clear(_mix);
        long now = Environment.TickCount64;
        // With many people in the channel, the ones who are saying the most are the ones worth decoding.
        HashSet<RemoteVoice>? loudest = null;
        if (_remotes.Count > MaxDecoded)
            loudest = _remotes.Values.OrderByDescending(r => r.LoudnessAt(now)).Take(MaxDecoded).ToHashSet();
        foreach (var remote in _remotes.Values)
        {
            // Not heard, so not worth decoding.
            if (_deafened || remote.LocalMute || (loudest != null && !loudest.Contains(remote))) { remote.Skip(now); continue; }
            if (!remote.ReadFrame(_tmp, now)) continue;
            if (_levelSpeakers) remote.Level(_tmp);
            float gain = remote.Gain;
            for (int i = 0; i < FrameSamples; i++) _mix[i] += _tmp[i] * gain;
        }
        float soundGain = _deafened || _allSoundboardsMuted ? 0f : SoundboardVolume;
        for (int k = _sounds.Count - 1; k >= 0; k--)
        {
            var sound = _sounds[k];
            if (soundGain == 0f || !sound.ReadFrame(_tmp)) { _sounds.RemoveAt(k); continue; }
            for (int i = 0; i < FrameSamples; i++) _mix[i] += _tmp[i] * soundGain;
            if (sound.Finished) _sounds.RemoveAt(k);
        }
        Array.Clear(_cueMix);
        for (int k = _cues.Count - 1; k >= 0; k--)
        {
            var cue = _cues[k];
            int n = Math.Min(FrameSamples, cue.Samples.Length - cue.Position);
            for (int i = 0; i < n; i++) _cueMix[i] += cue.Samples[cue.Position + i];
            cue.Position += n;
            if (cue.Position >= cue.Samples.Length) _cues.RemoveAt(k);
        }
        float master = OutputGain;
        bool levelled = _levelSpeakers;
        for (int i = 0; i < FrameSamples; i++)
        {
            float s = _mix[i] * master + _cueMix[i];
            // A boosted voice that goes past full scale is bent smoothly into the last 0.25, which sounds less harsh than a hard cut;
            // so are several leveled voices that add up past it.
            if (master > 1f || levelled)
            {
                if (s > 0.75f) s = 0.75f + 0.25f * MathF.Tanh((s - 0.75f) / 0.25f);
                else if (s < -0.75f) s = -0.75f - 0.25f * MathF.Tanh((-s - 0.75f) / 0.25f);
            }
            else s = s > 1f ? 1f : s < -1f ? -1f : s;
            _ring[(_ringStart + i) % _ring.Length] = s;
        }
        _ringCount = FrameSamples;
    }

    // ---- who to connect to ------------------------------------------------------------------

    /// <summary>Called when the list of people in the channel changes: reach everyone we are not yet connected to.</summary>
    internal void RosterChanged(IReadOnlyCollection<PeerId> others)
    {
        if (_disposed) return;
        // In a big channel the audio goes through a tree, so there is no need to reach everyone.
        bool tree = _node.VoiceTreeActive(_room);
        foreach (var gone in _dials.Keys.Where(id => tree || !others.Contains(id)).ToList())
            if (_dials.TryRemove(gone, out var cts)) cts.Cancel();
        if (tree) return;
        foreach (var id in others)
        {
            if (_node.IsConnected(id) || _dials.ContainsKey(id)) continue;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            if (!_dials.TryAdd(id, cts)) continue;
            _ = Task.Run(async () =>
            {
                try { await _node.OpenDirectChatAsync(id, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                finally { _dials.TryRemove(id, out _); }
            });
        }
    }

    internal IEnumerable<PeerId> Heard => _remotes.Keys;

    public void Leave() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _capture.Writer.TryComplete();
        foreach (var cts in _dials.Values) cts.Cancel();
        _node.EndVoice(_room, this);
        if (_sending) SpeakingChanged?.Invoke(_node.Id, false);
        foreach (var r in _remotes.Values) r.Dispose();
    }
}
