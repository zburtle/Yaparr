using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Tests;

public class CompanionTextTests
{
    [Fact]
    public void Each_state_of_the_other_devices_call_has_its_own_line_and_no_call_has_none()
    {
        using var device = PeerIdentity.Generate();
        Assert.Equal("", CompanionText.Of(null));
        var live = CompanionText.Of(new OtherDeviceCall(device.Id, "voice", CanMirror: true, Live: true));
        var waiting = CompanionText.Of(new OtherDeviceCall(device.Id, "voice", CanMirror: true, Live: false));
        var cannot = CompanionText.Of(new OtherDeviceCall(device.Id, "voice", CanMirror: false, Live: false));
        Assert.Equal(3, new[] { live, waiting, cannot }.Distinct().Count());
        Assert.All(new[] { live, waiting, cannot }, line => Assert.StartsWith("In the call on your other device", line));
        Assert.DoesNotContain("out of reach", live);
        Assert.Contains("out of reach", cannot);
    }

    [Fact]
    public void Every_way_an_order_can_fail_says_so_and_a_success_says_nothing()
    {
        Assert.Equal("", CompanionText.Of(CallControlResult.Done));
        var failures = Enum.GetValues<CallControlResult>().Where(r => r != CallControlResult.Done).Select(CompanionText.Of).ToList();
        Assert.All(failures, line => Assert.NotEmpty(line));
        Assert.Equal(failures.Count, failures.Distinct().Count());
        // The one that has the person do something names where.
        Assert.Contains("voice settings", CompanionText.Of(CallControlResult.NotAllowed));
    }
}
