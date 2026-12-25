using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using Yaparr.Chat;

namespace Yaparr.Voice;

/// <summary>
/// The sound that goes with a shared screen, sent as a stream of its own (stereo, 48 kHz, Opus, 20 ms to a frame). It is a
/// separate stream so that a lost picture never holds the sound back: the viewer hears everything that arrives.
/// <see cref="FramesPerPacket"/> frames go in one packet, since wrapping and signature are well over a quarter of a packet of one (see <see cref="StreamAudioPacket"/>).
/// </summary>
public sealed class StreamAudioSender : IDisposable
{
    public const int Channels = 2;
    public const int FrameSamples = RemoteVoice.FrameSamples;

    private readonly MediaSource _source;
    private readonly IOpusEncoder _encoder;
    private readonly float[] _frame = new float[FrameSamples * Channels];
    private readonly byte[] _opus = new byte[1275];
    private readonly object _gate = new();
    private readonly List<byte[]> _held = new(FramesPerPacket);
    private readonly Timer _flush;
    private int _fill;
    private ushort _seq;       // of the next frame to be sent, which is the first held
    private bool _disposed;

    /// <summary>
    /// How many frames a packet carries while there is sound: the first of them waits 20 ms for the second, well within what a viewer holds back. Not three: a lost packet is
    /// noticed when the next one comes, and at 60 ms between them what is sent again often came too late to be played (0.6 to 1.7% of the sound lost at 2% loss, against 0.1 to 0.3%).
    /// </summary>
    public const int FramesPerPacket = 2;

    // Some captures give nothing at all while nothing plays: what is held then goes out by itself, or the end of a sound would be heard before the next one.
    private const int FlushAfterMs = 80;

    public StreamAudioSender(MediaSource source, int kbps = 96)
    {
        _source = source;
        _encoder = OpusCodecFactory.CreateEncoder(VoiceSession.SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = kbps * 1000;
        _encoder.Complexity = 5;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 5;
        _flush = new Timer(_ =>
        {
            // On a pool thread, where an exception would end the program: the stream may have ended a moment ago.
            try { lock (_gate) SendHeld(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
        });
    }

    public long Packets { get; private set; }

    private const int SilentBeforeStopping = 25, FramesPerKeepalive = 50;
    private const float Silence = 1e-4f;   // 80 dB below full scale
    private int _silent;

    private static bool IsSilent(ReadOnlySpan<float> samples) => !samples.ContainsAnyExceptInRange(-Silence, Silence);

    /// <summary>Gives the sender sound to send: interleaved left and right samples (-1 to 1), in chunks of any size.</summary>
    public void Push(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            int n = Math.Min(samples.Length, _frame.Length - _fill);
            samples[..n].CopyTo(_frame.AsSpan(_fill));
            _fill += n;
            samples = samples[n..];
            if (_fill < _frame.Length) continue;
            _fill = 0;
            // Nothing playing: nothing is sent (each packet costs far more in wrapping and signature than a few bytes of silence), but for one a second, so
            // that the stream is not taken for dead. Not until it has been silent half a second, so that a pause between words is left as it is.
            _silent = IsSilent(_frame) ? _silent + 1 : 0;
            if (_silent > SilentBeforeStopping && (_silent - SilentBeforeStopping) % FramesPerKeepalive != 0) continue;
            int length = _encoder.Encode(_frame, FrameSamples, _opus, _opus.Length);
            lock (_gate)
            {
                if (_disposed) return;
                if (StreamAudioPacket.Size(_held, length) > _source.MaxPayload) SendHeld();
                _held.Add(_opus[..length]);
                // From the moment it is silent nothing is held: the next frame may be a second away.
                if (_held.Count == FramesPerPacket || _silent >= SilentBeforeStopping) SendHeld();
                else if (_held.Count == 1) _flush.Change(FlushAfterMs, Timeout.Infinite);
            }
        }
    }

    // Under the gate.
    private void SendHeld()
    {
        if (_disposed || _held.Count == 0) return;
        _flush.Change(Timeout.Infinite, Timeout.Infinite);
        var packet = StreamAudioPacket.Write(_seq, _held);
        _seq += (ushort)_held.Count;
        _held.Clear();
        _source.Send(packet);
        Packets++;
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _flush.Dispose();
    }
}

/// <summary>
/// A packet of a shared screen's sound: the number of its first frame (2 bytes), then either that one Opus frame, or a byte that says how many there are, the length of
/// each but the last (2 bytes each) and the frames. The byte is the count above the two lowest bits, which are both set: an Opus frame never begins so here, since in its first
/// byte they would say that it is itself made of several, and the encoder is only ever given one at a time.
/// </summary>
internal static class StreamAudioPacket
{
    private const int Marker = 3;
    private const int MostFrames = 6;

    /// <summary>How big the packet would be with one more frame of <paramref name="next"/> bytes.</summary>
    public static int Size(List<byte[]> frames, int next)
    {
        int size = 2 + next + (frames.Count == 0 ? 0 : 1 + 2 * frames.Count);
        foreach (var frame in frames) size += frame.Length;
        return size;
    }

    public static byte[] Write(ushort seq, IReadOnlyList<byte[]> frames)
    {
        bool several = frames.Count > 1;
        var packet = new byte[2 + (several ? 1 + 2 * (frames.Count - 1) : 0) + frames.Sum(f => f.Length)];
        BinaryPrimitives.WriteUInt16BigEndian(packet, seq);
        int at = 2;
        if (several)
        {
            packet[at++] = (byte)(frames.Count << 2 | Marker);
            for (int i = 0; i < frames.Count - 1; i++, at += 2) BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(at), (ushort)frames[i].Length);
        }
        foreach (var frame in frames) { frame.CopyTo(packet, at); at += frame.Length; }
        return packet;
    }

    /// <summary>The frames in a packet and the number of the first; false (and none) for one that is not whole.</summary>
    public static bool TryRead(ReadOnlyMemory<byte> packet, out ushort seq, out IReadOnlyList<ReadOnlyMemory<byte>> frames)
    {
        seq = 0;
        frames = Array.Empty<ReadOnlyMemory<byte>>();
        if (packet.Length <= 2) return false;
        var span = packet.Span;
        seq = BinaryPrimitives.ReadUInt16BigEndian(span);
        if ((span[2] & 3) != Marker) { frames = new[] { packet[2..] }; return true; }
        int count = span[2] >> 2, at = 3 + 2 * (count - 1);
        if (count is < 2 or > MostFrames || at >= packet.Length) return false;
        var found = new ReadOnlyMemory<byte>[count];
        for (int i = 0; i < count; i++)
        {
            int length = i < count - 1 ? BinaryPrimitives.ReadUInt16BigEndian(span[(3 + 2 * i)..]) : packet.Length - at;
            if (length == 0 || at + length > packet.Length) return false;
            found[i] = packet.Slice(at, length);
            at += length;
        }
        frames = found;
        return true;
    }
}

/// <summary>Plays the sound of a screen someone shares: puts the packets in order, covers for lost ones and holds a little back to ride out jitter.</summary>
public sealed class StreamAudioReceiver : IDisposable
{
    private const int FrameValues = StreamAudioSender.FrameSamples * StreamAudioSender.Channels;

