using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>Where a person stands with you. A person you have no state for is not in <see cref="AppSettings.Friends"/>.</summary>
public static class FriendStates
{
    /// <summary>You asked them; they have not answered.</summary>
    public const string Asked = "out";
    /// <summary>They asked you; you have not answered.</summary>
    public const string AskedYou = "in";
    /// <summary>Friends: one of you asked and the other said yes (or you asked each other at once).</summary>
    public const string Friends = "yes";
}

/// <summary>
/// Friends: a short list of people you have said yes to, and they to you. Asking is a message in a direct chat (<see cref="FriendMessage"/>), so it needs no server and
/// reaches the person when one of their devices is next connected to one that has it; the answer comes back the same way. Which people stand in which state is kept in
/// <see cref="AppSettings.Friends"/> and the same on all your devices (<see cref="SettingsSync"/>), so a request seen on one is answered on any. It changes nothing about
/// who can message whom: anyone you have not blocked can still write to you, and being friends only puts a person in your list and tells them they are in theirs.
/// Taking someone off your list sends them one more message that is neither shown nor announced, so that their list follows; declining a request tells them nothing.
/// </summary>
public static class Friends
{
    /// <summary>The most people kept in the list, in any state; a request beyond that is ignored.</summary>
    public const int Max = 500;

    public static string? StateOf(AppSettings s, string person) => s.Friends.TryGetValue(person, out var state) ? state : null;

    public static bool AreFriends(AppSettings s, string person) => StateOf(s, person) == FriendStates.Friends;

    public static IEnumerable<string> With(AppSettings s, string state) => s.Friends.Where(p => p.Value == state).Select(p => p.Key);

    /// <summary>The requests waiting for your answer.</summary>
    public static int WaitingCount(AppSettings s) => s.Friends.Count(p => p.Value == FriendStates.AskedYou);

    /// <summary>
    /// You ask someone to be friends (or say yes to their request, which is the same thing said back). Returns what to send them in their direct chat, or null when there is
    /// nothing to send: they are a friend already or you have already asked.
    /// </summary>
    public static FriendMessage? Ask(AppSettings s, string person)
    {
        switch (StateOf(s, person))
        {
            case FriendStates.Friends:
            case FriendStates.Asked:
                return null;
            case FriendStates.AskedYou:
                s.Friends[person] = FriendStates.Friends;
                return new FriendMessage(FriendMessageKind.Accept);
            default:
                if (s.Friends.Count >= Max) return null;
                s.Friends[person] = FriendStates.Asked;
                return new FriendMessage(FriendMessageKind.Ask);
        }
    }

    /// <summary>
    /// A request or an answer came from <paramref name="person"/> in a direct chat (not from someone you have blocked: that is for the caller). A request waits for your answer;
    /// nothing is sent back. <paramref name="changed"/> says whether the list changed, so it is saved, and <paramref name="becameRequest"/> that this is a new request, which is
    /// worth a notification.
    /// </summary>
    public static void Received(AppSettings s, string person, FriendMessageKind kind, out bool changed, out bool becameRequest)
    {
        changed = becameRequest = false;
        var state = StateOf(s, person);
        if (kind == FriendMessageKind.Ask)
        {
            if (state == FriendStates.Asked) { s.Friends[person] = FriendStates.Friends; changed = true; }   // asked each other
            else if (state == null && s.Friends.Count < Max) { s.Friends[person] = FriendStates.AskedYou; changed = becameRequest = true; }
            return;
        }
        if (kind == FriendMessageKind.Remove)
        {
            // They took you off their list, or withdrew a request: it goes from yours too. A request you made to them stays until they answer it.
            if (state is FriendStates.Friends or FriendStates.AskedYou) { s.Friends.Remove(person); changed = true; }
            return;
        }
        // An answer counts only to a request this person was asked: nobody can make themselves a friend by saying yes first.
        if (state == FriendStates.Asked) { s.Friends[person] = FriendStates.Friends; changed = true; }
    }

    /// <summary>The messages older than this are not acted on when they come in again (a history that is caught up): a request from long ago is not one to answer now.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromDays(30);

    /// <summary>What a request or an answer says in a chat, from the side of the one reading: "Ana wants to be friends", "You asked to be friends".</summary>
    public static string Say(FriendMessageKind kind, bool mine, string who) => (kind, mine) switch
    {
        (FriendMessageKind.Ask, true) => "You asked to be friends",
        (FriendMessageKind.Ask, false) => $"{who} wants to be friends",
        (FriendMessageKind.Accept, true) => "You said yes: you are friends",
        (FriendMessageKind.Remove, true) => "You took them off your friends",
        (FriendMessageKind.Remove, false) => $"{who} took you off their friends",
        _ => $"{who} said yes: you are friends",
    };

    /// <summary>The short words in a list of chats or a notification.</summary>
    public static string Short(FriendMessageKind kind, bool mine) => kind switch { FriendMessageKind.Ask => mine ? "Asked to be friends" : "Wants to be friends", FriendMessageKind.Accept => "Friends now", _ => "No longer friends" };

    /// <summary>Says no to a request. Nothing is sent: they are not told. True if the list changed.</summary>
    public static bool Decline(AppSettings s, string person) => StateOf(s, person) == FriendStates.AskedYou && s.Friends.Remove(person);

    /// <summary>
    /// Takes a friend off the list, or withdraws a request you made. Returns what to send them, so that their list follows (see <see cref="FriendMessageKind.Remove"/>), or null when
    /// there was nothing to remove. They are told in no way you would notice: the apps neither show nor announce it.
    /// </summary>
    public static FriendMessage? Unfriend(AppSettings s, string person)
    {
        if (StateOf(s, person) is not (FriendStates.Friends or FriendStates.Asked)) return null;
        s.Friends.Remove(person);
        return new FriendMessage(FriendMessageKind.Remove);
    }

    /// <summary>Takes someone off the list whatever their state, telling nobody (a state of the list that was wrong, or another device's change applied here). True if the list changed.</summary>
    public static bool Forget(AppSettings s, string person) => s.Friends.Remove(person);

    /// <summary>A change from another of your devices (see <see cref="SettingsSync"/>): <paramref name="state"/> null removes the person. A state this version does not know is kept in the account and not used here.</summary>
    public static bool Apply(AppSettings s, string person, string? state)
    {
        if (person.Length == 0) return false;
        if (state == null) return s.Friends.Remove(person);
        if (state is not (FriendStates.Asked or FriendStates.AskedYou or FriendStates.Friends)) return false;
        if (s.Friends.TryGetValue(person, out var had) && had == state) return false;
        if (had == null && s.Friends.Count >= Max) return false;
        s.Friends[person] = state;
        return true;
    }
}
