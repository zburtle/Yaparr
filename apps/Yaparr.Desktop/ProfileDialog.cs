using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>Everything about you in one card: your picture, your name, your status and Do Not Disturb, your bio and links, and your peer ID to copy.
/// Nothing changes until Save; the status, bio and links are optional, and leaving a box empty shares nothing.</summary>
public static class ProfileDialog
{
    /// <summary>What was saved. <see cref="AvatarChanged"/> tells a new or removed picture (then <see cref="Avatar"/> is the new one, or null) from an unchanged one.</summary>
    public sealed record Result(string Name, bool AvatarChanged, byte[]? Avatar, UserProfile Profile, UserStatus Status);

    /// <summary>Shows the card, starting from what is set now. <paramref name="apply"/> saves an answer and gives null, or gives what is wrong with it,
    /// which is shown on the card so it stays open to be fixed. Gives false when it was closed without saving.</summary>
    public static async Task<bool> AskAsync(Window owner, string name, byte[]? avatar, string peerId, UserProfile profile, UserStatus status, Func<Result, string?> apply)
    {
        bool saved = false;
        TextBox Box(string? text, int max, string hint, bool multi = false) => new()
        {
            Text = text ?? "", MaxLength = max, PlaceholderText = hint,
            AcceptsReturn = multi, TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multi ? 72 : 0,
        };
        // The small grey headings the main window uses, set here since its styles do not reach this window.
        TextBlock Label(string text, double top = 10) => new() { Text = text, Classes = { "muted" }, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, top, 0, 2) };
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "muted", "small" } };
        Button Small(string text) => new() { Content = text, Padding = new Thickness(10, 4), FontSize = 13, HorizontalContentAlignment = HorizontalAlignment.Center };

        var dialog = new Window
        {
            Title = "Your profile", Width = 460, SizeToContent = SizeToContent.Height, MaxHeight = 760, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        // The picture, with your name beside it. Choosing or removing a picture only shows it here until Save.
        byte[]? picture = avatar;
        bool pictureChanged = false;
        var nameBox = Box(name, 64, "Your name");
        var initial = new TextBlock { FontSize = 26 };
        var face = new Border { Classes = { "avatar" }, Width = 72, Height = 72, Child = initial, VerticalAlignment = VerticalAlignment.Top };
        var choose = Small("Change picture");
        var remove = Small("Remove");
        remove.Classes.Add("ghost");
        void ShowFace()
        {
            IBrush? brush = null;
            if (picture != null)
                try { brush = new ImageBrush(new Avalonia.Media.Imaging.Bitmap(new MemoryStream(picture))) { Stretch = Stretch.UniformToFill }; }
                catch (Exception) { brush = null; }
            var typed = string.IsNullOrWhiteSpace(nameBox.Text) ? name : nameBox.Text.Trim();
            face.Background = brush ?? Avatars.BrushFor(typed);
            initial.Text = brush != null ? "" : Avatars.Initial(typed);
            remove.IsVisible = picture != null;
        }
        nameBox.TextChanged += (_, _) => { if (picture == null) ShowFace(); };

        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
        void Fail(string text) { error.Text = text; error.IsVisible = true; }

        choose.Click += async (_, _) =>
        {
            var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose your profile picture",
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Pictures") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp" } } },
            });
            if (files.Count == 0) return;
            try
            {
                await using var stream = await files[0].OpenReadAsync();
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                if (copy.Length > 40 * 1024 * 1024) { Fail("That file is too big to use as a picture."); return; }
                picture = AppCore.ImageTools.Avatar(copy.ToArray());
                pictureChanged = true;
                error.IsVisible = false;
                ShowFace();
            }
            catch (ArgumentException ex) { Fail(ex.Message); }
            catch (IOException ex) { Fail("Could not read that file: " + ex.Message); }
        };
        remove.Click += (_, _) => { picture = null; pictureChanged = avatar != null; ShowFace(); };
        ShowFace();

        var who = new StackPanel { Spacing = 6, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(Label("Name", 0));
        who.Children.Add(nameBox);
        who.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { choose, remove } });
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Grid.SetColumn(who, 1);
        top.Children.Add(face);
        top.Children.Add(who);

        // Status and Do Not Disturb.
        var emoji = Box(status.Emoji, ChatNode.MaxStatusEmoji, "🙂");
        emoji.Width = 56;
        emoji.HorizontalContentAlignment = HorizontalAlignment.Center;
        emoji.FontFamily = MainWindow.EmojiFont;
        var text = Box(status.Text, ChatNode.MaxStatusText, "What are you up to?");
        text.Margin = new Thickness(6, 0, 0, 0);
        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Grid.SetColumn(text, 1);
        statusRow.Children.Add(emoji);
        statusRow.Children.Add(text);
        var dnd = new CheckBox { Content = "Do Not Disturb", IsChecked = status.Dnd, Margin = new Thickness(0, 4, 0, 0) };
        ToolTip.SetTip(dnd, "Silences notifications on all your devices, and tells the people in your rooms");

        // Bio and links.
        var bio = Box(profile.Bio, ChatNode.MaxBio, "A few words about you", multi: true);
        var links = Enumerable.Range(0, ChatNode.MaxProfileLinks)
            .Select(i => Box(i < profile.Links.Count ? profile.Links[i] : "", ChatNode.MaxProfileLink, "https://…")).ToArray();
        var linkList = new StackPanel { Spacing = 6 };
        foreach (var l in links) linkList.Children.Add(l);

        // Your peer ID, to give to someone who wants to open a direct chat with you.
        var id = new SelectableTextBlock { Text = peerId, FontFamily = new FontFamily("Consolas, Menlo, DejaVu Sans Mono, monospace"), TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var copy = Small("Copy");
        copy.VerticalAlignment = VerticalAlignment.Center;
        copy.Margin = new Thickness(10, 0, 0, 0);
        copy.Click += async (_, _) => copy.Content = await Dialogs.CopyAsync(dialog, peerId) ? "Copied" : "Try again";
        var idRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(copy, 1);
        idRow.Children.Add(id);
        idRow.Children.Add(copy);

        var panel = new StackPanel { Margin = new Thickness(18, 12, 18, 4) };
        panel.Children.Add(top);
        panel.Children.Add(Label("Status", 18));
        panel.Children.Add(statusRow);
        panel.Children.Add(dnd);
        panel.Children.Add(Label("About me"));
        panel.Children.Add(bio);
        panel.Children.Add(Label("Links (up to three, http or https)"));
        panel.Children.Add(linkList);
        panel.Children.Add(Label("Your peer ID"));
        panel.Children.Add(idRow);
        panel.Children.Add(Note("Give it to someone so they can open a direct chat with you."));
        panel.Children.Add(Note("Everything here is shown to the people in your rooms. Your bio and links are signed by you, so nobody can change them on the way."));
        ((TextBlock)panel.Children[^1]).Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(error);

        var save = new Button { Content = "Save", MinWidth = 80, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        save.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        var clear = new Button { Content = "Clear status and about me", HorizontalContentAlignment = HorizontalAlignment.Center };
        clear.Classes.Add("ghost");
        ToolTip.SetTip(clear, "Empties the status, bio and links here; Save to share nothing");
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(18, 10, 18, 16) };
        DockPanel.SetDock(clear, Dock.Left);
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(save, Dock.Right);
        save.Margin = new Thickness(0, 0, 8, 0);
        footer.Children.Add(clear);
        footer.Children.Add(cancel);
        footer.Children.Add(save);

        var body = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        body.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        dialog.Content = body;

        save.Click += (_, _) =>
        {
            var newName = (nameBox.Text ?? "").Trim();
            if (newName.Length == 0) { Fail("Your name cannot be empty."); return; }
            var typed = AppCore.ProfileText.ParseLinks(links.Select(l => l.Text));
            var bad = typed.FirstOrDefault(l => !ChatNode.IsProfileLink(l));
            if (bad != null) { Fail($"“{bad}” is not a web address that can be shown (http or https, no spaces)."); return; }
            var answer = new Result(newName, pictureChanged, picture,
                new UserProfile((bio.Text ?? "").Trim(), typed), new UserStatus((text.Text ?? "").Trim(), (emoji.Text ?? "").Trim(), dnd.IsChecked == true));
            if (apply(answer) is { } problem) { Fail(problem); return; }
            saved = true;
            dialog.Close();
        };
        clear.Click += (_, _) =>
        {
            emoji.Text = "";
            text.Text = "";
            bio.Text = "";
            foreach (var l in links) l.Text = "";
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => nameBox.Focus();
        await dialog.ShowCardAsync(owner);
        return saved;
    }
}
