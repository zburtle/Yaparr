using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

// Friends (see Friends in AppCore): asking someone, answering a request, and the list. A request is a message in a direct chat; it adds nobody until the person says so.
public sealed partial class Session
{
    /// <summary>The requests waiting for an answer, for a count.</summary>
    public int FriendRequests => Friends.WaitingCount(_settings);

    public string? FriendState(string person) => Friends.StateOf(_settings, person);

    /// <summary>The list: people who have asked you first, then friends, then those you asked and who have not answered.</summary>
    public IReadOnlyList<(string Id, string Name, string State)> FriendList()
    {
        int Order(string state) => state == FriendStates.AskedYou ? 0 : state == FriendStates.Friends ? 1 : 2;
        return _settings.Friends.Select(p => (Id: p.Key, Name: NameOfPerson(p.Key), State: p.Value))
            .OrderBy(r => Order(r.State)).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private string NameOfPerson(string person)
    {
        if (_directs.Values.FirstOrDefault(c => c.Direct is { IsNotes: false } d && d.PeerId.Value == person) is { } chat && chat.Title.Length > 0) return chat.Title;
        var known = _settings.KnownPeers.FirstOrDefault(k => k.Id == person);
        return known is { Name.Length: > 0 } ? known.Name : new PeerId(person).Short;
    }

    /// <summary>
    /// Asks the person of this direct chat to be friends, or says yes if they have asked you. Returns what to tell the person, or throws when it could not be sent
    /// (the list is then as it was).
    /// </summary>
    public async Task<string> AskToBeFriendsAsync(Chat chat)
    {
        if (_node is not { } node || chat.Direct is not { IsNotes: false } direct) throw new InvalidOperationException("There is no one to ask here.");
        var person = direct.PeerId.Value;
        if (person == node.AccountId.Value) return "That is you";
        if (node.IsBlocked(direct.PeerId)) return $"You have blocked {chat.Title}";
        switch (Friends.StateOf(_settings, person))
        {
            case FriendStates.Friends: return $"You and {chat.Title} are friends already";
            case FriendStates.Asked: return $"You have asked {chat.Title}; they have not answered yet";
        }
        var before = Friends.StateOf(_settings, person);
        if (Friends.Ask(_settings, person) is not { } message) return "Your friends list is full";
        try
        {
            var text = message.ToText();
            var id = await direct.SendAsync(text);
            chat.Add(new Line(ChatMessage.KeyOf(node.Id, id), node.DisplayName, "", DateTimeOffset.Now, mine: true, null, OwnMessage(chat, id, text, null, null)) { Friend = message });
            Resort(chat);
            _data.SaveSettings(_settings);
            RefreshFriendBubbles();
            return before == FriendStates.AskedYou ? $"You and {chat.Title} are friends" : $"Asked {chat.Title} to be friends. They answer when they like";
        }
        catch
        {
            // Not sent: the list goes back to how it was.
            if (before == null) Friends.Forget(_settings, person); else _settings.Friends[person] = before;
            throw;
        }
    }

    /// <summary>Says no to a request. Nothing is sent: they are not told.</summary>
    public void DeclineFriend(string person)
    {
        if (Friends.Decline(_settings, person)) _data.SaveSettings(_settings);
        RefreshFriendBubbles();
    }

    /// <summary>
    /// Takes a friend off the list, or withdraws a request you made, and sends them one more message, neither shown nor announced, so that their list follows
    /// (see <see cref="FriendMessageKind.Remove"/>). Nothing happens if it cannot be sent now.
    /// </summary>
    public async Task UnfriendAsync(string person)
    {
        if (Friends.Unfriend(_settings, person) is not { } message) return;
        _data.SaveSettings(_settings);
        RefreshFriendBubbles();
        if (_node is not { } node) return;
        try { await node.GetDirectChat(new PeerId(person)).SendAsync(message.ToText()); }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { }
    }

    // A request or an answer that came in a direct chat, live or from the history (but not an old one: see Friends.Fresh).
    private void ReceiveFriendMessage(Chat chat, Line line, ChatMessage m)
    {
        if (line.Friend is not { } friend || line.Mine || chat.Direct is not { IsNotes: false } direct || _node is not { } node) return;
        if (DateTimeOffset.UtcNow - m.Timestamp > Friends.Fresh || node.IsBlocked(direct.PeerId)) return;
        Friends.Received(_settings, direct.PeerId.Value, friend.Kind, out var changed, out _);
        if (changed) _data.SaveSettings(_settings);
        RefreshFriendBubbles();
    }

    /// <summary>The Accept and Decline under requests show only for those still waiting; the screens list again when the list changes.</summary>
    private void RefreshFriendBubbles()
    {
        foreach (var chat in Chats)
        {
            if (chat.Direct is not { } direct) continue;
            foreach (var line in chat.AllLines)
                if (line.Friend != null)
                    line.FriendOpen = line.Friend.Kind == FriendMessageKind.Ask && !line.Mine && Friends.StateOf(_settings, direct.PeerId.Value) == FriendStates.AskedYou;
        }
        FriendsChanged?.Invoke();
    }

    /// <summary>The friends list changed (here, or on another of your devices).</summary>
    public event Action? FriendsChanged;
}
