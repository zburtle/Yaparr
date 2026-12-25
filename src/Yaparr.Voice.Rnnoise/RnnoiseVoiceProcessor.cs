namespace Yaparr.Voice.Rnnoise;

/// <summary>
/// Noise removal alone (<see cref="NoiseRemover"/>: RNNoise, or DeepFilterNet3 when advanced noise suppression is on) as the <see cref="VoiceSession.Processor"/>: it takes noise out of the microphone and says how likely each frame is
/// speech, for voice activation. It does no echo cancellation; the phone app uses it after Android's own echo cancellation.
/// Create it with <see cref="TryCreate"/>, which says why when the library cannot be loaded.
/// </summary>
public sealed class RnnoiseVoiceProcessor : IVoiceProcessor
{
    private readonly object _gate = new();
    private readonly NoiseRemover _remover;
    private float? _speech;
    private bool _disposed;

    private RnnoiseVoiceProcessor(NoiseRemover remover) => _remover = remover;

    /// <summary>Whether DeepFilterNet3 does the cleaning (<see cref="NoiseRemover.Advanced"/>). Can be changed while running.</summary>
    public bool Advanced { get => _remover.Advanced; set => _remover.Advanced = value; }

    /// <summary>See <see cref="NoiseRemover.AdvancedFailed"/>.</summary>
    public event Action<string>? AdvancedFailed { add => _remover.AdvancedFailed += value; remove => _remover.AdvancedFailed -= value; }

    public bool RemovesClicks => _remover.IsAdvancedRunning;

    /// <summary>With RNNoise; set <see cref="Advanced"/> for DeepFilterNet3.</summary>
    public static bool TryCreate(out RnnoiseVoiceProcessor? processor, out string? error)
    {
        processor = null;
        if (!RnnoiseDenoiser.IsAvailable(out error)) return false;
        try
        {
            processor = new RnnoiseVoiceProcessor(new NoiseRemover());
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public float? SpeechProbability => _speech;

    public void ProcessCapture(Span<float> frame)
    {
        if (frame.Length % RnnoiseDenoiser.FrameSize != 0)
            throw new ArgumentException($"A frame must be a multiple of {RnnoiseDenoiser.FrameSize} samples (10 ms).", nameof(frame));
        lock (_gate)
        {
            if (_disposed) return;
            float speech = 0;
            for (int at = 0; at < frame.Length; at += RnnoiseDenoiser.FrameSize)
                speech = Math.Max(speech, _remover.Process(frame.Slice(at, RnnoiseDenoiser.FrameSize)));
            _speech = speech;
        }
    }

    public void ProcessPlayback(ReadOnlySpan<float> played) { }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _remover.Dispose();
        }
    }
}
