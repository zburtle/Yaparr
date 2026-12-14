using Yaparr.Chat;

namespace Yaparr.Desktop;

// Replacing a room's key. The owner does it to lock out anyone who was banned; everyone else follows when the new key reaches them.
public partial class MainWindow
{
    private static string? RoomIdOf(string invite)
    {
        try { return RoomKey.Parse(invite).RoomId; }
        catch (FormatException) { return null; }
    }

    private static int EpochOf(string invite)
    {
        try { return RoomKey.Parse(invite).Epoch; }
        catch (FormatException) { return 0; }
    }

    // The saved invite and the one shown follow the room's key.
    private void OnSecretChanged(ConversationVm conv, string before, string after)
    {
        if (_settings.PrivateRooms.FirstOrDefault(r => r.Key == before) is { } saved)
        {
            saved.Key = after;
            _data.SaveSettings(_settings);
        }
        conv.Invite = after;
        conv.Add(MessageVm.System("The room's key was replaced. The old invite no longer works; use \"Copy invite\" to share the new one."));
    }

    private async void RotateKey_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (OpenRoom() is not var (conv, room) || room.MyRole != RoomRole.Owner) return;
        var people = room.RotationCandidates;
        const string locked = "Banned people and anyone without the key can no longer find the room or talk in it, even if they kept the old invite.";
        if (people.Count == 0)
        {
            if (!await Dialogs.ConfirmAsync(this, "Replace the room key", $"Nobody else has been seen in this room, so nobody else is given the new key. {locked}\n\nReplace the key?", "Replace", "Cancel")) return;
        }
        else
        {
            var rows = people.Select(p => p.Name + " (" + p.Account.Short + ")" + (p.Online ? "" : p.LeftOut ? ", left out last time" : $", last here {p.LastSeen.LocalDateTime:d}")).ToList();
            var picked = await Dialogs.PickManyAsync(this, "Replace the room key",
                $"Give the room a new key. Those ticked are given it; anyone who is away gets it when they come back online within about a month.\n\n{locked}",
                rows, "Replace", people.Count, people.Select(p => !p.LeftOut).ToList(), allowNone: true);
            if (picked == null) return;
            people = picked.Select(i => people[i]).ToList();
        }
        try
        {
            var invite = room.RotateSecret(people.Select(p => p.Account).ToList());
            if (RoomSettingsOverlay.IsVisible) ShowRoomKey(conv, invite);
            var copied = await Dialogs.CopyAsync(this, invite);
            StatusText.Text = copied
                ? $"The room has a new key, for {people.Count} {(people.Count == 1 ? "person" : "people")}. The new invite was copied; send it to anyone new, or anyone away for more than a month."
                : $"The room has a new key, for {people.Count} {(people.Count == 1 ? "person" : "people")}. Use \"Copy invite\" to send it to anyone new, or anyone away for more than a month.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { StatusText.Text = ex.Message; }
    }
}
