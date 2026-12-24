using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Yaparr.Chat;
using Yaparr.Identity;
using Yaparr.Screen;

namespace Yaparr.Desktop;

/// <summary>
/// A small live readout while you share a screen, to tell a sender that cannot keep up from a network that loses packets,
/// with the button that ends the share. It sits in the main window, in the room being shared to.
/// </summary>
public sealed class SharerStatsView : Border
{
    private readonly ScreenSharer _sharer;
    private readonly int _targetFps;
    private readonly ChatRoom _room;
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(10);
    private readonly TextBlock _how = new() { FontSize = 11, Foreground = AppTheme.Brush("Muted"), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _rate = new() { FontSize = 13 };
    private readonly TextBlock _who = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _adapt = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.8, IsVisible = false };
    private readonly TextBlock _lower = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.8, IsVisible = false };
    private readonly TextBlock _warning = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = AppTheme.Brush("Warn"), IsVisible = false };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _frames, _bytes, _at = Environment.TickCount64, _retransmitted;

    public event Action? StopRequested, ChangeRequested;

    /// <summary>People (not devices) who began or stopped watching since the last second; for the sounds.</summary>
    public event Action<int, int>? ViewersChanged;

    private readonly PresenceTracker _watchers = new();

    /// <summary>Which devices are the sharer's own, so that watching on your other computer makes no sound.</summary>
    public Func<PeerId, bool>? IsMine { get; set; }

    public SharerStatsView(ScreenSharer sharer, int targetFps, ChatRoom room)
    {
        _sharer = sharer;
        _room = room;
        _targetFps = targetFps;
        Margin = new Avalonia.Thickness(10, 6, 10, 10);
        var stop = new Button { Content = "Stop", MinWidth = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center, Padding = new Avalonia.Thickness(6, 5) };
        ToolTip.SetTip(stop, "Stop sharing");
        stop.Click += (_, _) => StopRequested?.Invoke();
        var change = new Button { Content = "Change…", MinWidth = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center, Padding = new Avalonia.Thickness(6, 5) };
        ToolTip.SetTip(change, "Share another monitor or window");
        change.Click += (_, _) => ChangeRequested?.Invoke();
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6, Margin = new Avalonia.Thickness(0, 6, 0, 0) };
        Grid.SetColumn(stop, 1);
        buttons.Children.Add(change);
        buttons.Children.Add(stop);
        var title = new TextBlock { Text = "You are sharing", FontWeight = FontWeight.SemiBold };
        Child = new StackPanel { Spacing = 2, Margin = new Avalonia.Thickness(12, 10, 12, 12), Children = { title, _how, _rate, _adapt, _lower, _who, _warning, buttons } };
        CornerRadius = new Avalonia.CornerRadius(14);
        BorderThickness = new Avalonia.Thickness(1);
        this.Bind(BackgroundProperty, this.GetResourceObservable("BubbleOther"));
        this.Bind(BorderBrushProperty, this.GetResourceObservable("Line"));
        _frames = sharer.Frames;
        _bytes = sharer.Bytes;
        _leftOut = sharer.LeftOut;
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        DetachedFromVisualTree += (_, _) => _timer.Stop();
        AttachedToVisualTree += (_, _) => { _timer.Start(); Update(); };
        Update();
    }

    private long _leftOut;

    private void Update()
    {
        long now = Environment.TickCount64;
        double seconds = Math.Max(0.1, (now - _at) / 1000.0);
        long frames = _sharer.Frames, bytes = _sharer.Bytes;
        double fps = (frames - _frames) / seconds, kbps = (bytes - _bytes) * 8 / 1000.0 / seconds;
        // The pictures left out because the screen is still were due too: with them the share is on time.
        long still = _sharer.LeftOut;
        double due = fps + (still - _leftOut) / seconds;
        (_frames, _bytes, _leftOut, _at) = (frames, bytes, still, now);

        var status = _sharer.Source.Status;
        long resent = status.Retransmitted - _retransmitted;
        _retransmitted = status.Retransmitted;
        long gap = _sharer.TakeMaxFrameGapMs();

        // A gap far over the frame time means FFmpeg itself stalled (capture or encoding), whatever the network does.
        int target = _sharer.RunFps;   // lower while adaptive quality has lowered the frame rate
        bool idle = _sharer.Idle;
        bool behind = !idle && (due < target * 0.9 || gap > 3000.0 / Math.Max(1, target));
        bool card = _sharer.Codec is ScreenCodec.H264 or ScreenCodec.Av1 or ScreenCodec.H265 && _sharer.Encoder != null;
        string encoder = card ? $"{HardwareEncoders.Maker(_sharer.Encoder!.Value)} graphics card · {ScreenCodecs.Name(_sharer.Codec)}" : "Processor · VP8";
        _how.Text = encoder;
        _rate.Text = idle ? "Paused until someone watches"
                          : $"{(due > fps * 2 ? "Nothing is moving" : $"{fps:0} / {target} fps")} · {(kbps >= 1000 ? $"{kbps / 1000:0.0} Mbit/s" : $"{kbps:0} kbit/s")}";
        _adapt.Text = _sharer.AdaptiveLine ?? "";
        _adapt.IsVisible = _sharer.AdaptiveLine != null;
        // The lower-quality stream (issue #254): started on its own for viewers whose connection could not keep up; only this panel says so.
        var low = _sharer.Low;
        int lowViewers = low?.Viewers ?? 0;
        _lower.Text = low is { Started: true }
            ? lowViewers > 0
                ? $"A lower-quality stream is running for {lowViewers} viewer{(lowViewers == 1 ? "" : "s")} whose connection could not keep up with the full picture."
                : "A lower-quality stream was started for a viewer whose connection could not keep up; nobody is on it now."
            : "";
        _lower.IsVisible = low is { Started: true };
        // Those on the lower stream are still watching: they count with the others, so moving between the streams is no "joined" or "left".
        var viewers = low?.Source is { } lowSource ? _sharer.Source.Viewers.Concat(lowSource.Viewers).Distinct().ToList() : _sharer.Source.Viewers;
        _who.Text = "Watching: " + Names(viewers);
        var (came, went) = _watchers.Update(PeopleOf(viewers));
        if (came.Count > 0 || went.Count > 0) ViewersChanged?.Invoke(came.Count, went.Count);

        var problems = new List<string>();
        if (behind) problems.Add($"Capture or encoding is behind (longest wait {gap} ms).");
        if (_sharer is { FallbackReason: not null, Encoder: null }) problems.Add("No graphics card encoder could be used.");
        if (_sharer.CompatibilityNote is { } leftOut) problems.Add(leftOut + ".");
        if (resent > 0 || status.Dropped > 0) problems.Add($"Packets sent again: {resent}, dropped: {status.Dropped}.");
        if (_sharer.Source.Unreached(GiveUpAfter) is { Count: > 0 } stuck) problems.Add($"Cannot reach you yet: {Names(stuck)}. The connection guide in the Help menu can help.");
        _warning.Text = string.Join("\n", problems);
        _warning.IsVisible = problems.Count > 0;

        // The full figures, for anyone who wants them.
        var figures = _sharer.Figures();
        string encoding = figures.DescribeEncoding(_sharer.FrameBudgetMs);
        ToolTip.SetTip(this, $"Key frames: {figures.DescribeKeys()}\n{(encoding.Length > 0 ? "Encoder: " + encoding + "\n" : "")}Longest wait for a frame from FFmpeg: {gap} ms\nWatchers directly connected: {status.Children.Count}\nPackets sent again this second: {resent}, dropped in all: {status.Dropped}");
    }

    // One entry per person, leaving out the sharer's own devices.
    private IEnumerable<string> PeopleOf(IReadOnlyList<PeerId> devices)
    {
        var members = _room.Members;
        return devices.Where(d => IsMine?.Invoke(d) != true)
            .Select(d => members.FirstOrDefault(m => m.Id == d) is { } m ? m.Account.Value : d.Value).Distinct();
    }

    // People, not devices: someone watching on two computers is named once.
    private string Names(IReadOnlyList<PeerId> devices)
    {
        if (devices.Count == 0) return "nobody yet";
        var members = _room.Members;
        var names = devices
            .Select(d => members.FirstOrDefault(m => m.Id == d) is { } m ? (Account: m.Account.Value, Name: m.DisplayName) : (Account: d.Value, Name: d.Short))
            .DistinctBy(x => x.Account).Select(x => x.Name).ToList();
        return names.Count <= 8 ? string.Join(", ", names) : string.Join(", ", names.Take(8)) + $" and {names.Count - 8} more";
    }
}
