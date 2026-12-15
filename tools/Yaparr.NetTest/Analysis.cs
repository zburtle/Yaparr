using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>Everything one agent printed, with its last summary line picked out.</summary>
internal sealed class NodeResult
{
    public NodeResult(NodeSpec spec) => Spec = spec;

    public NodeSpec Spec { get; }
    public string Name => Spec.Name;
    public string Role => Spec.Role;
    public List<JsonElement> Lines { get; } = new();
    public List<string> Raw { get; } = new();

    /// <summary>The scenario ended this node on purpose (kill), so it has no summary and that is fine.</summary>
    public bool Killed { get; set; }
    public int ExitCode { get; set; }

    public string? Id => Lines.FirstOrDefault(l => Type(l) == "hello") is { ValueKind: JsonValueKind.Object } h ? h.GetProperty("id").GetString() : null;
    public JsonElement? Summary => Lines.LastOrDefault(l => Type(l) == "summary") is { ValueKind: JsonValueKind.Object } s ? s : null;
    public string? Error => Lines.LastOrDefault(l => Type(l) == "error") is { ValueKind: JsonValueKind.Object } e ? e.GetProperty("message").GetString() : null;
    public bool Failed => !Killed && (Summary == null || Error != null);

    public void Add(string line)
    {
        Raw.Add(line);
        try { using var doc = JsonDocument.Parse(line); Lines.Add(doc.RootElement.Clone()); }
        catch (JsonException) { }
    }

    private static string? Type(JsonElement e) => e.TryGetProperty("type", out var t) ? t.GetString() : null;

    /// <summary>The last once-a-second record it printed at or before <paramref name="time"/> (the machine's clock, unix milliseconds); null if there is none.</summary>
    public JsonElement? StatAt(long time) =>
        Lines.LastOrDefault(l => Type(l) == "stat" && l.TryGetProperty("t", out var t) && t.GetInt64() <= time) is { ValueKind: JsonValueKind.Object } s ? s : null;

    public double Num(string key, double fallback = 0) =>
        Summary is { } s && s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    public bool Flag(string key) => Summary is { } s && s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    public string? Str(string key) => Summary is { } s && s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

internal sealed record AssertionResult(AssertionSpec Spec, bool Passed, string Message);

internal static class Analysis
{
    private static double Seconds(double ms) => ms / 1000.0;

    /// <summary>
    /// How far off a viewer's delay figures can be, such as "within 1 ms": half the round trip of the ping that compared its clock
    /// with the sharer's. Null if they were not compared, so that the figures are only as good as the machines' own clock sync.
    /// </summary>
    internal static string? DelayError(NodeResult n) =>
        n.Flag("clockSynced") ? $"within {Math.Max(1, Math.Ceiling(n.Num("clockRttMs") / 2)):0} ms" : null;

    private static IEnumerable<NodeResult> Viewers(IReadOnlyList<NodeResult> nodes) => nodes.Where(n => n.Role == "watch" && !n.Killed);

    private static IEnumerable<NodeResult> Pick(IReadOnlyList<NodeResult> nodes, AssertionSpec a, Func<NodeResult, bool> byDefault) =>
        a.Nodes is { Count: > 0 } names ? nodes.Where(n => names.Contains(n.Name)) : nodes.Where(byDefault);

    /// <summary>
    /// What each voice member said of the voice tree while they were all still there. They stop at about the same moment, and the tree goes with whoever
    /// leaves first (the root's leaving ends it), so what a summary says can be about a channel that is already closing. So this is the last record each
    /// printed a second or more before the first of them ended, or its summary if it has none.
    /// </summary>
    internal static Dictionary<string, JsonElement> VoiceStates(IReadOnlyList<NodeResult> nodes)
    {
        var voice = nodes.Where(n => n.Role == "voice" && !n.Killed).ToList();
        var ends = voice.Select(n => n.Summary is { } s && s.TryGetProperty("t", out var t) ? t.GetInt64() : (long?)null).OfType<long>().ToList();
        long settled = ends.Count == 0 ? long.MaxValue : ends.Min() - 1000;
        var states = new Dictionary<string, JsonElement>();
        foreach (var n in voice)
            if ((n.StatAt(settled) ?? n.Summary) is { } state) states[n.Name] = state;
        return states;
    }

