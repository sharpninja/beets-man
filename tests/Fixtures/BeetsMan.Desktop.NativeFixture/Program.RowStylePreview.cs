using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Views;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.NativeFixture;

public static partial class Program
{
    /// <summary>Opens the real desktop in a separate profile for interactive review.</summary>
    /// <remarks>2026-12-29: Present native data rows on Legion2 for FR-DESKTOPSTYLE-001#ac-alternating-rows before the full suite.</remarks>
    private static int RunRowStylePreview(string profile)
    {
        if (Directory.Exists(profile))
            throw new InvalidOperationException("Choose a new directory for the isolated preview profile.");
        var music = Directory.CreateDirectory(Path.Combine(profile, "Music")).FullName;
        var defaults = JsonBootstrapFile.ResolveDefaults(profile, music);
        using var faults = new DesktopLifetimeFaults();
        var app = AppBuilder.Configure(() => new DesktopApp(faults, defaults)).UsePlatformDetect();
        app.AfterSetup(builder =>
        {
            if (builder.Instance is not { ApplicationLifetime: IClassicDesktopStyleApplicationLifetime desktop })
                throw new InvalidOperationException("The row style preview requires a desktop lifetime.");
            Dispatcher.UIThread.Post(() => { _ = ShowRowStylePreviewAsync(desktop); }, DispatcherPriority.Background);
        });
        return app.StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    /// <summary>Seeds local sample events and opens the production Diagnostics grid for visual inspection.</summary>
    /// <remarks>2026-12-29: Use the real Settings route and theme for TEST-DESKTOPSTYLE-001#ac-native-row-coverage.</remarks>
    private static async Task ShowRowStylePreviewAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var window = desktop.MainWindow as DesktopWindow ?? throw new InvalidOperationException("The preview window did not start.");
            var startup = window.Startup;
            var setup = startup.Setup?.Configuration ?? throw new InvalidOperationException("The isolated preview profile is unavailable.");
            while (setup.State?.Status != BootstrapStatus.FirstRun)
                await Task.Delay(50, deadline.Token);
            await setup.UseDefaultsCommand.ExecuteAsync(null).WaitAsync(deadline.Token);
            while (startup.ActiveWorkspace?.Presentation is null)
                await Task.Delay(50, deadline.Token);

            var messages = new[] { "Catalog opened", "Local playback ready", "Music folder scanned",
                "Queue restored", "Settings loaded", "Preview is ready for review" };
            for (var index = 0; index < messages.Length; index++)
                startup.FaultLogger.LogInformation(new EventId(9301 + index), "{PreviewEvent}", messages[index]);
            var models = startup.ActiveWorkspace!.Presentation!;
            await models.Shell.NavigateCommand.ExecuteAsync(new(Workspace.Settings)).WaitAsync(deadline.Token);
            await models.Shell.NavigateCommand.ExecuteAsync(new(Workspace.Diagnostics)).WaitAsync(deadline.Token);
            window.Title = "Beets Man - Alternating rows preview";
            window.Activate();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
        }
    }
}
