using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using BeetsMan.Desktop.Views;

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
        /// <remarks>2026-12-29: Exercise the platform script binding used for TEST-MUSICVIDEO-001#ac-silence-during-video-replacement.</remarks>
        /// <remarks>2026-12-29: Bind Windows profile initialization to the production browser for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                throw new InvalidOperationException("The video browser probe requires a desktop lifetime.");
            var browser = new NativeWebView();
            if (OperatingSystem.IsWindows())
            {
                var profile = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER") ??
                    throw new InvalidOperationException("The Windows browser probe requires an isolated profile directory.");
                YouTubeVideoAttempt.ConfigureBrowserProfile(browser, profile);
            }
            var host = new Border { Child = browser };
            var window = new Window { Title = "Beets Man native browser probe", Width = 420, Height = 300, Content = host };
            var adapterCreated = false;
            var phase = 0;
            browser.AdapterCreated += (_, _) => adapterCreated = true;
            browser.AdapterDestroyed += (_, _) =>
            {
                if (!adapterCreated || phase != 3)
                {
                    desktop.Shutdown(2);
                    return;
                }
                Console.WriteLine("native-adapter-created; document-message-received; pause-and-resume-acknowledged; native-adapter-destroyed");
                desktop.Shutdown();
            };
            browser.WebMessageReceived += async (_, args) =>
            {
                try
                {
                    switch (phase, args.Body)
                    {
                        case (0, "native-video-probe"):
                            phase = 1;
                            await browser.InvokeScript("beetsPause()");
                            break;
                        case (1, "native-video-paused"):
                            phase = 2;
                            await browser.InvokeScript("beetsResume()");
                            break;
                        case (2, "native-video-playing"):
                            phase = 3;
                            browser.Stop();
                            host.Child = null;
                            break;
                    }
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    desktop.Shutdown(3);
                }
            };
            window.Opened += (_, _) => browser.NavigateToString(
                """
                <!doctype html><html><body><script>
                window.beetsPause = () => invokeCSharpAction('native-video-paused');
                window.beetsResume = () => invokeCSharpAction('native-video-playing');
                invokeCSharpAction('native-video-probe');
                </script></body></html>
                """,
                new Uri("https://io.github.sharpninja.beetsman/"));
            desktop.MainWindow = window;
            base.OnFrameworkInitializationCompleted();
        }
    }
}
