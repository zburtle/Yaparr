using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Two devices of one person that were out of reach of each other when each joined voice: when they meet, the one that joined last stays and the other leaves.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class VoiceLateSiblingTests : IDisposable
{
    private readonly PeerIdentity _firstId = PeerIdentity.Generate();
    private readonly PeerIdentity _secondId;
    private readonly List<IDisposable> _nodes = new();

    public VoiceLateSiblingTests() => _secondId = _firstId.CreateDevice();

    public void Dispose()
    {
        foreach (var n in _nodes) n.Dispose();
        _firstId.Dispose(); _secondId.Dispose();
    }

    private ChatNode Node(InMemoryDiscoveryHub hub, PeerIdentity identity)
    {
        var node = TestUtil.NewNode(hub, "alice", identity: identity);
        _nodes.Add(node);
        node.Start();
        return node;
    }

    [Fact]
    public async Task A_device_that_was_out_of_reach_when_the_other_joined_voice_leaves_when_they_meet()
    {
        // Two networks that cannot see each other, so neither device is connected to the other when it joins voice.
        var first = Node(new InMemoryDiscoveryHub(), _firstId);
        var second = Node(new InMemoryDiscoveryHub(), _secondId);
        var r1 = await first.JoinRoomAsync("lobby");
        var r2 = await second.JoinRoomAsync("lobby");

        using var v1 = r1.JoinVoice();
        await Task.Delay(1500);   // clearly the earlier one
        using var v2 = r2.JoinVoice();
        Assert.NotNull(r1.ActiveVoice);
        Assert.NotNull(r2.ActiveVoice);

        var moved = new TaskCompletionSource<PeerId>();
        r1.VoiceTakenOver += d => moved.TrySetResult(d);
        second.Network.Connect(new IPEndPoint(IPAddress.Loopback, first.LocalPort));

        Assert.Equal(second.Id, await moved.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Null(r1.ActiveVoice);
        Assert.NotNull(r2.ActiveVoice);
    }
}
