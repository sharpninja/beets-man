using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeMaintenanceReviewScreenTests
{
    /// <summary>Displays two locally staged native approvals with their exact paths and field values.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-local and ac-batch-review, FR-NATIVELIBRARY-001#ac-organize-remove and ac-native-update-write.</remarks>
    [Fact]
    public Task BatchApprovalShowsStagedNativeCopyAndCatalogFieldWithoutEffects() =>
        NativeBulkMaintenanceBindingTests.ExerciseBatchReviewScreenAsync(TestContext.Current.CancellationToken);
}

public sealed partial class NativeBulkMaintenanceBindingTests
{
    internal static async Task ExerciseBatchReviewScreenAsync(CancellationToken token)
    {
        using var fixture = await Fixture.OpenAsync(token);
        var routes = await fixture.CreateScreenDispatchAsync(includeTags: true);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var services = new PresentationServices(routes, new AvaloniaUiScheduler(), fixture.ScreenOrigin);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var native = new NativeLibraryViewModel(services, Guid.NewGuid(), library);
            using var batch = new LibraryBatchViewModel(services, Guid.NewGuid(), fixture.ScreenOwner.LibraryId);
            services.BatchStageAccepted += batch.ReceiveStage;
            native.SelectCatalog(fixture.ScreenOwner, direct: null);
            var view = new LibraryView(library, playlist, shell: shell, batch: batch, mediaLogger: NullLogger.Instance, nativeLibraryModel: native);
            var window = new Window { Content = view, Width = 1350, Height = 920 };
            await batch.LoadCommand.ExecuteAsync(null);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var control = new MaintenanceScreenControls(client, headers, token);
                await control.ClickAsync("Library.Batch.Toggle");
                await control.WaitAsync(() => batch.Mode is { IsEnabled: true, ChangeCount: 0 });
                await OpenNativeBatchGridAsync(control, library);

                await StageNativeCopyAsync(control, native, library, batch, token);
                await OpenNativeBatchGridAsync(control, library);
                await StageCatalogFieldAsync(control, native, library, batch, token);
                await VerifyNativeBatchApprovalAsync(control, batch, fixture, window);
            }, token, allowedProperties: ["Text", "SelectedIndex"], maxSnapshotBytes: 16 * 1024 * 1024);
            services.BatchStageAccepted -= batch.ReceiveStage;
            return true;
        }, token);
    }

    private static async Task OpenNativeBatchGridAsync(MaintenanceScreenControls control, LibraryViewModel library)
    {
        var prior = library.MusicResult?.ResultId;
        await control.ClickAsync("Library.Native.OpenQuery");
        await control.SetTextAsync("Library.Native.Query.Terms", "artist:=\"Aster and the Coast\" id+");
        await control.ClickAsync("Library.Native.Query.Submit");
        await control.WaitAsync(() => library.MusicResult is { Count: 19, NativeQuery: not null } result &&
            result.ResultId != prior && library.HasActionableMusicResult);
    }

    private static async Task StageNativeCopyAsync(MaintenanceScreenControls control, NativeLibraryViewModel native,
        LibraryViewModel library, LibraryBatchViewModel batch, CancellationToken token)
    {
        var target = NativeBulkMaintenanceScenario.Filtered[0];
        await SelectBatchTargetAsync(library, target.Id, token);
        await control.ClickAsync("NativeMaintenance.Toolbar.Organize");
        await control.ClickAsync("NativeMaintenance.Organization.Copy");
        await control.WaitAsync(() => native.MaintenanceReview?.Action == NativeMaintenanceAction.Copy && !native.IsWriting);
        var copy = Assert.IsType<NativeMaintenanceReview>(native.MaintenanceReview);
        Assert.Equal(target.Id, Assert.Single(copy.Items).Entity.StableId);
        var collision = Assert.Single(copy.Collisions);
        Assert.Equal(target.Id, collision.ItemId);
        Assert.Equal(NativeBulkMaintenanceScenario.OccupiedNight, collision.Occupied.RelativePath);
        Assert.Equal(NativeMaintenanceDisposition.KeepBoth, collision.Disposition);
        Assert.Equal(NativeBulkMaintenanceScenario.KeepBothNight, collision.ResolvedPath);
        await control.ClickAsync("NativeMaintenance.Apply");
        await control.WaitAsync(() => native.MaintenanceResult?.Status == NativeMaintenanceStatus.Staged && batch.Mode?.ChangeCount == 1);
        await control.ClickAsync("NativeMaintenance.Done");
    }

    private static async Task StageCatalogFieldAsync(MaintenanceScreenControls control, NativeLibraryViewModel native,
        LibraryViewModel library, LibraryBatchViewModel batch, CancellationToken token)
    {
        var target = NativeBulkMaintenanceScenario.Filtered[1];
        await SelectBatchTargetAsync(library, target.Id, token);
        await control.ClickAsync("NativeMaintenance.Toolbar.Edit");
        await control.SetPropertyAsync("NativeMaintenance.Direction", "SelectedIndex", "1");
        await control.SetTextAsync("NativeMaintenance.FieldValue", NativeBulkMaintenanceScenario.Genre);
        await control.ClickAsync("NativeMaintenance.Review");
        await control.WaitAsync(() => native.TagReview?.Direction == NativeTagEffectDirection.CatalogOnly && !native.IsWriting);
        var tag = Assert.IsType<NativeTagEffectReview>(native.TagReview);
        Assert.Equal(target.Id, Assert.Single(tag.Targets).Entity.StableId);
        await control.ClickAsync("NativeMaintenance.Tag.Apply");
        await control.WaitAsync(() => native.TagReceipt?.Status == NativeTagEffectStatus.Staged && batch.Mode?.ChangeCount == 2);
        await control.ClickAsync("NativeMaintenance.Tag.Done");
    }

    private static async Task SelectBatchTargetAsync(LibraryViewModel library, Guid target, CancellationToken token)
    {
        var resultId = Assert.IsType<MusicGridResult>(library.MusicResult).ResultId;
        var exact = Assert.IsType<MusicGridSelection>(await library.ResolveMusicSelectionAsync(new(resultId, [new(target)], []), token));
        Assert.Equal(target, Assert.Single(exact.Rows).Key.CatalogId);
    }

    private static async Task VerifyNativeBatchApprovalAsync(MaintenanceScreenControls control, LibraryBatchViewModel batch,
        Fixture fixture, Window window)
    {
        var copy = NativeBulkMaintenanceScenario.Filtered[0];
        var tagged = NativeBulkMaintenanceScenario.Filtered[1];
        Assert.False(File.Exists(fixture.PathOf(NativeBulkMaintenanceScenario.KeepBothNight)));
        Assert.True(File.Exists(fixture.PathOf(copy.Path)));
        Assert.True(File.Exists(fixture.PathOf(NativeBulkMaintenanceScenario.OccupiedNight)));
        var staged = await fixture.GetBatchAsync();
        Assert.Collection(staged.Entries, entry => Assert.IsType<LibraryBatchChange.NativeMaintenance>(entry.Change),
            entry => Assert.IsType<LibraryBatchChange.NativeTagEffect>(entry.Change));
        var native = Assert.Single((await fixture.InspectAsync()).Items, item => item.RelativeAudioPath == tagged.Path);
        Assert.NotEqual(NativeBulkMaintenanceScenario.Genre, native.Genre);
        using var audio = TagLib.File.Create(fixture.PathOf(tagged.Path), TagLib.ReadStyle.None);
        Assert.NotEqual(NativeBulkMaintenanceScenario.Genre, audio.Tag.FirstGenre);

        await control.ClickAsync("Library.Batch.Review");
        await control.WaitAsync(() => batch.Review?.Entries.Length == 2);
        await control.FindAsync("Library.Batch.Commit");
        await control.FindAsync("Library.Batch.Revert");
        var first = BatchText(window, "Library.Batch.Change.1");
        Assert.Equal(string.Join(Environment.NewLine, "Copy audio",
            $"{copy.Path} → {NativeBulkMaintenanceScenario.KeepBothNight}", $"Keep both · {NativeBulkMaintenanceScenario.OccupiedNight}"), first);
        var second = BatchText(window, "Library.Batch.Change.2");
        Assert.Equal(string.Join(Environment.NewLine, "Edit native catalog fields",
            $"{tagged.Title} · genre: {native.Genre} → {NativeBulkMaintenanceScenario.Genre}"), second);
        Assert.True(await control.IsEnabledAsync("Library.Batch.Commit"));
        Assert.True(await control.IsEnabledAsync("Library.Batch.Revert"));
        RemoteControlIntegrationTests.CaptureEvidence(window, "native-maintenance-batch-approval.png");
        await control.ClickAsync("Library.Batch.Cancel");
    }

    private static string? BatchText(Window window, string id) => window.GetVisualDescendants().OfType<TextBlock>()
        .Single(block => block.IsEffectivelyVisible && AutomationProperties.GetAutomationId(block) == id).Text;
}
