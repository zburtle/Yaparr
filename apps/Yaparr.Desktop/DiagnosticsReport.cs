using System.Runtime.InteropServices;
using System.Text;
using Yaparr.Chat;
using Yaparr.Diagnostics;

namespace Yaparr.Desktop;

/// <summary>
/// Everything a bug report needs in one block of text: the version, the system, how the network looks, how each person is reached
/// and the end of the log. Names of people and rooms are left out, ids and addresses are shortened and keys and passwords removed.
/// </summary>
public static class DiagnosticsReport
{
    private const int LogLines = 300;

    public static async Task<string> BuildAsync(ChatNode node, AppSettings settings, FileLog log, string dataDirectory, Yaparr.Voice.VoiceSession? voice = null, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        void Line(string line = "") => text.AppendLine(line);

        Line($"Yaparr {Updater.CurrentVersion}");
        Line($"When: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Line($"System: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), {RuntimeInformation.FrameworkDescription}");
        Line($"Running for: {FormatSpan(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime)}");
        Line();

        // The check looks at the network again, so it runs first and the lines above it are read afterwards.
        NetworkCheckReport? report = null;
        string? checkProblem = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            report = await node.CheckNetworkAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { checkProblem = "The check did not finish in 20 seconds."; }
        catch (Exception ex) when (ex is not OperationCanceledException) { checkProblem = "The check failed: " + ex.Message; }

        var traversal = TraversalOptions.Load(Path.Combine(dataDirectory, "network.json"));
        var status = node.NetworkStatus;
        Line("Network");
        Line($"  Local UDP port: {node.LocalPort}");
        Line($"  Reachable by others: {(status.Reachable ? "yes" : "no")}");
        Line($"  {Scrub(status.Describe())}");
        Line($"  VPN: {node.VpnState}");
        Line($"  Settings: network checks {OnOff(traversal.Enabled)}, port mapping {OnOff(traversal.PortMapping)}, local discovery {OnOff(traversal.LocalDiscovery)}, "
             + $"TURN relay {(traversal.Turn is { Server.Length: > 0 } turn ? (turn.Enabled ? "on" : "set up but off") : "not set up")}");
        var relay = node.RelayStats;
        Line($"  Upload speed: {(node.MeasuredUploadBytesPerSecond is { } up ? $"about {up * 8 / 1_000_000.0:0.0} Mbit/s (passing on {node.RelayForwardKilobytes} KB/s of streams)" : "not measured yet")}");
        var paths = node.GetConnectionPaths();
        Line($"  Reached now: {paths.Describe()}; made since start: {paths.MadeDirect} direct, {paths.MadeViaMember} through members, {paths.MadeViaServer} through the shared server; "
             + $"{paths.MovedOffServer} moved off the server, standby took over {paths.StandbyTookOver}x; "
             + $"strict routers tried to meet {paths.PortPunchesTried}x, {paths.PortPunchesWorked} worked");
        Line($"  Post-quantum keys (ML-KEM): {paths.PostQuantum} of {paths.Total} connections (the others run an older version)");
        Line($"  Helps others connect: {(node.IsRelayCapable ? "yes" : "no")}; forwarded {relay.ForwardedFrames} frames ({relay.ForwardedBytes / 1024} KB), dropped {relay.DroppedFrames}, {relay.ActivePairs} active");
        Line();

        Line("Connection check");
        if (report != null)
        {
            foreach (var item in report.Items) Line($"  [{item.Level}] {item.Title}: {Scrub(item.Detail)}");
            Line($"  {report.Summary}");
        }
        else Line("  " + checkProblem);
        Line();

        var peers = node.ConnectedPeers.OrderBy(p => p.Id.Value).ToList();
        Line($"People connected: {peers.Count}");
        foreach (var peer in peers) Line($"  {peer.Id.Short}  {node.GetLink(peer.Id)}  post-quantum identity: {peer.PostQuantumIdentity}");
        Line($"Rooms: {node.Rooms.Count}");
        Line();

        Line("Network health (what each connection looks like to Yaparr)");
        var health = node.GetNetworkHealth(p => voice != null && voice.HeardFrom.Contains(p) && voice.Quality(p) is { Received: > 0 } q ? q.LossRate : null);
        if (health.Count == 0) Line("  nobody connected");
        foreach (var (h, d) in health) Line($"  {h.Id.Short}  {h.Link}  [{d.Level}] {d.Text}  (can relay: {h.RelaysForOthers?.ToString().ToLowerInvariant() ?? "unknown"}; fix: {d.Fix})");
        foreach (var room in node.Rooms)
            if (node.GetRoomGraph(room.RoomId) is { IsSplit: true } graph) Line($"  Room {room.Name}: {graph.Describe()}");
        Line();

        Line("Voice");
        Line($"  Microphone: {settings.VoiceInput ?? "default"}; speakers: {settings.VoiceOutput ?? "default"}");
        Line($"  Voice quality {Yaparr.Voice.VoiceSession.NormalizeBitrate(settings.VoiceBitrateKbps)} kbit/s, echo cancellation {OnOff(settings.VoiceEchoCancellation)}, background noise removal {OnOff(settings.VoiceNoiseRemoval)}, advanced noise suppression {OnOff(settings.UsesAdvancedNoiseSuppression)}, click suppression {OnOff(settings.VoiceClickSuppression)}, automatic volume {OnOff(settings.VoiceAutomaticVolume)}, leveling people {OnOff(settings.VoiceLevelSpeakers)}, {(settings.VoiceAlwaysOn ? "always sending" : "sending when talking")}");
        Line();

        if (voice != null)
        {
            Line("Voice quality (this call so far)");
            foreach (var peer in voice.HeardFrom.OrderBy(p => p.Value, StringComparer.Ordinal))
            {
                var q = voice.Quality(peer);
                Line($"  {peer.Short}: {q.Received} packets, {q.Lost} made up ({q.LossRate * 100:0.0}%), {q.Underruns} gaps, {q.BufferMs} ms held back, {node.GetLink(peer)}");
            }
            Line();
        }

        Line("Connections that dropped (the last 3 hours of the log)");
        var drops = log.Tail(30000).Where(l => l.Contains(" disconnected from ") && DateTime.TryParse(l.AsSpan(0, Math.Min(23, l.Length)), out var at) && at > DateTime.Now.AddHours(-3))
            .Select(l => System.Text.RegularExpressions.Regex.Match(l, @"disconnected from (\S+) at \S+: connection (.*)$"))
            .Where(m => m.Success).GroupBy(m => m.Groups[1].Value).OrderByDescending(g => g.Count()).ToList();
        if (drops.Count == 0) Line("  none");
        foreach (var g in drops) Line($"  {g.Key}: {g.Count()} times ({string.Join(", ", g.GroupBy(m => m.Groups[2].Value).Select(r => r.Key + " x" + r.Count()))})");
        Line();

        var tail = log.Tail(LogLines);
        Line($"Log (last {tail.Count} lines, addresses shortened)");
        foreach (var line in tail) Line("  " + Scrub(line));

        return HidePerson(text.ToString());
    }

    internal static string Scrub(string line) => LogScrubber.Scrub(line);

    // The Windows user name is in every path the log mentions.
    internal static string HidePerson(string text)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3) text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        if (Environment.UserName.Length >= 3) text = text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static string OnOff(bool on) => on ? "on" : "off";

    private static string FormatSpan(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{Math.Max(0, (int)span.TotalMinutes)} min";
}
