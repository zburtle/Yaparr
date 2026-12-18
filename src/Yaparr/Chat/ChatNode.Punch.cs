using System.Collections.Concurrent;
using System.Net;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

// Two members behind strict routers (a new public port for every destination), who can only reach each other through a member or the shared
// server, try to meet directly. Over that path they say which port their router will give next and by what step (measured just now, with two
// STUN servers neither has just used), then both send to the other's next ports at once, in the same order (see PortPunch). If it works, the
// direct connection replaces the relayed one, as any direct connection does. If not, nothing is lost but a few small packets.
public sealed partial class ChatNode
{
    // One try, then the next after this long; how many tries in a row; and how long to leave it after those.
    private const long PunchRoundMs = 6_000, PunchPauseMs = 15 * 60_000;
    private const int PunchRounds = 5;

    private sealed class PunchTries
    {
        public bool Running;
        public long Pause;
    }

    // What this side measured for the try the other side asked for.
    private sealed record PunchAsked(int Round, PortPrediction? Mine, long At);

    private readonly ConcurrentDictionary<PeerId, PunchTries> _punchTries = new();
    private readonly ConcurrentDictionary<PeerId, PunchAsked> _punchAsked = new();
    private readonly ConcurrentDictionary<string, long> _punchServerUsed = new();
    private List<IPEndPoint>? _punchServers;
    private long _punchTried, _punchWorked;

    /// <summary>For tests: what the measurement says, instead of asking STUN servers.</summary>
    internal Func<Task<PortPrediction?>>? PunchMeasureOverride { get; set; }

    /// <summary>For tests: the ports a try sent to, nearest first, and to whom.</summary>
    internal Action<PeerId, IReadOnlyList<int>>? PunchSent { get; set; }

    /// <summary>For tests: try even though the connection to the person is a direct one.</summary>
    internal bool PunchEvenIfDirect { get; set; }

    /// <summary>How many tries were made since the node started, and how many ended in a direct connection.</summary>
    internal (long Tried, long Worked) PunchCounts => (Interlocked.Read(ref _punchTried), Interlocked.Read(ref _punchWorked));

    private bool WantsPunch(PeerState peer) =>
        _options.PunchPorts && !IsBlocked(peer.Id) && (PunchEvenIfDirect || HasStrictRouter) && peer.StrictRouter
        && peer.Connection is { State: ConnectionState.Established } conn && (PunchEvenIfDirect || conn.IsRelayed || IsOnSharedServer(conn));

    /// <summary>The one with the lower id asks; the other answers.</summary>
    private bool AsksForPunch(PeerId other) => string.CompareOrdinal(Id.Value, other.Value) < 0;

    private void ConsiderPunch(PeerState peer)
    {
        if (!AsksForPunch(peer.Id) || !WantsPunch(peer)) return;
        var tries = _punchTries.GetOrAdd(peer.Id, _ => new PunchTries());
        lock (tries)
        {
            if (tries.Running || Environment.TickCount64 < tries.Pause) return;
            tries.Running = true;
        }
        _ = Task.Run(() => PunchLoopAsync(peer.Id, tries));
    }

    private async Task PunchLoopAsync(PeerId id, PunchTries tries)
    {
        try
        {
            for (int round = 1; round <= PunchRounds; round++)
            {
                if (_cts.IsCancellationRequested || !_peers.TryGetValue(id, out var peer) || !WantsPunch(peer)) return;
                Send(peer.Connection, new Wire { Type = Wire.Punch, Pm = $"req|{round}" });
                await Task.Delay((int)PunchRoundMs, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (tries) { tries.Running = false; tries.Pause = Environment.TickCount64 + PunchPauseMs; }
        }
    }

    private void OnPunch(PeerState peer, string text)
    {
        var parts = text.Split('|');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var round) || round < 1 || round > PunchRounds || !WantsPunch(peer)) return;
        var id = peer.Id;
        if (parts[0] == "req" && !AsksForPunch(id))
        {
            // At most one try in flight from them, and one every few seconds.
            if (_punchAsked.TryGetValue(id, out var last) && Environment.TickCount64 - last.At < PunchRoundMs / 2) return;
            _punchAsked[id] = new PunchAsked(round, null, Environment.TickCount64);
            _ = Task.Run(async () =>
            {
                var mine = await MeasureForPunchAsync().ConfigureAwait(false);
                _punchAsked[id] = new PunchAsked(round, mine, Environment.TickCount64);
                if (_peers.TryGetValue(id, out var now)) Send(now.Connection, InfoWire(round, mine));
            });
        }
        else if (parts[0] == "inf")
        {
            var theirs = parts.Length >= 3 ? PortPrediction.Decode(string.Join('|', parts.Skip(2))) : null;
            if (AsksForPunch(id))
            {
                // Their answer to our request: measure now, say it, and send at once.
                _ = Task.Run(async () =>
                {
                    var mine = theirs == null ? null : await MeasureForPunchAsync().ConfigureAwait(false);
                    if (_peers.TryGetValue(id, out var now)) Send(now.Connection, InfoWire(round, mine));
                    if (theirs != null && mine != null) await PunchAsync(id, theirs).ConfigureAwait(false);
                });
            }
            else if (_punchAsked.TryGetValue(id, out var asked) && asked.Round == round && asked.Mine != null && theirs != null)
                _ = Task.Run(() => PunchAsync(id, theirs));
        }
    }

