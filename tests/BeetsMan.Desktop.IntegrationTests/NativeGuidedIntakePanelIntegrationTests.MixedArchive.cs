using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Import = BeetsMan.Testing.NativeImportModeAssertions;
using IntakeFixture = BeetsMan.Desktop.IntegrationTests.NativeGuidedImportIntegrationTests.IntakeFixture;
using Mount = BeetsMan.Testing.NativeMixedArchiveMountAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeGuidedIntakePanelIntegrationTests
{
    /// <summary>Drives the approved mixed intake, real stock selection, and exact archive-only retry through the mounted controls.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind, use case 20029.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task MountedMixedIntakeRetainsAllEarlierOutcomesAfterArchiveRetry()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IntakeFixture();
        await fixture.PrepareAsync(token);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, allowCreate: true);
        var binding = await fixture.BindAsync(store, token);
        var sourcePaths = new[] { "intake/Open Water", "intake/Winter Signals", "intake/archive.zip" };
        var generic = await fixture.RetainGenericDuplicateAsync(store, binding, token);
        var routes = await fixture.CreateMixedArchiveRoutesAsync(store, binding, token);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        NativeImportReceipt? originalReceipt = null, combinedReceipt = null;
        string? genericCaption = null, originalCaption = null, combinedCaption = null;
        await session.Dispatch(async () =>
        {
            var services = new PresentationServices(routes, new AvaloniaUiScheduler(), fixture.Origin);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var native = new NativeLibraryViewModel(services, Guid.NewGuid(), library);
            using var intake = new NativeIntakeViewModel(services, Guid.NewGuid());
            var selected = NativeCatalogScope.FromBinding(binding);
            native.SelectCatalog(selected, null);
            intake.SelectCatalog(selected, null);
            var content = new LibraryView(library, playlist, shell: shell, mediaLogger: NullLogger.Instance,
                nativeLibraryModel: native, nativeIntakeModel: intake);
            var window = new Window { Content = content, Width = 1380, Height = 1020 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var control = new MixedArchiveControls(window, client, headers, token);
                await intake.LoadReviewCommand.ExecuteAsync(generic.Approval.ReviewId);
                await control.ClickAsync("NativeImport.Open");
                await control.ClickAsync("NativeImport.PreviousResult");
                genericCaption = Assert.Single(control.ResultRows()).Outcome;
                Assert.Equal("Duplicate kept", genericCaption);
                await control.ClickAsync("NativeImport.Done");
                await control.ClickAsync("Library.Native.OpenQuery");
                await control.SetAsync("Library.Native.Query.Terms", "Text", "title:=\"Old Northbound\"");
                await control.ClickAsync("Library.Native.Query.Submit");
                await UntilAsync(() => library.MusicResult is { Count: 1, NativeQuery: not null } && library.HasActionableMusicResult, token);
                await control.SetAsync("Library.Details", "SelectedIndex", "0");

                await control.ClickAsync("NativeImport.Open");
                await control.DropSourcesAsync(sourcePaths.Select(fixture.At));
                await UntilAsync(() => intake.Selection?.Sources.Length == 3, token);
                await control.ClickAsync("NativeImport.RetagSelected");
                await UntilAsync(() => intake.Review?.Sources.Length == 4, token);
                Assert.Equal(new[] { "Open Water", "Winter Signals", "archive.zip", "northbound.flac" },
                    intake.Review!.Sources.Select(row => row.Source.Name));
                Assert.Equal(NativeGuidedImportMode.Retag, intake.Review.Sources[3].Decision.Mode);
                var dry = await fixture.ObserveAsync(token);

                await control.ClickAsync("NativeImport.Lookup");
                await UntilAsync(() => intake.Review!.Sources[0].Lookup?.Status == MetadataLookupStatus.MatchForReview, token);
                await control.SetAsync("NativeImport.Matches", "SelectedIndex", "1");
                await control.ClickAsync("NativeImport.UseMatch");
                await UntilAsync(() => intake.Review!.Sources[0].Decision.Candidate?.CandidateId == Import.SelectedMatch, token);
                await control.SetAsync("NativeImport.SourceChoices", "SelectedIndex", "1");
                await control.ClickAsync("NativeImport.SkipDuplicate");
                await UntilAsync(() => intake.Review!.Sources[1].Decision.Collision == NativeImportCollisionChoice.Skip, token);
                await control.SetAsync("NativeImport.SourceChoices", "SelectedIndex", "2");
                await control.ClickAsync("NativeImport.KeepTags");
                await UntilAsync(() => intake.Review!.Sources[2].Decision.Choice == ImportChoiceKind.KeepTags, token);
                await control.SetAsync("NativeImport.SourceChoices", "SelectedIndex", "3");
                await control.ClickAsync("NativeImport.KeepTags");
                await UntilAsync(() => intake.Review?.Approval is not null, token);
                await control.ClickAsync("NativeImport.ExactReview");
                Import.VerifyUnchanged(dry, await fixture.ObserveAsync(token));
                await control.ClickAsync("NativeImport.Apply");
                await UntilAsync(() => intake.Receipt is not null && control.Heading == "Import result", token);
                var first = intake.Receipt!;
                var failed = await fixture.ObserveAsync(token);
                var before = first.Sources.Select(NativeGuidedImportIntegrationTests.ObserveMountedResult).ToArray();
                var initial = control.ResultRows();
                RemoteControlIntegrationTests.CaptureEvidence(window, "native-guided-mixed-archive-failed.png");
                Mount.VerifyFirstResult(initial);
                originalReceipt = first;
                originalCaption = initial[1].Outcome;
                var persistedInitial = await fixture.ReadDuplicateMarkerAsync(store, binding, first.Approval.ReviewId, first.Sources[1].Source.Id, carried: false, token);
                Mount.VerifyDuplicateMarker(true, persistedInitial, first.Sources[1].ExplicitDuplicateSkip, originalCaption);
                Assert.Equal(Import.Status.Duplicate, before[1].Disposition);
                Assert.Equal(Import.Status.Failed, before[2].Disposition);
                var failedSource = first.Sources[2].Source;
                Assert.Empty(first.Sources[2].Files);
                Assert.Empty(first.Sources[2].Items);
                var originalRetag = Assert.Single(dry.Catalog, item => item.Path == Import.RetagTarget);
                Assert.Equal(originalRetag with { Title = "Northbound" }, Assert.Single(failed.Catalog, item => item.Path == Import.RetagTarget));
                Assert.Equal(dry.Files.Single(file => file.Path == Import.RetagTarget), failed.Files.Single(file => file.Path == Import.RetagTarget));
                Assert.Equal(dry.Catalog.Single(item => item.Path == Import.DuplicateTarget), failed.Catalog.Single(item => item.Path == Import.DuplicateTarget));

                await File.WriteAllBytesAsync(fixture.At(sourcePaths[2]), Import.ArchiveFixture.CreateReviewedArchive(), token);
                var repaired = await fixture.ObserveAsync(token);
                var beforeRetry = fixture.WorkerApplyRequests.Count;
                await control.ClickAsync("NativeImport.Retry");
                await UntilAsync(() => intake.Receipt is null && intake.Review?.Sources is { Length: 1 } && control.Heading == "Review the repaired archive", token);
                Assert.Equal(failedSource.Id, Assert.Single(intake.Review!.Sources).Source.Id);
                Assert.True(await fixture.ReadDuplicateMarkerAsync(store, binding, intake.Review.Id, first.Sources[1].Source.Id, carried: true, token));
                await control.ClickAsync("NativeImport.KeepTags");
                await control.ClickAsync("NativeImport.ExactReview");
                var members = control.ReadGrid("NativeImport.Review.Members." + Assert.Single(intake.Review!.Sources).Source.Ordinal);
                Mount.VerifyOnlyTwoRenderedMembers([.. members.Select(row => new Mount.MemberRow(row[0], row[2]))]);
                var reviewed = await fixture.ObserveAsync(token);
                Assert.Equal(beforeRetry, fixture.WorkerApplyRequests.Count);
                RemoteControlIntegrationTests.CaptureEvidence(window, "native-guided-mixed-repaired-archive-review.png");
                await control.ClickAsync("NativeImport.Apply");
                await UntilAsync(() => intake.Receipt is not null && control.Heading == "Retry complete", token);
                var combined = control.ResultRows();
                var final = intake.Receipt!;
                combinedReceipt = final;
                combinedCaption = combined[1].Outcome;
                var imported = await fixture.ObserveAsync(token);
                Mount.VerifyCombinedResult(initial, combined, control.Heading!);
                Assert.Equal(beforeRetry + 1, fixture.WorkerApplyRequests.Count);
                Assert.Equal(failedSource.Id, final.Sources[2].Source.Id);
                Assert.Equal(first.Sources.Where(item => item.Source.Id != failedSource.Id).Select(item => item.Source),
                    final.Sources.Where(item => item.Source.Id != failedSource.Id).Select(item => item.Source));
                await fixture.VerifyMemberReadbacksAsync(store, binding, token);
                RemoteControlIntegrationTests.CaptureEvidence(window, "native-guided-mixed-archive-retry-complete.png");
                await control.ClickAsync("NativeImport.Done");
                Mount.VerifyNativeAndFiles(failed, repaired, reviewed, imported, before,
                    final.Sources.Select(NativeGuidedImportIntegrationTests.ObserveMountedResult).ToArray(), await fixture.ObserveAsync(token));
            }, token, allowedProperties: ["Text", "SelectedIndex"], maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
        store.Dispose();
        using var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppDatabase, allowCreate: false);
        await VerifyReopenedAsync(Assert.IsType<NativeImportReceipt>(originalReceipt), explicitlyApproved: true, originalCaption!);
        await VerifyReopenedAsync(Assert.IsType<NativeImportReceipt>(combinedReceipt), explicitlyApproved: true, combinedCaption!);
        await VerifyReopenedAsync(generic, explicitlyApproved: false, genericCaption!);

        async Task VerifyReopenedAsync(NativeImportReceipt expected, bool explicitlyApproved, string caption)
        {
            var duplicate = Assert.Single(expected.Sources, source => source.Source.Name == "Winter Signals");
            var snapshot = await fixture.ReopenMountedReceiptAsync(reopened, binding, expected.Approval.ReviewId, token);
            Assert.Equal(expected.OperationId, snapshot.OperationId);
            var after = Assert.Single(snapshot.Sources, source => source.Source.Id == duplicate.Source.Id);
            Assert.Equal(NativeImportDisposition.Duplicate, after.Disposition);
            Assert.Equal(duplicate.Album?.NativeKey, after.Album?.NativeKey);
            Assert.Equal(duplicate.Items.Select(item => item.NativeKey), after.Items.Select(item => item.NativeKey));
            var raw = await fixture.ReadDuplicateMarkerAsync(reopened, binding, expected.Approval.ReviewId, after.Source.Id, carried: false, token);
            Mount.VerifyDuplicateMarker(explicitlyApproved, raw, after.ExplicitDuplicateSkip, caption);
        }
    }

    private sealed class MixedArchiveControls(Window window, RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token)
    {
        internal string? Heading => window.GetVisualDescendants().OfType<TextBlock>()
            .SingleOrDefault(block => block.IsEffectivelyVisible && AutomationProperties.GetAutomationId(block) == "NativeImport.Heading")?.Text;

        internal async Task ClickAsync(string id)
        {
            var node = await FindAsync(id);
            var invoked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(invoked.Succeeded, invoked.Message);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        }

        internal async Task SetAsync(string id, string property, string value)
        {
            var node = await FindAsync(id);
            var changed = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(changed.Succeeded, $"{id}.{property}: {changed.Message}");
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        }

        internal Mount.ResultRow[] ResultRows() => [.. ReadGrid("NativeImport.Results").Select(row => new Mount.ResultRow(row[0], row[1], row[2]))];

        internal async Task DropSourcesAsync(IEnumerable<string> paths)
        {
            var target = Assert.Single(window.GetVisualDescendants().OfType<Control>(), control =>
                control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == "NativeImport.Drop");
            var transfer = new DataTransfer();
            var storage = new List<IStorageItem>();
            try
            {
            foreach (var path in paths)
            {
                Assert.True(Directory.Exists(path) || File.Exists(path));
                var uri = new Uri(path);
                IStorageItem? item = Directory.Exists(path) ? await window.StorageProvider.TryGetFolderFromPathAsync(uri) :
                    await window.StorageProvider.TryGetFileFromPathAsync(uri);
                storage.Add(Assert.IsAssignableFrom<IStorageItem>(item));
                transfer.Add(DataTransferItem.CreateFile(item!));
            }
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, target, new Point(4, 4), KeyModifiers.None);
            target.RaiseEvent(drop);
            Assert.True(drop.Handled);
            Assert.Equal(DragDropEffects.Copy, drop.DragEffects);
            }
            finally
            {
                foreach (var item in storage) item.Dispose();
            }
        }

        internal string[][] ReadGrid(string id)
        {
            window.UpdateLayout();
            var grid = Assert.Single(window.GetVisualDescendants().OfType<DataGrid>(), element =>
                element.IsEffectivelyVisible && AutomationProperties.GetAutomationId(element) == id);
            return [.. grid.GetVisualDescendants().OfType<DataGridRow>().Where(row => row.IsEffectivelyVisible)
                .OrderBy(row => row.TranslatePoint(default, grid)?.Y)
                .Select(row => row.GetVisualDescendants().OfType<DataGridCell>().Where(cell => cell.IsEffectivelyVisible)
                    .OrderBy(cell => cell.TranslatePoint(default, row)?.X)
                    .Select(cell => Assert.Single(cell.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible).Text ?? string.Empty).ToArray())];
        }

        private async Task<TreeNode> FindAsync(string id)
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(10), token);
                var node = snapshot.Nodes.SingleOrDefault(item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                if (node is not null) return node;
                await Task.Delay(20, token);
            }
            throw new InvalidOperationException($"The mounted control {id} did not become available.");
        }
    }
}

