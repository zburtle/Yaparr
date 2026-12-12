using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Yaparr.Desktop;

/// <summary>
/// "Ana is calling": a small window with Answer and Decline that rings until it is answered, declined, or the call is over. It closes by itself (<see cref="Over"/>) when the caller hangs up
/// or the ringing time is up, and tells which of the three happened.
/// </summary>
internal sealed class IncomingCallDialog
{
    private readonly Window _window;
    private readonly DispatcherTimer _ring = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private bool _done;

    public IncomingCallDialog(string caller, Action ring)
    {
        var answer = new Button { Content = "Answer", MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
        answer.Classes.Add("primary");
        var decline = new Button { Content = "Decline", MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
        _window = new Window
        {
            Title = "Incoming call",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = true,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = caller + " is calling", FontSize = 20, FontWeight = Avalonia.Media.FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, Children = { decline, answer } },
                },
            },
        };
        answer.Click += (_, _) => Finish(CallAnswer.Answered);
        decline.Click += (_, _) => Finish(CallAnswer.Declined);
        _window.Closed += (_, _) => { _ring.Stop(); Finish(CallAnswer.Over); };
        _ring.Tick += (_, _) => ring();
        _ring.Start();
        ring();
    }

    private TaskCompletionSource<CallAnswer> Result { get; } = new();

    /// <summary>Shows the window; completes with what became of the ringing.</summary>
    public Task<CallAnswer> ShowAsync(Window owner)
    {
        _window.Show(owner);
        _window.Activate();
        return Result.Task;
    }

    /// <summary>The call is over (the caller hung up, or it went unanswered): closes the window.</summary>
    public void Over() => Finish(CallAnswer.Over);

    private void Finish(CallAnswer answer)
    {
        if (_done) return;
        _done = true;
        _ring.Stop();
        Result.TrySetResult(answer);
        if (_window.IsVisible) _window.Close();
    }
}

internal enum CallAnswer { Answered, Declined, Over }
