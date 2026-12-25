using SoundFlow.Extensions.WebRtc.Apm;
using Yaparr.Voice.Rnnoise;

namespace Yaparr.Voice.WebRtc;

/// <summary>What to clean from the microphone: the echo of your own speakers, and background noise (with RNNoise, or with DeepFilterNet3 when advanced; see <see cref="NoiseRemover"/>).</summary>
public sealed record VoiceProcessing(bool EchoCancellation = true, bool NoiseRemoval = true, bool Advanced = false)
{
    /// <summary>True when there would be nothing to do, so no processor is needed.</summary>
    public bool IsOff => !EchoCancellation && !NoiseRemoval;
}

/// <summary>
/// Echo cancellation from Google's WebRTC audio processing and noise removal by RNNoise or DeepFilterNet3 (<see cref="NoiseRemover"/>, which runs on what is
/// left after the echo is taken out, and also says how likely each frame is speech), for <see cref="VoiceSession.Processor"/>.
/// It works on 10 ms pieces at 48 kHz mono and is safe to call from the microphone and speaker threads at the same time.
/// Loading can fail (the native library is missing, or the system is too old for it): use <see cref="TryCreate"/>. RNNoise has a library of its own;
/// when it cannot load, <see cref="RnnoiseProblem"/> says why and WebRTC's own noise suppression (at its moderate strength) is used in its place.
/// </summary>
public sealed class WebRtcVoiceProcessor : IVoiceProcessor
{
    private const int Rate = 48000, Chunk = 480;

    private static readonly object s_probeGate = new();
    private static bool s_probed;
    private static string? s_unavailable;

    private readonly AudioProcessingModule _apm;
    private readonly StreamConfig _stream = new(Rate, 1);
    private readonly ReaderWriterLockSlim _life = new();
    private bool _disposed;
    private volatile bool _echo;

    // RNNoise, and DeepFilterNet3 when asked for. The remover is made when it is asked for and let go when it is not; _denoiseGate keeps a change from landing in the middle of a frame.
    private readonly object _denoiseGate = new();
    private NoiseRemover? _remover;
    private float? _speech;   // only on the microphone's thread

    /// <summary>When noise removal was asked for and RNNoise could not be loaded, why (and noise suppression is WebRTC's); otherwise null.</summary>
    public string? RnnoiseProblem { get; private set; }

    /// <summary>Advanced noise suppression was asked for and is not used (any more), and why; RNNoise cleans instead. Raised on another thread.</summary>
    public event Action<string>? AdvancedFailed;

    public bool RemovesClicks => Volatile.Read(ref _remover)?.IsAdvancedRunning == true;

    /// <summary>How likely the last microphone frame was speech, as RNNoise judged it (the likelier of its two 10 ms pieces); null without RNNoise.</summary>
    public float? SpeechProbability => _speech;

    // Reused for every piece, so nothing is allocated while talking. Each pair belongs to one thread.
    private readonly float[][] _captureIn = { new float[Chunk] }, _captureOut = { new float[Chunk] };
    private readonly float[][] _playIn = { new float[Chunk] }, _playOut = { new float[Chunk] };
    private int _playFill;

    private WebRtcVoiceProcessor(VoiceProcessing settings)
    {
        _apm = new AudioProcessingModule();
        try { Reconfigure(settings); }
        catch { _apm.Dispose(); throw; }
    }

    /// <summary>Whether the native library can be loaded here; if not, why. The first answer is remembered.</summary>
    public static bool IsAvailable(out string? reason)
    {
        lock (s_probeGate)
        {
            if (!s_probed)
            {
                s_probed = true;
                try { using var probe = new WebRtcVoiceProcessor(new VoiceProcessing()); }
                catch (Exception ex) { s_unavailable = Describe(ex); }
            }
            reason = s_unavailable;
            return s_unavailable == null;
        }
    }

    /// <summary>Whether RNNoise's native library can be loaded here; if not, why. The first answer is remembered.</summary>
    public static bool IsRnnoiseAvailable(out string? reason) => RnnoiseDenoiser.IsAvailable(out reason);

    public static bool TryCreate(VoiceProcessing settings, out WebRtcVoiceProcessor? processor, out string? error)
    {
        processor = null;
        if (!IsAvailable(out error)) return false;
        try
        {
            processor = new WebRtcVoiceProcessor(settings);
            return true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            return false;
        }
    }

