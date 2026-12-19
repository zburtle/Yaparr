using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Yaparr.AppCore;

namespace Yaparr.IosApp;

/// <summary>
/// The first screen, while the app is brought up to what the Android app is. It only shows that the shared library runs on the phone: where the profile is kept
/// and whether there is an account in it.
/// </summary>
internal sealed class StartView : UserControl
{
    public StartView()
    {
        var data = new AppData(AppData.DefaultDirectory);
        Content = new StackPanel
        {
            Margin = new Thickness(24, 64, 24, 24),
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children =
            {
                new TextBlock { Text = "Yaparr", FontSize = 28, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                new TextBlock { Text = data.HasIdentity ? "There is an account on this phone." : "No account on this phone yet.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = "The iPhone app is being built. See docs/ios-app.md.", Opacity = 0.7, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            },
        };
    }
}
