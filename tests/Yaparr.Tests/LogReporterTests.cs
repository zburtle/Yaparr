using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace Yaparr.Tests;

public sealed class LogReporterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-reports-" + Guid.NewGuid().ToString("N"));
    private bool _on = true;
    private DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly Server _server = new();
    private readonly List<string> _log = new() { "Yaparr starting" };

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Sending_logs_is_on_until_the_person_turns_it_off()
    {
        Assert.True(new Yaparr.AppCore.AppSettings().SendLogs);
        Assert.True(JsonSerializer.Deserialize<Yaparr.AppCore.AppSettings>("{}")!.SendLogs);
        var off = JsonSerializer.Serialize(new Yaparr.AppCore.AppSettings { SendLogs = false });
        Assert.False(JsonSerializer.Deserialize<Yaparr.AppCore.AppSettings>(off)!.SendLogs);
    }

    private sealed class Server : HttpMessageHandler
    {
        public HttpStatusCode Answer = HttpStatusCode.NoContent;
        public bool Unreachable;
        public readonly List<LogReport> Got = new();
        public Uri? Asked;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unreachable) throw new HttpRequestException("no network");
            Asked = request.RequestUri;
            if (Answer == HttpStatusCode.NoContent)
            {
                await using var zip = new GZipStream(await request.Content!.ReadAsStreamAsync(ct), CompressionMode.Decompress);
                Got.Add((await JsonSerializer.DeserializeAsync<LogReport>(zip, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct))!);
            }
            return new HttpResponseMessage(Answer);
        }
    }

    private LogReporter Reporter(string? server = "https://logs.example") => new(_dir, server == null ? null : new Uri(server), "desktop", "1.2.3", "TestOS",
        () => _on, () => " Sam ", () => _log, () => ["Alice", "Bo"], new HttpClient(_server), () => _now);

    [Fact]
    public async Task How_people_are_connected_goes_in_the_summary_of_every_report()
    {
        var reporter = new LogReporter(_dir, new Uri("https://logs.example"), "desktop", "1.0.0", "Windows", () => true, () => null,
            () => _log, null, new HttpClient(_server), () => _now, context: () => ["paths: 2 directly, 1 through other members"]);
        reporter.Note(LogTrigger.ConnectionFailed, "could not connect");
        Assert.True(reporter.Flush());
        await reporter.SendAsync();

        Assert.Equal(["could not connect", "paths: 2 directly, 1 through other members"], Assert.Single(_server.Got).Summary);
    }

    [Fact]
    public async Task What_happens_close_together_is_one_report()
    {
        var reporter = Reporter();
        reporter.Note(LogTrigger.CallEnded, "call: 3 minutes");
        reporter.Note(LogTrigger.AppClosed);
        Assert.True(reporter.Flush());
        Assert.False(reporter.Flush());

        Assert.Equal(0, await reporter.SendAsync());

        var report = Assert.Single(_server.Got);
        Assert.Equal([LogTrigger.CallEnded, LogTrigger.AppClosed], report.Triggers);
        Assert.Equal(["call: 3 minutes"], report.Summary);
        Assert.Equal("Sam", report.Name);
        Assert.Equal("Yaparr starting", report.Log);
        Assert.Equal("https://logs.example/v1/logs", _server.Asked!.ToString());
    }

    [Fact]
    public async Task Names_addresses_and_keys_do_not_leave()
    {
        _log.Add("watching the screen Alice's screen from 203.0.113.77, password: hunter2");
        _log.Add("Bolts are not a name");
        var reporter = Reporter();
        reporter.Note(LogTrigger.Manual, "heard alice");
        reporter.Flush("it was fine");
        await reporter.SendAsync();

        var report = Assert.Single(_server.Got);
        Assert.DoesNotContain("Alice", report.Log);
        Assert.DoesNotContain("203.0.113.77", report.Log);
        Assert.DoesNotContain("hunter2", report.Log);
        // A name too short to take out safely ("Bo") leaves other words alone.
        Assert.Contains("Bolts", report.Log);
        Assert.Equal(["heard <name>"], report.Summary);
        Assert.Equal("it was fine", report.Comment);
    }

    [Fact]
    public async Task Nothing_is_written_or_sent_while_it_is_off()
    {
        _on = false;
        var reporter = Reporter();
        reporter.Note(LogTrigger.Crash);
        Assert.False(reporter.Flush());
        await reporter.SendAsync();
        Assert.Empty(reporter.Queued());
        Assert.Empty(_server.Got);
    }

    [Fact]
    public void A_build_with_nowhere_to_send_does_nothing()
    {
        var reporter = Reporter(server: null);
        reporter.Note(LogTrigger.Crash);
        Assert.False(reporter.Available);
        Assert.False(reporter.Flush());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_report_that_cannot_be_sent_now_waits(HttpStatusCode answer)
    {
        var reporter = Reporter();
        reporter.Note(LogTrigger.CallEnded);
        reporter.Flush();
        _server.Answer = answer;
        Assert.Equal(1, await reporter.SendAsync());

        _server.Answer = HttpStatusCode.NoContent;
        Assert.Equal(0, await reporter.SendAsync());
        Assert.Single(_server.Got);
    }

    [Fact]
    public async Task With_no_network_it_waits_for_the_next_start()
    {
        _server.Unreachable = true;
        var reporter = Reporter();
        reporter.Note(LogTrigger.Crash);
        reporter.Flush();
        Assert.Equal(1, await reporter.SendAsync());

        _server.Unreachable = false;
        Assert.Equal(0, await Reporter().SendAsync());
    }

    [Fact]
    public async Task A_report_the_server_will_never_take_is_dropped()
    {
        var reporter = Reporter();
        reporter.Note(LogTrigger.Crash);
        reporter.Flush();
        _server.Answer = HttpStatusCode.RequestEntityTooLarge;
        Assert.Equal(0, await reporter.SendAsync());
    }

    [Fact]
    public void Old_and_extra_reports_are_thrown_away()
    {
        var reporter = Reporter();
        for (int i = 0; i < LogReporter.MaxQueued + 3; i++)
        {
            _now = _now.AddSeconds(1);
            reporter.Note(LogTrigger.CallEnded);
            reporter.Flush();
        }
        Assert.Equal(LogReporter.MaxQueued, reporter.Queued().Count);

        _now += LogReporter.KeepFor + TimeSpan.FromDays(1);
        reporter.Note(LogTrigger.CallEnded);
        reporter.Flush();
        Assert.Single(reporter.Queued());
    }

    [Fact]
    public void Turning_it_off_throws_away_what_was_waiting()
    {
        var reporter = Reporter();
        reporter.Note(LogTrigger.CallEnded);
        reporter.Flush();
        reporter.Discard();
        Assert.Empty(reporter.Queued());
    }

    [Fact]
    public async Task A_drop_during_a_call_goes_with_the_call()
    {
        var reporter = Reporter();
        int noted = 0;
        reporter.Noted += () => noted++;
        reporter.Observe("disconnected from abcd1234 at 203.0.113.7:5000: connection was closed by the remote peer", inCall: true);
        reporter.Observe("disconnected from abcd1234 at 203.0.113.7:5000: connection timed out", inCall: false);
        reporter.Observe("disconnected from abcd1234 at 203.0.113.7:5000: connection timed out", inCall: true);
        Assert.Equal(0, noted);

        reporter.Note(LogTrigger.CallEnded);
        reporter.Flush();
        await reporter.SendAsync();
        Assert.Equal([LogTrigger.ConnectionDropped, LogTrigger.CallEnded], Assert.Single(_server.Got).Triggers);
    }

    [Fact]
    public void A_connection_that_keeps_failing_is_reported_once_an_hour()
    {
        var reporter = Reporter();
        int noted = 0;
        reporter.Noted += () => noted++;
        const string line = "could not connect to 203.0.113.7:5000: no answer; trying again in 5s";
        reporter.Observe(line, inCall: false);
        reporter.Observe(line, inCall: false);
        Assert.Equal(1, noted);

        _now += LogReporter.ConnectionFailureEvery;
        reporter.Observe(line, inCall: false);
        Assert.Equal(2, noted);
    }
}
