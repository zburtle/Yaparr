using System.Text.Json;
using Yaparr.AppCore;
using Yaparr.Discovery;
using Yaparr.Voice;
using Yaparr.Voice.DeepFilter;
using Yaparr.Voice.Rnnoise;

namespace Yaparr.Tests;

// Advanced noise suppression: DeepFilterNet3 for the sound, RNNoise until it is ready, when it cannot run, and to say what is speech.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class AdvancedNoiseTests
{
    private const int Rate = 48000, Piece = NoiseRemover.FrameSize;

    private static float[] Hiss(int pieces, double level, int seed)
    {
        var random = new Random(seed);
        var x = new float[pieces * Piece];
        for (int i = 0; i < x.Length; i++) x[i] = (float)((random.NextDouble() * 2 - 1) * level);
        return x;
    }

    private static double Db(ReadOnlySpan<float> x)
    {
        double sum = 0;
        foreach (var v in x) sum += v * v;
        return 10 * Math.Log10(sum / x.Length + 1e-12);
    }

    // There is no library for a Mac yet; everywhere else a missing one is a mistake.
    private static bool NoLibraryYet()
    {
        bool available = DeepFilterDenoiser.IsAvailable(out var reason);
        Assert.True(available || OperatingSystem.IsMacOS(), reason);
        return !available;
    }

    [Fact]
    public void DeepFilterNet_takes_noise_out()
    {
        if (NoLibraryYet()) return;
        using var denoiser = new DeepFilterDenoiser();
        var x = Hiss(200, 0.1, 1);
        double before = Db(x.AsSpan(100 * Piece));
        for (int i = 0; i < x.Length; i += Piece) Assert.True(denoiser.Process(x.AsSpan(i, Piece)));
        double after = Db(x.AsSpan(100 * Piece));
        Assert.True(before - after > 20, $"noise came down {before - after:0.0} dB");
    }

    [Fact]
    public async Task RNNoise_cleans_until_the_model_is_read_and_again_after_switching_off()
    {
        if (NoLibraryYet()) return;
        using var remover = new NoiseRemover();
        Assert.False(remover.IsAdvancedRunning);
        var failed = new List<string>();
        remover.AdvancedFailed += failed.Add;

        remover.Advanced = true;
        remover.Process(new float[Piece]);
        await TestUtil.WaitFor(() => remover.IsAdvancedRunning, 30_000);
        Assert.InRange(remover.Process(Hiss(1, 0.1, 2)), 0f, 1f);

        remover.Advanced = false;
        Assert.False(remover.IsAdvancedRunning);
        remover.Process(new float[Piece]);

        // Off before the model is read: it must not come on afterwards.
        remover.Advanced = true;
        remover.Advanced = false;
        await Task.Delay(1500);
        Assert.False(remover.IsAdvancedRunning);
        Assert.Empty(failed);
    }

    [Fact]
    public async Task Letting_go_while_the_model_is_read_or_in_use_is_safe()
    {
        if (NoLibraryYet()) return;
        new NoiseRemover(advanced: true).Dispose();
        var remover = new NoiseRemover(advanced: true);
        await TestUtil.WaitFor(() => remover.IsAdvancedRunning, 30_000);
        remover.Dispose();
        Assert.False(remover.IsAdvancedRunning);
        Assert.Equal(0, remover.Process(new float[Piece]));
    }

    [Fact]
    public void A_device_that_cannot_keep_up_is_noticed_but_one_slow_moment_is_not()
    {
        var load = new NoiseRemover.Load();
        bool Seconds(int seconds, double milliseconds)
        {
            bool slow = false;
            for (int i = 0; i < seconds * 100; i++) slow |= load.IsTooSlow(milliseconds);
            return slow;
        }
        Assert.False(Seconds(20, 2));
        Assert.False(Seconds(2, 9));
        Assert.False(Seconds(1, 2));
        Assert.False(Seconds(2, 9));
        Assert.True(Seconds(1, 9));
    }

    [Fact]
    public async Task The_processor_says_it_removes_clicks_only_while_DeepFilterNet_runs()
    {
        if (NoLibraryYet()) return;
        Assert.True(RnnoiseVoiceProcessor.TryCreate(out var processor, out var error), error);
        using (processor)
        {
            Assert.False(processor!.RemovesClicks);
            processor.Advanced = true;
            await TestUtil.WaitFor(() => processor.RemovesClicks, 30_000);
            processor.ProcessCapture(new float[VoiceSession.FrameSamples]);
            Assert.NotNull(processor.SpeechProbability);
            processor.Advanced = false;
            Assert.False(processor.RemovesClicks);
        }
    }

    // What comes to the processor: the click remover holds everything back 22 ms, so a loud frame arrives whole only when it is left out.
    private sealed class Listening(bool removesClicks) : IVoiceProcessor
    {
        public float First;
        public bool RemovesClicks => removesClicks;
        public void ProcessCapture(Span<float> frame) { if (First == 0) First = frame[^1] == 0 ? -1 : 1; }
        public void ProcessPlayback(ReadOnlySpan<float> played) { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true, 1f)]
    [InlineData(false, -1f)]
    public async Task The_click_remover_is_left_out_when_the_processor_removes_clicks(bool removesClicks, float expected)
    {
        using var node = TestUtil.NewNode(new InMemoryDiscoveryHub(), "alice");
        var room = await node.JoinRoomAsync("Lobby");
        using var voice = room.JoinVoice();
        var processor = new Listening(removesClicks);
        voice.ClickSuppression = true;
        voice.Processor = processor;
        var sound = new float[VoiceSession.FrameSamples];
        Array.Fill(sound, 0.2f);
        voice.PushCapture(sound);
        await TestUtil.WaitFor(() => processor.First != 0);
        Assert.Equal(expected, processor.First);
    }

    [Fact]
    public void It_is_on_for_a_computer_until_someone_chooses()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{}")!;
        Assert.Null(settings.VoiceAdvancedNoiseSuppression);
        Assert.True(settings.UsesAdvancedNoiseSuppression);

        settings.VoiceAdvancedNoiseSuppression = false;
        var saved = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.False(saved.UsesAdvancedNoiseSuppression);
    }
}
