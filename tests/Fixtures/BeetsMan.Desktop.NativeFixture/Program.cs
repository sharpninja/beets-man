using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.RemoteControl.Server;
using Avalonia.RemoteControl.Server.Hosting;
using Avalonia.Threading;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Tests;
using BeetsMan.Native;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;

namespace BeetsMan.Desktop.NativeFixture;

/// <summary>Starts a native Beets Man application with an isolated profile and an action-only RemoteControl listener.</summary>
/// <remarks>2026-11-27: Exercise native layout and restart for TEST-SETTINGS-002#ac-ui-whitespace-desktop. The server exists only in this test executable.</remarks>
public static partial class Program
{
    /// <summary>Runs the native Avalonia lifetime until the parent requests an orderly window close.</summary>
    /// <remarks>2026-11-28: Start an observed Task for native geometry and restart under TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [NativeLibraryProcessClient.WorkerArgument])
            return BeetsMan.Desktop.Program.Main(args);
        if (args is ["--video-browser-probe"])
            return RunVideoBrowserProbe();
        if (args is ["--row-style-preview", var previewProfile])
            return RunRowStylePreview(previewProfile);

        var profile = args[0];
        var controlDirectory = args[1];
        var token = Console.ReadLine() ?? throw new InvalidOperationException("The fixture requires a private token on stdin.");
        using var faults = new DesktopLifetimeFaults();
        var defaults = JsonBootstrapFile.ResolveDefaults(profile, Path.Combine(profile, "Music"));
        using var certificate = args.Length == 3 ? X509CertificateLoader.LoadCertificateFromFile(args[2]) : null;
        Func<DesktopHostProfile, IImportSourcePicker, DesktopHostBinding>? bindHost = null;
        if (certificate is not null)
        {
            var bearer = Console.ReadLine() ?? throw new InvalidOperationException("The connected fixture requires a host credential on stdin.");
            bindHost = (connection, picker) =>
            {
                if (!connection.Endpoint.IsLoopback)
                    throw new InvalidOperationException("The connected fixture can only bind a loopback host.");
                return new(connection.Endpoint, new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate)),
                    new FixtureCredential(connection.LibraryId, connection.InstanceId, bearer), picker);
            };
        }
        IMetadataNetworkProvider[]? metadataProviders = Environment.GetEnvironmentVariable("BEETSMAN_TEST_METADATA_SETTINGS") == "1"
            ? [new SettingsMetadataProvider()] : null;
        var app = AppBuilder.Configure(() => new DesktopApp(faults, defaults, bindHost, metadataProviders)).UsePlatformDetect();
        app.AfterSetup(builder =>
        {
            if (builder.Instance is not { ApplicationLifetime: IClassicDesktopStyleApplicationLifetime desktop } instance)
                throw new InvalidOperationException("The fixture requires a native desktop window.");
            // Pin the fixture's Follow system theme on both native backends.
            instance.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Dispatcher.UIThread.Post(() => { _ = ServeAsync(desktop, controlDirectory, token); }, DispatcherPriority.Background);
        });
        return app.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Starts the action-only fixture server and reports asynchronous failures to the parent process.</summary>
    /// <remarks>2026-11-28: Observe work and explicitly dispatch visual access for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-12-03: Signal endpoint readiness after closing the port file for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static async Task ServeAsync(IClassicDesktopStyleApplicationLifetime desktop, string directory, string token)
    {
        try
        {
            var window = desktop.MainWindow ?? throw new InvalidOperationException("No main window was created.");
            if (window.TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero)
                throw new InvalidOperationException("No native window handle was created.");
            AutomationProperties.SetAutomationId(window, "NativeFixture.Window");
            void ReportTheme() => AutomationProperties.SetName(window, window.ActualThemeVariant.ToString());
            ReportTheme();
            window.ActualThemeVariantChanged += (_, _) => ReportTheme();
            var services = new ServiceCollection();
            services.AddAvaloniaRemoteControl(options =>
            {
                options.IsEnabled = true;
                options.Host = IPAddress.Loopback;
                options.Port = 0;
                options.AuthenticationToken = token;
                options.AuthenticatedClientIdentity = "beets-man-native-fixture";
                options.AllowRemoteActions = true;
                options.AllowRemoteInput = false;
                options.AllowedMutableProperties.UnionWith(["SelectedIndex", nameof(Window.Width), nameof(Window.Height)]);
            });
            services.AddSingleton<IRemoteControlRootProvider>(new WindowRoot(window));
            var provider = services.BuildServiceProvider();
            await using (provider.ConfigureAwait(false))
            {
                var host = provider.GetRequiredService<AvaloniaRemoteControlServerHost>();
                await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
                var address = host.BoundAddress;
                if (address is null || !address.IsLoopback)
                    throw new InvalidOperationException("The fixture listener is unavailable on loopback.");
                File.WriteAllText(Path.Combine(directory, "port"), address.Port.ToString(CultureInfo.InvariantCulture));
                File.WriteAllText(Path.Combine(directory, "port-ready"), string.Empty);
                await CaptureUntilCloseAsync(window, directory, address, token).ConfigureAwait(false);
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            await Dispatcher.UIThread.InvokeAsync(() => window.Close());
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            await Dispatcher.UIThread.InvokeAsync(() => desktop.Shutdown(1));
        }
    }

    /// <summary>Renders acknowledged capture requests on the UI thread until the parent asks to close.</summary>
    /// <remarks>2026-11-28: Use explicit UI dispatch for native frame observations in TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-11-28: Accept one isolated interaction run for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-28: Use an empty start marker after the scenario input is closed on Windows.</remarks>
    /// <remarks>2027-01-01: Apply each complete Windows viewport request through one native resize for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static async Task CaptureUntilCloseAsync(Window window, string directory, Uri address, string token)
    {
        var sequence = 1;
        var resizeSequence = 1;
        var close = Path.Combine(directory, "close");
        var importOverrideRequest = Path.Combine(directory, "verify-native-import-override");
        var importOverrideRun = false;
        var metadataSourcesRequest = Path.Combine(directory, "verify-metadata-sources");
        var metadataSourcesRun = false;
        while (!File.Exists(close))
        {
            if (File.Exists(Path.Combine(directory, $"resize-ready-{resizeSequence}")))
            {
                var request = Path.Combine(directory, $"resize-{resizeSequence}");
                await ResizeClientAsync(window, request).ConfigureAwait(false);
                resizeSequence++;
            }

            if (!importOverrideRun && File.Exists(importOverrideRequest))
            {
                importOverrideRun = true;
                await VerifyNativeImportOverrideAsync(window, directory, address, token).ConfigureAwait(false);
            }
            if (!metadataSourcesRun && File.Exists(metadataSourcesRequest))
            {
                metadataSourcesRun = true;
                await VerifyMetadataSourcesAsync(window, directory, address, token).ConfigureAwait(false);
            }
            if (File.Exists(Path.Combine(directory, $"capture-{sequence}")))
            {
                var frame = Path.Combine(directory, $"frame-{sequence}.png");
                await Dispatcher.UIThread.InvokeAsync(() => Capture(window, frame));
                File.WriteAllText(Path.Combine(directory, $"captured-{sequence}"), "");
                sequence++;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>Applies a complete client size through the window platform on the UI thread.</summary>
    /// <remarks>2027-01-01: Windows may acknowledge independent layout property writes without resizing the native window for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static async Task ResizeClientAsync(Window window, string request)
    {
        var dimensions = await File.ReadAllLinesAsync(request).ConfigureAwait(false);
        if (dimensions is not [var widthText, var heightText] ||
            !int.TryParse(widthText, NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(heightText, NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            width <= 0 || height <= 0)
            throw new InvalidDataException("The native fixture requires two positive client dimensions.");

        var result = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { Handle: var hwnd } || hwnd == IntPtr.Zero)
                throw new InvalidOperationException("The resize request requires a Windows fixture window.");

            var before = window.ClientSize;
            window.Width = width;
            window.Height = height;
            window.UpdateLayout();

            var dpi = GetDpiForWindow(hwnd);
            if (dpi == 0 || !GetWindowRect(hwnd, out var frame) || !GetClientRect(hwnd, out var client))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot read the native fixture dimensions.");

            // SetWindowPos takes frame pixels. Keep the current non-client border and title bar extents.
            var clientWidth = (int)Math.Round(width * dpi / 96d);
            var clientHeight = (int)Math.Round(height * dpi / 96d);
            if (client.Width != clientWidth || client.Height != clientHeight)
            {
                var frameWidth = clientWidth + frame.Width - client.Width;
                var frameHeight = clientHeight + frame.Height - client.Height;
                const uint noMove = 0x0002, noZOrder = 0x0004, noActivate = 0x0010;
                if (!SetWindowPos(hwnd, IntPtr.Zero, 0, 0, frameWidth, frameHeight, noMove | noZOrder | noActivate))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot resize the native fixture window.");
            }

            if (!GetClientRect(hwnd, out var resizedClient))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot confirm the native fixture client dimensions.");
            return FormattableString.Invariant(
                $"DPI {dpi}, prior client {before.Width}x{before.Height}, native client pixels {resizedClient.Width}x{resizedClient.Height}, Avalonia client {window.ClientSize.Width}x{window.ClientSize.Height}");
        });
        await File.WriteAllTextAsync($"{request}-result", result).ConfigureAwait(false);
        await File.WriteAllTextAsync($"{request}-result-ready", "").ConfigureAwait(false);
    }

    /// <summary>Reads the pixel extents of the native frame or client area.</summary>
    /// <remarks>2027-01-01: Retain frame offsets during a TEST-SETTINGS-002#ac-fluent-settings-desktop client resize.</remarks>
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Win32Rect
    {
        private readonly int left, top, right, bottom;
        internal int Width => right - left;
        internal int Height => bottom - top;
    }

    /// <summary>Reads the effective DPI of the fixture's Windows monitor.</summary>
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetDpiForWindow(IntPtr window);

    /// <summary>Reads the outer window rectangle in pixels.</summary>
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Win32Rect rectangle);

    /// <summary>Reads the window client rectangle in pixels.</summary>
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Win32Rect rectangle);

    /// <summary>Applies one outer-window resize without moving or activating the window.</summary>
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);


    /// <summary>Renders the fixture window after a RemoteControl state assertion.</summary>
    /// <remarks>2026-11-27: Save the native window frame for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var scale = window.RenderScaling;
        var pixels = PixelSize.FromSize(window.ClientSize, scale);
        using var image = new RenderTargetBitmap(pixels, new Vector(96 * scale, 96 * scale));
        image.Render(window);
        image.Save(path, PngBitmapEncoderOptions.Default);
    }

    private sealed class WindowRoot(Window window) : IRemoteControlRootProvider
    {
        public Control GetRootControl() => window;
    }

    /// <summary>Supplies the disposable host credential only for this fixture's registration.</summary>
    private sealed class FixtureCredential(Guid library, Guid instance, string bearer) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(libraryId == library && instanceId == instance ? bearer : null);
        }
    }
}
