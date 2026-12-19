using Avalonia.Threading;
using Yaparr.AppCore;

namespace Yaparr.Desktop;

// "Playing <game>" on your presence, from the Steam client on this computer (see SteamDetector). Off unless the person turns it on.
public partial class MainWindow
{
    private readonly DispatcherTimer _gameTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _lookingForGame;

    private void SetUpGames()
    {
        ShareGameItem.IsChecked = _settings.ShareGame;
        ShareGameItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.ShareGame = ShareGameItem.IsChecked == true;
            _data.SaveSettings(_settings);
            if (_settings.ShareGame) LookForGame(); else _node?.SetPlaying(null);   // turned off: the game goes from everyone's view at once
        };
        _gameTimer.Tick += (_, _) => LookForGame();
        _gameTimer.Start();
    }

    private async void LookForGame()
    {
        if (!_settings.ShareGame || _node == null || _lookingForGame) return;
        _lookingForGame = true;
        try
        {
            var game = await Task.Run(() => SteamDetector.Detect());
            if (_settings.ShareGame) _node?.SetPlaying(game);   // checked again: it may have been turned off while the files were read
        }
        finally { _lookingForGame = false; }
    }
}
