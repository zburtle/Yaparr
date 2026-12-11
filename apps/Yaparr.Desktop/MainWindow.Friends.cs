using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Friends (see Friends in AppCore): asking someone, answering a request, and the list of friends. A request is a message in a direct chat; it adds nobody until the person says so.
public partial class MainWindow
{
    private async void AddFriendDirect_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is { IsRoom: false, IsNotes: false, PeerId: { } peer }) await AskToBeFriendsAsync(new PeerId(peer));
    }

    private async void AddFriendPerson_Click(object? sender, RoutedEventArgs e)
    {
        if (PeopleList.SelectedItem is PeerVm person) await AskToBeFriendsAsync(new PeerId(person.Id));
    }

    /// <summary>Asks the person to be friends in their direct chat (opened if there is none), or says yes if they have asked you.</summary>
    private async Task AskToBeFriendsAsync(PeerId person)
    {
        if (_node == null) return;
        var name = FriendName(person.Value);
        if (person.Value == _node.AccountId.Value) { StatusText.Text = "That is you."; return; }
        if (_node.IsBlocked(person)) { StatusText.Text = $"You have blocked {name}."; return; }
        switch (Friends.StateOf(_settings, person.Value))
        {
            case FriendStates.Friends: StatusText.Text = $"You and {name} are friends already."; return;
            case FriendStates.Asked: StatusText.Text = $"You have asked {name}; they have not answered yet."; return;
        }
        ConversationVm? chat;
        lock (_directConversations) _directConversations.TryGetValue(person, out chat);
        if (chat == null)
        {
            await OpenDirectAsync(person);
            lock (_directConversations) _directConversations.TryGetValue(person, out chat);
        }
        if (chat == null) { StatusText.Text = $"Couldn't open a chat with {name}, so nothing was sent."; return; }
        var before = Friends.StateOf(_settings, person.Value);
        if (Friends.Ask(_settings, person.Value) is not { } message) { StatusText.Text = "Your friends list is full."; return; }
        try
        {
            var id = await chat.Send(message.ToText());
            chat.Add(new MessageVm(DateTimeOffset.Now, _node.DisplayName, "", isMine: true, id: id) { Friend = message, Key = ChatMessage.KeyOf(_node.Id, id) });
            _data.SaveSettings(_settings);
            RefreshFriendBubbles();
            StatusText.Text = before == FriendStates.AskedYou ? $"You and {name} are friends." : $"Asked {name} to be friends. They are told in your direct chat and answer when they like.";
        }
        catch (InvalidOperationException ex)
        {
            // Not sent: the list goes back to how it was.
            if (before == null) Friends.Forget(_settings, person.Value); else _settings.Friends[person.Value] = before;
            StatusText.Text = "Couldn't send the request: " + ex.Message;
        }
    }

    // A request or an answer that came in a direct chat, live or from the history (but not an old one: see Friends.Fresh).
    private void ReceiveFriendMessage(ConversationVm conv, MessageVm message)
    {
        if (message.Friend is not { } friend || message.IsMine || !conv.IsDirect || conv.IsNotes || conv.PeerId is not { } person || _node == null) return;
        if (DateTimeOffset.Now - message.Time > Friends.Fresh || _node.IsBlocked(new PeerId(person))) return;
        Friends.Received(_settings, person, friend.Kind, out var changed, out _);
        if (changed) _data.SaveSettings(_settings);
        RefreshFriendBubbles();
    }

    // The Accept and Decline under requests show only for those still waiting.
    private void RefreshFriendBubbles()
    {
        foreach (var conv in _conversations)
            foreach (var vm in conv.AllMessages)
                if (vm.Friend != null)
                    vm.FriendOpen = vm.Friend.Kind == FriendMessageKind.Ask && !vm.IsMine && conv.PeerId is { } p && Friends.StateOf(_settings, p) == FriendStates.AskedYou;
        RefreshFriendsPanel();
    }

    // The list under the people (or in their place, when no room is open): people who have asked you first, then friends, then those you asked who have not answered.
    private readonly System.Collections.ObjectModel.ObservableCollection<FriendVm> _friendItems = new();

    private void RefreshFriendsPanel()
    {
        if (FriendsList.ItemsSource == null) FriendsList.ItemsSource = _friendItems;
        var online = _node?.ConnectedPeers.Select(p => p.Account.Value).ToHashSet() ?? new HashSet<string>();
        var selected = (FriendsList.SelectedItem as FriendVm)?.Id;
        _friendItems.Clear();
        foreach (var row in FriendRows()) _friendItems.Add(new FriendVm(row.Id, row.Name, row.State, online.Contains(row.Id)));
        if (selected != null) FriendsList.SelectedItem = _friendItems.FirstOrDefault(f => f.Id == selected);
        int waiting = Friends.WaitingCount(_settings);
        FriendsCount.Text = waiting > 0 ? $"{waiting} waiting" : _friendItems.Count > 0 ? _friendItems.Count(f => f.IsFriend).ToString() : "";
        FriendsEmpty.IsVisible = _friendItems.Count == 0;
        // Both when a room is open (the people above, half each); the friends alone otherwise.
        PeopleColumn.RowDefinitions[0].Height = PeoplePanel.IsVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private FriendVm? SelectedFriend => FriendsList.SelectedItem as FriendVm;

    private void FriendsMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (SelectedFriend is not { } friend) { e.Cancel = true; return; }
        FriendAcceptItem.IsVisible = friend.State == FriendStates.AskedYou;
        FriendRemoveItem.Header = friend.State switch { FriendStates.AskedYou => "_Decline", FriendStates.Asked => "_Cancel request", _ => "_Remove" };
    }

    private async void FriendsList_DoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (SelectedFriend is { } friend) await OpenDirectAsync(new PeerId(friend.Id));
    }

    private async void FriendMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedFriend is { } friend) await OpenDirectAsync(new PeerId(friend.Id));
    }

    private async void FriendAcceptItem_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedFriend is { } friend) await AskToBeFriendsAsync(new PeerId(friend.Id));
    }

    private void FriendRemove_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedFriend is { } friend) RemoveFriend(friend.Id);
    }

    private void RemoveFriendDirect_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is { IsDirect: true, IsNotes: false, PeerId: { } peer }) RemoveFriend(peer);
    }

    // A request is declined without a word; a friend, or a request you made, is taken off and their list follows (see FriendMessageKind.Remove).
    private void RemoveFriend(string person)
    {
        if (Friends.Decline(_settings, person)) StatusText.Text = "Declined. They are not told.";
        else if (Friends.Unfriend(_settings, person) is { } message)
        {
            _ = SendQuietlyAsync(person, message);
            StatusText.Text = $"{FriendName(person)} is no longer in your friends.";
        }
        else return;
        _data.SaveSettings(_settings);
        RefreshFriendBubbles();
    }

    // Sent in the direct chat but not shown there: it only changes their list. Nothing happens if it cannot be sent now; their list keeps you until you are next in touch.
    private async Task SendQuietlyAsync(string person, FriendMessage message)
    {
        if (_node == null) return;
        try { await _node.GetDirectChat(new PeerId(person)).SendAsync(message.ToText()); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { _log.Write("Could not tell a person they were taken off the friends list: " + ex.Message); }
    }

    private async void FriendAccept_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is { IsDirect: true, PeerId: { } peer }) await AskToBeFriendsAsync(new PeerId(peer));
    }

    private void FriendDecline_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is not { IsDirect: true, PeerId: { } peer }) return;
        RemoveFriend(peer);
    }

    private string FriendName(string person)
    {
        lock (_directConversations)
            if (_directConversations.TryGetValue(new PeerId(person), out var conv) && !conv.IsNotes && conv.Name.Length > 0) return conv.Name;
        var known = _settings.KnownPeers.FirstOrDefault(k => k.Id == person);
        return known is { Name.Length: > 0 } ? known.Name : new PeerId(person).Short;
    }

    // The list: people who have asked you first, then friends, then those you asked and who have not answered.
    private sealed record FriendRow(string Id, string Name, string State);

    private List<FriendRow> FriendRows()
    {
        int Order(string state) => state == FriendStates.AskedYou ? 0 : state == FriendStates.Friends ? 1 : 2;
        return _settings.Friends.Select(p => new FriendRow(p.Key, FriendName(p.Key), p.Value))
            .OrderBy(r => Order(r.State)).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string FriendLabel(FriendRow row) => row.Name + row.State switch
    {
        FriendStates.AskedYou => "  (wants to be friends)",
        FriendStates.Asked => "  (waiting for an answer)",
        _ => "",
    };
}

/// <summary>One row of the friends list.</summary>
public sealed class FriendVm
{
    public FriendVm(string id, string name, string state, bool online) { Id = id; Name = name; State = state; Online = online; }

    public string Id { get; }
    public string Name { get; }
    public string State { get; }
    public bool Online { get; }
    public bool IsFriend => State == FriendStates.Friends;
    public string Initial => AvatarPictures.Has(Id) ? "" : Avatars.Initial(Name);
    public IBrush Avatar => AvatarPictures.For(Id) ?? Avatars.BrushFor(Name);
    public string Detail => State switch { FriendStates.AskedYou => "Wants to be friends", FriendStates.Asked => "Waiting for an answer", _ => Online ? "Online" : "" };
    public bool HasDetail => Detail.Length > 0;
}