public sealed partial class NativeGuidedImportIntegrationTests
{
    internal static Import.Result ObserveMountedResult(NativeImportSourceResult source) => Result(source);

    internal sealed partial class IntakeFixture
    {
        internal async Task<IRequestDispatcher> CreateMixedArchiveRoutesAsync(LiteDbDesktopPlaylistStore store,
            NativeLibraryBinding binding, CancellationToken token)
        {
            var worker = new StockWorker(WorkerApplyRequests);
            var projection = new NativeWorkspaceCatalog(store, worker);
            var reader = new LiteDbCatalogReader(store, binding.LibraryId, binding.MusicRoot, static () => false,
                batchScope: new LibraryBatchScope(binding.LibraryId, Origin));
            reader.ActivateNativeCatalog(Accepted(await projection.ReadAsync(binding, token, allowNewMappings: true)));
            var routes = new RequestDispatcher.Builder()
                .RegisterQuery<BrowseCatalog, CatalogPage>(reader)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(reader)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(reader);
            new NativeLibraryReadHandlers(worker, reader, reader).Register(routes);
            Create(store, binding).Register(routes);
            return routes.Build(typeof(OpenNativeMusicGrid), typeof(ApplyNativeImport));
        }

        internal async Task<NativeImportReceipt> RetainGenericDuplicateAsync(LiteDbDesktopPlaylistStore store,
            NativeLibraryBinding binding, CancellationToken token)
        {
            var owner = Create(store, binding);
            var selection = Accepted(await owner.HandleAsync(new SelectNativeImportSources(Intake, [At("intake/Winter Signals")]), Command(), token));
            var current = Accepted(await owner.HandleAsync(new BeginNativeImport(Intake, new NativeImportInput.Picked(selection.Token)), Command(), token));
            var reviewed = Accepted(await owner.HandleAsync(new ReviseNativeImport(current.Id, current.Revision,
                [Assert.Single(current.Sources).Decision with { Choice = ImportChoiceKind.Skip }]), Command(), token));
            var approval = Assert.IsType<NativeImportApproval>(reviewed.Approval);
            var receipt = Accepted(await owner.HandleAsync(new ApplyNativeImport(approval), Command(), token));
            Assert.Equal(NativeImportDisposition.Duplicate, Assert.Single(receipt.Sources).Disposition);
            return receipt;
        }

