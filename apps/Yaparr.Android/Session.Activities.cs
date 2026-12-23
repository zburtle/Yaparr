using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Activities made by plugins (a game of chess) in a room: started from the + sheet, drawn inside the message from what the plugin says, played by tapping.
public sealed partial class Session
{
    /// <summary>Whether a plugin that can be started here is on this device (the + sheet offers chess only then).</summary>
    public bool CanStartActivity(string plugin) => _node?.Plugins.Find(plugin) != null;

    /// <summary>
    /// Goes to the activity of a plugin in this chat (in the channel on show): there is one to a chat, so one that is not over is found and shown, and only otherwise a new one is
    /// started. Gives its line, or null when there is none to show.
    /// </summary>
    public async Task<Line?> StartActivityAsync(Chat chat, string plugin, string init = "")
    {
        // A game is for two, in a direct chat; a shared activity (a whiteboard) is for everyone, in a room as well.
        var shared = _node?.Plugins.Find(plugin)?.Shared == true;
        if (_node == null || !(shared && chat.Room != null || chat.Direct is { IsNotes: false })) throw new InvalidOperationException(shared ? "A whiteboard is for a room or a chat with someone." : "A game is played in a direct chat with someone.");
        string key;
        bool isNew;
        ChatMessage? message;
        if (shared && chat.Room is { } room)
        {
            var channel = chat.CurrentChannel;
            (key, isNew) = await room.OpenActivityAsync(plugin, init, channel == RoomChannels.DefaultText ? null : channel);
            message = room.GetMessage(key);
        }
        else
        {
            (key, isNew) = await chat.Direct!.OpenActivityAsync(plugin, init);
            message = chat.Direct.GetMessage(key);
        }
        if (message == null) return null;
        if (!isNew && chat.FindByKey(key) is { } existing) return existing;     // already in the list
        var line = ToLine(message);
        chat.Add(line);
        line.SetReactions(Array.Empty<ReactionSummary>(), _node.AccountId);
        Resort(chat);
        return line;
    }

    /// <summary>Shrinks a picture (also dropping camera and location details) and keeps it for a whiteboard; the people of the chat fetch it from here.</summary>
    public async Task<Attachment> PrepareActivityPictureAsync(byte[] original, string fileName)
    {
        if (_node is not { } node) throw new InvalidOperationException("Not connected yet.");
        var prepared = await Task.Run(() => ImageTools.Prepare(original, fileName));
        return node.PrepareAttachment(prepared.Bytes, prepared.FileName, prepared.Thumbnail);
    }

    /// <summary>Fetches a picture on a whiteboard of this chat from the people in it.</summary>
    public Task<AttachmentState> FetchActivityPictureAsync(Chat? chat, string hash, long size, bool force) =>
        _node is not { } node || chat == null ? Task.FromResult(AttachmentState.Unavailable)
        : chat.Room is { } room ? node.FetchActivityPictureAsync(hash, size, room, null, force)
        : chat.Direct is { } direct ? node.FetchActivityPictureAsync(hash, size, null, direct.PeerId, force)
        : Task.FromResult(AttachmentState.Unavailable);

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
    public async Task<string?> TapActivityAsync(Line line, string cell)
    {
        if (_node == null || line.ActivityHost is not { } host || line.ActivityPlugin is not { } plugin || host.GetActivity(line.Id) is not { } game) return null;
        try
        {
            var tapped = plugin.Tap(game.State, line.ActivitySelection, cell, _node.AccountId.Value);
            line.ActivitySelection.Clear();
            line.ActivitySelection.AddRange(tapped.Selection);
            DrawActivity(line);
            if (tapped.Move != null) await host.MoveAsync(line.Id, tapped.Move);
            return tapped.Start;
        }
        catch
        {
            line.ActivitySelection.Clear();
            DrawActivity(line);
            throw;
        }
    }
}
