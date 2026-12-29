using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace BeetsMan.Desktop.NativeFixture;

public static partial class Program
{
    /// <summary>Runs the native browser lifecycle with a local document and no media requests.</summary>
    /// <remarks>2026-12-29: Check the platform adapter and message bridge used for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
    private static int RunVideoBrowserProbe() =>
        AppBuilder.Configure(() => new VideoBrowserProbe()).UsePlatformDetect()
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);

    /// <summary>Provides a real native window for the isolated browser probe.</summary>
    /// <remarks>2026-12-29: Capture native browser adapter creation, document messages, and destruction for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
    private sealed class VideoBrowserProbe : Avalonia.Application
    {
        /// <inheritdoc />
        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                throw new InvalidOperationException("The video browser probe requires a desktop lifetime.");
            var browser = new NativeWebView();
            var host = new Border { Child = browser };
            var window = new Window { Title = "Beets Man native browser probe", Width = 420, Height = 300, Content = host };
            var adapterCreated = false;
            var bridgeReceived = false;
            browser.AdapterCreated += (_, _) => adapterCreated = true;
            browser.AdapterDestroyed += (_, _) =>
            {
                if (!adapterCreated || !bridgeReceived)
                {
                    desktop.Shutdown(2);
                    return;
                }
                Console.WriteLine("native-adapter-created; document-message-received; native-adapter-destroyed");
                desktop.Shutdown();
            };
            browser.WebMessageReceived += (_, args) =>
            {
                if (!string.Equals(args.Body, "native-video-probe", StringComparison.Ordinal))
                    return;
                bridgeReceived = true;
                browser.Stop();
                host.Child = null;
            };
            window.Opened += (_, _) => browser.NavigateToString(
                """<!doctype html><html><body><script>invokeCSharpAction('native-video-probe');</script></body></html>""",
                new Uri("https://io.github.sharpninja.beetsman/"));
            desktop.MainWindow = window;
            base.OnFrameworkInitializationCompleted();
        }
    }
}