        internal async Task<bool?> ReadDuplicateMarkerAsync(LiteDbDesktopPlaylistStore store, NativeLibraryBinding binding, Guid reviewId,
            Guid duplicate, bool carried, CancellationToken token)
        {
            var key = new NativeManagementReviewKey(binding.LibraryId, binding.LocalCatalogId, Origin, null, NativeManagementWorkflow.Import, reviewId);
            var row = Assert.IsType<NativeManagementReviewEntry>(Accepted(await ((INativeManagementReviewStore)store).ReadAsync(key, token)));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(row.Payload)), row.PayloadSha256);
            using var document = JsonDocument.Parse(row.Payload);
            var rows = carried ? document.RootElement.GetProperty("Carried") : document.RootElement.GetProperty("Receipt").GetProperty("Sources");
            var stored = Assert.Single(rows.EnumerateArray(), value => value.GetProperty("Source").GetProperty("Id").GetGuid() == duplicate);
            return stored.TryGetProperty("ExplicitDuplicateSkip", out var decision) ? decision.GetBoolean() : null;
        }

        internal async Task<NativeImportReceipt> ReopenMountedReceiptAsync(LiteDbDesktopPlaylistStore store, NativeLibraryBinding binding,
            Guid reviewId, CancellationToken token)
        {
            var snapshot = Accepted(await Create(store, binding).HandleAsync(new GetNativeImport(reviewId), Command().Request, token));
            return Assert.IsType<NativeImportReceipt>(snapshot.Receipt);
        }
    }
}
