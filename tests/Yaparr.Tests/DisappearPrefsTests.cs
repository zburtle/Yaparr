using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.Tests;

// The timer chosen for a channel or chat is kept in the settings: it outlives a restart and is the same on all of a person's devices.
public sealed class DisappearPrefsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-prefs-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string Room = "ab12cd34";
    private static readonly string Account = new('c', 64);

    [Fact]
    public void A_timer_is_kept_for_each_channel_and_chat_and_only_the_offered_ones_count()
    {
        var s = new AppSettings();
        Assert.Null(DisappearPrefs.Get(s, DisappearPrefs.RoomKey(Room, "0123456789abcdef")));
        Assert.True(DisappearPrefs.Set(s, DisappearPrefs.RoomKey(Room, "0123456789abcdef"), TimeSpan.FromDays(1)));
        Assert.False(DisappearPrefs.Set(s, DisappearPrefs.RoomKey(Room, "0123456789abcdef"), TimeSpan.FromDays(1)));   // nothing changed
        Assert.True(DisappearPrefs.Set(s, DisappearPrefs.DirectKey(Account), TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromDays(1), DisappearPrefs.Get(s, DisappearPrefs.RoomKey(Room, "0123456789abcdef")));
        Assert.Equal(TimeSpan.FromHours(1), DisappearPrefs.Get(s, DisappearPrefs.DirectKey(Account)));
        Assert.Null(DisappearPrefs.Get(s, DisappearPrefs.RoomKey(Room, null)));   // another channel has its own
        Assert.False(DisappearPrefs.Set(s, DisappearPrefs.DirectKey(Account), TimeSpan.FromMinutes(5)));   // not an offered timer
        Assert.Equal(TimeSpan.FromHours(1), DisappearPrefs.Get(s, DisappearPrefs.DirectKey(Account)));
        // The first channel is named the same however it is given.
        Assert.Equal(DisappearPrefs.RoomKey(Room, null), DisappearPrefs.RoomKey(Room, ""));
        Assert.True(DisappearPrefs.Set(s, DisappearPrefs.DirectKey(Account), null));
        Assert.Null(DisappearPrefs.Get(s, DisappearPrefs.DirectKey(Account)));
        s.DisappearTimers["junk"] = 5;
        Assert.Null(DisappearPrefs.Get(s, "junk"));   // a number nobody offers is no timer
    }

    [Fact]
    public void The_timers_survive_saving_and_loading_the_settings()
    {
        var data = new AppData(_dir);
        var s = new AppSettings();
        DisappearPrefs.Set(s, DisappearPrefs.RoomKey(Room, "0123456789abcdef"), TimeSpan.FromDays(7));
        DisappearPrefs.Set(s, DisappearPrefs.DirectKey(Account), TimeSpan.FromHours(1));
        data.SaveSettings(s);
        var loaded = new AppData(_dir).LoadSettings();
        Assert.Equal(TimeSpan.FromDays(7), DisappearPrefs.Get(loaded, DisappearPrefs.RoomKey(Room, "0123456789abcdef")));
        Assert.Equal(TimeSpan.FromHours(1), DisappearPrefs.Get(loaded, DisappearPrefs.DirectKey(Account)));
    }

    [Fact]
    public void The_timers_travel_between_a_persons_devices_and_fit_an_account_entry()
    {
        var first = new AppSettings();
        DisappearPrefs.Set(first, DisappearPrefs.RoomKey(Room, "0123456789abcdef"), TimeSpan.FromDays(1));
        DisappearPrefs.Set(first, DisappearPrefs.DirectKey(Account), TimeSpan.FromDays(7));
        var sent = SettingsSync.Snapshot(first);
        Assert.Equal(2, sent.Count);   // both fit the limits of an account entry

        var second = new AppSettings();
        foreach (var (name, value) in sent) Assert.True(SettingsSync.Apply(second, name, value));
        Assert.Equal(TimeSpan.FromDays(1), DisappearPrefs.Get(second, DisappearPrefs.RoomKey(Room, "0123456789abcdef")));
        Assert.Equal(TimeSpan.FromDays(7), DisappearPrefs.Get(second, DisappearPrefs.DirectKey(Account)));
        Assert.False(SettingsSync.Apply(second, "dt:" + DisappearPrefs.DirectKey(Account), "7777"));   // a timer a newer version offers is not used here
        Assert.False(SettingsSync.Apply(second, "dt:" + DisappearPrefs.DirectKey(Account), "x"));
        Assert.Equal(TimeSpan.FromDays(7), DisappearPrefs.Get(second, DisappearPrefs.DirectKey(Account)));

        foreach (var name in sent.Keys) Assert.True(SettingsSync.Apply(second, name, null));
        Assert.Empty(second.DisappearTimers);
    }
}
