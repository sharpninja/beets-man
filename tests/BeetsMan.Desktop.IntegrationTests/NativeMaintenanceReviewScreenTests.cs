using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Invokes the mounted native maintenance flows through the desktop RemoteControl protocol.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove, use case 20029.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "NativeDesktop")]
public sealed partial class NativeMaintenanceReviewScreenTests
{
    [Fact]
    public Task FullFilteredReviewRefreshesTheSameTargetsAndAppliesVerifiedTags() =>
        NativeBulkMaintenanceBindingTests.ExerciseScreenAsync(delete: false, TestContext.Current.CancellationToken);

    [Fact]
    public Task DeleteReviewRequiresSeparateConsentAndShowsVerifiedOutcome() =>
        NativeBulkMaintenanceBindingTests.ExerciseScreenAsync(delete: true, TestContext.Current.CancellationToken);
}

public sealed partial class NativeBulkMaintenanceBindingTests
{
    internal static async Task ExerciseScreenAsync(bool delete, CancellationToken token)
    {
        using var fixture = await Fixture.OpenAsync(token);
        var routes = await fixture.CreateScreenDispatchAsync();
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var services = new PresentationServices(routes, new AvaloniaUiScheduler(), fixture.ScreenOrigin);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var native = new NativeLibraryViewModel(services, Guid.NewGuid(), library);
            native.SelectCatalog(fixture.ScreenOwner, direct: null);
            var view = new LibraryView(library, playlist, shell: shell, mediaLogger: NullLogger.Instance, nativeLibraryModel: native);
            var window = new Window { Content = view, Width = 1350, Height = 920 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var control = new MaintenanceScreenControls(client, headers, token);
                await control.ClickAsync("Library.Native.OpenQuery");
                await control.SetTextAsync("Library.Native.Query.Terms", "artist:=\"Aster and the Coast\" id+");
                await control.ClickAsync("Library.Native.Query.Submit");
                await control.WaitAsync(() => library.MusicResult is { Count: 19, NativeQuery: not null } && library.HasActionableMusicResult);
                if (delete)
                    await ExerciseDeletionScreenAsync(control, native, library, fixture, window, token);
                else
                    await ExerciseBulkScreenAsync(control, native, library, fixture, window);
            }, token, allowedProperties: ["Text"], maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
    }

    private static async Task ExerciseBulkScreenAsync(MaintenanceScreenControls control, NativeLibraryViewModel native,
        LibraryViewModel library, Fixture fixture, Window window)
    {
        var seed = NativeBulkMaintenanceScenario.Filtered;
        var untouched = await fixture.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        await control.ClickAsync("Library.Native.Query.SelectFiltered");
        await control.ClickAsync("Library.Native.Query.ReviewEdits");
        await control.SetTextAsync("NativeMaintenance.FieldValue", NativeBulkMaintenanceScenario.Genre);
        await control.ClickAsync("NativeMaintenance.Review");
        await control.WaitAsync(() => native.MaintenanceReview?.Items.Length == 19 && !native.IsWriting);
        await control.FindAsync("NativeMaintenance.ViewPaths");
        var approved = Assert.IsType<NativeMaintenanceReview>(native.MaintenanceReview);
        Assert.Equal(seed.Select(row => row.Id), approved.Items.Select(item => item.Entity.StableId));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-bulk-review.png");

        await control.ClickAsync("NativeMaintenance.ViewPaths");
        await control.FindAsync("NativeMaintenance.Paths");
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-bulk-paths.png");
        await control.ClickAsync("NativeMaintenance.Paths.Back");

        await fixture.ChangeAlbumFromNativeOwnerAsync(approved, NativeBulkMaintenanceScenario.Headland, "Indie Rock");
        await fixture.MakeOutsideRecordingMatchAsync(approved);
        await control.ClickAsync("NativeMaintenance.Apply");
        await control.WaitAsync(() => native.MaintenanceResult?.Status == NativeMaintenanceStatus.Stale &&
            Heading(window) == "Refresh the library selection");
        Assert.Equal("Refresh the library selection", Heading(window));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-bulk-stale.png");

        await control.ClickAsync("NativeMaintenance.Refresh");
        // The review model can finish before the panel renders and enables the refreshed approval.
        await control.WaitAsync(() => native.MaintenanceReview is { } reviewed && reviewed.Version != approved.Version && !native.IsWriting &&
            Heading(window) == "Review refreshed library changes");
        await control.FindAsync("NativeMaintenance.Apply");
        var refreshed = Assert.IsType<NativeMaintenanceReview>(native.MaintenanceReview);
        Assert.Equal(20, library.MusicResult!.Count);
        Assert.DoesNotContain(refreshed.Items, row => row.Entity.StableId == NativeBulkMaintenanceScenario.OutsideSelection.Id);
        Assert.Equal(seed.Select(row => (row.Id, row.Path)),
            refreshed.Items.Select(item => (item.Entity.StableId, item.Entity.Before.RelativeAudioPath!)));
        var headland = Assert.Single(refreshed.Albums, album => album.StableId == NativeBulkMaintenanceScenario.Headland);
        Assert.Equal("Indie Rock", Assert.Single(headland.Fields).Before?.Value);
        Assert.Equal("Review refreshed library changes", Heading(window));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-bulk-refreshed.png");

        await control.ClickAsync("NativeMaintenance.Apply");
        await control.WaitAsync(() => native.MaintenanceResult?.Status == NativeMaintenanceStatus.Applied &&
            Heading(window) == "Reviewed changes applied");
        var receipt = Assert.IsType<NativeMaintenanceResult>(native.MaintenanceResult);
        Assert.Equal(seed.Select(row => row.Id), receipt.VerifiedItems);
        Assert.Equal("Reviewed changes applied", Heading(window));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-bulk-applied.png");
        Assert.Equal(untouched, await fixture.HashAsync(NativeBulkMaintenanceScenario.OtherFile));
        foreach (var recording in seed)
        {
            using var audio = TagLib.File.Create(fixture.PathOf(recording.Path), TagLib.ReadStyle.None);
            Assert.Equal(recording.Title, audio.Tag.Title);
            Assert.Equal(NativeBulkMaintenanceScenario.Genre, audio.Tag.FirstGenre);
        }
        await control.ClickAsync("NativeMaintenance.Done");
    }

