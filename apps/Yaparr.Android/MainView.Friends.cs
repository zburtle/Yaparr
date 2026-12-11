using Avalonia.Controls;
using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Friends (see Friends in AppCore): the list, asking someone, answering a request. A request is a message in a direct chat; it adds nobody until the person says so.
public partial class MainView
{
    // "Friends", with how many are waiting for you.
    private string FriendsLabel() => _session is { FriendRequests: > 0 and var n } ? $"Friends ({n} waiting)" : "Friends";

    // The list in the same sheet the menus use: a request has Accept and Decline, a friend opens the chat.
    private void ShowFriends()
    {
        if (_session is not { Started: true } session) { ListStatus.Text = "Still connecting. Try again in a moment."; return; }
        var rows = session.FriendList();
        ActionTitle.Text = rows.Count == 0 ? "No friends yet. Add one from a chat's menu" : "Friends";
        ActionList.Children.Clear();
        foreach (var row in rows)
        {
            var person = row;
            switch (person.State)
            {
                case FriendStates.AskedYou:
                    AddAction($"Accept {person.Name}", () => _ = AnswerFriend(person.Id, accept: true));
                    AddAction($"Decline {person.Name}", () => { session.DeclineFriend(person.Id); ShowFriends(); });
                    break;
                case FriendStates.Asked:
                    AddAction($"{person.Name} (waiting for an answer): cancel the request", () => { _ = session.UnfriendAsync(person.Id); ShowFriends(); });
                    break;
                default:
                    AddAction(person.Name, () => _ = OpenFriendChat(person.Id));
                    break;
            }
        }
        ActionPanel.IsVisible = true;
    }

    private async Task OpenFriendChat(string person)
    {
        if (_session is not { } session) return;
        ActionPanel.IsVisible = false;
        try { OpenChat(await session.OpenDirectAsync(new Yaparr.Identity.PeerId(person))); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { ListStatus.Text = "Couldn't open the chat: " + ex.Message; }
    }

    private async Task AnswerFriend(string person, bool accept)
    {
        if (_session is not { } session) return;
        ActionPanel.IsVisible = false;
        try
        {
            var chat = await session.OpenDirectAsync(new Yaparr.Identity.PeerId(person));
            ListStatus.Text = await session.AskToBeFriendsAsync(chat);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { ListStatus.Text = "Couldn't answer: " + ex.Message; }
    }

    // A friend is taken off the list here and, quietly, on theirs.
    private async void RemoveFriendClicked(Chat chat)
    {
        if (_session is not { } session || chat.Direct is not { } direct) return;
        await session.UnfriendAsync(direct.PeerId.Value);
        ShowChatNote(chat, $"{chat.Title} is no longer in your friends");
    }

    private async void AskToBeFriends(Chat chat)
    {
        if (_session is not { } session) return;
        try { ShowChatNote(chat, await session.AskToBeFriendsAsync(chat)); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { ShowChatNote(chat, "Couldn't send the request: " + ex.Message); }
    }

    private void FriendAcceptClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_current is { Direct: not null } chat) AskToBeFriends(chat);
    }

    private void FriendDeclineClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_current is { Direct: { } direct } && _session is { } session && session.FriendState(direct.PeerId.Value) == FriendStates.AskedYou)
        {
            session.DeclineFriend(direct.PeerId.Value);
            ShowChatNote(_current, "Declined. They are not told");
        }
    }
}
