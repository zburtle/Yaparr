using Yaparr.Identity;

namespace Yaparr.Tests;

[CollectionDefinition("large room", DisableParallelization = true)]
public sealed class LargeRoomCollection { }

// Audio is played and judged at the pace of a clock, and some tests time how long a search takes. A busy machine delays the packets
// and the answers, so these run by themselves, after the parallel tests have finished, one after another.
[CollectionDefinition("real-time audio", DisableParallelization = true)]
public sealed class RealTimeCollection { }

// Twenty nodes in one process need most of the machine. Run alongside other tests it misses its deadlines, so it runs
// by itself, after the parallel tests have finished.
[Collection("large room")]
[Trait(TestTraits.Run, TestTraits.Alone)]
[Trait(TestTraits.Category, TestTraits.Integration)]
public class LargeRoomTests
{
    [Fact]
    public async Task A_whole_room_of_twenty_can_watch_one_stream_when_nobody_sends_to_more_than_three()
    {
        using var c = await MediaTreeTests.Cluster.StartAsync(20, fanout: 3, rootFanout: 3);
        using var source = c.Root.StartMedia(c.Rooms[0], "screen", "big screen");
        var views = await c.WatchAllAsync(source.Info.Id);
        try
        {
            // A viewer counts as attached as soon as it has a parent, but the parent may not have taken it on as a child yet (on a busy machine that takes a while), and a live stream
            // does not give the packets that went by before. So send a few throwaway packets until every viewer has had one: from then on the tree reaches everyone.
            var fed = new bool[views.Count];
            for (int i = 0; i < views.Count; i++) { int n = i; views[i].Received += _ => fed[n] = true; }
            var warmUpEnds = Environment.TickCount64 + 30_000L * TestUtil.Patience;
            while (!fed.All(f => f))
            {
                Assert.True(Environment.TickCount64 < warmUpEnds, "the stream did not reach every viewer, not even the first packets: " + string.Join(",", fed.Select((f, i) => f ? "" : "n" + (i + 1)).Where(s => s != "")));
                source.Send("warm-up"u8.ToArray());
                await Task.Delay(100);
            }

            var received = views.Select(MediaTreeTests.Collect).ToList();
            await MediaTreeTests.SendRange(source, 0, 40);
            try { await TestUtil.WaitFor(() => received.All(q => q.Count(s => s.StartsWith('p')) >= 36), 20_000); }
            catch (TimeoutException)
            {
                var report = string.Join("; ", views.Select((v, i) =>
                {
                    var st = v.Status;
                    var have = received[i].ToHashSet();
                    var lost = Enumerable.Range(0, 40).Where(n => !have.Contains("p" + n)).ToList();
                    return $"n{i + 1}: got {received[i].Count(s => s.StartsWith('p'))} lost=[{string.Join(",", lost)}] parent={st.Parent?.Short ?? "-"} kids={st.Children.Count} dropped={st.Dropped} dup={st.Duplicates} rec={st.Recovered} resent={st.Retransmitted}";
                }));
                var root = source.Status;
                Assert.Fail($"root kids={root.Children.Count} dropped={root.Dropped} forwarded={root.Forwarded}; " + report);
            }

            var parentOf = views.Select((v, i) => (Id: c.Nodes[i + 1].Id, v.Status.Parent)).ToDictionary(x => x.Id, x => x.Parent!.Value);
            int Depth(PeerId id) { int d = 1; while (parentOf[id] != c.Root.Id) { id = parentOf[id]; d++; Assert.True(d < 20); } return d; }
            Assert.True(source.Status.Children.Count <= 3);
            Assert.True(parentOf.Keys.Max(Depth) >= 2, "nineteen viewers cannot all sit directly under a sharer who sends to three");
            Assert.All(views, v => Assert.True(v.Status.Children.Count <= 3));
        }
        finally { foreach (var v in views) v.Dispose(); }
    }
}
