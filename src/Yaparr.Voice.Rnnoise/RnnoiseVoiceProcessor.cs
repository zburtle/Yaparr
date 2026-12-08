namespace Yaparr.Voice.Rnnoise;

/// <summary>
/// RNNoise alone as the <see cref="VoiceSession.Processor"/>: it takes noise out of the microphone and says how likely each frame is
/// speech, for voice activation. It does no echo cancellation; the phone app uses it after Android's own echo cancellation.
/// Create it with <see cref="TryCreate"/>, which says why when the library cannot be loaded.
/// </summary>
public sealed class RnnoiseVoiceProcessor : IVoiceProcessor
{
    private readonly object _gate = new();
    private RnnoiseDenoiser? _denoiser;
    private float? _speech;

    private RnnoiseVoiceProcessor(RnnoiseDenoiser denoiser) => _denoiser = denoiser;

    public static bool TryCreate(out RnnoiseVoiceProcessor? processor, out string? error)
    {
        processor = null;
        if (!RnnoiseDenoiser.IsAvailable(out error)) return false;
        try
        {
            processor = new RnnoiseVoiceProcessor(new RnnoiseDenoiser());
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
            if (_denoiser is not { } denoiser) return;
            float speech = 0;
            for (int at = 0; at < frame.Length; at += RnnoiseDenoiser.FrameSize)
                speech = Math.Max(speech, denoiser.Process(frame.Slice(at, RnnoiseDenoiser.FrameSize)));
            _speech = speech;
        }
    }

    public void ProcessPlayback(ReadOnlySpan<float> played) { }

    public void Dispose()
    {
        lock (_gate)
        {
            _denoiser?.Dispose();
            _denoiser = null;
        }
    }
}
