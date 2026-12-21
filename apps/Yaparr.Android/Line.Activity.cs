using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// An activity of a plugin in a message (a game of chess): what it starts, and what the plugin draws for this person now. The board is drawn by ActivityBoard (Yaparr.Plugins.Avalonia).
public sealed partial class Line
{
    /// <summary>The activity of a plugin this message starts, or null.</summary>
    public Yaparr.Chat.Activity? PluginActivity { get; init; }

    /// <summary>The room or direct chat it is played in and the plugin that plays it: both set when this device has the plugin (otherwise the words of the message are shown).</summary>
    public IActivityHost? ActivityHost { get; set; }
    public IActivityPlugin? ActivityPlugin { get; set; }

    /// <summary>The cells this person has chosen so far (kept on this device only).</summary>
    public List<string> ActivitySelection { get; } = new();

    private ActivityView? _activityView;

    /// <summary>What the plugin draws for this person now, or null when the activity cannot be played here.</summary>
    public ActivityView? ActivityView
    {
        get => _activityView;
        set { _activityView = value; Raise(); Raise(nameof(HasActivity)); Raise(nameof(HasPlainText)); }
    }

    public bool HasActivity => _activityView != null;
}
