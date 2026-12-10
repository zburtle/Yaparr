namespace Yaparr.Voice;

/// <summary>
/// Takes short, sharp clicks out of the microphone: keyboard keys, mouse buttons and the like. RNNoise turns typing down
/// but lets the sharp start of a loud key through, so this runs before it. It works on 1 ms blocks and calls something a
/// click when four things are true, which tell recorded keys and mice apart from recorded speech:
/// <list type="bullet">
/// <item>the part above 3 kHz jumps by <see cref="OnsetDb"/> over what it was just before;</item>
/// <item>the sound is bright: most of it is above 3 kHz (<see cref="BrightnessDb"/>), where a voice is mostly below;</item>
/// <item>it stands <see cref="StandOutDb"/> over the 20 ms before it;</item>
/// <item>it has died down by <see cref="DecayDb"/> some 15 ms later, where a consonant runs on into its vowel.</item>
/// </list>
/// A click is turned down by <see cref="AttenuationDb"/> until it has faded, for at most 20 ms. This does not catch every
/// click: dull or long ringing ones get through.
/// <para>
/// To see how a sound goes on, the output lags the input by 22 ms (<see cref="DelaySamples"/>); the voice session adds that
/// delay only while this is switched on. Mono, 48 kHz, samples from -1 to 1, in frames that are a multiple of 1 ms
/// (48 samples). Not thread safe: it is used by the microphone's thread only.
/// </para>
/// </summary>
public sealed class ClickSuppressor
{
    public const int SampleRate = 48000;
    public const int BlockSamples = 48;                                 // 1 ms
    public const int DelaySamples = 22 * BlockSamples;                  // 22 ms of lookahead

    public const double OnsetDb = 10;                                   // the jump above 3 kHz, over the 12 ms before
    public const double BrightnessDb = -7;                              // how far under the whole sound the part above 3 kHz may be
    public const double StandOutDb = 8;                                 // over most of the 20 ms before
    public const double DecayDb = 10;                                   // how far it has fallen 12 to 18 ms after its peak
    public const float AttenuationDb = -30f;
    private const double QuietestClickDb = -55;                         // anything fainter than this is not worth taking out
    private const double TailDb = DecayDb + 6;                          // turned down until it is this far under its peak

    private const int Wait = 20;                                        // blocks after a click's first one that are needed to judge it
    private const int History = 20;                                     // blocks before it that are looked at
    private const int BlockRing = 64, SampleRing = 8192;

    private readonly float[] _samples = new float[SampleRing];
    private readonly double[] _db = new double[BlockRing];              // loudness of each block
    private readonly double[] _high = new double[BlockRing];            // and of its part above 3 kHz
    private readonly float[] _target = Enumerable.Repeat(1f, BlockRing).ToArray();   // every block passes until a click is found in it
    private readonly float _attenuation = (float)Math.Pow(10, AttenuationDb / 20);
    private long _count;                                                // samples written so far
    private long _clickEnd = -1;                                        // the last block of the last click found
    private float _gain = 1f;

    // A second order high pass at 3 kHz, to hear the bright part on its own.
    private readonly double _b0, _a1, _a2;
    private double _z1, _z2;
    private double _blockSum, _highSum;

    public ClickSuppressor()
    {
        double k = Math.Tan(Math.PI * 3000 / SampleRate);
        double norm = 1 / (1 + Math.Sqrt(2) * k + k * k);
        _b0 = norm;
        _a1 = 2 * (k * k - 1) * norm;
        _a2 = (1 - Math.Sqrt(2) * k + k * k) * norm;
    }

    /// <summary>Cleans a frame in place. The frame comes out <see cref="DelaySamples"/> later than it went in (silence at first).</summary>
    public void Process(Span<float> frame)
    {
        if (frame.Length % BlockSamples != 0) throw new ArgumentException($"A frame must be a multiple of {BlockSamples} samples (1 ms).", nameof(frame));
        for (int i = 0; i < frame.Length; i++)
        {
            long t = _count++;
            float x = frame[i];
            _samples[t % SampleRing] = x;
            double high = _b0 * x + _z1;
            _z1 = -2 * _b0 * x - _a1 * high + _z2;
            _z2 = _b0 * x - _a2 * high;
            _blockSum += (double)x * x;
            _highSum += high * high;

            if (t >= DelaySamples)
            {
                long s = t - DelaySamples;
                float target = _target[(s / BlockSamples) % BlockRing];
                // Down at once, because the start of a click is its loudest part; back up over a millisecond, so the return is not heard.
                _gain = target < _gain ? target : Math.Min(target, _gain + 1f / BlockSamples);
                frame[i] = _samples[s % SampleRing] * _gain;
            }
            else frame[i] = 0f;

            if ((t + 1) % BlockSamples == 0)
            {
                long newest = t / BlockSamples;
                int slot = (int)(newest % BlockRing);
                _db[slot] = Decibels(_blockSum / BlockSamples);
                _high[slot] = Decibels(_highSum / BlockSamples);
                _target[slot] = 1f;
                _blockSum = _highSum = 0;
                if (newest >= Wait + History) Look(newest - Wait);
            }
        }
    }

    private static double Decibels(double power) => 10 * Math.Log10(power + 1e-12);
    private double Level(long block) => _db[block % BlockRing];
    private double High(long block) => _high[block % BlockRing];

    // Whether a click starts at this block, and if so turns it down. The blocks up to Wait after it are in.
    private void Look(long start)
    {
        if (start <= _clickEnd || Level(start) < QuietestClickDb) return;

        double highBefore = double.MinValue;
        for (long b = start - 13; b < start - 1; b++) highBefore = Math.Max(highBefore, High(b));
        if (High(start) - highBefore < OnsetDb) return;

        long peak = start;
        double highPeak = High(start);
        for (long b = start + 1; b < start + 4; b++)
        {
            if (Level(b) > Level(peak)) peak = b;
            highPeak = Math.Max(highPeak, High(b));
        }
        double loudest = Level(peak);
        if (highPeak - loudest < BrightnessDb) return;

        double after = 0;
        for (long b = peak + 12; b < peak + 18; b++) after += Math.Pow(10, Level(b) / 10);
        if (loudest - Decibels(after / 6) < DecayDb) return;

        // Most of what came before: the level that seven in ten of those blocks are under.
        Span<double> before = stackalloc double[History - 1];
        for (int j = 0; j < before.Length; j++) before[j] = Level(start - History + j);
        before.Sort();
        double rank = 0.7 * (before.Length - 1);
        int low = (int)rank;
        double usual = before[low] + (rank - low) * (before[low + 1] - before[low]);
        if (loudest - usual < StandOutDb) return;

        long end = peak + 1;
        while (end < start + Wait && Level(end) > loudest - TailDb) end++;
        // From a block early, for the start of the click that did not yet show in the loudness.
        for (long b = start - 1; b <= end; b++) _target[b % BlockRing] = _attenuation;
        _clickEnd = end;
    }
}
