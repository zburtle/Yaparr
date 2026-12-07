using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Tests;

// The check at startup: damaged files are set aside and repaired from a good copy, and nothing good is touched.
public class ProfileCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-check-" + Guid.NewGuid().ToString("N"));
    private readonly AppData _data;

    public ProfileCheckTests() => _data = new AppData(_dir);

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private string At(string name) => Path.Combine(_dir, name);

    private static AppSettings WithRoom() => new()
    {
        DisplayName = "Sam",
        VoiceSensitivity = 40,
        PrivateRooms = { new PrivateRoomSetting { Label = "Den", Key = "some-key" } },
    };

    [Fact]
    public void An_empty_profile_has_nothing_to_report()
    {
        var report = ProfileCheck.Run(_data);

        Assert.Empty(report.Log);
        Assert.Null(report.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_good_profile_is_left_as_it_is()
    {
        _data.SaveSettings(WithRoom());
        using var identity = _data.LoadOrCreateIdentity();
        var before = File.ReadAllBytes(At("settings.json"));

        var report = ProfileCheck.Run(_data);

        Assert.Empty(report.Log);
        Assert.Null(report.Message);
        Assert.Equal(before, File.ReadAllBytes(At("settings.json")));
        Assert.True(File.Exists(At("identity.key.good")));
    }

    [Fact]
    public void An_unset_nullable_number_is_not_taken_for_damage()
    {
        // The sidebar's width is null until it is dragged; reading that as a bad value repaired the settings at every start.
        _data.SaveSettings(new AppSettings { DisplayName = "Sam", SidebarWidth = null });
        using var identity = _data.LoadOrCreateIdentity();

        var report = ProfileCheck.Run(_data);

        Assert.Empty(report.Log);
        Assert.Null(report.Message);
        Assert.Null(_data.LoadSettings().SidebarWidth);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { (byte)'{', (byte)'"' })]
    public void Damaged_settings_come_back_from_the_copy_and_are_kept_aside(byte[] damage)
    {
        _data.SaveSettings(WithRoom());
        File.WriteAllBytes(At("settings.json"), damage);

        var report = ProfileCheck.Run(_data);

        Assert.Equal("Den", Assert.Single(_data.LoadSettings().PrivateRooms).Label);
        Assert.Equal(damage, File.ReadAllBytes(At("settings.json.damaged")));
        Assert.NotNull(report.Message);
    }

    [Fact]
    public void Missing_settings_come_back_from_the_copy()
    {
        _data.SaveSettings(WithRoom());
        File.Delete(At("settings.json"));

        ProfileCheck.Run(_data);

        Assert.Equal("Sam", _data.LoadSettings().DisplayName);
    }

    [Fact]
    public void Damaged_settings_without_a_copy_are_set_aside_not_written_over()
    {
        File.WriteAllText(At("settings.json"), "not json at all");

        var report = ProfileCheck.Run(_data);

        Assert.False(File.Exists(At("settings.json")));
        Assert.Equal("not json at all", File.ReadAllText(At("settings.json.damaged")));
        Assert.Contains("no good copy", report.Message);
    }

    [Fact]
    public void One_bad_value_does_not_cost_the_others()
    {
        File.WriteAllText(At("settings.json"), """
            { "DisplayName": "Sam", "VoiceSensitivity": "loud", "KnownPeers": null, "SoundboardVolume": 5000,
              "PrivateRooms": [ null, { "Label": "Gone", "Key": null }, { "Label": null, "Key": "some-key" } ] }
            """);

        var report = ProfileCheck.Run(_data);
        var settings = _data.LoadSettings();

        Assert.Equal("Sam", settings.DisplayName);
        Assert.Equal(new AppSettings().VoiceSensitivity, settings.VoiceSensitivity);
        Assert.Empty(settings.KnownPeers);
        Assert.Equal(200, settings.SoundboardVolume);
        Assert.Equal("some-key", Assert.Single(settings.PrivateRooms).Key);
        Assert.NotNull(report.Message);
        Assert.Null(ProfileCheck.Run(_data).Message);      // repaired once, then good
    }

    [Fact]
    public void A_bad_value_is_taken_from_the_copy()
    {
        _data.SaveSettings(WithRoom());
        File.WriteAllText(At("settings.json"), """{ "DisplayName": "Newer", "PrivateRooms": 7 }""");

        ProfileCheck.Run(_data);
        var settings = _data.LoadSettings();

        Assert.Equal("Newer", settings.DisplayName);
        Assert.Equal("Den", Assert.Single(settings.PrivateRooms).Label);
    }

    [Fact]
    public void Settings_that_are_unset_may_stay_unset()
    {
        _data.SaveSettings(new AppSettings());

        Assert.Empty(ProfileCheck.Run(_data).Log);
    }

    [Fact]
    public void A_damaged_identity_comes_back_from_the_copy()
    {
        string id;
        using (var identity = _data.LoadOrCreateIdentity()) id = identity.Id.Value;
        File.WriteAllBytes(At("identity.key"), new byte[64]);

        var report = ProfileCheck.Run(_data);
        using var again = _data.LoadOrCreateIdentity();

        Assert.Equal(id, again.Id.Value);
        Assert.NotNull(report.Message);
    }

    [Fact]
    public void A_damaged_history_key_comes_back_from_the_copy()
    {
        var key = HistoryCipher.LoadOrCreate(At("history.key")).DatabaseKey();
        ProfileCheck.Run(_data);
        File.WriteAllBytes(At("history.key"), new byte[5]);

        ProfileCheck.Run(_data);

        Assert.Equal(key, HistoryCipher.LoadOrCreate(At("history.key")).DatabaseKey());
    }

    [Fact]
    public void A_removed_vpn_configuration_is_not_brought_back()
    {
        File.WriteAllText(At("vpn.conf.good"), "anything");

        ProfileCheck.Run(_data);

        Assert.False(File.Exists(At("vpn.conf")));
    }

    [Fact]
    public void Damaged_caches_are_set_aside_without_a_word_to_the_person()
    {
        File.WriteAllText(At("peers.json"), """{ "room": null }""");
        File.WriteAllText(At("clocks.json"), "{");

        var report = ProfileCheck.Run(_data);

        Assert.False(File.Exists(At("peers.json")));
        Assert.False(File.Exists(At("clocks.json")));
        Assert.Equal(2, report.Log.Count);
        Assert.Null(report.Message);
    }

    [Fact]
    public void A_file_another_program_holds_is_left_alone()
    {
        if (!OperatingSystem.IsWindows()) return;
        _data.SaveSettings(WithRoom());
        using (new FileStream(At("settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(ProfileCheck.Run(_data).Message);

        Assert.False(File.Exists(At("settings.json.damaged")));
    }

    [Fact]
    public void Nothing_is_brought_back_while_a_log_out_is_waiting()
    {
        _data.SaveSettings(WithRoom());
        File.Delete(At("settings.json"));
        _data.RequestLogOut();

        ProfileCheck.Run(_data);

        Assert.False(File.Exists(At("settings.json")));
    }

    [Fact]
    public void Restoring_a_profile_drops_the_copies_of_the_old_one()
    {
        _data.SaveSettings(WithRoom());
        using (var identity = _data.LoadOrCreateIdentity()) { }
        File.WriteAllText(At("vpn.conf.good"), "old");
        var staging = Path.Combine(_dir, "staged");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "settings.json"), JsonSerializer.Serialize(new AppSettings { DisplayName = "Other" }));

        _data.ApplyStagedProfile(staging);

        Assert.False(File.Exists(At("settings.json.good")));
        Assert.False(File.Exists(At("identity.key.good")));
        Assert.False(File.Exists(At("vpn.conf.good")));
    }
}
