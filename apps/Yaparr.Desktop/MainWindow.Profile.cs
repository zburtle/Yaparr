using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Your bio, links, custom status and Do Not Disturb: editing them (all optional, nothing is shared until you do), and showing other people's.
public partial class MainWindow
{
    private async void EditProfile_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) return;
        var answer = await ProfileDialog.AskAsync(this, _node.MyProfile, _node.MyStatus);
        if (answer == null) return;
        try
        {
            _node.SetProfile(answer.Profile.Bio, answer.Profile.Links);
            _node.SetStatus(answer.Status);
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = ex.Message;
            return;
        }
        ShowOwnProfile();
        StatusText.Text = answer.Profile.IsEmpty && answer.Status.IsEmpty ? "Your profile and status are cleared." : "Your profile and status are saved. The people in your rooms will see them.";
    }

    private void Dnd_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) return;
        var now = _node.MyStatus;
        _node.SetStatus(now with { Dnd = DndCheck.IsChecked == true });
        StatusText.Text = DndCheck.IsChecked == true ? "Do Not Disturb is on: no sounds, flashes or pop-ups, on any of your devices." : "Do Not Disturb is off.";
    }

    // The header's details: what you share now, and whether Do Not Disturb is on (it may have been changed on another of your devices).
    private void ShowOwnProfile()
    {
        if (_node == null) return;
        var status = _node.MyStatus;
        var profile = _node.MyProfile;
        // Under your name: what you share, or a nudge when there is nothing yet.
        var empty = ProfileText.StatusLine(status).Length == 0 && profile.Bio.Length == 0 && profile.Links.Count == 0;
        var summary = empty ? "Set a status" : ProfileText.Summary(status, profile);
        var emoji = status.Emoji.Trim();
        ProfileSummaryText.Inlines?.Clear();
        if (!empty && emoji.Length > 0 && summary.StartsWith(emoji, StringComparison.Ordinal))
        {
            // The emoji in its own colour font, so it shows in full colour next to the muted words.
            ProfileSummaryText.Inlines ??= new Avalonia.Controls.Documents.InlineCollection();
            ProfileSummaryText.Inlines.Add(new Avalonia.Controls.Documents.Run(emoji) { FontFamily = EmojiFont, FontSize = 13 });
            ProfileSummaryText.Inlines.Add(new Avalonia.Controls.Documents.Run(summary[emoji.Length..]));
        }
        else ProfileSummaryText.Text = summary;
        Avalonia.Controls.ToolTip.SetTip(ProfileSummaryText, summary);
        DndCheck.IsChecked = status.Dnd;
    }

    // Someone's profile arrived or changed: the list of people shows it (and yours, in the header).
    private void OnProfileChanged(PeerId account)
    {
        if (_node == null) return;
        if (account == _node.AccountId) ShowOwnProfile();
        else RefreshPeers();
    }
}
