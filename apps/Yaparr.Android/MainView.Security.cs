using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

// What a person's sheet says about their security key, and comparing security codes with them.
public partial class MainView
{
    // In the sheet's list, so it goes when the next sheet clears it.
    private void AddSecurity(PersonSecurity security)
    {
        if (PersonSecurityText.Title(security) is not { } title) return;
        var lines = new StackPanel { Spacing = 2, Margin = new Thickness(16, 6) };
        lines.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        lines.Children.Add(new TextBlock { Text = PersonSecurityText.Detail(security), FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
        ActionList.Children.Add(lines);
    }

    private void AddCompare(PeerId id, string name)
    {
        if (_session?.Node is not { } node || node.GetSecurityCode(id) is not { } code) return;
        AddAction(PersonSecurityText.Menu, () =>
        {
            bool verified = node.GetPersonSecurity(id) == PersonSecurity.Verified;
            Ask(PersonSecurityText.Question(name, code, verified), verified ? PersonSecurityText.Unmark : PersonSecurityText.Match, () =>
            {
                if (!node.SetPersonVerified(id, code, !verified) && _current != null) ShowChatNote(_current, name + "'s security code has changed. Compare the new one.");
                return Task.CompletedTask;
            });
        });
    }
}
