using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Yaparr.Desktop;

// How the window is drawn, beside the colours of MainWindow.Appearance.cs: the text size (the sidebar, the chat and the people panel larger or smaller
// together) and the compact layout of the messages. Both are chosen in the settings under Appearance and kept in the settings; the text size also
// follows Ctrl+=, Ctrl+- and Ctrl+0 anywhere in the window.
public partial class MainWindow
{
    /// <summary>The sizes offered, as a share of the usual size.</summary>
    internal static readonly double[] TextScales = { 0.8, 0.9, 1.0, 1.1, 1.25, 1.5 };

    /// <summary>The offered size nearest to a saved one (a hand-edited or odd value is brought into line).</summary>
    internal static double NearestTextScale(double scale) =>
        double.IsFinite(scale) ? TextScales.MinBy(s => Math.Abs(s - scale)) : 1.0;

    /// <summary>The size one step bigger (<paramref name="step"/> 1) or smaller (-1), staying at the ends; 0 is back to the usual size.</summary>
    internal static double StepTextScale(double current, int step)
    {
        if (step == 0) return 1.0;
        int at = Array.IndexOf(TextScales, NearestTextScale(current));
        return TextScales[Math.Clamp(at + step, 0, TextScales.Length - 1)];
    }

    private bool _settingDisplay;

    private void SetUpDisplay()
    {
        _settings.TextScale = NearestTextScale(_settings.TextScale);
        _settingDisplay = true;
        TextSizeBox.ItemsSource = TextScales.Select(s => $"{s * 100:0}%").ToList();
        TextSizeBox.SelectedIndex = Array.IndexOf(TextScales, _settings.TextScale);
        CompactMessagesBox.IsChecked = _settings.CompactMessages;
        _settingDisplay = false;
        ApplyTextScale();
        ApplyCompact();

        TextSizeBox.SelectionChanged += (_, _) =>
        {
            if (_settingDisplay || TextSizeBox.SelectedIndex < 0) return;
            SetTextScale(TextScales[TextSizeBox.SelectedIndex]);
        };
        CompactMessagesBox.IsCheckedChanged += (_, _) =>
        {
            if (_settingDisplay) return;
            _settings.CompactMessages = CompactMessagesBox.IsChecked == true;
            SaveDisplay();
            ApplyCompact();
        };
        // Tunnel: the message box would otherwise take Ctrl+- and Ctrl+0 for itself.
        AddHandler(KeyDownEvent, OnTextScaleKey, RoutingStrategies.Tunnel);
    }

    private void OnTextScaleKey(object? sender, KeyEventArgs e)
    {
        if ((e.KeyModifiers & PrimaryKey.Key) == 0 || (e.KeyModifiers & KeyModifiers.Alt) != 0) return;
        int? step = e.Key switch
        {
            Key.OemPlus or Key.Add => 1,
            Key.OemMinus or Key.Subtract => -1,
            Key.D0 or Key.NumPad0 => 0,
            _ => null,
        };
        if (step is not { } s) return;
        e.Handled = true;
        SetTextScale(StepTextScale(_settings.TextScale, s));
        StatusText.Text = $"Text size {_settings.TextScale * 100:0}%.";
    }

    private void SetTextScale(double scale)
    {
        scale = NearestTextScale(scale);
        if (scale == _settings.TextScale) return;
        _settings.TextScale = scale;
        SaveDisplay();
        ApplyTextScale();
        _settingDisplay = true;
        TextSizeBox.SelectedIndex = Array.IndexOf(TextScales, scale);
        _settingDisplay = false;
    }

    private void ApplyTextScale()
    {
        var s = _settings.TextScale;
        ZoomHost.LayoutTransform = s == 1.0 ? null : new ScaleTransform(s, s);
        FoldSidebarWhenNarrow(ClientSize.Width);
    }

    private void ApplyCompact()
    {
        bool compact = _settings.CompactMessages;
        MessageVm.Compact = compact;
        MessageList.Classes.Set("compact", compact);
        foreach (var conv in _conversations)
            foreach (var message in conv.AllMessages) message.Relayout();
    }

    private void SaveDisplay()
    {
        try { _data.SaveSettings(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Write("could not save the display settings: " + ex.Message); }
    }
}
