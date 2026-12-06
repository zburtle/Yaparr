using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Voice;

namespace Yaparr.Tests;

// Companion mode, stage 4: from the phone, how loud a person is made on the computer, silencing someone for it, playing a sound in its call, and moving its call to another voice channel.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class CompanionMixTests
{
    private sealed class Setup : IDisposable
    {
        public readonly InMemoryDiscoveryHub Hub = new();
        public readonly PeerIdentity DesktopId = PeerIdentity.Generate();
        public PeerIdentity PhoneId = null!;
        public ChatNode Desktop = null!, Phone = null!, Friend = null!;
        public ChatRoom OnDesktop = null!, OnPhone = null!, OnFriend = null!;
        public VoiceSession Call = null!, FriendsCall = null!;

        public static async Task<Setup> StartAsync()
        {
            var s = new Setup();
            s.PhoneId = s.DesktopId.CreateDevice();
            s.Desktop = TestUtil.NewNode(s.Hub, "zach", identity: s.DesktopId);
            s.Phone = TestUtil.NewNode(s.Hub, "zach", identity: s.PhoneId);
            s.Friend = TestUtil.NewNode(s.Hub, "bob");
            // The computer's account owns the room, so it can add channels.
            var key = RoomKey.Generate(s.Desktop.AccountId);
            s.OnDesktop = await s.Desktop.JoinRoomAsync(key, "lobby");
            s.OnPhone = await s.Phone.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
            s.OnFriend = await s.Friend.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
            await TestUtil.WaitFor(() => s.OnDesktop.Members.Count == 2 && s.OnPhone.Members.Count == 2 && s.OnFriend.Members.Count == 2);
            s.Call = s.OnDesktop.JoinVoice();
            s.FriendsCall = s.OnFriend.JoinVoice();
            await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { CanControl: true } && s.OnDesktop.VoiceParticipants.Any(p => p.Peer.Id == s.Friend.Id));
            return s;
        }

        public void Dispose()
        {
            Desktop.Dispose(); Phone.Dispose(); Friend.Dispose();
            DesktopId.Dispose(); PhoneId.Dispose();
        }
    }

    [Fact]
    public async Task The_phone_sets_how_loud_a_person_is_on_the_computer_and_sees_it_come_back()
    {
        using var s = await Setup.StartAsync();
        var changed = new List<PeerId>();
        s.OnDesktop.VoiceMixChanged += p => { lock (changed) changed.Add(p); };
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });
        Assert.Empty(s.OnPhone.OtherDeviceMix);

        Assert.Equal(CallControlResult.Done, await s.OnPhone.SetOtherDeviceVolumeAsync(s.Friend.Id, 150));
        Assert.Equal(1.5f, s.Call.GetVolume(s.Friend.Id), 3);
        lock (changed) Assert.Equal(new[] { s.Friend.Id }, changed);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceMix.TryGetValue(s.Friend.Id, out var mix) && mix is { Percent: 150, Silenced: false }, 3_000);

        // Back to the default: nobody is listed.
        Assert.Equal(CallControlResult.Done, await s.OnPhone.SetOtherDeviceVolumeAsync(s.Friend.Id, 100));
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceMix.Count == 0, 3_000);
    }

    [Fact]
    public async Task The_phone_silences_a_person_for_the_computer_and_brings_them_back()
    {
        using var s = await Setup.StartAsync();
        s.OnPhone.WatchOtherDeviceCall(true);
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceCall is { Live: true });

        Assert.Equal(CallControlResult.Done, await s.OnPhone.MuteOnOtherDeviceAsync(s.Friend.Id, true));
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceMix.TryGetValue(s.Friend.Id, out var mix) && mix.Silenced, 3_000);
        Assert.Contains(s.Call.Mix, m => m.Peer == s.Friend.Id && m.LocalMute);

        Assert.Equal(CallControlResult.Done, await s.OnPhone.MuteOnOtherDeviceAsync(s.Friend.Id, false));
        await TestUtil.WaitFor(() => s.OnPhone.OtherDeviceMix.Count == 0, 3_000);
    }

    [Fact]
    public async Task A_volume_outside_the_range_or_about_no_one_changes_nothing()
    {
        using var s = await Setup.StartAsync();
        // Out of range, by hand (the room's own call clamps what the phone sends).
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "1", Text = "volume", Arg = s.Friend.Id.Value, Num = 201 });
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "2", Text = "volume", Arg = "not a device id", Num = 50 });
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "3", Text = "volume", Arg = s.Desktop.Id.Value, Num = 50 });   // oneself
        s.Phone.SendWireForTest(s.Desktop.Id, s.OnPhone, new Wire { Type = Wire.VoiceCommand, Id = "4", Text = "volume", Arg = s.Friend.Id.Value });   // no number
        await Task.Delay(500);
        Assert.Equal(1f, s.Call.GetVolume(s.Friend.Id));
        Assert.Empty(s.Call.Mix);
    }

    [Fact]
    public async Task The_phone_plays_a_sound_in_the_computers_call()
    {
        using var s = await Setup.StartAsync();
        var sound = s.OnDesktop.AddSound("beep", SoundClip.FromPcm(Enumerable.Range(0, 48000).Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * 440 * i / 48000.0))).ToArray()));
        var played = new TaskCompletionSource<SoundInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.OnDesktop.SoundPlayed += (_, info) => played.TrySetResult(info);

        Assert.Equal(CallControlResult.Done, await s.OnPhone.PlaySoundOnOtherDeviceAsync(sound.Id));
        Assert.Equal(sound.Id, (await played.Task.WaitAsync(TimeSpan.FromSeconds(10))).Id);

        Assert.Equal(CallControlResult.NotFound, await s.OnPhone.PlaySoundOnOtherDeviceAsync("no-such-sound"));
    }

    [Fact]
    public async Task The_phone_moves_the_computers_call_to_another_voice_channel_by_asking_the_app()
    {
        using var s = await Setup.StartAsync();
        var lounge = s.OnDesktop.CreateChannel("Lounge", ChannelKind.Voice);
        var games = s.OnDesktop.CreateChannel("games", ChannelKind.Text);
        await TestUtil.WaitFor(() => s.OnPhone.Channels.Any(c => c.Id == lounge.Id));

        // No app listening: there is no one to join the channel, so it is not done.
        Assert.Equal(CallControlResult.NeedsUpdate, await s.OnPhone.SwitchOtherDeviceChannelAsync(lounge.Id));
        Assert.Equal(RoomChannels.DefaultVoice, s.OnDesktop.CurrentVoice!.ChannelId);

        var asked = new List<string>();
        s.OnDesktop.VoiceSwitchRequested += (device, channel) =>
        {
            lock (asked) asked.Add(channel);
            s.OnDesktop.JoinVoice(channel);   // what the app does, with its own audio set up
        };
        Assert.Equal(CallControlResult.Done, await s.OnPhone.SwitchOtherDeviceChannelAsync(lounge.Id));
        Assert.Equal(lounge.Id, s.OnDesktop.CurrentVoice!.ChannelId);
        lock (asked) Assert.Equal(new[] { lounge.Id }, asked);

        // The channel it is in already is done without asking again; a text channel or one that is not there is not found.
        Assert.Equal(CallControlResult.Done, await s.OnPhone.SwitchOtherDeviceChannelAsync(lounge.Id));
        Assert.Equal(CallControlResult.NotFound, await s.OnPhone.SwitchOtherDeviceChannelAsync(games.Id));
        Assert.Equal(CallControlResult.NotFound, await s.OnPhone.SwitchOtherDeviceChannelAsync("gone"));
        lock (asked) Assert.Single(asked);
    }

    [Fact]
    public async Task A_person_who_turned_remote_control_off_is_not_obeyed_for_any_of_these()
    {
        using var s = await Setup.StartAsync();
        s.Desktop.AllowRemoteVoiceControl = false;
        Assert.Equal(CallControlResult.NotAllowed, await s.OnPhone.SetOtherDeviceVolumeAsync(s.Friend.Id, 50));
        Assert.Equal(CallControlResult.NotAllowed, await s.OnPhone.MuteOnOtherDeviceAsync(s.Friend.Id, true));
        Assert.Equal(CallControlResult.NotAllowed, await s.OnPhone.PlaySoundOnOtherDeviceAsync("x"));
        Assert.Equal(CallControlResult.NotAllowed, await s.OnPhone.SwitchOtherDeviceChannelAsync(RoomChannels.DefaultVoice));
        Assert.Empty(s.Call.Mix);
    }

    [Fact]
    public async Task Someone_who_is_not_one_of_your_devices_cannot_do_any_of_these()
    {
        using var s = await Setup.StartAsync();
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceCommand, Id = "1", Text = "volume", Arg = s.Friend.Id.Value, Num = 0 });
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceCommand, Id = "2", Text = "localmute", Arg = s.Friend.Id.Value, On = true });
        s.Friend.SendWireForTest(s.Desktop.Id, s.OnFriend, new Wire { Type = Wire.VoiceCommand, Id = "3", Text = "channel", Arg = RoomChannels.DefaultVoice });
        await Task.Delay(500);
        Assert.Empty(s.Call.Mix);
    }

    [Fact]
    public void The_mix_is_said_as_id_percent_and_m_for_silenced_and_at_most_sixty_four_people()
    {
        using var a = PeerIdentity.Generate();
        using var b = PeerIdentity.Generate();
        Assert.Empty(ChatNode.FeedMix(Array.Empty<(PeerId, float, bool)>()));
        Assert.Equal(new[] { a.Id.Value + "|150", b.Id.Value + "|0|m" }, ChatNode.FeedMix(new[] { (a.Id, 1.5f, false), (b.Id, 0f, true) }));
        Assert.Equal(64, ChatNode.FeedMix(Enumerable.Range(0, 100).Select(_ => (PeerIdentity.Generate().Id, 0.5f, false))).Length);
    }
}
