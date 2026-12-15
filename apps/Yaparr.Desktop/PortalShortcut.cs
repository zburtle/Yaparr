using Avalonia.Input;
using Tmds.DBus.Protocol;

namespace Yaparr.Desktop;

/// <summary>
/// One key that works while any program has the focus, on a Linux desktop with the GlobalShortcuts portal (xdg-desktop-portal, over D-Bus; KDE,
/// GNOME 48 and Hyprland have it). The desktop decides: it is asked for the key we would like, may show the person a dialog, and may give another
/// key or none. It then says when the key goes down and up. Used for push-to-talk.
/// </summary>
internal sealed class PortalShortcut : IDisposable
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string Shortcuts = "org.freedesktop.portal.GlobalShortcuts";

    /// <summary>The name of the .desktop file the .deb installs, which is how a program outside a sandbox says who it is.</summary>
    private const string AppId = "yaparr";

    private static int _counter;

    private readonly DBusConnection _connection;
    private readonly List<IDisposable> _watches = [];
    private string? _session;
    private volatile bool _disposed;

    private PortalShortcut(DBusConnection connection) => _connection = connection;

    /// <summary>What the desktop says to press, in its own words ("Press F8"); empty when it gave no key.</summary>
    public string Trigger { get; private set; } = "";

    /// <summary>
    /// The key as the XDG shortcuts specification names it (an XKB keysym), for the desktop to offer; null for a key it has no name for here, and then
    /// the person chooses in the desktop's dialog.
    /// </summary>
    public static string? PreferredTrigger(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString().ToLowerInvariant(),
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.F1 and <= Key.F24 => key.ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "KP_" + ((int)key - (int)Key.NumPad0),
        Key.Space => "space",
        Key.Tab => "Tab",
        Key.Return => "Return",
        Key.CapsLock => "Caps_Lock",
        Key.Scroll => "Scroll_Lock",
        Key.Pause => "Pause",
        Key.Insert => "Insert",
        Key.Delete => "Delete",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "Page_Up",
        Key.PageDown => "Page_Down",
        Key.LeftCtrl => "Control_L",
        Key.RightCtrl => "Control_R",
        Key.LeftShift => "Shift_L",
        Key.RightShift => "Shift_R",
        Key.LeftAlt => "Alt_L",
        Key.RightAlt => "Alt_R",
        Key.OemTilde => "grave",
        _ => null,
    };

    /// <summary>
    /// Asks the desktop for the key. <paramref name="changed"/> is told when it goes down and up, on another thread. This waits for the person where the
    /// desktop shows a dialog. Null where there is no portal for it, or the person says no.
    /// </summary>
    public static async Task<PortalShortcut?> StartAsync(Key key, Action<bool> changed, Action<string>? log = null, string? busAddress = null, CancellationToken ct = default)
    {
        busAddress ??= DBusAddress.Session;
        if (busAddress == null) return null;
        var connection = new DBusConnection(busAddress);
        var shortcut = new PortalShortcut(connection);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            await shortcut.BindAsync(key, changed, ct).ConfigureAwait(false);
            return shortcut;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log?.Invoke("push to talk: the desktop gave no key that works everywhere: " + ex.Message);
            shortcut.Dispose();
            return null;
        }
    }

    private async Task BindAsync(Key key, Action<bool> changed, CancellationToken ct)
    {
        await RegisterAsync().ConfigureAwait(false);
        string sender = _connection.UniqueName!.TrimStart(':').Replace('.', '_');

        var created = await RequestAsync(sender, "CreateSession", "a{sv}", (ref MessageWriter w, string token) =>
        {
            var options = w.WriteDictionaryStart();
            Entry(ref w, "handle_token", token);
            Entry(ref w, "session_handle_token", "yaparr" + Environment.ProcessId + "k" + Interlocked.Increment(ref _counter));
            w.WriteDictionaryEnd(options);
        }, ct).ConfigureAwait(false);
        string session = _session = created["session_handle"].GetString();

        // Heard from before the key is bound, so that a press cannot be missed.
        await WatchAsync("Activated", session, () => changed(true)).ConfigureAwait(false);
        await WatchAsync("Deactivated", session, () => changed(false)).ConfigureAwait(false);

        // The desktop remembers what it gave for a shortcut's name, so each key asked for has a name of its own.
        string id = "push-to-talk-" + key.ToString().ToLowerInvariant();
        var bound = await RequestAsync(sender, "BindShortcuts", "oa(sa{sv})sa{sv}", (ref MessageWriter w, string token) =>
        {
            w.WriteObjectPath(session);
            var list = w.WriteArrayStart(DBusType.Struct);
            w.WriteStructureStart();
            w.WriteString(id);
            var about = w.WriteDictionaryStart();
            Entry(ref w, "description", "Push to talk");
            if (PreferredTrigger(key) is { } preferred) Entry(ref w, "preferred_trigger", preferred);
            w.WriteDictionaryEnd(about);
            w.WriteArrayEnd(list);
            w.WriteString("");   // no parent window to hang the dialog on
            var options = w.WriteDictionaryStart();
            Entry(ref w, "handle_token", token);
            w.WriteDictionaryEnd(options);
        }, ct).ConfigureAwait(false);

        if (bound.TryGetValue("shortcuts", out var given))
            for (int i = 0; i < given.Count; i++)
                if (given.GetItem(i).GetItem(1).GetDictionary<string, VariantValue>().TryGetValue("trigger_description", out var trigger))
                    Trigger = trigger.GetString();
    }

    // Outside a sandbox the portal has to be told who is asking, before anything else is asked. A sandbox (Flatpak) is known already and refuses this.
    private async Task RegisterAsync()
    {
        try
        {
            await _connection.CallMethodAsync(Message(Service, PortalPath, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}",
                static (ref MessageWriter w, string _) =>
                {
                    w.WriteString(AppId);
                    var options = w.WriteDictionaryStart();
                    w.WriteDictionaryEnd(options);
                })).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException) { }   // an older portal, a sandbox, or a copy run from a build with no .desktop file
    }

    private async Task WatchAsync(string member, string session, Action happened)
    {
        _watches.Add(await _connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Service, Path = PortalPath, Interface = Shortcuts, Member = member },
            static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString(),
            (Notification<string> n) => { if (n.HasValue && n.Value == session && !_disposed) happened(); },
            false, ObserverFlags.None, null).ConfigureAwait(false));
    }

    private delegate void Fill(ref MessageWriter writer, string token);

    // A portal call answers with the Response signal of a request object whose path follows from the token we pick (see PortalScreenCast).
    private async Task<Dictionary<string, VariantValue>> RequestAsync(string sender, string member, string signature, Fill fill, CancellationToken ct)
    {
        string token = "yaparr" + Environment.ProcessId + "k" + Interlocked.Increment(ref _counter);
        var answer = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await _connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Service, Path = $"{PortalPath}/request/{sender}/{token}", Interface = "org.freedesktop.portal.Request", Member = "Response" },
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                uint code = reader.ReadUInt32();
                return (code, reader.ReadDictionaryOfStringToVariantValue());
            },
            (Notification<(uint Code, Dictionary<string, VariantValue> Results)> n) =>
            {
                if (n.HasValue) answer.TrySetResult(n.Value);
                else if (n.IsCompletion) answer.TrySetException(new InvalidOperationException("The connection to the desktop ended before it answered."));
            },
            false, ObserverFlags.None, null).ConfigureAwait(false);

        await _connection.CallMethodAsync(Message(Service, PortalPath, Shortcuts, member, signature, fill, token)).ConfigureAwait(false);

        using var registration = ct.Register(() => answer.TrySetCanceled(ct));
        var (code, results) = await answer.Task.ConfigureAwait(false);
        return code == 0 ? results : throw new InvalidOperationException(code == 1 ? "It was turned down in the desktop's dialog." : "The desktop refused it.");
    }

    // The writer is a struct that must be written to and disposed as the one variable it is; a copy of it would leave the message without its buffer.
    private MessageBuffer Message(string destination, string path, string @interface, string member, string? signature, Fill fill, string token = "")
    {
        var writer = _connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination, path, @interface, member, signature);
            fill(ref writer, token);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }

    private static void Entry(ref MessageWriter w, string key, string value)
    {
        w.WriteDictionaryEntryStart();
        w.WriteString(key);
        w.WriteVariantString(value);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var watch in _watches) watch.Dispose();
        if (_session != null)
        {
            try
            {
                _connection.TrySendMessage(Message(Service, _session, "org.freedesktop.portal.Session", "Close", null, static (ref MessageWriter _, string _) => { }));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        _connection.Dispose();
    }
}
