using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Comparing security codes with someone, to mark their identity as checked.
public partial class MainWindow
{
    private async void ComparePerson_Click(object? sender, RoutedEventArgs e)
    {
        if (PeopleList.SelectedItem is not PeerVm person) return;
        await CompareCodesAsync(new PeerId(person.Id), person.Name);
    }

    private async void CompareDirect_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null || _selected is not { IsRoom: false, IsNotes: false, PeerId: { } peer }) return;
        var id = new PeerId(peer);
        await CompareCodesAsync(id, _node.GetDirectChat(id).DisplayName);
    }

    private async Task CompareCodesAsync(PeerId id, string name)
    {
        if (_node is not { } node || node.GetSecurityCode(id) is not { } code) return;
        bool verified = node.GetPersonSecurity(id) == PersonSecurity.Verified;
        if (!await Dialogs.ConfirmAsync(this, "Security code", PersonSecurityText.Question(name, code, verified),
                yes: verified ? PersonSecurityText.Unmark : PersonSecurityText.Match, no: "Close")) return;
        if (!node.SetPersonVerified(id, code, !verified)) StatusText.Text = $"{name}'s security code has changed. Compare the new one.";
        RefreshPeers();
    }
}
