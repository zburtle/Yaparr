using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Yaparr.Desktop;

/// <summary>A small window that says what is being waited for, with a Cancel, while <paramref name="work"/> runs. Returns what it produced, or throws what it threw; cancelling throws <see cref="OperationCanceledException"/>.</summary>
internal static class WaitDialog
{
    public static async Task<T> RunAsync<T>(Window owner, string title, string text, Func<CancellationToken, Task<T>> work)
    {
        using var cts = new CancellationTokenSource();
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center };
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new ProgressBar { IsIndeterminate = true },
                    cancel,
                },
            },
        };
        cancel.Click += (_, _) => { cts.Cancel(); dialog.Close(); };
        dialog.Closed += (_, _) => cts.Cancel();
        var task = Task.Run(() => work(cts.Token));
        var shown = dialog.ShowCardAsync(owner);
        try { return await task.ConfigureAwait(true); }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            await shown;
        }
    }
}
