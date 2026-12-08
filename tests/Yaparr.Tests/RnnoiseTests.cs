using Yaparr.Voice;
using Yaparr.Voice.Rnnoise;

namespace Yaparr.Tests;

// RNNoise on its own, as the phone app uses it (after Android's echo cancellation) and the computer app when WebRTC's library cannot load.
public class RnnoiseTests
{
    private const int Rate = 48000, Frame = VoiceSession.FrameSamples;

    private static float[] Hiss(int seconds, double level, int seed)
    {
        var rng = new Random(seed);
        var x = new float[Rate * seconds];
        for (int i = 0; i < x.Length; i++) x[i] = (float)(level * (rng.NextDouble() * 2 - 1));
        return x;
    }

    private static double Rms(float[] x, int from, int to)
    {
        double sum = 0;
        for (int i = from; i < to; i++) sum += x[i] * (double)x[i];
        return Math.Sqrt(sum / (to - from));
    }

    [Fact]
    public void The_library_built_for_Yaparr_loads_here()
    {
        Assert.True(RnnoiseDenoiser.IsAvailable(out var reason), reason);
    }

    [Fact]
    public void On_its_own_it_takes_hiss_out_and_says_it_is_not_speech()
    {
        Assert.True(RnnoiseVoiceProcessor.TryCreate(out var processor, out var error), error);
        using var _ = processor;
        var hiss = Hiss(5, 0.03, 7);
        var cleaned = (float[])hiss.Clone();
        for (int at = 0; at + Frame <= cleaned.Length; at += Frame)
        {
            processor!.ProcessCapture(cleaned.AsSpan(at, Frame));
            Assert.InRange(processor.SpeechProbability!.Value, 0f, 1f);
        }
        double db = 20 * Math.Log10(Rms(cleaned, 2 * Rate, 5 * Rate) / Rms(hiss, 2 * Rate, 5 * Rate));
        Assert.True(db < -10, $"hiss only came down {-db:0} dB");
        Assert.True(processor!.SpeechProbability < VoiceSession.SpeechThreshold);
        Assert.All(cleaned, v => Assert.True(float.IsFinite(v)));
    }

    [Fact]
    public void A_piece_of_the_wrong_size_is_refused_and_a_disposed_one_does_nothing()
    {
        using var denoiser = new RnnoiseDenoiser();
        Assert.Throws<ArgumentException>(() => denoiser.Process(new float[100]));

        Assert.True(RnnoiseVoiceProcessor.TryCreate(out var processor, out var error), error);
        Assert.Throws<ArgumentException>(() => processor!.ProcessCapture(new float[100]));
        processor!.Dispose();
        processor.Dispose();
        var frame = Hiss(1, 0.05, 3).AsSpan(0, Frame).ToArray();
        var before = frame.ToArray();
        processor.ProcessCapture(frame);
        Assert.Equal(before, frame);
    }
}
