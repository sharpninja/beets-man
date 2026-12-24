using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using BeetsMan.Desktop.Bootstrap;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the app identity and public repository while the desktop opens its workspace.</summary>
/// <remarks>2026-11-26: Show the branded launch surface for FR-STARTUP-001#ac-branding.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class StartupSplash : UserControl
{
    private static readonly Uri Mark = new("avares://BeetsMan.Desktop/Assets/io.github.sharpninja.BeetsMan.png");
    private readonly Bitmap logo;

    /// <summary>Builds a responsive startup surface with a keyboard-accessible GitHub link.</summary>
    internal StartupSplash(Func<Uri, Task<bool>>? launchRepository = null, Action<Exception>? reportFailure = null)
    {
        using var source = AssetLoader.Open(Mark);
        logo = new Bitmap(source);
        var repository = new HyperlinkButton
        {
            Content = new TextBlock
            {
                Text = "github.com/sharpninja/beets-man",
                TextDecorations = new TextDecorationCollection { new TextDecoration { Location = TextDecorationLocation.Underline } }
            },
            CommandParameter = new Uri("https://github.com/sharpninja/beets-man"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        repository.Command = new AsyncRelayCommand<Uri>(OpenRepositoryAsync);
        AutomationProperties.SetAutomationId(repository, "Startup.Repository");
        var contents = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Image { Source = logo, Width = 104, Height = 104, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "Beets Man", FontSize = 40, FontWeight = FontWeight.SemiBold,
                    Foreground = DesktopTheme.SetupInk, TextAlignment = TextAlignment.Center },
                new TextBlock { Text = "Opening your library…", Foreground = DesktopTheme.SetupMuted,
                    TextAlignment = TextAlignment.Center },
                new ProgressBar { IsIndeterminate = true, Width = 240, Height = 4 },
                repository
            }
        }.WithSpacing(gap: 12, margin: new Thickness(24));
        Content = new ThemeVariantScope
        {
            RequestedThemeVariant = ThemeVariant.Light,
            Child = new Border { Background = DesktopTheme.SetupCanvas, Child = contents }
        };
        AutomationProperties.SetAutomationId(this, "Startup.Splash");
        DetachedFromVisualTree += (_, _) => logo.Dispose();

        async Task OpenRepositoryAsync(Uri? target)
        {
            if (target is null)
                return;
            try
            {
                if (launchRepository is not null)
                    repository.IsVisited = await launchRepository(target);
                else if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
                    repository.IsVisited = await launcher.LaunchUriAsync(target);
            }
            catch (Exception error) when (DesktopFaults.IsRecoverable(error))
            {
                reportFailure?.Invoke(error);
            }
        }
    }

    /// <summary>Loads the same artwork for native window chrome.</summary>
    internal static WindowIcon CreateWindowIcon()
    {
        using var source = AssetLoader.Open(Mark);
        return new WindowIcon(source);
    }
}