    private static async Task ExerciseDeletionScreenAsync(MaintenanceScreenControls control, NativeLibraryViewModel native,
        LibraryViewModel library, Fixture fixture, Window window, CancellationToken token)
    {
        var target = NativeBulkMaintenanceScenario.Filtered[0];
        var unrelated = await fixture.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        var resultId = Assert.IsType<MusicGridResult>(library.MusicResult).ResultId;
        var exact = await library.ResolveMusicSelectionAsync(new(resultId, [new(target.Id)], []), token);
        Assert.Equal(target.Id, Assert.Single(exact!.Rows).Key.CatalogId);

        await control.ClickAsync("NativeMaintenance.Toolbar.Operations");
        await control.ClickAsync("NativeMaintenance.Operations.Delete");
        await control.WaitAsync(() => native.MaintenanceReview?.Action == NativeMaintenanceAction.DeleteAudio && !native.IsWriting);
        await control.FindAsync("NativeMaintenance.ApproveDeletion");
        var approved = Assert.IsType<NativeMaintenanceReview>(native.MaintenanceReview);
        Assert.Equal(target.Id, Assert.Single(approved.Items).Entity.StableId);
        Assert.False(await control.IsVisibleAsync("NativeMaintenance.Apply"));
        Assert.True(File.Exists(fixture.PathOf(target.Path)));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-delete-review.png");

        await control.ClickAsync("NativeMaintenance.ApproveDeletion");
        await control.WaitAsync(() => native.DeletionConsent?.Version == approved.Version && !native.IsWriting);
        await control.FindAsync("NativeMaintenance.Apply");
        var consent = Assert.IsType<NativeDeletionConsent>(native.DeletionConsent);
        Assert.Equal(target.Id, Assert.Single(consent.Targets).StableId);
        Assert.True(File.Exists(fixture.PathOf(target.Path)));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-delete-approved.png");

        var gate = fixture.HoldScreenApply();
        try
        {
            await control.ClickAsync("NativeMaintenance.Apply");
            await gate.Entered.Task.WaitAsync(token);
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border =>
                AutomationProperties.GetAutomationId(border) == "NativeMaintenance.Dialog");
            Assert.Equal(nameof(StandardCursorType.Wait), dialog.Cursor?.ToString());
            Assert.False(await control.IsEnabledAsync("NativeMaintenance.Apply"));
            Assert.True(File.Exists(fixture.PathOf(target.Path)));
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        await control.WaitAsync(() => native.MaintenanceResult?.Status == NativeMaintenanceStatus.Applied &&
            Heading(window) == "Reviewed audio deletion complete");
        Assert.Equal("Reviewed audio deletion complete", Heading(window));
        Assert.False(File.Exists(fixture.PathOf(target.Path)));
        Assert.Equal(unrelated, await fixture.HashAsync(NativeBulkMaintenanceScenario.OtherFile));
        Assert.DoesNotContain((await fixture.InspectAsync()).Items, row => row.NativeKey == approved.Items[0].Entity.Before.NativeKey);
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-delete-result.png");
        await control.ClickAsync("NativeMaintenance.Done");
    }

