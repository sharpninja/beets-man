using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace BeetsMan.Desktop.Views;

/// <summary>Provides the shared native control and Details grid styles.</summary>
/// <remarks>2026-11-26: Use the same Avalonia styles for FR-CONFIG-001#ac-defaults and FR-LIBRARY-001#ac-browse in the app and screen verification.</remarks>
internal static class DesktopTheme
{
    internal static readonly IBrush SetupCanvas = new ImmutableSolidColorBrush(Color.Parse("#F4F6FB"));
    internal static readonly IBrush SetupInk = new ImmutableSolidColorBrush(Color.Parse("#20212A"));
    internal static readonly IBrush SetupMuted = new ImmutableSolidColorBrush(Color.Parse("#545762"));

    /// <summary>Loads shared control styles using the platform theme until a local choice is read.</summary>
    /// <remarks>2026-11-26: Use the actual system theme for the STB07 inherited value under FR-SETTINGS-001#ac-precedence.</remarks>
    /// <remarks>2026-11-27: Initialize the shared whitespace resources for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
    internal static void Apply(Avalonia.Application application)
    {
        application.RequestedThemeVariant = ThemeVariant.Default;
        DesktopSpacing.Initialize(application);
        application.Styles.Add(new FluentTheme());
        application.Styles.Add(new StyleInclude(new Uri("avares://BeetsMan.Desktop/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")
        });
        WorkspaceChrome.Apply(application);
    }
}
