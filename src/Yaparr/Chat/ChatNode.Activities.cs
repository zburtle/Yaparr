using System.Collections.Concurrent;
using Yaparr.Identity;

namespace Yaparr.Chat;

// Shared activities made by plugins (a game of chess, say) in a room. An activity is an ordinary message that names a plugin; each move is a message of its own, signed by the person
// who made it and filed under the activity like a reaction, so it travels, is kept, is caught up and is backed up exactly as messages are. Where the activity has got to is worked out
// from the moves (see ActivityTally), the same on every device, by the plugin that the message names.
public sealed partial class ChatNode
{
    private readonly ConcurrentDictionary<string, ActivityTally> _activityTallies = new();

    /// <summary>The plugins this device can run. Add one with <see cref="ActivityPlugins.Register"/>; an activity whose plugin is not here shows only its words.</summary>
    public ActivityPlugins Plugins { get; } = new();

    /// <summary>
    /// Starts an activity of a plugin in a room and returns the key of its message (<see cref="ChatMessage.Key"/>, which the moves name). <paramref name="init"/> is what the plugin needs
    /// to begin, or empty.
    /// </summary>
    internal string StartActivity(ChatRoom room, string plugin, string init, string? channel)
    {
        var found = Plugins.Find(plugin) ?? throw new InvalidOperationException("This device does not have that plugin.");
        var activity = new Activity(found.Id, 1, init);
        if (!activity.IsValid) throw new ArgumentException("That is not something the plugin can begin with.", nameof(init));
        if (found.Begin(init, AccountId.Value) == null) throw new ArgumentException("The plugin cannot begin with that.", nameof(init));
        var id = SendRoomMessage(room, MessageEnvelope.WrapActivity(activity, found.Words(init, DisplayName)), channel);
        return SignedMessage.KeyOf(Id.Value, id);
    }

    /// <summary>
    /// Where the activity started by the message with this key has got to, or null when that message is not held or shown, is not an activity, or names a plugin this device does not have
    /// (or one that cannot begin with what it was given). Moves from people you blocked or the room banned do not count.
    /// </summary>
    internal ActivityGame? GetActivity(ChatRoom room, string key)
    {
        if (!MessageEnvelope.IsKey(key) || room.History.Find(new[] { key }).FirstOrDefault() is not { } start || !IsShown(room, start)) return null;
        if (MessageEnvelope.Parse(start.Text).Activity is not { } activity || Plugins.Find(activity.Plugin) is not { } plugin) return null;
        var moves = room.History.ReactionsTo(new[] { key })
            .Where(m => MessageEnvelope.IsMoveText(m.Text) && !IsBlocked(new PeerId(m.From)))
            .Select(m => (Key: SignedMessage.Key(m), Account: ActorOf(m.From), m.Text))
            .Where(m => !IsBannedIn(room, m.Account) && MessageEnvelope.TryReadMove(m.Text, out _))
            .Select(m => { MessageEnvelope.TryReadMove(m.Text, out var move); return (m.Key, Actor: m.Account.Value, Move: move); });
        var tally = _activityTallies.GetOrAdd(room.Key + "/" + key, _ => new ActivityTally());
        lock (tally) return tally.Build(plugin, key, activity.Init, ActorOf(start.From).Value, moves);
    }

    /// <summary>Starts an activity of a plugin in a direct chat and returns the key its message has on this device.</summary>
    internal string StartDirectActivity(PeerId person, string plugin, string init)
    {
        if (IsNotesChat(person)) throw new InvalidOperationException("A game needs someone to play with.");
        var found = Plugins.Find(plugin) ?? throw new InvalidOperationException("This device does not have that plugin.");
        var activity = new Activity(found.Id, 1, init);
        if (!activity.IsValid) throw new ArgumentException("That is not something the plugin can begin with.", nameof(init));
        if (found.Begin(init, AccountId.Value) == null) throw new ArgumentException("The plugin cannot begin with that.", nameof(init));
        var id = SendDirectMessage(person, MessageEnvelope.WrapActivity(activity, found.Words(init, DisplayName)));
        return ChatMessage.KeyOf(Id, id);
    }

