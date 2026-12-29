using System.Globalization;
using System.Net;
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
    private static async Task CaptureUntilCloseAsync(Window window, string directory, Uri address, string token)
    {
        var sequence = 1;
        var close = Path.Combine(directory, "close");
        var settingsRequest = Path.Combine(directory, "verify-settings");
        var settingsRun = false;
        var importOverrideRequest = Path.Combine(directory, "verify-native-import-override");
        var importOverrideRun = false;
        var metadataSourcesRequest = Path.Combine(directory, "verify-metadata-sources");
        var metadataSourcesRun = false;
        while (!File.Exists(close))
        {
            if (!settingsRun && File.Exists(settingsRequest))
            {
                settingsRun = true;
                await VerifySettingsAsync(window, directory, address, token).ConfigureAwait(false);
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

    /// <summary>Uses the fixture's authenticated RemoteControl server to drive the shared Settings interactions in the real window.</summary>
    /// <remarks>2026-11-28: Capture independently checked native states for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static async Task VerifySettingsAsync(Window window, string directory, Uri address, string token)
    {
        var observations = new List<string>();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(7));
        var cancellationToken = limit.Token;
        try
        {
            var settingsMode = Path.Combine(directory, "settings-mode.txt");
            var connectedOperator = bool.Parse(await File.ReadAllTextAsync(settingsMode, cancellationToken).ConfigureAwait(false));
            using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { MaxReceiveMessageSize = 16 * 1024 * 1024 });
            var client = new RemoteControl.RemoteControlClient(channel);
            var headers = new Metadata { { "authorization", $"Bearer {token}" } };
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var startup = ((DesktopWindow)window).Startup;
                var ready = startup.ActiveWorkspace ?? throw new InvalidOperationException("The desktop has no activated workspace.");
                var models = ready.Presentation ?? throw new InvalidOperationException("The workspace has no active presentation.");
                if (connectedOperator != models.HasMediaHost)
                    throw new InvalidOperationException("The fixture's requested host mode differs from its active workspace.");
                var archives = FluentSettingsInteractionDriver.FixtureVersions.Select(version =>
                    Path.Combine(directory, $"settings-plugin-{version}", "selected.zip")).ToArray();
                await FluentSettingsInteractionDriver.SeedTablesAsync(startup, ready, archives, cancellationToken);
                await FluentSettingsInteractionDriver.VerifyRoutes(window, models, connectedOperator, client, headers,
                    cancellationToken, observations.Add, name => Capture(window, Path.Combine(directory, "interaction-" + name + ".png")));
            });
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "settings-error.txt"), error.ToString(), CancellationToken.None).ConfigureAwait(false);
        }
        await File.WriteAllLinesAsync(Path.Combine(directory, "settings-observations.txt"), observations, CancellationToken.None).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory, "settings-verified"), "", CancellationToken.None).ConfigureAwait(false);
    }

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
