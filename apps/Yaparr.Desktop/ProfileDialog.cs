using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>The window for your bio, links, custom status and Do Not Disturb. Everything is optional; leaving a box empty shares nothing.</summary>
public static class ProfileDialog
{
    public sealed record Result(UserProfile Profile, UserStatus Status);

    /// <summary>Asks for the profile and status, starting from what is set now; null when it was cancelled.</summary>
    public static async Task<Result?> AskAsync(Window owner, UserProfile profile, UserStatus status)
    {
        Result? result = null;
        TextBox Box(string? text, int max, string hint, bool multi = false) => new()
        {
            Text = text ?? "", MaxLength = max, PlaceholderText = hint,
            AcceptsReturn = multi, TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multi ? 80 : 0,
        };
        TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };

        var emoji = Box(status.Emoji, ChatNode.MaxStatusEmoji, "🙂");
        emoji.Width = 70;
        var text = Box(status.Text, ChatNode.MaxStatusText, "What are you up to?");
        var dnd = new CheckBox { Content = "Do Not Disturb (silence notifications on all my devices)", IsChecked = status.Dnd };
        var bio = Box(profile.Bio, ChatNode.MaxBio, "A few words about you", multi: true);
        var links = Enumerable.Range(0, ChatNode.MaxProfileLinks)
            .Select(i => Box(i < profile.Links.Count ? profile.Links[i] : "", ChatNode.MaxProfileLink, "https://…")).ToArray();
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, IsVisible = false };

        var save = new Button { Content = "Save", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        save.Classes.Add("primary");
        var clear = new Button { Content = "Clear everything", HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };

        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 6 };
        panel.Children.Add(Note("Both are optional and shown to everyone in your rooms. The bio and links are signed by you, so nobody can change them on the way."));
        panel.Children.Add(Label("Status"));
        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        text.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(text, 1);
        statusRow.Children.Add(emoji);
        statusRow.Children.Add(text);
        panel.Children.Add(statusRow);
        panel.Children.Add(dnd);
        panel.Children.Add(Label("About me"));
        panel.Children.Add(bio);
        panel.Children.Add(Label("Links (up to three, http or https)"));
        foreach (var l in links) panel.Children.Add(l);
        panel.Children.Add(error);
        panel.Children.Add(new DockPanel
        {
            Margin = new Thickness(0, 8, 0, 0), LastChildFill = false,
            Children = { Dock(clear, Avalonia.Controls.Dock.Left), Dock(cancel, Avalonia.Controls.Dock.Right), Dock(save, Avalonia.Controls.Dock.Right) },
        });

        var dialog = new Window
        {
            Title = "Profile and status", Width = 480, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
        };
        save.Click += (_, _) =>
        {
            var typed = AppCore.ProfileText.ParseLinks(links.Select(l => l.Text));
            var bad = typed.FirstOrDefault(l => !ChatNode.IsProfileLink(l));
            if (bad != null) { error.Text = $"“{bad}” is not a web address that can be shown (http or https, no spaces)."; error.IsVisible = true; return; }
            result = new Result(new UserProfile((bio.Text ?? "").Trim(), typed), new UserStatus((text.Text ?? "").Trim(), (emoji.Text ?? "").Trim(), dnd.IsChecked == true));
            dialog.Close();
        };
        clear.Click += (_, _) =>
        {
            result = new Result(new UserProfile("", Array.Empty<string>()), new UserStatus());
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { dialog.Close(); e.Handled = true; } };
        await dialog.ShowCardAsync(owner);
        return result;
    }

    private static T Dock<T>(T control, Dock side) where T : Control
    {
        DockPanel.SetDock(control, side);
        if (side == Avalonia.Controls.Dock.Right) control.Margin = new Thickness(8, 0, 0, 0);
        return control;
    }
}