    private readonly MediaView _view;
    private readonly RemoteVoice _remote;
    private readonly float[] _tmp = new float[FrameValues];
    private readonly float[] _ring = new float[FrameValues * 2];
    private int _ringStart, _ringCount;
    private readonly object _lock = new();
    private volatile float _gain = 1f;
    private volatile bool _disposed;

    /// <param name="delayMs">How far behind the picture the sound is held back, so the two stay together.</param>
    public StreamAudioReceiver(MediaView view, int delayMs = 160)
    {
        _view = view;
        _remote = new RemoteVoice(view.Info.Root, StreamAudioSender.Channels, Math.Clamp(delayMs / 20, 2, 25));
        view.Received += OnPacket;
    }

    /// <summary>How loud it is, 0 to 2 (1 is as sent).</summary>
    public float Gain { get => _gain; set => _gain = Math.Clamp(value, 0f, 2f); }

    public int Received => _remote.Received;
    public int Lost => _remote.Lost;
    public int Underruns => _remote.Underruns;

    private void OnPacket(MediaPacket packet)
    {
        // The tiny packets that follow a pause carry no sound.
        if (_disposed || !StreamAudioPacket.TryRead(packet.Payload, out ushort seq, out var frames)) return;
        foreach (var frame in frames) _remote.Enqueue(seq++, frame.Span);
    }

    /// <summary>Fills <paramref name="output"/> with interleaved stereo samples (48 kHz). Silence when nothing is arriving.</summary>
    public void Pull(Span<float> output)
    {
        float gain = _gain;
        lock (_lock)
        {
            while (!output.IsEmpty)
            {
                if (_ringCount == 0)
                {
                    if (!_remote.ReadFrame(_tmp, Environment.TickCount64)) Array.Clear(_tmp);
                    for (int i = 0; i < FrameValues; i++)
                    {
                        float s = _tmp[i] * gain;
                        _ring[i] = s > 1f ? 1f : s < -1f ? -1f : s;
                    }
                    _ringStart = 0;
                    _ringCount = FrameValues;
                }
                int n = Math.Min(output.Length, _ringCount);
                _ring.AsSpan(_ringStart, n).CopyTo(output);
                _ringStart += n;
                _ringCount -= n;
                output = output[n..];
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.Received -= OnPacket;
        _remote.Dispose();
    }
}