    /// <summary>What one voice member did over the last <paramref name="overMs"/> while everyone was still there.</summary>
    public static VoiceMeasure Voice(NodeResult n, IReadOnlyList<NodeResult> nodes, long overMs = 30_000)
    {
        var states = VoiceStates(nodes);
        double? upload = null, cpu = null;
        if (states.TryGetValue(n.Name, out var last) && last.TryGetProperty("t", out var t1) && n.StatAt(t1.GetInt64() - overMs) is { } first)
        {
            double ms = t1.GetInt64() - first.GetProperty("t").GetInt64();
            double? Grew(string key) => last.TryGetProperty(key, out var b) && b.ValueKind == JsonValueKind.Number && first.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Number
                ? b.GetDouble() - a.GetDouble() : null;
            if (ms > 0)
            {
                upload = Grew("txBytes") * 8 / ms;           // kbit/s
                cpu = Grew("cpuMs") / ms;                    // cores
            }
        }

        // What reached it from each speaker, as "received/lost/underruns", while they were all there: the summary only lists who is left at the end.
        long received = 0, lost = 0;
        int voices = 0;
        if (states.TryGetValue(n.Name, out var s) && s.TryGetProperty("speakers", out var speakers) && speakers.ValueKind == JsonValueKind.Object)
            foreach (var p in speakers.EnumerateObject())
            {
                var parts = p.Value.GetString()!.Split('/');
                long got = long.Parse(parts[0], CultureInfo.InvariantCulture);
                if (got == 0) continue;
                voices++;
                received += got;
                lost += long.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        return new(voices, received + lost == 0 ? null : (double)lost / (received + lost), upload, cpu);
    }

    /// <summary>How many links the audio crosses from one voice member to another through the tree: up to where their branches meet, and down. Null if unknown.</summary>
    public static int? VoiceHops(IReadOnlyList<NodeResult> nodes, string from, string to)
    {
        var states = VoiceStates(nodes);
        var names = nodes.Where(n => n.Id != null).ToDictionary(n => n.Id!, n => n.Name);
        List<string>? Up(string name)
        {
            var chain = new List<string> { name };
            while (chain.Count <= nodes.Count && states.TryGetValue(chain[^1], out var s))
            {
                if (s.TryGetProperty("isRoot", out var root) && root.ValueKind == JsonValueKind.True) return chain;
                if (!s.TryGetProperty("parent", out var p) || p.GetString() is not { } id || !names.TryGetValue(id, out var parent)) return null;
                chain.Add(parent);
            }
            return null;
        }
        if (Up(from) is not { } a || Up(to) is not { } b) return null;
        for (int i = 0; i < a.Count; i++)
            if (b.IndexOf(a[i]) is var j and >= 0) return i + j;
        return null;
    }

    /// <summary>Depth of each watcher in the tree: 1 for one directly under the sharer. Zero if it never attached.</summary>
    public static Dictionary<string, int> Depths(IReadOnlyList<NodeResult> nodes)
    {
        var byId = nodes.Where(n => n.Id != null).ToDictionary(n => n.Id!, n => n);
        var sharer = nodes.FirstOrDefault(n => n.Role == "share");
        var depths = new Dictionary<string, int>();
        foreach (var v in nodes.Where(n => n.Role == "watch"))
        {
            int depth = 0;
            var cur = v;
            for (int steps = 0; steps < 64; steps++)
            {
                // The last parent it had while the stream ran; at the very end the sharer has stopped and nobody has one.
                var parent = cur.Str("lastParent") ?? cur.Str("parent");
                if (parent == null || !(cur.Num("attachedAtMs", -1) >= 0 || cur.Flag("attached"))) { depth = 0; break; }
                depth++;
                if (sharer?.Id == parent) break;
                if (!byId.TryGetValue(parent, out var next)) { depth = 0; break; }
                cur = next;
            }
            depths[v.Name] = depth;
        }
        return depths;
    }

    public static List<AssertionResult> Check(Scenario scenario, IReadOnlyList<NodeResult> nodes)
    {
        var results = new List<AssertionResult>();
        var depths = Depths(nodes);

        AssertionResult Each(AssertionSpec a, IEnumerable<NodeResult> targets, Func<NodeResult, (bool Ok, string Detail)> test, string what)
        {
            var list = targets.ToList();
            if (list.Count == 0) return new(a, false, $"{what}: no nodes to check");
            var failures = list.Select(n => (n, r: test(n))).Where(x => !x.r.Ok).ToList();
            return failures.Count == 0
                ? new(a, true, $"{what}: " + string.Join(", ", list.Select(n => $"{n.Name} {test(n).Detail}")))
                : new(a, false, $"{what}: " + string.Join("; ", failures.Select(f => $"{f.n.Name} {f.r.Detail}")));
        }

        foreach (var a in scenario.Assertions)
        {
            switch (a.Type)
            {
                case "viewersReceive":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                    {
                        double span = n.Num("span"), got = n.Num("distinct");
                        double fraction = span > 0 ? got / span : 0;
                        return (n.Flag("sawGroup") && fraction >= a.Value, $"got {got:0} of {span:0} frames ({fraction:P1})");
                    }, $"every viewer gets at least {a.Value:P0} of the frames between its first and last"));
                    break;

                case "discoveryWithin":
                    results.Add(Each(a, Pick(nodes, a, n => !n.Killed), n =>
                    {
                        double at = n.Num("firstPeerAtMs", -1);
                        return (at >= 0 && Seconds(at) <= a.Value, at >= 0 ? $"found someone after {Seconds(at):0.0} s" : "never found anyone");
                    }, $"found another member within {a.Value:0} s of starting"));
                    break;

                case "attachWithin":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                    {
                        double took = Seconds(n.Num("attachedAtMs", -1) - n.Num("groupSeenAtMs"));
                        return (n.Num("attachedAtMs", -1) >= 0 && took <= a.Value, n.Num("attachedAtMs", -1) >= 0 ? $"attached after {took:0.0} s" : "never attached");
                    }, $"attached within {a.Value:0} s of seeing the stream"));
                    break;