    // The message of a direct chat that starts an activity, with the record it comes from, or null when it is not held, not shown or not an activity.
    private (DirectRecord Record, Activity Activity)? DirectActivityStart(PeerId person, string key)
    {
        if (!MessageEnvelope.IsKey(key) || FindDirectByKeys(person.Value, new HashSet<string> { key.ToLowerInvariant() }).FirstOrDefault() is not { } r || !IsShownDirect(r, person)) return null;
        return MessageEnvelope.Parse(r.Text).Activity is { } a ? (r, a) : null;
    }

    /// <summary>Where the activity of a direct chat has got to (see <see cref="GetActivity"/>); the message and its moves are named by the key of the device that wrote them, which every reader can work out.</summary>
    internal ActivityGame? GetDirectActivity(PeerId person, string key)
    {
        if (DirectActivityStart(person, key) is not var (start, activity) || Plugins.Find(activity.Plugin) is not { } plugin) return null;
        var gameKey = DirectWriterKey(start);
        var moves = _directHistory.ReactionsTo(person.Value, MessageKeysOf(start, person).ToList())
            .Where(m => MessageEnvelope.IsMoveText(m.Text) && IsShownDirect(m, person) && MessageEnvelope.TryReadMove(m.Text, out _))
            .Select(m => { MessageEnvelope.TryReadMove(m.Text, out var move); return (Key: DirectWriterKey(m), Actor: DirectAuthor(m, person).Value, Move: move); });
        var tally = _activityTallies.GetOrAdd("d:" + person.Value + "/" + gameKey, _ => new ActivityTally());
        lock (tally) return tally.Build(plugin, gameKey, activity.Init, DirectAuthor(start, person).Value, moves);
    }

    /// <summary>Makes a move in an activity of a direct chat (see <see cref="MakeMove"/>).</summary>
    internal string MakeDirectMove(PeerId person, string key, string move)
    {
        var game = GetDirectActivity(person, key) ?? throw new InvalidOperationException("That is not an activity this device can play.");
        if (!ActivityMove.IsAcceptable(move)) throw new ArgumentException("That is not a move.", nameof(move));
        var (start, activity) = DirectActivityStart(person, key)!.Value;
        string? after;
        try { after = Plugins.Find(activity.Plugin)!.Apply(game.State, move, AccountId.Value); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { after = null; }
        if (after == null) throw new InvalidOperationException("That move is not allowed now.");
        var id = SendDirectMessage(person, MessageEnvelope.WrapMove(DirectWriterKey(start), game.Head, move));
        GetDirectChat(person).RaiseActivityChanged(DirectKeyOnThisDevice(start, person));
        return id;
    }

    // A move arrived: the activity it is in is announced under the key this device shows it by.
    internal void AnnounceDirectActivity(PeerId person, string writerKey)
    {
        if (FindDirectByKeys(person.Value, new HashSet<string> { writerKey }).FirstOrDefault() is { } start) GetDirectChat(person).RaiseActivityChanged(DirectKeyOnThisDevice(start, person));
    }

    // Your own devices are you even when a linked one's id is not the account's; anyone else's is the account their device belongs to.
    private PeerId ActorOf(string device) => IsMyDevice(new PeerId(device)) ? AccountId : AccountOf(new PeerId(device));

    /// <summary>
    /// Makes a move in an activity. The move follows the latest one this device knows of, so it is only sent when the plugin accepts it from you now (a move that would not count is
    /// refused here rather than sent). Returns the id of the message.
    /// </summary>
    internal string MakeMove(ChatRoom room, string key, string move)
    {
        var game = GetActivity(room, key) ?? throw new InvalidOperationException("That is not an activity this device can play.");
        if (!ActivityMove.IsAcceptable(move)) throw new ArgumentException("That is not a move.", nameof(move));
        var start = room.History.Find(new[] { key }).First();
        var plugin = Plugins.Find(MessageEnvelope.Parse(start.Text).Activity!.Plugin)!;
        string? after;
        try { after = plugin.Apply(game.State, move, AccountId.Value); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { after = null; }
        if (after == null) throw new InvalidOperationException("That move is not allowed now.");
        var id = SendRoomMessage(room, MessageEnvelope.WrapMove(key, game.Head, move), start.Chan is { Length: > 0 } c ? c : null);
        room.RaiseActivityChanged(key);
        return id;
    }
}
