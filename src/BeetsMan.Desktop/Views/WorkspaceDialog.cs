using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace BeetsMan.Desktop.Views;

/// <summary>Hosts workspace dialogs over the existing controls and restores the previous focus on dismissal.</summary>
/// <remarks>2026-11-26: Share the modal shell for FR-DISPATCH-001#ac-update and FR-LIBRARY-002#ac-batch-review.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal static class WorkspaceDialog
{
    /// <summary>Frames dialog content with a shared backdrop and size limits.</summary>
    /// <remarks>2026-11-26: Allow the compact SCR51 review for FR-FILESYNC-001#ac-mirror.</remarks>
    internal static Border Frame(Control content, double maxWidth = 1050, bool centered = false)
    {
        var sheet = new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(8),
            MaxWidth = maxWidth, MaxHeight = 720, Child = content,
            VerticalAlignment = centered ? VerticalAlignment.Center : VerticalAlignment.Stretch
        }.WithSpacing(padding: new Thickness(22));
        sheet.ActualThemeVariantChanged += (_, _) => sheet.Background = sheet.ActualThemeVariant == ThemeVariant.Dark
            ? new SolidColorBrush(Color.FromRgb(39, 41, 42)) : Brushes.White;
        return new Border { Background = new SolidColorBrush(Color.FromArgb(145, 18, 33, 27)), Child = sheet }.WithSpacing(padding: new Thickness(32));
    }

    /// <summary>Disables underlying actions while any hosted modal is visible.</summary>
    internal static Grid Attach(Grid layout, params Control[] dialogs)
    {
        var host = new Grid { Children = { layout } };
        IInputElement? previous = null;
        foreach (var dialog in dialogs)
        {
            host.Children.Add(dialog);
            dialog.PropertyChanged += (_, args) =>
            {
                if (args.Property == Visual.IsVisibleProperty)
                    Update();
            };
        }
        Update();
        return host;

        void Update()
        {
            var showing = dialogs.Any(dialog => dialog.IsVisible);
            if (showing && layout.IsEnabled)
                previous = TopLevel.GetTopLevel(layout)?.FocusManager?.GetFocusedElement();
            layout.IsEnabled = !showing;
            if (!showing && previous is Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control)
            {
                previous = null;
                control.Focus();
            }
        }
    }
}