    private static Wire InfoWire(int round, PortPrediction? mine) =>
        new() { Type = Wire.Punch, Pm = mine == null ? $"inf|{round}" : $"inf|{round}|{mine.Encode()}" };

    private async Task PunchAsync(PeerId id, PortPrediction theirs)
    {
        // Only to an address we know the person has (it comes from them, so this keeps it from being used to send packets to someone else).
        bool known = _candidates.Values.Any(c => c.Id == id && c.EndPoint.Address.Equals(theirs.Address))
            || (_peers.TryGetValue(id, out var peer) && peer.Connection.RemoteEndPoint.Address.Equals(theirs.Address) && !peer.Connection.IsRelayed);
        if (!known) { _options.Log?.Invoke($"{id.Short}: not trying to meet at {theirs.Address}, which is not an address we know for them"); return; }

        var ports = theirs.Ports(PortPunch.Targets).ToList();
        PunchSent?.Invoke(id, ports);
        Interlocked.Increment(ref _punchTried);
        _options.Log?.Invoke($"{id.Short}: meeting through strict routers, sending to ports {ports[0]} to {ports[^1]} at {theirs.Address}");
        var conn = Network.Punch(id, theirs.Address, ports);
        try { await Task.Delay(4_000, _cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (Network.Get(id) is { State: ConnectionState.Established, IsRelayed: false } live && !IsOnSharedServer(live))
        {
            Interlocked.Increment(ref _punchWorked);
            _options.Log?.Invoke($"{id.Short}: reached directly at {live.RemoteEndPoint}");
        }
        else if (conn is { State: ConnectionState.Connecting }) conn.Close(notifyPeer: false);
    }

    private async Task<PortPrediction?> MeasureForPunchAsync()
    {
        try
        {
            if (PunchMeasureOverride is { } over) return await over().ConfigureAwait(false);
            var servers = await PunchServersAsync().ConfigureAwait(false);
            // Those used longest ago first: a server used a moment ago already has a port for us, and gives it again instead of a new one.
            var order = servers.OrderBy(s => _punchServerUsed.GetValueOrDefault(s.ToString())).Take(4).ToList();
            long now = Environment.TickCount64;
            foreach (var server in order.Take(2)) _punchServerUsed[server.ToString()] = now;
            return await PortPunch.MeasureAsync(_mux, order, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.Sockets.SocketException) { return null; }
    }

    private async Task<List<IPEndPoint>> PunchServersAsync()
    {
        if (_punchServers is { } done) return done;
        var names = _options.Traversal.StunServers.Concat(new[] { "stun2.l.google.com:19302", "stun3.l.google.com:19302", "stun4.l.google.com:19302" }).Distinct();
        var found = new List<IPEndPoint>();
        foreach (var name in names)
        {
            try
            {
                var (host, port) = TurnClient.SplitHostPort(name, 3478);
                var addresses = await Dns.GetHostAddressesAsync(host, System.Net.Sockets.AddressFamily.InterNetwork, _cts.Token).ConfigureAwait(false);
                if (addresses.Length > 0 && !found.Any(f => f.Address.Equals(addresses[0]))) found.Add(new IPEndPoint(addresses[0], port));
            }
            catch (System.Net.Sockets.SocketException) { }
        }
        if (found.Count >= 2) _punchServers = found;
        return found;
    }
}
