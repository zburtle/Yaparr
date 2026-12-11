using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>
/// Shows the one-time code that links another device, as text and as a QR code for a phone. The code works once: it holds no key, the new device has to meet this one (which stays on
/// and connected) to get its identity, and it stops working after ten minutes, after a few wrong tries and once a device has used it. The dialog says when the device is linked.
/// </summary>
internal static class LinkQrDialog
{
    public static async Task ShowAsync(Window owner, LinkOffer offer)
    {
        var matrix = AppCore.LinkQr.Matrix(offer.Code);
        // Four pixels to a square: smaller ones are hard for a phone camera to tell apart.
        double side = Math.Max(300, matrix.GetLength(0) * 4);
        var code = new TextBox { Text = offer.Passphrase, IsReadOnly = true, FontSize = 20, FontFamily = new Avalonia.Media.FontFamily("Consolas, monospace"), HorizontalContentAlignment = HorizontalAlignment.Center };
        var status = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var done = new Button { Content = "Cancel", MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center };
        var dialog = new Window
        {
            Title = "Link another device",
            Width = Math.Max(side + 32, 440),
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "On the new device, choose \"Link this device\" and type this code, or on a phone scan the QR code. It works once, and this computer has to stay on and connected until the other device has used it. " +
                               "Keep it to yourself: whoever uses it first becomes you.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    code,
                    new QrView { Matrix = matrix, Width = side, Height = side, HorizontalAlignment = HorizontalAlignment.Center },
                    status,
                    done,
                },
            },
        };
        done.Click += (_, _) => dialog.Close();

        void Show()
        {
            var left = offer.Expires - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) { dialog.Close(); return; }
            status.Text = $"Waiting for the new device…  This code works for {(int)left.TotalMinutes}:{left.Seconds:00} more.";
        }
        Show();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Show();
        timer.Start();
        _ = offer.Result.ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            timer.Stop();
            if (t.Result) { status.Text = "Linked. The new device is on your account now."; done.Content = "Done"; }
            else { status.Text = "This code can no longer be used. Make a new one."; done.Content = "Close"; }
        }), TaskScheduler.Default);
        dialog.Closed += (_, _) => { timer.Stop(); offer.Dispose(); };
        await dialog.ShowCardAsync(owner);
    }
}
