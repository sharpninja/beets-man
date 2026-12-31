using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Grpc.Net.Client;
using Xunit;

namespace BeetsMan.Desktop.NativeFixture;

public sealed record MetadataSettingsScenario(bool Connected, bool Dark, int Width, int Height, MetadataSettingsResult? Expected = null);

public sealed record MetadataSettingsResult(string Provider, long Revision, string Theme, bool Connected, int Width, int Height, double Padding);

public static partial class Program
{
    private const string FixtureProvider = "fixture-album-track";
    private const string SourceKey = MetadataProviderPreferences.Source;

    private static async Task VerifyMetadataSourcesAsync(Window window, string directory, Uri address, string token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var cancel = deadline.Token;
        try
        {
            var document = await File.ReadAllTextAsync(Path.Combine(directory, "metadata-sources.json"), cancel).ConfigureAwait(false);
            var scenario = JsonSerializer.Deserialize<MetadataSettingsScenario>(document) ?? throw new InvalidDataException("Missing Settings case input.");
            using var channel = GrpcChannel.ForAddress(address);
            var client = new RemoteControl.RemoteControlClient(channel);
            var headers = new Metadata { { "authorization", $"Bearer {token}" } };
            var result = await Dispatcher.UIThread.InvokeAsync(() =>
                ObserveMetadataSettingsAsync(window, scenario, client, headers, cancel,
                    name => Capture(window, Path.Combine(directory, name))));
            await File.WriteAllTextAsync(Path.Combine(directory, "metadata-sources-result.json"), JsonSerializer.Serialize(result), cancel).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "metadata-sources-error.txt"), error.ToString()).ConfigureAwait(false);
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "metadata-sources-verified"), "").ConfigureAwait(false);
    }

    /// <summary>Creates the local-only provider used by the Settings ownership fixtures.</summary>
    /// <remarks>2026-12-29: Keep provider behavior identical for native and headless TEST-SETTINGS-002#ac-fluent-settings-desktop runs.</remarks>
    public static IMetadataNetworkProvider CreateSettingsMetadataProvider() => new SettingsMetadataProvider();

    /// <summary>Exercises the same configuration, draft, focus and geometry checks on either Avalonia backend.</summary>
    /// <remarks>2026-12-29: Share TEST-SETTINGS-002#ac-fluent-settings-desktop with the headless layout matrix.</remarks>
    public static Task<MetadataSettingsResult> ObserveMetadataSettingsAsync(Window window, MetadataSettingsScenario scenario,
        RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token, Action<string>? capture = null) =>
        new MetadataSettingsDriver(Assert.IsType<DesktopWindow>(window), client, headers, token, capture).ObserveAsync(scenario);

    private sealed class SettingsMetadataProvider : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor { get; } = new(FixtureProvider, "Configured provider", MetadataCapability.Album | MetadataCapability.Track);

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Changing metadata Settings must not perform a provider lookup.");
    }

