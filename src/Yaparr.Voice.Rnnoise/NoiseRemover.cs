using System.Diagnostics;
using Yaparr.Voice.DeepFilter;

namespace Yaparr.Voice.Rnnoise;

/// <summary>
/// Takes noise out of the microphone, in pieces of 10 ms, and says how likely each is speech. With <see cref="Advanced"/> off that is RNNoise. With it on,
/// DeepFilterNet3 cleans the sound (<see cref="DeepFilterDenoiser"/>) and RNNoise only judges what is left. Reading DeepFilterNet's model takes a moment, so it is
/// done in the background and RNNoise cleans until it is ready. RNNoise also takes over again, for as long as this lives or until
/// <see cref="Advanced"/> is switched off and on, when DeepFilterNet cannot start, fails, or this device cannot keep up with it.
/// </summary>
public sealed class NoiseRemover : IDisposable
{
    /// <summary>The samples in one piece: 10 ms at 48 kHz.</summary>
    public const int FrameSize = RnnoiseDenoiser.FrameSize;

    // Too slow: this share of the time there is, over a second, this many seconds running.
    internal const double SlowShare = 0.6;
    internal const int SlowSeconds = 3;
    private const int PiecesPerSecond = 48000 / FrameSize;

    private readonly object _gate = new();
    private readonly float[] _judged = new float[FrameSize];
    private readonly Load _load = new();
    private RnnoiseDenoiser? _rnnoise;
    private DeepFilterDenoiser? _deep;
    private bool _advanced, _disposed;
    private int _wanted;               // goes up with every change, so that a model that was read for an earlier one is let go

    /// <summary>RNNoise must load here (<see cref="RnnoiseDenoiser.IsAvailable"/>).</summary>
    public NoiseRemover(bool advanced = false)
    {
        _rnnoise = new RnnoiseDenoiser();
        Advanced = advanced;
    }

    /// <summary>DeepFilterNet was asked for and is not used (any more), and why. Raised on another thread.</summary>
    public event Action<string>? AdvancedFailed;

    /// <summary>Whether DeepFilterNet is asked for. It is in use a moment later: <see cref="IsAdvancedRunning"/>.</summary>
    public bool Advanced
    {
        get { lock (_gate) return _advanced; }
        set
        {
            int wanted;
            lock (_gate)
            {
                if (_disposed || value == _advanced) return;
                _advanced = value;
                wanted = ++_wanted;
                if (!value) { LetGo(); return; }
            }
            Task.Run(() => Start(wanted));
        }
    }

    /// <summary>DeepFilterNet cleans the sound now.</summary>
    public bool IsAdvancedRunning => Volatile.Read(ref _deep) != null;

    private void Start(int wanted)
    {
        DeepFilterDenoiser? made = null;
        string? problem;
        try
        {
            if (DeepFilterDenoiser.IsAvailable(out problem)) made = new DeepFilterDenoiser();
        }
        catch (Exception ex) { problem = ex.Message; }
        lock (_gate)
        {
            if (_disposed || wanted != _wanted) { made?.Dispose(); return; }
            _load.Clear();
            Volatile.Write(ref _deep, made);
        }
        if (made == null) AdvancedFailed?.Invoke(problem ?? "it could not start");
    }

    // Under the gate.
    private void LetGo()
    {
        _deep?.Dispose();
        Volatile.Write(ref _deep, null);
    }

    /// <summary>Cleans one piece of exactly <see cref="FrameSize"/> samples (-1 to 1) in place; returns how likely it is speech, from 0 to 1.</summary>
    public float Process(Span<float> piece)
    {
        string? problem = null;
        float speech;
        lock (_gate)
        {
            if (_rnnoise is not { } rnnoise) return 0;
            if (_deep is { } deep)
            {
                long started = Stopwatch.GetTimestamp();
                if (!deep.Process(piece)) problem = "it stopped working";
                else if (_load.IsTooSlow(Stopwatch.GetElapsedTime(started).TotalMilliseconds)) problem = "this device is too slow for it";
                if (problem != null) LetGo();
                piece.CopyTo(_judged);
                speech = rnnoise.Process(_judged);
            }
            else speech = rnnoise.Process(piece);
        }
        if (problem != null && AdvancedFailed is { } failed) Task.Run(() => failed(problem));
        return speech;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            LetGo();
            _rnnoise?.Dispose();
            _rnnoise = null;
        }
    }

    /// <summary>Whether cleaning takes so much of the time there is that the microphone would fall behind. A single slow second (the computer was busy) does not count.</summary>
    internal sealed class Load
    {
        private double _spent;
        private int _pieces, _slow;

        public void Clear() => (_spent, _pieces, _slow) = (0, 0, 0);

        public bool IsTooSlow(double milliseconds)
        {
            _spent += milliseconds;
            if (++_pieces < PiecesPerSecond) return false;
            _slow = _spent > SlowShare * 1000 ? _slow + 1 : 0;
            (_spent, _pieces) = (0, 0);
            return _slow >= SlowSeconds;
        }
    }
}
