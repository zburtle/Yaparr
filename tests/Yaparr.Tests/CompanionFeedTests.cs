using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Companion mode, stage 1: a device of yours that is not in the call (a phone) can ask the one that is (the computer) who is speaking, and show it.
// Only your own devices may ask or answer; nothing is sent unless asked for; what is not said again stops counting.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class CompanionFeedTests
{
    private sealed class Setup : IDisposable
    {
        public readonly InMemoryDiscoveryHub Hub = new();
        public readonly PeerIdentity DesktopId = PeerIdentity.Generate();
        public PeerIdentity PhoneId = null!;
        public ChatNode Desktop = null!, Phone = null!, Friend = null!;
        public ChatRoom OnDesktop = null!, OnPhone = null!, OnFriend = null!;

        public static async Task<Setup> StartAsync()
        {
            var s = new Setup();
            s.PhoneId = s.DesktopId.CreateDevice();
            s.Desktop = TestUtil.NewNode(s.Hub, "zach", identity: s.DesktopId);
            s.Phone = TestUtil.NewNode(s.Hub, "zach", identity: s.PhoneId);
            s.Friend = TestUtil.NewNode(s.Hub, "bob");
            s.OnDesktop = await s.Desktop.JoinRoomAsync("lobby");
            s.OnPhone = await s.Phone.JoinRoomAsync("lobby");
            s.OnFriend = await s.Friend.JoinRoomAsync("lobby");
            await TestUtil.WaitFor(() => s.OnDesktop.Members.Count == 2 && s.OnPhone.Members.Count == 2 && s.OnFriend.Members.Count == 2);
            return s;
        }

        public void Dispose()
        {
            Desktop.Dispose(); Phone.Dispose(); Friend.Dispose();
            DesktopId.Dispose(); PhoneId.Dispose();
        }
    }

    private static Wire Feed(string channel, params PeerId[] speaking) =>
        new() { Type = Wire.VoiceFeed, Text = channel, Have = speaking.Select(p => p.Value).ToArray() };

    [Fact]
    public async Task Nothing_is_sent_to_a_device_that_did_not_ask()
    {
        using var s = await Setup.StartAsync();
        using var call = s.OnDesktop.JoinVoice();

        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { CanMirror: true });
        await Task.Delay(300);
        Assert.Equal(0, s.Desktop.WatchersOf(s.OnDesktop));
        Assert.False(s.OnPhone.OtherDeviceCall!.Live);
        Assert.Empty(s.OnPhone.OtherDeviceSpeaking);
    }

    [Fact]
    public async Task Asking_shows_the_call_as_live_and_it_stops_when_the_call_ends()
    {
        using var s = await Setup.StartAsync();
        var lounge = s.OnDesktop.Channels.First(c => c.Kind == ChannelKind.Voice);
        var call = s.OnDesktop.JoinVoice(lounge.Id);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { CanMirror: true });

        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });
        var seen = s.OnPhone.OtherDeviceCall!;
        Assert.Equal(s.Desktop.Id, seen.Device);
        Assert.Equal(lounge.Id, seen.Channel);
        Assert.Equal(1, s.Desktop.WatchersOf(s.OnDesktop));

        call.Dispose();
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall == null);
        Assert.Empty(s.OnPhone.OtherDeviceSpeaking);
    }

    [Fact]
    public async Task A_call_that_starts_after_asking_is_shown_at_once()
    {
        using var s = await Setup.StartAsync();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.Desktop.WatchersOf(s.OnDesktop) == 1);
        Assert.Null(s.OnPhone.OtherDeviceCall);

        using var call = s.OnDesktop.JoinVoice();
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });
    }

    [Fact]
    public async Task Stopping_ends_it_on_both_sides()
    {
        using var s = await Setup.StartAsync();
        using var call = s.OnDesktop.JoinVoice();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });

        s.OnPhone.WatchOtherDeviceCall(false);
        Assert.False(s.OnPhone.OtherDeviceCall!.Live);
        await TestUtil.WaitFor(() => s.Desktop.WatchersOf(s.OnDesktop) == 0);
    }

    [Fact]
    public async Task Who_the_device_in_the_call_says_is_speaking_is_shown_and_announced_when_it_changes()
    {
        using var s = await Setup.StartAsync();
        using var call = s.OnDesktop.JoinVoice();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });
        int changes = 0;
        s.OnPhone.OtherDeviceCallChanged += () => Interlocked.Increment(ref changes);

        s.Desktop.SendWireForTest(s.Phone.Id, s.OnDesktop, Feed(s.OnDesktop.CurrentVoice!.ChannelId, s.Friend.Id));
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceSpeaking.Contains(s.Friend.Id) && Volatile.Read(ref changes) >= 1);

        // The same again changes nothing; an empty one clears it.
        int before = Volatile.Read(ref changes);
        s.Desktop.SendWireForTest(s.Phone.Id, s.OnDesktop, Feed(s.OnDesktop.CurrentVoice!.ChannelId, s.Friend.Id));
        await Task.Delay(300);
        Assert.Equal(before, Volatile.Read(ref changes));
        s.Desktop.SendWireForTest(s.Phone.Id, s.OnDesktop, Feed(s.OnDesktop.CurrentVoice!.ChannelId));
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceSpeaking.Count == 0);
    }

    [Fact]
    public async Task What_is_not_said_again_stops_counting_and_the_screen_is_told()
    {
        using var s = await Setup.StartAsync();
        s.Phone.FeedFreshMs = 300;
        // The computer is not in a call, so it sends nothing of its own that would replace what is said here by hand.
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.Desktop.WatchersOf(s.OnDesktop) == 1);
        s.Desktop.SendWireForTest(s.Phone.Id, s.OnDesktop, Feed(RoomChannels.DefaultVoice, s.Friend.Id));
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceSpeaking.Contains(s.Friend.Id));

        int changes = 0;
        s.OnPhone.OtherDeviceCallChanged += () => Interlocked.Increment(ref changes);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceSpeaking.Count == 0 && Volatile.Read(ref changes) >= 1);
    }

    [Fact]
    public async Task Someone_who_is_not_one_of_your_devices_can_neither_ask_nor_be_believed()
    {
        using var s = await Setup.StartAsync();
        using var call = s.OnDesktop.JoinVoice();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });
        Assert.Equal(1, s.Desktop.WatchersOf(s.OnDesktop));

        // A friend asking to watch our call is not one of our devices.
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceWatch, On = true });
        // And a friend saying who is speaking is not believed by the phone either.
        s.Friend.SendWireForTest(s.Phone.Id, s.OnFriend, Feed(call.ChannelId, s.Friend.Id));
        await Task.Delay(500);
        Assert.Equal(1, s.Desktop.WatchersOf(s.OnDesktop));
        Assert.Empty(s.OnPhone.OtherDeviceSpeaking);
    }

    [Fact]
    public async Task A_phone_does_not_take_a_feed_it_did_not_ask_for()
    {
        using var s = await Setup.StartAsync();
        using var call = s.OnDesktop.JoinVoice();
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { CanMirror: true });

        s.Desktop.SendWireForTest(s.Phone.Id, s.OnDesktop, Feed(call.ChannelId, s.Friend.Id));
        await Task.Delay(500);
        Assert.Empty(s.OnPhone.OtherDeviceSpeaking);
    }

    [Fact]
    public async Task A_message_of_a_kind_this_version_does_not_know_is_ignored_and_the_connection_stays()
    {
        using var s = await Setup.StartAsync();
        var got = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.OnPhone.MessageReceived += m => got.TrySetResult(m);

        s.Desktop.SendWireForTest(s.Phone.Id, s.OnDesktop, new Wire { Type = "from-a-newer-version", Text = "?", On = true });
        await Task.Delay(300);
        Assert.Equal(2, s.OnPhone.Members.Count);

        await s.OnDesktop.SendAsync("still here");
        var message = await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("still here", message.Text);
    }

    [Fact]
    public void The_speakers_said_are_the_others_and_this_device_when_its_microphone_is_sent_each_once()
    {
        using var a = PeerIdentity.Generate();
        using var b = PeerIdentity.Generate();
        using var me = PeerIdentity.Generate();

        Assert.Empty(ChatNode.FeedSpeakers(Array.Empty<PeerId>(), false, me.Id));
        Assert.Equal(new[] { a.Id.Value }, ChatNode.FeedSpeakers(new[] { a.Id }, false, me.Id));
        Assert.Equal(new[] { a.Id.Value, b.Id.Value, me.Id.Value }, ChatNode.FeedSpeakers(new[] { a.Id, b.Id, a.Id }, true, me.Id));
        Assert.Equal(64, ChatNode.FeedSpeakers(Enumerable.Range(0, 100).Select(_ => PeerIdentity.Generate().Id), false, me.Id).Length);
    }
}
