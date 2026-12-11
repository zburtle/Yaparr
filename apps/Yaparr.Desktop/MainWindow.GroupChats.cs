using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Group chats (see GroupChats in AppCore): a small room made with a few people, listed with the direct chats and shown without channels. Making one makes a room and
// sends each person an invitation in a direct chat that says it is a group chat; they join when they accept, as with any invitation.
public partial class MainWindow
{
    private void NewDirectChatItem_Click(object? sender, RoutedEventArgs e) => DirectChat_Click(sender, e);

    private async void NewGroupChat_Click(object? sender, RoutedEventArgs e)
    {
        if (_node is not { } node) return;
        var people = PeopleToInvite(node);
        if (people.Count == 0)
        {
            await Dialogs.MessageAsync(this, "New group chat", "There is no one to add yet. People you have met in a room or a direct chat show up here.");
            return;
        }
        var picked = await Dialogs.PickManyAsync(this, "New group chat",
            "Who should be in it? Each of them is sent an invitation in a direct chat and joins when they accept. Anyone in the group can invite more people later.",
            people.Select(p => p.Name).ToList(), "Make group chat", GroupChats.MaxPeople - 1);
        if (picked is not { Count: > 0 } || _node == null) return;
        var chosen = picked.Select(i => people[i]).ToList();

        var name = GroupChats.NameFor(node.DisplayName, chosen.Select(p => p.Name).ToList());
        var key = RoomKey.Generate(node.AccountId);
        if (GroupChats.Mark(_settings, key.RoomId)) _data.SaveSettings(_settings);
        await JoinKeyedRoomAsync(name, key, persist: true, created: true, group: true);

        var invite = new RoomInvite(key.ToString(), name, Group: true);
        int sent = 0;
        foreach (var person in chosen)
            if (await SendInviteAsync(person.Id, person.Name, invite)) sent++;
        StatusText.Text = sent == chosen.Count
            ? $"Made \"{name}\". Everyone was sent an invitation."
            : $"Made \"{name}\". {chosen.Count - sent} of the invitations could not be sent; invite them from the group's people list.";
    }

    // The people who can be added: those met in a room or a direct chat, not blocked, not you; friends first.
    private List<(PeerId Id, string Name)> PeopleToInvite(ChatNode node)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var known in _settings.KnownPeers) if (known.Id.Length == 64) all[known.Id] = known.Name;
        List<KeyValuePair<PeerId, ConversationVm>> chats;
        lock (_directConversations) chats = _directConversations.ToList();
        foreach (var (person, conv) in chats) if (!conv.IsNotes) all[person.Value] = conv.Name;
        return all.Where(p => p.Key != node.AccountId.Value && !node.IsBlocked(new PeerId(p.Key)))
            .Select(p => (new PeerId(p.Key), p.Value.Length > 0 ? p.Value : new PeerId(p.Key).Short))
            .OrderBy(p => Friends.AreFriends(_settings, p.Item1.Value) ? 0 : 1).ThenBy(p => p.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // Sends an invitation in the direct chat with someone (opened if there is none). False when it could not be.
    private async Task<bool> SendInviteAsync(PeerId person, string display, RoomInvite invite)
    {
        if (_node == null) return false;
        ConversationVm? chat;
        lock (_directConversations) _directConversations.TryGetValue(person, out chat);
        if (chat == null)
        {
            await OpenDirectAsync(person);
            lock (_directConversations) _directConversations.TryGetValue(person, out chat);
        }
        if (chat == null) return false;
        try
        {
            var id = await chat.Send(invite.ToText());
            chat.Add(new MessageVm(DateTimeOffset.Now, _node.DisplayName, "", isMine: true, id: id) { Invite = invite, Key = ChatMessage.KeyOf(_node.Id, id) });
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    // Another of your devices made a room a group chat (or joined one): it moves to the direct chats here too.
    private void ApplyGroupKinds()
    {
        foreach (var (room, conv) in _roomConversations.ToList())
        {
            bool group = GroupChats.Is(_settings, room.RoomId);
            if (conv.IsGroup == group) continue;
            conv.IsGroup = group;
            _roomItems.Remove(conv);
            _chatItems.Remove(conv);
            (conv.InRoomList ? _roomItems : _chatItems).Add(conv);
        }
        RefreshPins();
        if (_selected != null) SelectConversation(_selected);
    }
}
