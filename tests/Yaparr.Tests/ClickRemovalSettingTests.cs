using System.Text.Json;
using Yaparr.AppCore;

namespace Yaparr.Tests;

public class ClickRemovalSettingTests
{
    [Theory]
    [InlineData("{}")]
    // What every settings file saved while it was off by default says.
    [InlineData("{\"VoiceClickSuppression\": false}")]
    public void Clicks_are_taken_out_unless_turned_off(string saved) =>
        Assert.True(JsonSerializer.Deserialize<AppSettings>(saved)!.VoiceClickSuppression);

    [Fact]
    public void Turning_it_off_is_remembered()
    {
        var saved = JsonSerializer.Serialize(new AppSettings { VoiceClickSuppression = false });
        Assert.False(JsonSerializer.Deserialize<AppSettings>(saved)!.VoiceClickSuppression);
    }
}