                case "firstFrameWithin":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                    {
                        double took = Seconds(n.Num("firstFrameAtMs", -1) - n.Num("groupSeenAtMs"));
                        return (n.Num("firstFrameAtMs", -1) >= 0 && took <= a.Value, n.Num("firstFrameAtMs", -1) >= 0 ? $"first frame after {took:0.0} s" : "no frame");
                    }, $"first frame within {a.Value:0} s of seeing the stream"));
                    break;

                case "treeDepthAtLeast":
                    {
                        int max = depths.Values.DefaultIfEmpty(0).Max();
                        results.Add(new(a, max >= a.Value, $"the tree is {max} deep (wanted at least {a.Value:0})"));
                        break;
                    }

                case "treeDepthAtMost":
                    {
                        int max = depths.Values.DefaultIfEmpty(0).Max();
                        results.Add(new(a, max <= a.Value, $"the tree is {max} deep (wanted at most {a.Value:0})"));
                        break;
                    }

                case "latencyP95Below":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                        (n.Num("latencyP95Ms") < a.Value, $"p95 {n.Num("latencyP95Ms"):0} ms ({DelayError(n) ?? "clocks not compared"})"), $"95th percentile delay below {a.Value:0} ms"));
                    break;

                case "maxFrameGapBelow":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                        (Seconds(n.Num("maxFrameGapMs")) <= a.Value, $"longest gap {Seconds(n.Num("maxFrameGapMs")):0.0} s"), $"no gap between frames longer than {a.Value:0.0} s"));
                    break;

                case "overServer":
                    results.Add(Each(a, Pick(nodes, a, _ => false), n => (n.Flag("overServer") && !n.Flag("attached"), n.Flag("overServer") ? "refused: too big for the shared server" : "was not refused"), "refused because the stream is too big for the TURN server"));
                    break;

                case "noOverServer":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n => (!n.Flag("overServer"), n.Flag("overServer") ? "was refused" : "fine"), "not refused for the TURN server"));
                    break;

                case "retransmitsAtLeast":
                    {
                        double total = nodes.Sum(n => n.Num("retransmitted"));
                        results.Add(new(a, total >= a.Value, $"{total:0} packets were sent again (wanted at least {a.Value:0})"));
                        break;
                    }

                case "natIs":
                    results.Add(Each(a, Pick(nodes, a, _ => false), n => (string.Equals(n.Str("nat"), a.Text, StringComparison.OrdinalIgnoreCase), $"reports {n.Str("nat") ?? "nothing"}"), $"detected as {a.Text}"));
                    break;

                case "relayCapable":
                    results.Add(Each(a, Pick(nodes, a, _ => false), n => (n.Flag("relayCapable") == (a.Value != 0), n.Flag("relayCapable") ? "can relay" : "cannot relay"), a.Value != 0 ? "can relay" : "cannot relay"));
                    break;

                case "parentChangesAtLeast":
                    results.Add(Each(a, Pick(nodes, a, _ => false), n => (n.Num("parentChanges") >= a.Value, $"changed parent {n.Num("parentChanges"):0} times"), $"changed parent at least {a.Value:0} times"));
                    break;

                case "streamsAtLeast":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                    {
                        double streams = n.Flag("sawGroup") ? n.Num("stream", 1) : n.Num("stream", 1) - 1;
                        return (streams >= a.Value, $"saw {streams:0}");
                    }, $"watched at least {a.Value:0} streams one after another"));
                    break;

                case "resumeWithin":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "watch" && !n.Killed), n =>
                    {
                        double took = n.Num("resumedAfterMs", -1);
                        return (took >= 0 && Seconds(took) <= a.Value, took >= 0 ? $"video again after {Seconds(took):0.0} s" : "no video from a second stream");
                    }, $"video again within {a.Value:0} s of the last frame of the stream before"));
                    break;

                case "voiceHeard":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "voice" && !n.Killed), n =>
                        (n.Num("heardFrames") >= a.Value, $"heard sound in {n.Num("heardFrames"):0} frames"), $"heard at least {a.Value:0} frames of sound"));
                    break;

                case "voiceAllHeard":
                    {
                        int speakers = nodes.Count(n => n.Role == "voice" && n.Flag("speaker"));
                        results.Add(Each(a, Pick(nodes, a, n => n.Role == "voice" && !n.Killed), n =>
                        {
                            int expected = speakers - (n.Flag("speaker") ? 1 : 0), got = Voice(n, nodes).Voices;
                            return (got >= expected, $"got {got} of {expected} voices");
                        }, "everyone gets audio from every speaker"));
                        break;
                    }

                case "voiceLossBelow":
                    {
                        // Everyone with someone to hear: a lone speaker is sent nothing.
                        int speakers = nodes.Count(n => n.Role == "voice" && n.Flag("speaker"));
                        results.Add(Each(a, Pick(nodes, a, n => n.Role == "voice" && !n.Killed && speakers > (n.Flag("speaker") ? 1 : 0)), n =>
                            Voice(n, nodes).Loss is { } loss ? (loss <= a.Value, $"lost {loss:P1}") : (false, "got no audio"), $"at most {a.Value:P0} of the voice packets are lost"));
                        break;
                    }

                case "voiceDelayBelow":
                    results.Add(Each(a, Pick(nodes, a, n => n.Role == "voice" && !n.Killed && n.Spec.Args.ContainsKey("time")), n =>
                        n.Num("delaySamples") >= 5 ? (n.Num("delayP95Ms") <= a.Value, $"{n.Num("delayP95Ms"):0} ms") : (false, $"timed only {n.Num("delaySamples"):0} beeps"),
                        $"95% of beeps are heard within {a.Value:0} ms"));
                    break;

                case "voiceTreeUsed":
                    {
                        var voice = nodes.Where(n => n.Role == "voice" && !n.Killed).ToList();
                        var states = VoiceStates(nodes);
                        int Count(string key) => voice.Count(n => states.TryGetValue(n.Name, out var s) && s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True);
                        int roots = Count("isRoot"), onTree = Count("tree");
                        results.Add(new(a, roots == 1 && onTree == voice.Count, $"{onTree} of {voice.Count} are on the voice tree, {roots} root(s)"));
                        break;
                    }

                default:
                    results.Add(new(a, false, $"unknown assertion type '{a.Type}'"));
                    break;
            }
        }

        foreach (var n in nodes.Where(n => n.Failed))
            results.Add(new(new AssertionSpec { Type = "noErrors" }, false, $"{n.Name}: {(n.Error ?? "the agent ended without a summary")} (exit code {n.ExitCode})"));
        return results;
    }
}

