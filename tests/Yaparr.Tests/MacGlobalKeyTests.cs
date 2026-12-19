using Avalonia.Input;
using Yaparr.Desktop;

namespace Yaparr.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public class MacGlobalKeyTests
{
    [Theory]
    [InlineData(Key.F13, 105)]
    [InlineData(Key.F1, 122)]
    [InlineData(Key.Space, 49)]
    [InlineData(Key.A, 0)]
    [InlineData(Key.Up, 126)]
    public void A_key_has_the_code_macOS_gives_it(Key key, int code) => Assert.Equal(code, MacGlobalKeyHook.KeyCodeOf(key));

    [Fact]
    public void Every_function_key_the_settings_offer_is_known()
    {
        for (var key = Key.F1; key <= Key.F20; key++) Assert.NotNull(MacGlobalKeyHook.KeyCodeOf(key));
    }

    [Fact]
    public void No_two_keys_share_a_code()
    {
        var codes = Enum.GetValues<Key>().Distinct().Select(MacGlobalKeyHook.KeyCodeOf).Where(c => c != null).ToList();
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }
}
