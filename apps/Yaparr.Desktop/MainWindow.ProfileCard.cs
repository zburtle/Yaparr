using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// The profile card: a click on a name (or picture) beside a message shows who it is, with their status, bio and links when they have shared them.
public partial class MainWindow
{
    private void SenderCard_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || _node == null || sender is not Control anchor || anchor.DataContext is not MessageVm { Account: { Length: 64 } account } message) return;
        e.Handled = true;
        ShowProfileCard(anchor, ProfileCard.For(_node, new PeerId(account), message.Sender));
    }

    private void ShowProfileCard(Control anchor, ProfileCard card)
    {
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var body = new StackPanel { Spacing = 6, MaxWidth = 300, MinWidth = 220 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var picture = AvatarPictures.For(card.Account);
        head.Children.Add(new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Background = picture ?? Avatars.BrushFor(card.Name),
            Child = picture != null ? null : new TextBlock { Text = Avatars.Initial(card.Name), FontSize = 16, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        head.Children.Add(new TextBlock { Text = card.IsMe ? card.Name + " (you)" : card.Name, FontWeight = FontWeight.SemiBold, FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 230 });
        body.Children.Add(head);

        if (card.HasStatus) body.Children.Add(new TextBlock { Text = card.Status, TextWrapping = TextWrapping.Wrap });
        if (card.HasBio) body.Children.Add(new TextBlock { Text = card.Bio, TextWrapping = TextWrapping.Wrap, FontStyle = FontStyle.Italic });
        foreach (var link in card.Links)
        {
            var url = link;
            var button = new Button { Content = url, Classes = { "ghost" }, Padding = new Thickness(0, 2), HorizontalAlignment = HorizontalAlignment.Left, Foreground = (IBrush?)this.FindResource("Accent") ?? Brushes.SteelBlue };
            ToolTip.SetTip(button, "Opens in your browser, after asking");
            button.Click += async (_, _) => { flyout.Hide(); await OpenLinkAsync(url); };
            body.Children.Add(button);
        }
        if (card.IsEmpty) body.Children.Add(new TextBlock { Text = card.EmptyText, TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });

        if (!card.IsMe && _node?.IsBlocked(new PeerId(card.Account)) == false)
        {
            var chat = new Button { Content = "Send a direct message", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            chat.Click += async (_, _) => { flyout.Hide(); await OpenDirectAsync(new PeerId(card.Account)); };
            body.Children.Add(chat);
        }
        flyout.Content = body;
        flyout.ShowAt(anchor);
    }
}
