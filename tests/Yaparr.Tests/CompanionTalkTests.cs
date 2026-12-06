using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Voice;

namespace Yaparr.Tests;

// Companion mode, stage 3: holding push-to-talk on the computer's call from the phone. The microphone must close by itself whenever the phone stops saying it is held.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class CompanionTalkTests
{
    private sealed class Setup : IDisposable
    {
        public readonly InMemoryDiscoveryHub Hub = new();
        public readonly PeerIdentity DesktopId = PeerIdentity.Generate();
        public PeerIdentity PhoneId = null!;
        public ChatNode Desktop = null!, Phone = null!, Friend = null!;
        public ChatRoom OnDesktop = null!, OnPhone = null!, OnFriend = null!;
        public VoiceSession Call = null!;

        public static async Task<Setup> StartAsync(VoiceActivation mode = VoiceActivation.PushToTalk)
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
            s.Call = s.OnDesktop.JoinVoice();
            s.Call.Activation = mode;
            await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { CanControl: true });
            return s;
        }

        public void Dispose()
        {
            Desktop.Dispose(); Phone.Dispose(); Friend.Dispose();
            DesktopId.Dispose(); PhoneId.Dispose();
        }
    }

    [Fact]
    public async Task Holding_the_button_opens_the_microphone_and_letting_go_closes_it_at_once()
    {
        using var s = await Setup.StartAsync();
        Assert.False(s.Call.RemotePushToTalkHeld);

        var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);
        Assert.True(talk.Held);

        talk.Dispose();
        await TestUtil.WaitFor(() => !s.Call.RemotePushToTalkHeld, 1_000);
        Assert.False(talk.Held);
    }

    [Fact]
    public async Task A_button_held_for_longer_than_the_limit_stays_held_because_it_says_so_again_and_again()
    {
        using var s = await Setup.StartAsync();
        using var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);

        // Well past the 1.5 seconds a single hold lasts, sampled all the way.
        var until = Environment.TickCount64 + 3_000;
        while (Environment.TickCount64 < until)
        {
            Assert.True(s.Call.RemotePushToTalkHeld);
            await Task.Delay(100);
        }
        Assert.True(talk.Held);
    }

    [Fact]
    public async Task A_phone_that_vanishes_with_the_button_down_cannot_leave_the_microphone_open()
    {
        using var s = await Setup.StartAsync();
        using var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);

        // No goodbye: the phone is simply gone.
        s.Phone.Dispose();
        var gone = Environment.TickCount64;
        await TestUtil.WaitFor(() => !s.Call.RemotePushToTalkHeld, 4_000);
        Assert.True(Environment.TickCount64 - gone <= VoiceSession.RemoteHoldMilliseconds + 1_000);
    }

    [Fact]
    public async Task The_key_of_the_computer_itself_ends_a_hold_ordered_from_the_phone()
    {
        using var s = await Setup.StartAsync();
        using var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);

        s.Call.PushToTalkHeld = true;
        Assert.False(s.Call.RemotePushToTalkHeld);
        s.Call.PushToTalkHeld = false;
        Assert.False(s.Call.PushToTalkHeld);
    }

    [Fact]
    public async Task A_computer_not_set_to_push_to_talk_says_so_and_nothing_is_held()
    {
        using var s = await Setup.StartAsync(VoiceActivation.VoiceActivity);
        var ended = new TaskCompletionSource<CallControlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        talk.Ended += r => ended.TrySetResult(r);

        Assert.Equal(CallControlResult.NotPushToTalk, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(s.Call.RemotePushToTalkHeld);
        Assert.False(talk.Held);
    }

    [Fact]
    public async Task A_person_who_turned_remote_control_off_is_not_obeyed_for_talking_either()
    {
        using var s = await Setup.StartAsync();
        s.Desktop.AllowRemoteVoiceControl = false;
        var ended = new TaskCompletionSource<CallControlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        talk.Ended += r => ended.TrySetResult(r);

        Assert.Equal(CallControlResult.NotAllowed, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(s.Call.RemotePushToTalkHeld);
    }

    [Fact]
    public async Task When_the_call_ends_the_hold_ends_and_the_phone_is_told()
    {
        using var s = await Setup.StartAsync();
        var ended = new TaskCompletionSource<CallControlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var talk = s.OnPhone.HoldToTalkOnOtherDevice();
        talk.Ended += r => ended.TrySetResult(r);
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);

        s.Call.Dispose();
        Assert.Equal(CallControlResult.NotInCall, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_screen_that_stops_watching_lets_go_of_the_microphone_without_waiting_for_the_limit()
    {
        using var s = await Setup.StartAsync();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.Desktop.WatchersOf(s.OnDesktop) == 1);
        // One hold said by hand, so that nothing else lets go of it: only the end of the watch can, and sooner than the limit would.
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "h", Text = "ptt", On = true });
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);

        s.OnPhone.WatchOtherDeviceCall(false);
        await TestUtil.WaitFor(() => !s.Call.RemotePushToTalkHeld, 1_000);
    }

    [Fact]
    public async Task Someone_who_is_not_one_of_your_devices_cannot_hold_the_microphone()
    {
        using var s = await Setup.StartAsync();
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceCommand, Id = "1", Text = "ptt", On = true });
        await Task.Delay(500);
        Assert.False(s.Call.RemotePushToTalkHeld);
    }

    [Fact]
    public async Task What_the_phone_needs_to_know_about_the_computer_arrives_with_the_feed()
    {
        using var s = await Setup.StartAsync();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true, PushToTalk: true });

        s.Call.Activation = VoiceActivation.VoiceActivity;
        // The feed says it again every few seconds, and when someone starts or stops talking.
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true, PushToTalk: false }, 15_000);
    }

    [Fact]
    public async Task A_hold_lasts_only_as_long_as_the_limit_without_being_said_again()
    {
        using var s = await Setup.StartAsync();
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "a", Text = "ptt", On = true });
        await TestUtil.WaitFor(() => s.Call.RemotePushToTalkHeld);
        await TestUtil.WaitFor(() => !s.Call.RemotePushToTalkHeld, 4_000);
    }
}
