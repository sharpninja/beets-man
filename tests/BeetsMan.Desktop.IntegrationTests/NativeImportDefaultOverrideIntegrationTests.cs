using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using FluentDriver = BeetsMan.Desktop.Tests.FluentSettingsInteractionDriver;
using Verified = BeetsMan.Desktop.Tests.NativeImportDefaultOverrideEvidence;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved Settings override through mounted controls, Toolkit, CQRS and the durable local preference owner.</summary>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NativeImportDefaultOverrideIntegrationTests
{
    [Theory]
    [InlineData(false, 700, 480)]
    [InlineData(false, 1007, 680)]
    [InlineData(false, 1008, 680)]
    [InlineData(false, 1280, 800)]
    [InlineData(true, 700, 480)]
    [InlineData(true, 1007, 680)]
    [InlineData(true, 1008, 680)]
    [InlineData(true, 1280, 800)]
    public async Task CompactNativeImportReviewRetainsChoiceAndPersistsOnlyExplicitLocalApproval(bool dark, int width, int height)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-native-override-ui-");
            try
            {
                var primary = Fixture.Create(folder, "primary");
                var isolated = Fixture.Create(folder, "isolated", primary.AppDatabase);

                var target = new Verified.ImportViewport(dark, width, height);
                ImportActions decisions;
                using (var store = LiteDbDesktopPlaylistStore.Open(primary.AppDatabase, true))
                {
                    await primary.SeedAsync(store, token);
                    await isolated.SeedAsync(store, token);
                    using var view = new ImportSettingsWindow(primary, store, target with { Width = 1280, Height = 800 });
                    decisions = await ExerciseImportDecisionsAsync(view, target, token);
                }

                Verified.DefaultAtViewport? reopenedView = null;
                using (var reopenedStore = LiteDbDesktopPlaylistStore.Open(primary.AppDatabase, false))
                using (var view = new ImportSettingsWindow(primary, reopenedStore, target))
                    await RemoteControlIntegrationTests.WithRemoteWindowAsync(view.Window, async (_, _, _) =>
                    {
                        await view.WaitForSettingsAsync(token);
                        reopenedView = await view.ReadDefaultAsync(token);
                    }, token);
                var reopened = Assert.IsType<Verified.DefaultAtViewport>(reopenedView);
                var second = await ReadProfileAsync(isolated, token);
                var original = decisions.Original.Current;
                var canceled = decisions.Canceled.Current;
                var accepted = decisions.Applied.Current;
                Verified.AssertOverrideLifecycle(new(original, decisions.Reviews[0].Draft!, decisions.Reviews[1].Draft, canceled,
                    checked((int)(canceled.Scope.OverrideRevision - original.Scope.OverrideRevision)), accepted, reopened.Current, second,
                    checked((int)(reopened.Current.Scope.OverrideRevision - original.Scope.OverrideRevision)), primary.SourceWasChanged(), 0),
                    original.Scope, second.Scope);
                Verified.AssertAdaptiveOverride(new(decisions.Reviews, decisions.Canceled, decisions.CanceledWide, decisions.Applied,
                    decisions.AppliedWide, reopened), target, original, accepted);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    private static async Task<ImportActions> ExerciseImportDecisionsAsync(ImportSettingsWindow view, Verified.ImportViewport target, CancellationToken token)
    {
        ImportActions? observed = null;
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(view.Window, async (client, headers, _) =>
        {
            await view.WaitForSettingsAsync(token);
            var wide = target with { Width = 1280, Height = 800 };
            var original = await view.ReadDefaultAsync(token);
            var (cancelWide, cancelTarget) = await ReviewAndResizeAsync();
            await ClickAsync("Cancel");
            await SettleAsync(view.Window, () => view.Model.NativeImportReview is null, token);
            var canceled = await view.ReadDefaultAsync(token);
            await view.ResizeAsync(wide, token);
            var canceledWide = await view.ReadDefaultAsync(token);
            var (applyWide, applyTarget) = await ReviewAndResizeAsync();
            await ClickAsync("Apply");
            await SettleAsync(view.Window, () => view.Model.NativeLibrarySettings?.ProfileImportDefaults?.Override == NativeImportFileOperation.InPlace, token);
            var applied = await view.ReadDefaultAsync(token);
            await view.ResizeAsync(wide, token);
            var appliedWide = await view.ReadDefaultAsync(token);
            observed = new(original, [cancelWide, cancelTarget, applyWide, applyTarget], canceled, canceledWide, applied, appliedWide);

            async Task<(Verified.ReviewAtViewport Wide, Verified.ReviewAtViewport Target)> ReviewAndResizeAsync()
            {
                await ClickAsync("Review");
                await SettleAsync(view.Window, () => view.Model.NativeImportReview is not null, token);
                var before = await view.ReadReviewAsync(token);
                await view.ResizeAsync(target, token);
                return (before, await view.ReadReviewAsync(token));
            }

            async Task ClickAsync(string id)
            {
                var control = view.Find<Button>(id);
                await view.RevealAsync(control);
                var visible = await FluentDriver.ReadSnapshotAsync(client, headers, token);
                var automationId = AutomationProperties.GetAutomationId(control);
                var button = Assert.Single(visible.Nodes, node => node.AutomationId == automationId && node.IsVisible && node.IsEnabled);
                var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers,
                    DateTime.UtcNow.AddSeconds(5), token);
                Assert.True(result.Succeeded, result.Message);
            }
        }, token);
        return Assert.IsType<ImportActions>(observed);
    }

    private sealed record ImportActions(Verified.DefaultAtViewport Original, Verified.ReviewAtViewport[] Reviews,
        Verified.DefaultAtViewport Canceled, Verified.DefaultAtViewport CanceledWide, Verified.DefaultAtViewport Applied,
        Verified.DefaultAtViewport AppliedWide);

    private sealed class ImportSettingsWindow : IDisposable
    {
        private readonly Fixture fixture;
        private readonly NativeLibraryHandlers owner;
        private readonly RequestDispatcher routes;
        private readonly ShellViewModel shell;

        internal ImportSettingsWindow(Fixture fixture, LiteDbDesktopPlaylistStore store, Verified.ImportViewport viewport)
        {
            this.fixture = fixture;
            owner = fixture.Bind(store);
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.LibrarySettings), PresentationMode.Normal,
                PresentationMode.Normal, Guid.NewGuid(), []);
            routes = owner.Register(new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())).Build();
            var services = new PresentationServices(routes, new AvaloniaUiScheduler(), Verified.OwnerActor);
            Model = new SettingsViewModel(services, Guid.NewGuid(), activeNativeSettingsCatalog: () => fixture.CatalogId);
            shell = new ShellViewModel(services, initial.WindowId, initial);
            var storage = new BootstrapSettings(Path.ChangeExtension(fixture.AppDatabase, "json"), fixture.AppDatabase,
                fixture.Locations.MusicRoot, ImmutableDictionary<string, string>.Empty);
            Window = new Window
            {
                Width = viewport.Width, Height = viewport.Height, RequestedThemeVariant = viewport.Dark ? ThemeVariant.Dark : ThemeVariant.Light,
                Content = new SettingsView(Model, shell, storage: storage)
            };
        }

        internal Window Window { get; }
        internal SettingsViewModel Model { get; }
        internal Task WaitForSettingsAsync(CancellationToken token) =>
            SettleAsync(Window, () => Model.NativeLibrarySettings is { ProfileImportDefaults: not null }, token);

        internal async Task ResizeAsync(Verified.ImportViewport target, CancellationToken token)
        {
            Window.Width = target.Width;
            Window.Height = target.Height;
            await SettleAsync(Window, () => ObserveViewport() == target, token);
        }

        internal async Task<Verified.ReviewAtViewport> ReadReviewAsync(CancellationToken token)
        {
            var review = Assert.IsType<NativeImportDefaultReview>(Model.NativeImportReview);
            var before = Snapshot(review);
            var dialog = Find<Border>("Review.Dialog");
            Assert.True(dialog.IsEffectivelyVisible);
            Assert.Equal("Inherited file operation · Copy into library", Find<TextBlock>("Review.Inherited").Text);
            Assert.Equal("Proposed file operation · In place", Find<TextBlock>("Review.Proposed").Text);
            Assert.Equal($"Active catalog · {before.Before.CatalogPath}", Find<TextBlock>("Review.Catalog").Text);
            var cancel = await ReviewActionReachableAsync("Cancel");
            var apply = await ReviewActionReachableAsync("Apply");
            var artwork = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), text =>
                string.Equals(text.Text, "Artwork settings unchanged.", StringComparison.Ordinal));
            await RevealAsync(artwork);
            return new(ObserveViewport(), before, await ReadPersistedAsync(token), cancel, apply, FitsVisibleViewport(artwork));
        }

        internal async Task<Verified.DefaultAtViewport> ReadDefaultAsync(CancellationToken token)
        {
            var current = Snapshot(Assert.IsType<NativeLibraryEffectiveSettings>(Model.NativeLibrarySettings));
            var mode = Find<TextBlock>("ImportMode");
            var catalog = Find<TextBlock>("Catalog");
            await RevealAsync(mode);
            Assert.True(FitsVisibleViewport(mode));
            await RevealAsync(catalog);
            Assert.True(FitsVisibleViewport(catalog));
            Verified.ImportFileMode? displayed = mode.Text switch
            {
                "Import default · Copy into library" => Verified.ImportFileMode.Copy,
                "Import default · In place" => Verified.ImportFileMode.InPlace,
                _ => null
            };
            const string catalogLabel = "Active catalog · ";
            var path = catalog.Text is { } label && label.StartsWith(catalogLabel, StringComparison.Ordinal) ? label[catalogLabel.Length..] : null;
            Assert.Equal(await ReadPersistedAsync(token), current);
            return new(ObserveViewport(), current, displayed, path);
        }

        internal T Find<T>(string id) where T : Control => Assert.Single(Window.GetVisualDescendants().OfType<T>(),
            control => string.Equals(AutomationProperties.GetAutomationId(control), "Settings.Library.Native." + id, StringComparison.Ordinal));

        internal async Task RevealAsync(Control control)
        {
            control.BringIntoView();
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            Window.UpdateLayout();
        }

        private async Task<bool> ReviewActionReachableAsync(string id)
        {
            var button = Find<Button>(id);
            await RevealAsync(button);
            return button.IsEffectivelyEnabled && FitsVisibleViewport(button);
        }

        private bool FitsVisibleViewport(Control target)
        {
            var visible = FluentDriver.SizeInsideClips(target, Window);
            return target.IsEffectivelyVisible && target.Bounds.Width > 0 && target.Bounds.Height > 0 &&
                visible.Width >= target.Bounds.Width - 0.5 && visible.Height >= target.Bounds.Height - 0.5;
        }

        private Verified.ImportViewport ObserveViewport() => new(Window.ActualThemeVariant == ThemeVariant.Dark,
            (int)Math.Round(Window.ClientSize.Width), (int)Math.Round(Window.ClientSize.Height));

        private async Task<Verified.SettingsSnapshot> ReadPersistedAsync(CancellationToken token) =>
            Snapshot(Accepted(await routes.QueryAsync(new GetNativeLibraryEffectiveSettings(), fixture.Request, token)));

        public void Dispose()
        {
            shell.Dispose();
            Model.Dispose();
            owner.Dispose();
        }
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("catalog")]
    [InlineData("binding revision")]
    [InlineData("configuration revision")]
    [InlineData("override revision")]
    [InlineData("actor")]
    [InlineData("Direct selection")]
    public async Task ExactNativeOverrideRejectsAuthorityOrRevisionBeforeAnyLocalWrite(string mismatch)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-native-override-cas-");
        try
        {
            var fixture = Fixture.Create(folder, "primary");
            using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, true);
            await fixture.SeedAsync(store, token);
            using var owner = fixture.Bind(store);
            var routes = owner.Register(new RequestDispatcher.Builder()).Build();
            var prior = Accepted(await routes.QueryAsync(new GetNativeLibraryEffectiveSettings(), fixture.Request, token));
            var review = Assert.IsType<NativeProfileImportDefaults>(prior.ProfileImportDefaults).Stamp;
            var request = fixture.Request;
            switch (mismatch)
            {
                case "profile": review = review with { ProfileId = Guid.NewGuid() }; break;
                case "catalog": review = review with { LocalCatalogId = Guid.NewGuid() }; break;
                case "binding revision": review = review with { BindingRevision = review.BindingRevision + 1 }; break;
                case "configuration revision": fixture.Worker.Provider = "discogs"; break;
                case "override revision": review = review with { OverrideRevision = review.OverrideRevision + 1 }; break;
                case "actor": request = request with { OriginInstanceId = Guid.NewGuid() }; break;
                case "Direct selection": request = request with { DirectCatalog = new DirectPeerCatalogTarget(Guid.NewGuid(), Guid.NewGuid()) }; break;
                default: throw new ArgumentException("Unknown override mismatch.", nameof(mismatch));
            }

            var attempt = await routes.SendAsync(new SetNativeImportDefaultOverride(review, NativeImportFileOperation.InPlace),
                new(request, Guid.NewGuid()), token);
            Assert.True(attempt is Outcome<NativeLibraryEffectiveSettings>.Conflict or Outcome<NativeLibraryEffectiveSettings>.Invalid);
            var observed = Snapshot(Accepted(await routes.QueryAsync(new GetNativeLibraryEffectiveSettings(), fixture.Request, token)));
            Verified.AssertRejected(new(attempt is Outcome<NativeLibraryEffectiveSettings>.Success success ? Snapshot(success.Value) : null,
                checked((int)observed.Scope.OverrideRevision), observed));
            Assert.False(fixture.SourceWasChanged());
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task<Verified.SettingsSnapshot> ReadProfileAsync(Fixture profile, CancellationToken token)
    {
        using var store = LiteDbDesktopPlaylistStore.Open(profile.AppDatabase, false);
        using var owner = profile.Bind(store);
        var routes = owner.Register(new RequestDispatcher.Builder()).Build();
        return Snapshot(Accepted(await routes.QueryAsync(new GetNativeLibraryEffectiveSettings(), profile.Request, token)));
    }

    private static Verified.ReviewedDefault Snapshot(NativeImportDefaultReview review) =>
        new(Snapshot(review.Before), Mode(review.Proposed));

    private static Verified.SettingsSnapshot Snapshot(NativeLibraryEffectiveSettings result)
    {
        var selected = Assert.IsType<NativeLibraryBinding>(result.Binding);
        var defaults = Assert.IsType<NativeProfileImportDefaults>(result.ProfileImportDefaults);
        var stamp = defaults.Stamp;
        return new(new(stamp.ProfileId, stamp.LibraryId, stamp.LocalCatalogId, stamp.BindingRevision, stamp.EffectiveConfigurationDigest,
            stamp.OverrideRevision), Mode(defaults.Inherited), defaults.Override is { } local ? Mode(local) : null,
            KeepArtwork: true, selected.ConfigPath, selected.CatalogPath, selected.MusicRoot);
    }

    private static Verified.ImportFileMode Mode(NativeImportFileOperation mode) =>
        mode == NativeImportFileOperation.Copy ? Verified.ImportFileMode.Copy : Verified.ImportFileMode.InPlace;

    private static async Task SettleAsync(Window window, Func<bool> ready, CancellationToken token)
    {
        for (var attempts = 0; attempts < 140 && !ready(); attempts++)
        {
            await Task.Delay(15, token);
            window.UpdateLayout();
        }
        Assert.True(ready(), "The native settings control did not reach its expected state.");
    }

    private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class Fixture(string appDatabase, NativeLibraryLocations locations, byte[] original)
    {
        private static readonly string Digest = new('A', 64);
        private Guid ProfileId { get; } = Guid.NewGuid();
        private Guid LibraryId { get; } = Guid.NewGuid();
        internal Guid CatalogId { get; } = Guid.NewGuid();
        internal string AppDatabase => appDatabase;
        internal NativeLibraryLocations Locations => locations;
        internal RequestContext Request => new(Guid.NewGuid(), Verified.OwnerActor);
        internal ReadOnlyWorker Worker { get; } = new(locations);

        internal static Fixture Create(DirectoryInfo root, string name, string? appDatabase = null)
        {
            var folder = root.CreateSubdirectory(name);
            var config = Path.Combine(folder.FullName, "beets.yaml");
            var catalog = Path.Combine(folder.FullName, "beets.db");
            var music = folder.CreateSubdirectory("Music").FullName;
            var original = "import:\n  copy: true\n"u8.ToArray();
            File.WriteAllBytes(config, original);
            File.WriteAllBytes(catalog, [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(music, "retained.flac"), [4, 5, 6]);
            return new(appDatabase ?? Path.Combine(folder.FullName, "profile.db"), new(config, catalog, music), original);
        }

        internal async Task SeedAsync(LiteDbDesktopPlaylistStore store, CancellationToken token)
        {
            var proposed = new NativeLibraryBinding(ProfileId, LibraryId, CatalogId, locations.ConfigurationPath,
                locations.CatalogPath, locations.MusicRoot, Digest, null, 0);
            _ = Accepted(await ((INativeLibraryBindingStore)store).SaveNativeLibraryBindingAsync(proposed, 0, token));
        }

        internal NativeLibraryHandlers Bind(LiteDbDesktopPlaylistStore store) => new(ProfileId, LibraryId, store, Worker,
            nativeImportDefaults: store, origin: Verified.OwnerActor, activeNativeCatalog: () => CatalogId);

        internal bool SourceWasChanged() => !File.ReadAllBytes(locations.ConfigurationPath).SequenceEqual(original) ||
            !File.ReadAllBytes(locations.CatalogPath).SequenceEqual(new byte[] { 1, 2, 3 }) ||
            !File.ReadAllBytes(Path.Combine(locations.MusicRoot, "retained.flac")).SequenceEqual(new byte[] { 4, 5, 6 });

        internal sealed class ReadOnlyWorker(NativeLibraryLocations selected) : INativeLibraryWorker
        {
            internal string Provider { get; set; } = "musicbrainz";

            public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
            {
                Assert.Equal(NativeWorkerOperation.Inspect, request.Operation);
                Assert.Equal(selected, request.Locations);
                return Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Success, Inspection: new(
                    new("2.14.1", "3.14", Digest, true, true), new([selected.ConfigurationPath], selected.MusicRoot,
                        [new("default", "$albumartist/$album/$title")], "copy", Provider), [], [])));
            }
        }
    }
}
