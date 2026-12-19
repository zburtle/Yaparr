using Yaparr.Screen;

namespace Yaparr.Tests;

public class MacCameraTests
{
    [Fact]
    public void A_mac_camera_is_opened_by_its_number_with_no_microphone() =>
        Assert.Equal("1:none", new CameraDevice("avfoundation", "1", "FaceTime HD Camera").Url);

    [Fact]
    public void Asking_a_mac_for_its_cameras_gives_a_list_and_does_not_fail()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var names = Cameras.MacNamesForTest();
        Assert.NotNull(names);
        Assert.All(names, name => Assert.False(string.IsNullOrWhiteSpace(name)));
    }
}
