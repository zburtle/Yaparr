using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Companion mode, stage 2: a device of yours that is not in the call (a phone) mutes, deafens or takes out of voice the call another of your devices is in (the computer).
// Only your own devices may give orders; the person can turn it off; nothing is kept to be sent later; an order is answered.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class CompanionControlTests
{
    private sealed class Setup : IDisposable
    {
        public readonly InMemoryDiscoveryHub Hub = new();
        public readonly PeerIdentity DesktopId = PeerIdentity.Generate();
        public PeerIdentity PhoneId = null!;
        public ChatNode Desktop = null!, Phone = null!, Friend = null!;
        public ChatRoom OnDesktop = null!, OnPhone = null!, OnFriend = null!;
        public Yaparr.Voice.VoiceSession Call = null!;

        public static async Task<Setup> StartAsync(bool inCall = true)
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
            if (inCall)
            {
                s.Call = s.OnDesktop.JoinVoice();
                await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { CanControl: true });
            }
            return s;
        }

        public void Dispose()
        {
            Desktop.Dispose(); Phone.Dispose(); Friend.Dispose();
            DesktopId.Dispose(); PhoneId.Dispose();
        }

        public bool PhoneSees(Func<VoiceParticipant, bool> test) =>
            OnPhone.VoiceParticipants.Any(p => p.Peer.Id == Desktop.Id && test(p));
    }

    [Fact]
    public async Task The_phone_can_mute_and_unmute_the_computers_call_and_everyone_sees_it()
    {
        using var s = await Setup.StartAsync();
        var controlled = new List<CallCommand>();
        s.OnDesktop.VoiceControlled += (_, c) => { lock (controlled) controlled.Add(c); };

        Assert.Equal(CallControlResult.Done, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, true));
        Assert.True(s.Call.Muted);
        await TestUtil.WaitFor(() => s.PhoneSees(p => p.Muted));
        await TestUtil.WaitFor(() => s.OnFriend.VoiceParticipants.Any(p => p.Peer.Id == s.Desktop.Id && p.Muted));

        Assert.Equal(CallControlResult.Done, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, false));
        Assert.False(s.Call.Muted);
        await TestUtil.WaitFor(() => s.PhoneSees(p => !p.Muted));
        lock (controlled) Assert.Equal(new[] { CallCommand.Mute, CallCommand.Mute }, controlled);
    }

    [Fact]
    public async Task The_phone_can_deafen_and_undeafen_the_computers_call()
    {
        using var s = await Setup.StartAsync();
        Assert.Equal(CallControlResult.Done, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Deafen, true));
        Assert.True(s.Call.Deafened);
        await TestUtil.WaitFor(() => s.PhoneSees(p => p.Deafened));

        Assert.Equal(CallControlResult.Done, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Deafen, false));
        Assert.False(s.Call.Deafened);
    }

    [Fact]
    public async Task The_phone_can_take_the_computer_out_of_voice_and_the_app_is_told()
    {
        using var s = await Setup.StartAsync();
        var told = new TaskCompletionSource<(PeerId, CallCommand)>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.OnDesktop.VoiceControlled += (device, command) => told.TrySetResult((device, command));

        Assert.Equal(CallControlResult.Done, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Leave));
        Assert.Null(s.OnDesktop.CurrentVoice);
        var (from, what) = await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(s.Phone.Id, from);
        Assert.Equal(CallCommand.Leave, what);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall == null);
    }

    [Fact]
    public async Task A_person_who_turned_it_off_is_not_obeyed_and_the_phone_is_told_why()
    {
        using var s = await Setup.StartAsync();
        s.Desktop.AllowRemoteVoiceControl = false;

        Assert.Equal(CallControlResult.NotAllowed, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, true));
        Assert.Equal(CallControlResult.NotAllowed, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Leave));
        Assert.False(s.Call.Muted);
        Assert.NotNull(s.OnDesktop.CurrentVoice);

        s.Desktop.AllowRemoteVoiceControl = true;
        Assert.Equal(CallControlResult.Done, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, true));
    }

    [Fact]
    public async Task With_none_of_your_devices_in_a_call_there_is_nothing_to_order()
    {
        using var s = await Setup.StartAsync(inCall: false);
        Assert.Equal(CallControlResult.NotInCall, await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, true));
    }

    [Fact]
    public async Task A_computer_that_is_out_of_reach_ends_the_order_at_once_and_nothing_is_kept_to_send_later()
    {
        using var s = await Setup.StartAsync();
        s.Desktop.Dispose();
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is not { CanControl: true });

        // A computer that shuts down says it left the call (nothing to order); one that just vanished is out of reach. Either way it ends at once.
        var started = Environment.TickCount64;
        var result = await s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, true);
        Assert.Contains(result, new[] { CallControlResult.NotInCall, CallControlResult.Unreachable });
        Assert.True(Environment.TickCount64 - started < 2_000);
    }

    [Fact]
    public async Task Someone_who_is_not_one_of_your_devices_is_not_obeyed_and_not_answered()
    {
        using var s = await Setup.StartAsync();
        var answered = false;
        // A friend gives the order straight to the computer; whatever came back would be for the friend's own pending orders, and there are none.
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceCommand, Id = "1", Text = "mute", On = true });
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceCommand, Id = "2", Text = "leave" });
        s.OnDesktop.VoiceControlled += (_, _) => answered = true;
        await Task.Delay(500);
        Assert.False(s.Call.Muted);
        Assert.NotNull(s.OnDesktop.CurrentVoice);
        Assert.False(answered);
    }

    [Fact]
    public async Task An_answer_from_a_device_the_order_was_not_given_to_is_not_believed()
    {
        using var s = await Setup.StartAsync();
        // The computer is made not to answer, by an order it cannot pass (the room), while the friend answers with an invented ok.
        s.Desktop.AllowRemoteVoiceControl = false;
        var order = s.OnPhone.ControlOtherDeviceCallAsync(CallCommand.Mute, true);
        for (int n = 1; n <= 5; n++)
            s.Friend.SendWireForTest(s.Phone.Id, s.OnFriend, new Wire { Type = Wire.VoiceAck, Id = n.ToString(), Text = "ok" });
        // The computer's own answer is the one that counts.
        Assert.Equal(CallControlResult.NotAllowed, await order);
    }

    [Fact]
    public async Task A_device_that_gives_too_many_orders_is_not_answered_past_the_limit()
    {
        using var s = await Setup.StartAsync();
        int done = 0;
        s.OnDesktop.VoiceControlled += (_, _) => Interlocked.Increment(ref done);
        for (int n = 0; n < ChatNode.CommandsPerWindow * 2; n++)
            s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "x" + n, Text = "mute", On = n % 2 == 0 });
        await Task.Delay(1_000);
        Assert.InRange(Volatile.Read(ref done), 1, ChatNode.CommandsPerWindow);
    }

    [Fact]
    public async Task An_order_of_a_kind_this_version_does_not_know_is_answered_as_unknown_and_changes_nothing()
    {
        using var s = await Setup.StartAsync();
        // The computer answers these as unknown, and the answer is dropped (they are not orders of the phone's): what is checked is that nothing changed on the computer.
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "9", Text = "format-the-disk", On = true });
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "10", Text = "mute" });   // no value
        await Task.Delay(500);
        Assert.False(s.Call.Muted);
        Assert.NotNull(s.OnDesktop.CurrentVoice);
    }
}
