using Avalonia.Controls;
using Avalonia.Layout;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>Everyone a message was sent to, those still to confirm it first, in a window that scrolls (a very large room has more names than a tooltip holds).</summary>
internal static class DeliveryDialog
{
    public static Task ShowAsync(Window owner, IReadOnlyList<DeliveryRecipient> recipients)
    {
        var list = new StackPanel { Spacing = 4 };
        void Section(string title, IReadOnlyList<DeliveryRecipient> people)
        {
            if (people.Count == 0) return;
            list.Children.Add(new TextBlock { Text = $"{title} ({people.Count})", FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Avalonia.Thickness(0, 8, 0, 2) });
            foreach (var person in people) list.Children.Add(new TextBlock { Text = person.Name, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
        }
        Section("Not confirmed yet", recipients.Where(r => !r.Delivered).ToList());
        Section("Received", recipients.Where(r => r.Delivered).ToList());

        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true, IsDefault = true };
        var note = new TextBlock { Text = "Confirmations are watched for about ten minutes after sending.", TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 };
        var panel = new DockPanel { Margin = new Avalonia.Thickness(16) };
        DockPanel.SetDock(close, Dock.Bottom);
        DockPanel.SetDock(note, Dock.Bottom);
        panel.Children.Add(close);
        panel.Children.Add(note);
        panel.Children.Add(new ScrollViewer { Content = list, Margin = new Avalonia.Thickness(0, 0, 0, 8) });
        var window = new Window
        {
            Title = "Delivery details",
            Width = 360, Height = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = panel,
        };
        close.Click += (_, _) => window.Close();
        return window.ShowCardAsync(owner);
    }
}
