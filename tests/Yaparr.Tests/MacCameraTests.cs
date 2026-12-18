using Yaparr.Screen;

namespace Yaparr.Tests;

public class MacCameraTests
{
    [Fact]
    public void A_mac_camera_is_opened_by_its_number_with_no_microphone() =>
        Assert.Equal("1:none", new CameraDevice("avfoundation", "1", "FaceTime HD Camera").Url);
}
