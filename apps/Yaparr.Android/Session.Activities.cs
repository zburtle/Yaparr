using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Activities made by plugins (a game of chess) in a room: started from the + sheet, drawn inside the message from what the plugin says, played by tapping.
public sealed partial class Session
{
    /// <summary>Whether a plugin that can be started here is on this device (the + sheet offers chess only then).</summary>
    public bool CanStartActivity(string plugin) => _node?.Plugins.Find(plugin) != null;

    /// <summary>Starts an activity of a plugin in the room, in the channel on show, and shows it.</summary>
    public async Task StartActivityAsync(Chat chat, string plugin, string init = "")
    {
        // A game is for two, in a direct chat; a shared activity (a whiteboard) is for everyone, in a room as well.
        var shared = _node?.Plugins.Find(plugin)?.Shared == true;
        if (_node == null || !(shared && chat.Room != null || chat.Direct is { IsNotes: false })) throw new InvalidOperationException(shared ? "A whiteboard is for a room or a chat with someone." : "A game is played in a direct chat with someone.");
        string key;
        ChatMessage? message;
        if (shared && chat.Room is { } room)
        {
            var channel = chat.CurrentChannel;
            key = await room.StartActivityAsync(plugin, init, channel == RoomChannels.DefaultText ? null : channel);
            message = room.GetMessage(key);
        }
        else
        {
            key = await chat.Direct!.StartActivityAsync(plugin, init);
            message = chat.Direct.GetMessage(key);
        }
        if (message == null) return;
        var line = ToLine(message);
        chat.Add(line);
        line.SetReactions(Array.Empty<ReactionSummary>(), _node.AccountId);
        Resort(chat);
    }

    // A message that starts an activity: when this device has the plugin it is drawn as the activity, otherwise the words of the message stay.
    private void SetUpActivity(Line line, ChatMessage m)
    {
        if (_node == null || line.PluginActivity is not { } activity || _node.Plugins.Find(activity.Plugin) is not { } plugin) return;
        IActivityHost? host = m.Room != null
            ? _rooms.Keys.FirstOrDefault(r => r.Name == m.Room)
            : _directs.Values.Select(c => c.Direct).FirstOrDefault(d => d != null && d.GetActivity(m.Key) != null);
        if (host == null) return;
        line.ActivityHost = host;
        line.ActivityPlugin = plugin;
        DrawActivity(line);
    }

    private void RefreshActivity(Chat chat, string key)
    {
        if (chat.FindByKey(key) is not { ActivityHost: not null } line) return;
        if (line.ActivityPlugin?.Shared != true) line.ActivitySelection.Clear();   // what you chose in a game is dropped when it moves; a pen colour is kept
        DrawActivity(line);
    }

    // Asks the plugin what to draw for this person from where the game has got to.
    private void DrawActivity(Line line)
    {
        if (_node == null || line.ActivityHost is not { } host || line.ActivityPlugin is not { } plugin) return;
        try
        {
            line.ActivityView = host.GetActivity(line.Id) is { } game ? WithRecord(plugin.View(game.State, line.ActivitySelection, _node.AccountId.Value), host, plugin) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            line.ActivityView = null;
        }
    }

    // Under the board: how you stand against this opponent so far.
    private static ActivityView WithRecord(ActivityView view, IActivityHost host, IActivityPlugin plugin) =>
        host is DirectChat direct && direct.GetRecord(plugin.Id) is { Total: > 0 } record ? view with { Footer = record.Describe(direct.DisplayName) } : view;

    /// <summary>A tap on a cell or button of an activity: the plugin says what it means (a cell chosen, or a move to make). A move that is not allowed throws and nothing is sent.</summary>
    public async Task TapActivityAsync(Line line, string cell)
    {
        if (_node == null || line.ActivityHost is not { } host || line.ActivityPlugin is not { } plugin || host.GetActivity(line.Id) is not { } game) return;
        try
        {
            var tapped = plugin.Tap(game.State, line.ActivitySelection, cell, _node.AccountId.Value);
            line.ActivitySelection.Clear();
            line.ActivitySelection.AddRange(tapped.Selection);
            DrawActivity(line);
            if (tapped.Move != null) await host.MoveAsync(line.Id, tapped.Move);
        }
        catch
        {
            line.ActivitySelection.Clear();
            DrawActivity(line);
            throw;
        }
    }
}
