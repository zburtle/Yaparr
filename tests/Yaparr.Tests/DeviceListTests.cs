using Yaparr.AppCore;

namespace Yaparr.Tests;

public class DeviceListTests
{
    private static readonly string A = new('a', 64), B = new('b', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_device_lists_itself_under_its_own_name_and_keeps_a_name_you_gave_it()
    {
        var s = new AppSettings();
        Assert.True(DeviceList.Touch(s, A, "DESKTOP-7", DeviceList.Computer, Now));
        Assert.Equal("DESKTOP-7", DeviceList.NameOf(s, A));

        Assert.True(DeviceList.Rename(s, A, "  Office PC "));
        Assert.Equal("Office PC", DeviceList.NameOf(s, A));

        // It says it is there again much later: the name stays yours, only the time moves.
        Assert.True(DeviceList.Touch(s, A, "DESKTOP-7", DeviceList.Computer, Now.AddDays(1)));
        Assert.Equal("Office PC", DeviceList.NameOf(s, A));
        Assert.Equal(Now.AddDays(1), Assert.Single(DeviceList.All(s)).Seen);
    }

    [Fact]
    public void Saying_it_is_there_does_not_change_the_settings_more_than_every_few_hours()
    {
        var s = new AppSettings();
        DeviceList.Touch(s, A, "Pixel", DeviceList.Phone, Now);
        Assert.False(DeviceList.Touch(s, A, "Pixel", DeviceList.Phone, Now.AddHours(1)));
        Assert.False(DeviceList.Touch(s, A, "Pixel", DeviceList.Phone, Now.AddHours(5)));
        Assert.True(DeviceList.Touch(s, A, "Pixel", DeviceList.Phone, Now.AddHours(7)));
    }

    [Fact]
    public void Names_are_cleaned_and_an_empty_one_is_refused()
    {
        var s = new AppSettings();
        DeviceList.Touch(s, A, "PC", DeviceList.Computer, Now);
        Assert.False(DeviceList.Rename(s, A, "   "));
        Assert.False(DeviceList.Rename(s, B, "Unknown device"));
        DeviceList.Rename(s, A, new string('x', 200) + "\n");
        Assert.Equal(DeviceList.MaxName, DeviceList.NameOf(s, A)!.Length);
    }

    [Fact]
    public void The_list_is_the_same_on_another_device_through_the_synced_settings()
    {
        var mine = new AppSettings();
        DeviceList.Touch(mine, A, "Laptop", DeviceList.Computer, Now);
        DeviceList.Rename(mine, A, "Laptop at home");

        var other = new AppSettings();
        foreach (var (name, value) in SettingsSync.Snapshot(mine)) SettingsSync.Apply(other, name, value);

        var known = Assert.Single(DeviceList.All(other));
        Assert.Equal("Laptop at home", known.Name);
        Assert.Equal(A, known.Id);
        Assert.Equal(Now, known.Seen);
    }

    [Fact]
    public void A_forgotten_device_leaves_every_list_and_comes_back_when_it_is_next_seen()
    {
        var mine = new AppSettings();
        DeviceList.Touch(mine, A, "Laptop", DeviceList.Computer, Now);
        Assert.True(SettingsSync.Apply(mine, "device:" + A, null));
        Assert.Empty(DeviceList.All(mine));

        Assert.True(DeviceList.Touch(mine, A, "Laptop", DeviceList.Computer, Now.AddDays(2)));
        Assert.Single(DeviceList.All(mine));
        Assert.True(DeviceList.Forget(mine, A));
        Assert.False(DeviceList.Forget(mine, A));
    }

    [Fact]
    public void Garbage_from_another_device_and_too_many_devices_are_not_taken()
    {
        var s = new AppSettings();
        Assert.False(DeviceList.Apply(s, "nothex", "{\"n\":\"x\",\"k\":\"phone\",\"s\":1}"));
        Assert.False(DeviceList.Apply(s, A, "not json"));
        Assert.False(DeviceList.Apply(s, A, ""));
        Assert.Empty(s.Devices);

        for (int i = 0; i < DeviceList.Max; i++)
            Assert.True(DeviceList.Touch(s, i.ToString("x").PadLeft(64, '0'), "d" + i, DeviceList.Computer, Now));
        Assert.False(DeviceList.Touch(s, A, "one too many", DeviceList.Computer, Now));
        Assert.False(DeviceList.Apply(s, B, "{\"n\":\"x\",\"k\":\"phone\",\"s\":1}"));
    }

    [Fact]
    public void The_list_puts_the_most_recently_seen_first_and_says_how_long_ago()
    {
        var s = new AppSettings();
        DeviceList.Touch(s, A, "Old", DeviceList.Computer, Now.AddDays(-3));
        DeviceList.Touch(s, B, "New", DeviceList.Phone, Now);
        Assert.Equal(new[] { "New", "Old" }, DeviceList.All(s).Select(d => d.Name));
        Assert.Equal("seen just now", DeviceList.SeenText(Now, Now));
        Assert.Equal("seen 3 hours ago", DeviceList.SeenText(Now.AddHours(-3), Now));
        Assert.Equal("seen yesterday", DeviceList.SeenText(Now.AddHours(-30), Now));
        Assert.Equal("seen 3 days ago", DeviceList.SeenText(Now.AddDays(-3), Now));
    }
}
