using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Your profile: picture, name, bio, links, custom status and Do Not Disturb, edited together in one card, and showing other people's.
public partial class MainWindow
{
    // A click on your picture, name or status at the top left opens your profile, where all of them are changed and saved together.
    private async void EditProfile_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) return;
        var node = _node;
        string said = "";
        await ProfileDialog.AskAsync(this, node.DisplayName, node.MyAvatar, node.AccountId.Value, node.MyProfile, node.MyStatus, answer =>
        {
            var renamed = answer.Name != node.DisplayName;
            try
            {
                // The name first: it is the one a bad answer can still be refused for, before anything else is shared.
                if (renamed) node.Rename(answer.Name);
                if (answer.AvatarChanged) node.SetAvatar(answer.Avatar);
                node.SetProfile(answer.Profile.Bio, answer.Profile.Links);
                node.SetStatus(answer.Status);
            }
            catch (ArgumentException ex) { return ex.Message; }
            if (renamed)
            {
                _settings.DisplayName = node.DisplayName;
                _data.SaveSettings(_settings);
                ShowOwnName(node.DisplayName);
            }
            said = renamed ? $"Your profile is saved. You are now {node.DisplayName}; messages you already sent keep the old name." : "Your profile is saved. The people in your rooms will see it.";
            return null;
        });
        if (said.Length == 0) return;
        ShowOwnProfile();
        StatusText.Text = said;
    }

    // Under your name at the top left: what you share now (it may have been changed on another of your devices).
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
            ProfileSummaryText.Inlines.Add(new Avalonia.Controls.Documents.Run(emoji) { FontFamily = EmojiFont, FontSize = 15.6 });
            ProfileSummaryText.Inlines.Add(new Avalonia.Controls.Documents.Run(summary[emoji.Length..]));
        }
        else ProfileSummaryText.Text = summary;
        Avalonia.Controls.ToolTip.SetTip(ProfileSummaryText, summary);
    }

    // Someone's profile arrived or changed: the list of people shows it (and yours, in the header).
    private void OnProfileChanged(PeerId account)
    {
        if (_node == null) return;
        if (account == _node.AccountId) ShowOwnProfile();
        else RefreshPeers();
    }
}
