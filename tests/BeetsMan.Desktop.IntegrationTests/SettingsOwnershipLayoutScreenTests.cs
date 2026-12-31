using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Desktop.Tests;
using BeetsMan.Native;
using Grpc.Core;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies both Settings owners and breakpoint layouts in the shared headless application.</summary>
/// <remarks>2026-12-29: Keep the full viewport and theme matrix for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SettingsOwnershipLayoutScreenTests
{
    /// <summary>Supplies the same owner, theme and viewport combinations as the mounted Settings fixture.</summary>
    public static TheoryData<bool, bool, int, int> Matrix
    {
        get
        {
            var result = new TheoryData<bool, bool, int, int>();
            foreach (var connected in new[] { false, true })
            foreach (var dark in new[] { false, true })
            foreach (var (width, height) in new[] { (700, 480), (1007, 680), (1008, 680), (1280, 800) })
                result.Add(connected, dark, width, height);
            return result;
        }
    }

    /// <summary>Checks that a metadata source draft and saved preference remain owned by the desktop.</summary>
    [Theory]
    [MemberData(nameof(Matrix))]
    public Task MetadataSourcesRetainLocalOwnerAndDraft(bool connected, bool dark, int width, int height) =>
        NativeWhitespaceScreenTests.VerifyMetadataSourcesAsync(new(connected, dark, width, height),
            TestContext.Current.CancellationToken);

    /// <summary>Checks that import defaults keep the selected owner and review controls after resizing and reopening.</summary>
    [Theory]
    [MemberData(nameof(Matrix))]
    public Task ImportOverrideRetainsOwnerAndFocus(bool connected, bool dark, int width, int height) =>
        NativeWhitespaceScreenTests.VerifyLibraryOverrideAsync(connected, dark, width, height,
            TestContext.Current.CancellationToken, headless: true);
}

public sealed partial class NativeWhitespaceScreenTests
{
    /// <summary>Mounts the normal Settings window in the existing headless application and restores its theme afterward.</summary>
    /// <remarks>2026-12-29: Use the same Settings actions and temporary stores without a native fixture process for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static Task<T> RunSettingsHeadlessAsync<T>(BootstrapSettings storage, NativeImportHost? host, Guid library, Guid instance,
        Func<Window, RemoteControl.RemoteControlClient, Metadata, Task<T>> observe, CancellationToken token,
        IReadOnlyList<IMetadataNetworkProvider>? providers = null) where T : class
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        return session.Dispatch(async () =>
        {
            var app = Assert.IsAssignableFrom<Avalonia.Application>(Avalonia.Application.Current);
            var originalTheme = app.RequestedThemeVariant;
            app.RequestedThemeVariant = ThemeVariant.Light;
            var binding = host?.Bind(library, instance);
            using var client = binding?.Client;
            var nativeWorker = new NativeLibraryProcessClient(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);
            await using var startup = new DesktopStartup(storage, [], library, instance,
                host: binding, presentationScheduler: new AvaloniaUiScheduler(), metadataProviders: providers, nativeWorker: nativeWorker);
            var window = new DesktopWindow(startup, models => DesktopApp.CreateWorkspace(models,
                startup.ActiveWorkspace?.PluginPackages, startup.ActiveWorkspace?.Bootstrap.Effective, binding?.Endpoint.Host));
            T? result = null;
            try
            {
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, _) =>
                {
                    await window.StartupReady.WaitAsync(token);
                    if (startup.ActiveWorkspace is null)
                        await Click("SCR01.C01");
                    using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
                    ready.CancelAfter(TimeSpan.FromSeconds(30));
                    while (startup.ActiveWorkspace?.Presentation is null)
                        await Task.Delay(25, ready.Token);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    await Click("Workspace.Settings");
                    await Click("Settings.Appearance");
                    result = await observe(window, remote, headers);

                    async Task Click(string id)
                    {
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                        limit.CancelAfter(TimeSpan.FromSeconds(20));
                        TreeNode? node;
                        do
                        {
                            window.UpdateLayout();
                            var tree = await FluentSettingsInteractionDriver.ReadSnapshotAsync(remote, headers, limit.Token);
                            node = tree.Nodes.SingleOrDefault(item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                            if (node is null)
                                await Task.Delay(25, limit.Token);
                        } while (node is null);
                        var response = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers,
                            DateTime.UtcNow.AddSeconds(10), limit.Token);
                        Assert.True(response.Succeeded, response.Message);
                    }
                }, token, ["SelectedIndex"], maxSnapshotBytes: 16 * 1024 * 1024);
                return Assert.IsType<T>(result);
            }
            finally
            {
                app.RequestedThemeVariant = originalTheme;
                DesktopSpacing.Apply(null);
            }
        }, token);
    }

    /// <summary>Supplies only the credential for the disposable registered host and desktop.</summary>
    private sealed class SettingsHostCredential(Guid library, Guid instance, string bearer) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(libraryId == library && instanceId == instance ? bearer : null);
        }
    }
}
