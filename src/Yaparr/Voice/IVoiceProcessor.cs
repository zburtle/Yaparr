namespace Yaparr.Voice;

/// <summary>
/// Cleans up your microphone before it is sent: echo cancellation, noise suppression and the like. The library has no
/// signal processing of its own; an app hands one to <see cref="VoiceSession.Processor"/>. Everything is mono, 48 kHz,
/// samples from -1 to 1. The two methods are called from different threads (the microphone's and the speakers').
/// </summary>
public interface IVoiceProcessor : IDisposable
{
    /// <summary>Cleans one microphone frame (<see cref="VoiceSession.FrameSamples"/> samples, 20 ms) in place.</summary>
    void ProcessCapture(Span<float> frame);

    /// <summary>
    /// Says what has just been given to the speakers, in blocks of any size. Echo cancellation needs this to
    /// recognise your own speakers in the microphone.
    /// </summary>
    void ProcessPlayback(ReadOnlySpan<float> played);

    /// <summary>
    /// How likely the frame last given to <see cref="ProcessCapture"/> was speech, from 0 to 1, or null when this processor does not
    /// judge that. Voice activation sends only frames that are loud enough and, when this says, are speech; so a loud keyboard or a door
    /// does not open the microphone. Read on the microphone's thread, right after <see cref="ProcessCapture"/>.
    /// </summary>
    float? SpeechProbability => null;

    /// <summary>
    /// This processor takes keyboard and mouse clicks out itself, so the session leaves its <see cref="ClickSuppressor"/> (and the delay that adds) out,
    /// whatever <see cref="VoiceSession.ClickSuppression"/> says. Asked before every frame, on the microphone's thread; it may change while running.
    /// </summary>
    bool RemovesClicks => false;
}