internal sealed record VoiceMeasure(int Voices, double? Loss, double? UploadKbps, double? Cores);

internal static class Report
{
    private static string Found(NodeResult n) =>
        n.Num("firstPeerAtMs", -1) >= 0 ? (n.Num("firstPeerAtMs") / 1000).ToString("0.0", CultureInfo.InvariantCulture) : "never";

    public static string Build(Scenario scenario, IReadOnlyList<NodeResult> nodes, IReadOnlyList<AssertionResult> checks, string runId, IReadOnlyList<string> notes)
    {
        var depths = Analysis.Depths(nodes);
        var voiceStates = Analysis.VoiceStates(nodes);
        var byId = nodes.Where(n => n.Id != null).ToDictionary(n => n.Id!, n => n.Name);
        var sb = new StringBuilder();
        sb.AppendLine($"# {scenario.Name}  ({runId})");
        if (scenario.Description.Length > 0) sb.AppendLine().AppendLine(scenario.Description);
        sb.AppendLine();
        bool pass = checks.All(c => c.Passed);
        sb.AppendLine(pass ? "**Result: PASS**" : "**Result: FAIL**").AppendLine();

        sb.AppendLine("| Node | Role | Region | NAT set / found | Found a peer s | Parent | Depth | Frames | Kept | Attach s | First frame s | Delay p50 / p95 ms | Longest gap s | Resent / recovered |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var n in nodes)
        {
            string? parentId = n.Role != "voice" ? n.Str("lastParent") ?? n.Str("parent")
                : voiceStates.TryGetValue(n.Name, out var state) && state.TryGetProperty("parent", out var up) ? up.GetString() : null;
            string parent = parentId != null && byId.TryGetValue(parentId, out var pn) ? pn : "-";
            string nat = $"{n.Spec.Nat} / {n.Str("nat") ?? "?"}{(n.Flag("relayCapable") ? " (relays)" : "")}";
            if (n.Role == "watch")
            {
                double span = n.Num("span"), got = n.Num("distinct");
                string attach = n.Num("attachedAtMs", -1) >= 0 ? ((n.Num("attachedAtMs") - n.Num("groupSeenAtMs")) / 1000).ToString("0.0", CultureInfo.InvariantCulture) : "never";
                string first = n.Num("firstFrameAtMs", -1) >= 0 ? ((n.Num("firstFrameAtMs") - n.Num("groupSeenAtMs")) / 1000).ToString("0.0", CultureInfo.InvariantCulture) : "none";
                sb.AppendLine($"| {n.Name}{(n.Killed ? " (killed)" : "")}{(n.Flag("overServer") ? " (too big for TURN)" : "")}{(n.Summary == null || n.Flag("sawGroup") ? "" : " (never saw the stream)")} | watch | {n.Spec.Region} | {nat} | {Found(n)} | {parent} | {depths.GetValueOrDefault(n.Name)} | {got:0}/{span:0} | {(span > 0 ? (got / span).ToString("P0") : "-")} | {attach} | {first} | {n.Num("latencyP50Ms"):0} / {n.Num("latencyP95Ms"):0} ({Analysis.DelayError(n) ?? "clocks"}) | {n.Num("maxFrameGapMs") / 1000:0.0} | {n.Num("retransmitted"):0} / {n.Num("recovered"):0} |");
            }
            else if (n.Role == "share")
                sb.AppendLine($"| {n.Name} | share | {n.Spec.Region} | {nat} | {Found(n)} | - | 0 | {n.Num("frames"):0} sent | - | - | - | - | - | {n.Num("retransmitted"):0} / - |");
            else
                sb.AppendLine($"| {n.Name} | voice{(n.Flag("speaker") ? " (speaks)" : "")} | {n.Spec.Region} | {nat} | {Found(n)} | {parent} | - | heard {n.Num("heardFrames"):0} | - | {(n.Num("treeAttachedAtMs", -1) >= 0 ? (n.Num("treeAttachedAtMs") / 1000).ToString("0.0", CultureInfo.InvariantCulture) : "-")} | - | - | - | - |");
        }

        var voice = nodes.Where(n => n.Role == "voice").ToList();
        if (voice.Count > 0)
        {
            var timed = voice.FirstOrDefault(n => n.Spec.Args.ContainsKey("beep"))?.Name;
            sb.AppendLine().AppendLine("## Voice").AppendLine();
            sb.AppendLine("Upload and CPU are over the last 30 s of the call; upload counts all the machine sent. CPU is the share of one core.").AppendLine();
            sb.AppendLine("| Node | Children | Links from timed speaker | Delay p50 / p95 ms (beeps, clocks) | Voices | Lost | Upload kbit/s | CPU |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var n in voice)
            {
                var m = Analysis.Voice(n, nodes);
                var state = voiceStates.GetValueOrDefault(n.Name);
                string children = state.ValueKind == JsonValueKind.Object && state.TryGetProperty("children", out var c) ? c.ToString() : "-";
                string hops = timed != null && n.Name != timed && Analysis.VoiceHops(nodes, timed, n.Name) is { } h ? h.ToString() : "-";
                string delay = n.Num("delaySamples") > 0 ? $"{n.Num("delayP50Ms"):0} / {n.Num("delayP95Ms"):0} ({n.Num("delaySamples"):0}, ±{n.Num("delayRoundTripMs") / 2:0})" : "-";
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {n.Name} | {children} | {hops} | {delay} | {m.Voices} | {(m.Loss is { } l ? (l * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "-")} | {(m.UploadKbps is { } up ? up.ToString("0", CultureInfo.InvariantCulture) : "-")} | {(m.Cores is { } cores ? (cores * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "-")} |"));
            }
        }

        sb.AppendLine().AppendLine("## Checks").AppendLine();
        foreach (var c in checks) sb.AppendLine($"- {(c.Passed ? "PASS" : "**FAIL**")}  {c.Message}");
        if (checks.Count == 0) sb.AppendLine("- (the scenario has no assertions)");
        if (notes.Count > 0)
        {
            sb.AppendLine().AppendLine("## Notes").AppendLine();
            foreach (var note in notes) sb.AppendLine("- " + note);
        }
        return sb.ToString();
    }
}