    private static string? Heading(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(block => block.IsEffectivelyVisible && AutomationProperties.GetAutomationId(block) == "NativeMaintenance.Heading")?.Text;

    private sealed partial class Fixture
    {
        private GatedScreenEffects? screenEffects;

        internal ApplyGate HoldScreenApply() => screenEffects!.Hold();

        internal Guid ScreenOrigin => origin;
        internal NativeCatalogScope ScreenOwner => NativeCatalogScope.FromBinding(binding);

        internal async Task MakeOutsideRecordingMatchAsync(NativeMaintenanceReview prior)
        {
            var selected = NativeBulkMaintenanceScenario.OutsideSelection;
            var catalog = await InspectAsync();
            var outside = Assert.Single(catalog.Items, row => row.RelativeAudioPath == selected.Path);
            var field = new NativeMaintenanceFieldDelta(Assert.Single(outside.Fields, value => value.Name == "artist"),
                new("artist", NativeFieldKind.Text, "Aster and the Coast"));
            var item = new NativeMaintenanceItem(new(selected.Id, 1, outside, [field]), selected.AlbumId, null, null, null);
            var edited = prior with
            {
                Action = NativeMaintenanceAction.WriteCatalogTags,
                Albums = [],
                Items = [item],
                Collisions = [],
                Version = prior.Version with { ReviewId = Guid.NewGuid(), ReviewDigest = string.Empty }
            };
            edited = edited with { Version = edited.Version with { ReviewDigest = edited.ComputeDigest() } };
            var response = await worker.ExecuteAsync(new(NativeWorkerOperation.ApplyMaintenance, paths, Maintenance:
                new(prior.Scope, Guid.NewGuid(), [outside.NativeKey], edited, [])), token);
            Assert.True(response.Status == NativeWorkerStatus.Success, response.Code);
            Assert.Equal("Aster and the Coast", Assert.Single(response.Maintenance!.Items).Artist);
        }

        internal async Task<IRequestDispatcher> CreateScreenDispatchAsync(bool includeTags = false)
        {
            var scope = new LibraryBatchScope(binding.LibraryId, origin);
            var projection = new NativeWorkspaceCatalog(store, worker);
            var reader = new LiteDbCatalogReader(store, binding.LibraryId, binding.MusicRoot, static () => false, batchScope: scope);
            reader.ActivateNativeCatalog(Read(await projection.ReadAsync(binding, token, allowNewMappings: false)));
            var read = new NativeLibraryReadHandlers(worker, reader, reader);
            var routes = new RequestDispatcher.Builder()
                .RegisterQuery<BrowseCatalog, CatalogPage>(reader)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(reader)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(reader)
                .RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(new ScreenRefresh(reader, projection, binding));
            read.Register(routes);
            var exactSelection = routes.Build(typeof(OpenNativeMusicGrid), typeof(ResolveMusicGridSelection));
            var journal = new NativeMaintenanceReviewStore(store);
            var effects = new NativeMaintenanceEffects(store, worker, journal, new NativeLocalAudioFileOwner(), NullLogger.Instance);
            screenEffects = new(effects);
            var maintenance = new NativeMaintenanceHandlers(reader, exactSelection, journal, screenEffects, batches);
            maintenance.Register(routes);
            if (includeTags)
                new NativeTagEffectHandlers(reader, store, worker, store, new DesktopNativeTagEffectFiles(NullLogger.Instance),
                    _ => batches).Register(routes);
            batches.Register(routes);
            return routes.Build(typeof(OpenNativeMusicGrid), typeof(ConfirmNativeMaintenance), typeof(RefreshNativeLibraryCatalog));
        }
    }

    private sealed class ApplyGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatedScreenEffects(INativeMaintenanceEffectOwner actual) : INativeMaintenanceEffectOwner
    {
        private ApplyGate? next;

        internal ApplyGate Hold() => next = new();

        public Task<Outcome<NativeMaintenanceReview>> PreviewAsync(NativeLibraryBinding binding, NativeMaintenanceScope scope,
            MusicGridSelection selection, OpenNativeMaintenanceReview command, CancellationToken token) =>
            actual.PreviewAsync(binding, scope, selection, command, token);

        public Task<Outcome<NativeMaintenanceStatus?>> ValidateAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
            CancellationToken token) => actual.ValidateAsync(binding, review, token);

        public async Task<Outcome<NativeMaintenanceResult>> ApplyAsync(NativeLibraryBinding binding, NativeMaintenanceReview review,
            Guid operationId, CancellationToken token)
        {
            if (Interlocked.Exchange(ref next, null) is { } hold)
            {
                hold.Entered.TrySetResult();
                await hold.Release.Task.WaitAsync(token).ConfigureAwait(false);
            }
            return await actual.ApplyAsync(binding, review, operationId, token).ConfigureAwait(false);
        }
    }