    // Loading a native library fails in several ways, none of them worth telling apart to the person using the app.
    private static string Describe(Exception ex) => ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException
        ? "the audio processing library could not be loaded on this system (" + (ex.InnerException ?? ex).Message + ")"
        : ex.Message;

    /// <summary>Changes what is cleaned while running.</summary>
    public void Reconfigure(VoiceProcessing settings)
    {
        string? problem = null;
        bool rnnoise = settings.NoiseRemoval && IsRnnoiseAvailable(out problem);
        RnnoiseProblem = settings.NoiseRemoval && !rnnoise ? problem : null;
        lock (_denoiseGate)
        {
            if (rnnoise && _remover == null)
            {
                var remover = new NoiseRemover();
                remover.AdvancedFailed += why => AdvancedFailed?.Invoke(why);
                Volatile.Write(ref _remover, remover);
            }
            else if (!rnnoise && _remover != null) { _remover.Dispose(); Volatile.Write(ref _remover, null); }
            if (_remover != null) _remover.Advanced = settings.Advanced;
        }

        using var config = new ApmConfig();
        config.SetEchoCanceller(settings.EchoCancellation, false);
        // RNNoise works on what the echo canceller leaves. WebRTC's own noise suppression is only for when RNNoise cannot be loaded (the two are not stacked).
        config.SetNoiseSuppression(settings.NoiseRemoval && !rnnoise, NoiseSuppressionLevel.Moderate);
        // Automatic volume is not done here: the old gain controller made quiet breathing swell between words with open microphones,
        // and the newer one, switched on through this wrapper, was measured to change nothing at all (the wrapper offers no settings
        // for it). The library's own SpeechLeveler does it instead, for the microphone and for each person heard.
        config.SetGainController1(false, GainControlMode.AdaptiveDigital, 3, 9, true);
        config.SetGainController2(false);
        config.SetHighPassFilter(true);

        _life.EnterReadLock();
        try
        {
            if (_disposed) return;
            var error = _apm.ApplyConfig(config);
            if (error != ApmError.NoError) throw new InvalidOperationException("Audio processing refused its settings: " + error);
            _echo = settings.EchoCancellation;
        }
        finally { _life.ExitReadLock(); }
    }

    public void ProcessCapture(Span<float> frame)
    {
        if (frame.Length % Chunk != 0) throw new ArgumentException($"A frame must be a multiple of {Chunk} samples (10 ms).", nameof(frame));
        _life.EnterReadLock();
        try
        {
            if (_disposed) return;
            float? speech = null;
            for (int at = 0; at < frame.Length; at += Chunk)
            {
                var piece = frame.Slice(at, Chunk);
                piece.CopyTo(_captureIn[0]);
                var error = _apm.ProcessStream(_captureIn, _stream, _stream, _captureOut);
                if (error != ApmError.NoError) throw new InvalidOperationException("Audio processing failed: " + error);
                _captureOut[0].CopyTo(piece);
                lock (_denoiseGate)
                {
                    if (_remover is { } remover) speech = Math.Max(speech ?? 0, remover.Process(piece));
                }
            }
            _speech = speech;
        }
        finally { _life.ExitReadLock(); }
    }

    public void ProcessPlayback(ReadOnlySpan<float> played)
    {
        if (!_echo) return;
        _life.EnterReadLock();
        try
        {
            if (_disposed) return;
            while (!played.IsEmpty)
            {
                int n = Math.Min(played.Length, Chunk - _playFill);
                played[..n].CopyTo(_playIn[0].AsSpan(_playFill));
                _playFill += n;
                played = played[n..];
                if (_playFill < Chunk) continue;
                _playFill = 0;
                var error = _apm.ProcessReverseStream(_playIn, _stream, _stream, _playOut);
                if (error != ApmError.NoError) throw new InvalidOperationException("Audio processing failed: " + error);
            }
        }
        finally { _life.ExitReadLock(); }
    }

    public void Dispose()
    {
        _life.EnterWriteLock();
        try
        {
            if (_disposed) return;
            _disposed = true;
            lock (_denoiseGate) { _remover?.Dispose(); Volatile.Write(ref _remover, null); }
            _apm.Dispose();
            _stream.Dispose();
        }
        finally { _life.ExitWriteLock(); }
    }
}
