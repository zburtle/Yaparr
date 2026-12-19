using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Yaparr.AndroidApp;

public partial class App : Avalonia.Application
{
    /// <summary>Reads a QR code with the camera. Null where there is nothing to scan with (the iPhone app, for now).</summary>
    public static QrScanner? Scanner { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime single)
            single.MainView = new MainView();
        base.OnFrameworkInitializationCompleted();
    }
}
