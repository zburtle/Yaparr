using Avalonia;
using Avalonia.Controls;

using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Yaparr.Desktop;

/// <summary>Makes a dialog look like a card over the app instead of a window of the system: no system title bar or buttons, a rounded card on a clear
/// background with the title and a close button of its own, which also moves it. What is inside the dialog is left as it was.</summary>
public static class DialogCard
{
    private const double Margin = 24;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> Locked = new();

    /// <summary>For a dialog that cannot be closed until something is done (it cancels its own Closing): no close button on the card, and Escape does nothing.</summary>
    public static void CannotBeClosed(Window dialog) => Locked.TryAdd(dialog, new object());

    public static Task ShowCardAsync(this Window dialog, Window owner)
    {
        Dress(dialog);
        return dialog.ShowDialog(owner);
    }

    public static Task<T> ShowCardAsync<T>(this Window dialog, Window owner)
    {
        Dress(dialog);
        return dialog.ShowDialog<T>(owner);
    }

    /// <summary>Fades and settles the card in when the window opens: a short rise from a little smaller, not a pop.</summary>
    public static void EaseIn(Window dialog, Border card)
    {
        card.Opacity = 0;
        card.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.97)");
        card.RenderTransformOrigin = RelativePoint.Center;
        card.Transitions = new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(140) },
            new Avalonia.Animation.TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = new Avalonia.Animation.Easings.CubicEaseOut() },
        };
        dialog.Opened += (_, _) =>
        {
            card.Opacity = 1;
            card.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
        };
    }

    public static void Dress(Window dialog)
    {
        if (dialog.Tag is "card") return;
        dialog.Tag = "card";
        var inner = dialog.Content as Control;
        dialog.Content = null;

        dialog.WindowDecorations = WindowDecorations.None;
        dialog.Background = Brushes.Transparent;
        dialog.TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        // The clear margin around the card is part of the window, so the window is that much larger.
        if (!double.IsNaN(dialog.Width)) dialog.Width += Margin * 2;
        if (!double.IsNaN(dialog.Height)) dialog.Height += Margin * 2;
        if (dialog.MinWidth > 0) dialog.MinWidth += Margin * 2;
        if (dialog.MinHeight > 0) dialog.MinHeight += Margin * 2;
        if (!double.IsPositiveInfinity(dialog.MaxWidth)) dialog.MaxWidth += Margin * 2;
        if (!double.IsPositiveInfinity(dialog.MaxHeight)) dialog.MaxHeight += Margin * 2;

        var title = new TextBlock { Text = dialog.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var cross = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M3.5,3.5 L12.5,12.5 M12.5,3.5 L3.5,12.5"),
            Classes = { "ic" },
            MaxWidth = 12,
            MaxHeight = 12,
        };
        cross.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, cross.GetResourceObservable("Muted"));
        var close = new Button { Classes = { "ghost" }, Content = cross, Padding = new Thickness(6), Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        close.IsVisible = !Locked.TryGetValue(dialog, out _);
        ToolTip.SetTip(close, "Close");
        Avalonia.Automation.AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => dialog.Close();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 10, 8, 0), Background = Brushes.Transparent };
        header.Children.Add(title);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed && e.Source is not Button) dialog.BeginMoveDrag(e);
        };

        var body = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        if (inner != null) body.Children.Add(inner);

        var card = new Border { Margin = new Thickness(Margin), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), ClipToBounds = true, Child = body };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("SurfaceRaised"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("Line"));
        card.Bind(Border.BoxShadowProperty, card.GetResourceObservable("ElevationHigh"));
        dialog.Content = card;
        EaseIn(dialog, card);

        // Escape closes it, unless something inside already used the key.
        dialog.KeyDown += (_, e) => { if (!e.Handled && e.Key == Key.Escape && !Locked.TryGetValue(dialog, out _)) { dialog.Close(); e.Handled = true; } };
    }
}
