using Avalonia.Controls;
using Avalonia.Layout;
using Yaparr.Identity;

namespace Yaparr.Desktop;

/// <summary>Asks for the app lock's passphrase before anything is read (see <see cref="AppLock"/>).</summary>
internal static class LockDialog
{
    /// <summary>True once unlocked; false when the person quit instead.</summary>
    public static async Task<bool> UnlockAsync(Window owner, string directory)
    {
        var byKey = AppLock.UsesSyncKey(directory);
        var box = new TextBox { PasswordChar = '•', PlaceholderText = byKey ? "Sync key" : "Passphrase" };
        var show = new CheckBox { Content = "Show what I type" };
        show.IsCheckedChanged += (_, _) => box.RevealPassword = show.IsChecked == true;
        var status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
        var unlock = new Button { Content = "Unlock", IsDefault = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        unlock.Classes.Add("primary");
        var quit = new Button { Content = "Quit", IsCancel = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        var window = new Window
        {
            Title = "Yaparr is locked",
            Width = 400, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16), Spacing = 10,
                Children =
                {
                    new TextBlock { Text = byKey ? "Enter your Sync key." : "Enter your passphrase.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    box, show, status,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { quit, unlock } },
                },
            },
        };
        var unlocked = false;
        quit.Click += (_, _) => window.Close();
        unlock.Click += async (_, _) =>
        {
            var passphrase = box.Text ?? "";
            unlock.IsEnabled = false;
            status.Text = "Checking…";
            unlocked = await Task.Run(() => AppLock.TryUnlock(directory, passphrase));   // slow on purpose
            if (unlocked) { window.Close(); return; }
            status.Text = byKey ? "That is not the Sync key." : "That is not the passphrase.";
            box.Text = "";
            unlock.IsEnabled = true;
            box.Focus();
        };
        window.Opened += (_, _) => box.Focus();
        await window.ShowDialog(owner);
        return unlocked;
    }
}
