using Avalonia;
using Avalonia.iOS;
using Foundation;
using Yaparr.AndroidApp;

namespace Yaparr.IosApp;

[Register("AppDelegate")]
public class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) => base.CustomizeAppBuilder(builder).WithInterFont();
}
