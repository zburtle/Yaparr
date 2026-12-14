using Yaparr.Desktop;

namespace Yaparr.Tests;

/// <summary>A release carries Yaparr Relay beside the desktop app: the app must never take it for its own update.</summary>
public class RelayAssetTests
{
    [Theory]
    [InlineData("YaparrRelay-1.150.0-x64.zip")]
    public void The_relay_installer_is_not_an_update_of_the_app(string name)
    {
        Assert.False(Updater.IsInstaller(name));
        Assert.False(Updater.IsVelopackSetup(name));
    }
}