    private sealed class ScreenRefresh(LiteDbCatalogReader reader, NativeWorkspaceCatalog projection, NativeLibraryBinding binding)
        : ICommandHandler<RefreshNativeLibraryCatalog, NativeLibraryActivation>
    {
        public async Task<Outcome<NativeLibraryActivation>> HandleAsync(RefreshNativeLibraryCatalog command, CommandContext context,
            CancellationToken token)
        {
            var selected = await ((INativeManagementOwnerResolver)reader).ResolveAsync(context.Request, writable: true, token);
            if (selected is not Outcome<NativeManagementCatalogOwner>.Success { Value.Binding: var current } || current != binding ||
                command.ExpectedOwner != NativeCatalogScope.FromBinding(binding))
                return new Outcome<NativeLibraryActivation>.Conflict("screen-test-owner-changed", binding.Revision);
            var rows = await projection.ReadAsync(binding, token, allowNewMappings: false);
            if (rows is not Outcome<NativeWorkspaceRows>.Success { Value: var observed })
                return new Outcome<NativeLibraryActivation>.DependencyFailure("screen-test-native-inspection-failed", true);
            reader.ActivateNativeCatalog(observed);
            return new Outcome<NativeLibraryActivation>.Success(new(binding, false, true, observed.Tracks.Count, observed.Albums.Count));
        }
    }

    private sealed class MaintenanceScreenControls(RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token)
    {
        internal async Task ClickAsync(string id)
        {
            var node = await FindAsync(id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, Deadline(), token);
            Assert.True(result.Succeeded, result.Message);
        }

        internal Task SetTextAsync(string id, string value) => SetPropertyAsync(id, "Text", value);

        internal async Task SetPropertyAsync(string id, string property, string value)
        {
            var node = await FindAsync(id);
            var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                headers, Deadline(), token);
            Assert.True(result.Succeeded, result.Message);
        }

        internal async Task<TreeNode> FindAsync(string id)
        {
            TreeNode? match = null;
            await WaitAsync(async () =>
            {
                match = (await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, Deadline(), token)).Nodes
                    .FirstOrDefault(node => node.IsVisible && node.IsEnabled && node.AutomationId == id);
                return match is not null;
            }, $"RemoteControl did not expose {id}.");
            return match!;
        }

        internal async Task<bool> IsVisibleAsync(string id) =>
            (await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, Deadline(), token)).Nodes
                .Any(node => node.IsVisible && node.AutomationId == id);

        internal async Task<bool> IsEnabledAsync(string id) =>
            (await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, Deadline(), token)).Nodes
                .Any(node => node.IsVisible && node.IsEnabled && node.AutomationId == id);

        internal Task WaitAsync(Func<bool> condition) =>
            WaitAsync(() => Task.FromResult(condition()), "The expected native review state did not become visible.");

        private async Task WaitAsync(Func<Task<bool>> condition, string error)
        {
            var expires = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < expires)
            {
                if (await condition())
                    return;
                await Task.Delay(50, token);
            }
            throw new TimeoutException(error);
        }

        private static DateTime Deadline() => DateTime.UtcNow.AddSeconds(12);
    }
}
