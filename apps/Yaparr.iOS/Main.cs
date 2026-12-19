using UIKit;

namespace Yaparr.IosApp;

public static class Program
{
    // The entry point iOS calls: it starts UIKit with the app delegate that sets Avalonia up.
    public static void Main(string[] args) => UIApplication.Main(args, null, typeof(Yaparr.IosApp.AppDelegate));
}