#pragma warning disable MA0004 // Native controls and layout must be read on the Avalonia dispatcher after each awaited action.
    private sealed class MetadataSettingsDriver(DesktopWindow window, RemoteControl.RemoteControlClient client, Metadata headers,
        CancellationToken token, Action<string>? capture)
    {
        private const string Prefix = MetadataSourcesSettingsPanel.AutomationPrefix;

        internal async Task<MetadataSettingsResult> ObserveAsync(MetadataSettingsScenario scenario)
        {
            var startup = Assert.IsType<Bootstrap.DesktopStartupState>(window.Startup.ActiveWorkspace);
            var workspace = Assert.IsAssignableFrom<IRequestDispatcher>(startup.Workspace);
            var models = Assert.IsType<Bootstrap.DesktopPresentation>(startup.Presentation);
            var settings = models.Settings;
            Assert.Equal(scenario.Connected, models.HasMediaHost);
            var expectedTheme = scenario.Dark ? ThemeVariant.Dark : ThemeVariant.Light;

            await ResizeAsync(1280, 800);
            if (scenario.Expected is null && window.ActualThemeVariant != expectedTheme)
            {
                await SetPropertyAsync("Settings.Appearance.Theme", "SelectedIndex", scenario.Dark ? 1 : 0);
                await ClickAsync("SCR28.C01");
                await SettleAsync(() => window.ActualThemeVariant == expectedTheme);
            }
            Assert.Equal(expectedTheme, window.ActualThemeVariant);

            var request = models.Services.NewRequest();
            if (scenario.Expected is not null)
            {
                await OpenLibraryAsync(settings);
                await ResizeAsync(scenario.Width, scenario.Height);
                var existing = await ReadAsync(workspace, request);
                var reopened = await ObserveSavedAsync(scenario, existing, "reopened");
                Assert.Equal(scenario.Expected, reopened);
                return reopened;
            }

            await CheckDensityAndDraftAsync(scenario, settings);
            var before = await ReadAsync(workspace, request);
            Assert.Equal(new PreferenceValue.Text(MetadataProviderPreferences.MusicBrainz), before.Value);
            Assert.Equal(PreferenceSource.BuiltIn, before.Source);
            Assert.Null(before.SharedDefault);
            await ClickAsync(Prefix + ".Embedded");
            await SettleAsync(() => string.Equals(settings.ProposedMetadataProvider?.Id, MetadataProviderPreferences.EmbeddedTags, StringComparison.Ordinal));
            Assert.Equal("Off for metadata workflows", Find<TextBlock>(Prefix + ".Review.Capabilities").Text);
            await ClickAsync(Prefix + ".Cancel");
            Assert.Equal(before, await ReadAsync(workspace, request));
            await VerifyRetryAsync(workspace, request, settings, before);
            var current = await ReadAsync(workspace, request);
            Assert.Equal(before.Revision + 2, current.Revision);
            return await ObserveSavedAsync(scenario, current, "saved");
        }

        private async Task CheckDensityAndDraftAsync(MetadataSettingsScenario scenario, SettingsViewModel settings)
        {
            var densities = new[]
            {
                (AppearancePreferences.Minimal, 0.75), (AppearancePreferences.Normal, 1.0), (AppearancePreferences.Spacious, 1.25)
            };
            for (var index = 0; index < densities.Length; index++)
            {
                var (density, scale) = densities[index];
                await ResizeAsync(1280, 800);
                await ClickAsync("Settings.Appearance");
                if (settings.EffectiveWhitespace?.Value != new PreferenceValue.Text(density))
                {
                    await SetPropertyAsync("Settings.Appearance.Whitespace", "SelectedIndex", index);
                    await ClickAsync("Settings.Appearance.ApplyWhitespace");
                    await SettleAsync(() => settings.EffectiveWhitespace?.Value == new PreferenceValue.Text(density));
                }
                await OpenLibraryAsync(settings);
                await ResizeAsync(scenario.Width, scenario.Height);
                await CheckCardAsync(scenario.Width, scale);
                Assert.Equal("MusicBrainz", Find<TextBlock>(Prefix + ".Default").Text);
                await ClickAsync(Prefix + ".Choose");
                await SettleAsync(() => IsFocused(Prefix + ".Apply"));
                Assert.Equal("Configured provider", Find<TextBlock>(Prefix + ".Review.Proposed").Text);
                Assert.Equal("Album and track", Find<TextBlock>(Prefix + ".Review.Capabilities").Text);
                Assert.Equal("Unavailable", Find<TextBlock>(Prefix + ".Review.Disc").Text);
                capture?.Invoke($"metadata-review-{density}.png");
                var otherWidth = scenario.Width < 1008 ? 1280 : 700;
                var otherHeight = scenario.Width < 1008 ? 800 : 480;
                await ResizeAsync(otherWidth, otherHeight);
                await CheckCardAsync(otherWidth, scale);
                Assert.Equal(FixtureProvider, settings.ProposedMetadataProvider?.Id);
                Assert.True(IsFocused(Prefix + ".Apply"));
                await CheckActionBoundsAsync(Prefix + ".Apply");
                await ClickAsync(Prefix + ".Cancel");
                await SettleAsync(() => settings.MetadataSourceDraft is null && IsFocused(Prefix + ".Heading"));
            }
            await ResizeAsync(scenario.Width, scenario.Height);
        }

        private async Task VerifyRetryAsync(IRequestDispatcher workspace, RequestContext request, SettingsViewModel settings,
            EffectivePreference original)
        {
            await ClickAsync(Prefix + ".Choose");
            await SettleAsync(() => IsFocused(Prefix + ".Apply"));
            var independentlySaved = Assert.IsType<Outcome<EffectivePreference>.Success>(await workspace.SendAsync(
                new SetLocalOverride(SourceKey, new PreferenceValue.Text(MetadataProviderPreferences.EmbeddedTags), original.Revision),
                new(request, Guid.NewGuid()), token)).Value;
            await ClickAsync(Prefix + ".Apply");
            try
            {
                await SettleAsync(() => settings.MetadataSourceFailure?.Kind == PresentationFailureKind.Conflict && IsFocused(Prefix + ".Apply"));
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                var focused = (window.FocusManager?.GetFocusedElement() as Control) is { } element
                    ? AutomationProperties.GetAutomationId(element) : null;
                throw new InvalidOperationException($"Retry did not settle. Failure={settings.MetadataSourceFailure?.Code}, " +
                    $"Current={settings.EffectiveMetadataSource?.Revision}, Draft={settings.MetadataSourceDraft?.Revision}, Focus={focused}.", error);
            }
            Assert.Equal(independentlySaved, settings.EffectiveMetadataSource);
            Assert.Equal(FixtureProvider, settings.ProposedMetadataProvider?.Id);
            Assert.Equal(independentlySaved.Revision, settings.MetadataSourceDraft?.Revision);
            await CheckActionBoundsAsync(Prefix + ".Apply");
            Assert.Contains("changed", Find<TextBlock>(Prefix + ".Feedback").Text ?? string.Empty, StringComparison.Ordinal);
            capture?.Invoke("metadata-retry.png");

            var card = Find<Border>(Prefix);
            var busy = false;
            var waiting = false;
            var blocked = false;
            settings.PropertyChanged += ObserveWait;
            try
            {
                await ClickAsync(Prefix + ".Apply");
                await SettleAsync(() => settings.MetadataSourceDraft is null && IsFocused(Prefix + ".Heading"));
            }
            finally { settings.PropertyChanged -= ObserveWait; }
            Assert.True(busy && waiting && blocked);
            Assert.Null(card.Cursor);
            Assert.Equal(FixtureProvider, settings.SavedMetadataProvider?.Id);

            void ObserveWait(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (!string.Equals(args.PropertyName, nameof(settings.IsInteractionBlocked), StringComparison.Ordinal) || !settings.IsInteractionBlocked)
                    return;
                busy = true;
                waiting = string.Equals(card.Cursor?.ToString(), nameof(StandardCursorType.Wait), StringComparison.Ordinal);
                blocked = !Find<Button>(Prefix + ".Apply").IsEffectivelyEnabled && !Find<Button>(Prefix + ".Cancel").IsEffectivelyEnabled;
            }
        }

        private async Task<MetadataSettingsResult> ObserveSavedAsync(MetadataSettingsScenario scenario, EffectivePreference current,
            string phase)
        {
            Assert.Equal(new PreferenceValue.Text(FixtureProvider), current.Value);
            Assert.Equal(PreferenceSource.LocalOverride, current.Source);
            Assert.Null(current.SharedDefault);
            Assert.Equal("Configured provider", Find<TextBlock>(Prefix + ".Saved.Source").Text);
            Assert.Equal("Album and track", Find<TextBlock>(Prefix + ".Saved.Capabilities").Text);
            Assert.Equal("Unavailable", Find<TextBlock>(Prefix + ".Saved.Disc").Text);
            await CheckActionBoundsAsync(Prefix + ".Disc");
            await CheckActionBoundsAsync(Prefix + ".Import");
            await CheckActionBoundsAsync(Prefix + ".Track");
            await CheckCardAsync(scenario.Width, 1.25);
            capture?.Invoke($"metadata-{phase}.png");
            return new(FixtureProvider, current.Revision, window.ActualThemeVariant.ToString(), scenario.Connected, scenario.Width,
                scenario.Height, Find<Border>(Prefix).Padding.Left);
        }

        private async Task OpenLibraryAsync(SettingsViewModel settings)
        {
            await ClickAsync("Settings.Library");
            await SettleAsync(() => settings.SavedMetadataProvider is not null && Find<Border>(Prefix).IsEffectivelyVisible);
            Assert.Contains(settings.MetadataProviderOptions, provider => string.Equals(provider.Id, FixtureProvider, StringComparison.Ordinal));
        }

        private async Task CheckCardAsync(int width, double density)
        {
            var card = Find<Border>(Prefix);
            await SettleAsync(() => Math.Abs(card.Padding.Left - 16 * density) < 0.001);
            var content = Assert.IsType<StackPanel>(card.Child);
            Assert.Equal(8 * density, content.Spacing, 2);
            Assert.Equal(width < 1008, Find<ToggleButton>("Settings.Categories").IsEffectivelyVisible);
        }

        private async Task<EffectivePreference> ReadAsync(IRequestDispatcher workspace, RequestContext request) =>
            Assert.IsType<Outcome<EffectivePreference>.Success>(await workspace.QueryAsync(new GetPreference(SourceKey), request, token)).Value;

        private T Find<T>(string id) where T : Control =>
            Assert.Single(window.GetVisualDescendants().OfType<T>().Where(control => string.Equals(AutomationProperties.GetAutomationId(control), id, StringComparison.Ordinal)));

        private bool IsFocused(string id) => window.FocusManager?.GetFocusedElement() is Control control &&
            string.Equals(AutomationProperties.GetAutomationId(control), id, StringComparison.Ordinal);

        private async Task ClickAsync(string id)
        {
            var node = await TargetAsync(id);
            var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(reply.Succeeded, reply.Message);
        }

        private async Task SetPropertyAsync(string id, string property, int value)
        {
            var node = await TargetAsync(id);
            var reply = await client.SetPropertyAsync(new SetPropertyRequest
            {
                NodeId = node.Id, PropertyName = property, Value = value.ToString(CultureInfo.InvariantCulture)
            }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(reply.Succeeded, reply.Message);
        }

        private async Task<TreeNode> NodeAsync(string id)
        {
            var tree = await FluentSettingsInteractionDriver.ReadSnapshotAsync(client, headers, token);
            return Assert.Single(tree.Nodes, node => string.Equals(node.AutomationId, id, StringComparison.Ordinal));
        }

        private async Task<TreeNode> TargetAsync(string id)
        {
            var control = Find<Control>(id);
            control.BringIntoView();
            await SettleAsync(() => control.IsEffectivelyVisible && control.IsEffectivelyEnabled);
            return await NodeAsync(id);
        }

        private async Task CheckActionBoundsAsync(string id)
        {
            var control = Find<Control>(id);
            control.BringIntoView();
            await SettleAsync();
            var visible = FluentSettingsInteractionDriver.SizeInsideClips(control, window);
            Assert.True(control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0 &&
                visible.Width >= control.Bounds.Width - 0.5 && visible.Height >= control.Bounds.Height - 0.5,
                $"{id} is clipped at {window.ClientSize}.");
        }

        /// <summary>Sets the native viewport and waits for the actual client dimensions.</summary>
        /// <param name="width">The requested client width in logical pixels.</param>
        /// <param name="height">The requested client height in logical pixels.</param>
        /// <returns>A task that waits until the mounted client matches both requested dimensions.</returns>
        /// <remarks>2026-12-26: TEST-SETTINGS-002#ac-fluent-settings-desktop prepares viewport size on the fixture dispatcher so an RPC timeout cannot interrupt draft and focus verification.</remarks>
        private async Task ResizeAsync(int width, int height)
        {
            window.Width = width;
            window.Height = height;
            await SettleAsync(() => Math.Abs(window.ClientSize.Width - width) < 0.5 && Math.Abs(window.ClientSize.Height - height) < 0.5);
        }

        private async Task SettleAsync(Func<bool>? predicate = null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            while (true)
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (predicate is null || predicate())
                    return;
                await Task.Delay(25, deadline.Token);
            }
        }
    }
#pragma warning restore MA0004
}
