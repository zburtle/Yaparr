using Yaparr.Chat;

namespace Yaparr.AndroidApp;

/// <summary>A sound file read in full, from which a person picks the part (up to <see cref="SoundClip.MaxSeconds"/> seconds) that becomes the sound.</summary>
public sealed record SoundDraft(float[] Samples, int Rate, int Channels)
{
    public double Seconds => (double)Samples.Length / Channels / Rate;

    /// <summary>How late in the file the kept part can start.</summary>
    public double LatestStart => Math.Max(0, Seconds - SoundClip.MaxSeconds);

    /// <summary>The part from <paramref name="start"/> seconds on, at most <see cref="SoundClip.MaxSeconds"/> long. Throws <see cref="ArgumentException"/> with a message for the person.</summary>
    public SoundClip Clip(double start)
    {
        start = Math.Clamp(start, 0, LatestStart);
        int first = (int)(start * Rate) * Channels;
        int count = (int)(Math.Min(SoundClip.MaxSeconds, Seconds - start) * Rate) * Channels;
        count = Math.Min(count, Samples.Length - first);
        return SoundClip.FromPcm(Samples.AsSpan(first, count), Rate, Channels);
    }
}
