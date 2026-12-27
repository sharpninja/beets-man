using Avalonia;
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
using Oracle = BeetsMan.Testing.NativeMaintenanceMountedJourneysAssertions;
using Removal = BeetsMan.Testing.NativeMaintenanceRemovalResultAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeMaintenanceReviewScreenTests
{
    /// <summary>Reads all reviewed paths across the mounted viewports and moves exactly the 19 selected recordings.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and TEST-NATIVELIBRARY-001#ac-mock-then-bind, use case 20029.</remarks>
    [Fact]
    public Task MountedFullMoveReviewsAllPathsAndPreservesTheOccupiedDestination() =>
        NativeBulkMaintenanceBindingTests.ExerciseMountedMoveAsync(false, TestContext.Current.CancellationToken);

    /// <summary>Opens the explicit Night Drive branch and independently verifies its only physical and catalog effect.</summary>
    [Fact]
    public Task MountedNarrowedMoveUpdatesOnlyNightDrive() =>
        NativeBulkMaintenanceBindingTests.ExerciseMountedMoveAsync(true, TestContext.Current.CancellationToken);

    /// <summary>Verifies the separately approved repoint and catalog-only removal surfaces through stock and real file readback.</summary>
    [Theory]
    [InlineData(NativeMaintenanceAction.Repoint)]
    [InlineData(NativeMaintenanceAction.RemoveCatalog)]
    public Task MountedCatalogOperationsKeepTheApprovedAudio(NativeMaintenanceAction action) =>
        NativeBulkMaintenanceBindingTests.ExerciseMountedCatalogOperationAsync(action, TestContext.Current.CancellationToken);

    /// <summary>Reads the selected First Light FLAC through Library information and applies only the reviewed native field.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001#ac-mock-then-bind, use case 20029.</remarks>
    [Fact]
    public Task MountedReadFileTagsUpdatesStockWithoutWritingTheFile() =>
        NativeBulkMaintenanceBindingTests.ExerciseMountedReadTagsAsync(TestContext.Current.CancellationToken);
}

public sealed partial class NativeBulkMaintenanceBindingTests
{
    private sealed record MountedJourney(MaintenanceScreenControls Control, NativeLibraryViewModel Native, LibraryViewModel Library, Fixture Owner, Window Window);

    internal static Task ExerciseMountedMoveAsync(bool narrow, CancellationToken token) => WithMountedJourneyAsync(async mounted =>
    {
        var seed = NativeBulkMaintenanceScenario.Filtered;
        var baseline = await mounted.Owner.InspectAsync();
        var physical = new Dictionary<Guid, string>();
        foreach (var track in seed)
            physical.Add(track.Id, await mounted.Owner.HashAsync(track.Path));
        var occupied = await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight);
        var unrelated = await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        await mounted.Control.ClickAsync("Library.Native.Query.SelectFiltered");
        await mounted.Control.ClickAsync("Library.Native.Query.ReviewEdits");
        await mounted.Control.SetTextAsync("NativeMaintenance.FieldValue", NativeBulkMaintenanceScenario.Genre);
        await mounted.Control.ClickAsync("NativeMaintenance.Review");
        await mounted.Control.ClickAsync("NativeMaintenance.OrganizeSelection");
        var full = await WaitForMountedReviewAsync(mounted, NativeMaintenanceAction.Move, seed.Length, "Review organization");
        Assert.Equal(seed.Select(track => track.Id), full.Items.Select(item => item.Entity.StableId));
        full = await ReviewKeepBothAsync(mounted, full);
        RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, narrow ? "native-maintenance-narrow-entry.png" : "native-maintenance-move-19-review.png");

        if (narrow)
        {
            await mounted.Control.ClickAsync("NativeMaintenance.Narrow");
            var single = await WaitForMountedReviewAsync(mounted, NativeMaintenanceAction.Move, 1, "Move recording");
            Oracle.VerifyNarrowed([.. single.Items.Select(item => item.Entity.StableId)], full.Items.Select(item => item.Entity.StableId).ToArray());
            Assert.Equal(19, mounted.Library.MusicResult?.Count);
            await ReviewKeepBothAsync(mounted, single);
            RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, "native-maintenance-narrow-move-review.png");
        }
        else
        {
            await mounted.Control.ClickAsync("NativeMaintenance.ViewPaths");
            await mounted.Control.FindAsync("NativeMaintenance.Paths");
            Oracle.VerifyPaths(await ObserveMountedPathsAsync(mounted));
            await mounted.Control.ClickAsync("NativeMaintenance.Paths.Back");
            await mounted.Control.WaitAsync(() => Heading(mounted.Window) == "Review organization");
        }

        // All stock records and files still hold their independent original values before final confirmation.
        var preApply = await mounted.Owner.InspectAsync();
        Assert.Equal(baseline.Items.Select(item => (item.NativeKey, item.RelativeAudioPath)), preApply.Items.Select(item => (item.NativeKey, item.RelativeAudioPath)));
        Assert.Equal(occupied, await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight));
        var destinations = Oracle.ExpectedPaths();
        var selected = narrow ? seed[..1] : seed;
        var previousStock = selected.Select(track => Assert.Single(baseline.Items, item => item.RelativeAudioPath == track.Path)).ToArray();
        var (preview, action, heading, result) = await ApplyMountedOperationAsync(mounted, "Reviewed move complete",
            destinations[..selected.Length]);
        var after = await mounted.Owner.InspectAsync();
        var expected = new List<Oracle.PathEffect>();
        var actual = new List<Oracle.PathEffect>();
        for (var index = 0; index < selected.Length; index++)
        {
            var track = selected[index];
            var key = previousStock[index].NativeKey;
            var moved = Assert.Single(after.Items, item => item.NativeKey == key);
            var expectedPath = destinations[index].Destination;
            expected.Add(new(key, expectedPath, null, physical[track.Id]));
            actual.Add(new(moved.NativeKey, moved.RelativeAudioPath, await FileHashIfPresentAsync(mounted.Owner, track.Path),
                await FileHashIfPresentAsync(mounted.Owner, expectedPath)));
        }
        Oracle.VerifyOperation(
            new(narrow ? "Move recording" : "Review organization", narrow ? "Move reviewed file" : "Move reviewed files",
                "Reviewed move complete", [.. selected.Select(track => track.Id)], [.. expected], occupied, unrelated),
            new(preview, action, heading, [.. result.VerifiedItems], [.. actual],
                await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight), await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile)));
        if (narrow)
        {
            foreach (var untouched in seed.Skip(1))
            {
                Assert.Equal(physical[untouched.Id], await mounted.Owner.HashAsync(untouched.Path));
                Assert.Contains(after.Items, item => item.RelativeAudioPath == untouched.Path);
            }
        }
        Assert.Contains(narrow ? "1 of 1" : "19 of 19", MountedTexts(mounted.Window));
        RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, narrow ? "native-maintenance-narrow-move-result.png" : "native-maintenance-move-19-result.png");
        await mounted.Control.ClickAsync("NativeMaintenance.Done");
    }, token);

    internal static Task ExerciseMountedCatalogOperationAsync(NativeMaintenanceAction requested, CancellationToken token) => WithMountedJourneyAsync(async mounted =>
    {
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var repoint = requested == NativeMaintenanceAction.Repoint;
        var destination = NativeBulkMaintenanceScenario.OccupiedNight;
        if (repoint)
            File.Copy(mounted.Owner.PathOf(track.Path), mounted.Owner.PathOf(destination), overwrite: true);
        var original = await mounted.Owner.HashAsync(track.Path);
        var existing = await mounted.Owner.HashAsync(destination);
        var unrelated = await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        var originalStock = Assert.Single((await mounted.Owner.InspectAsync()).Items, item => item.RelativeAudioPath == track.Path);
        await SelectBatchTargetAsync(mounted.Library, track.Id, token);
        await mounted.Control.ClickAsync("NativeMaintenance.Toolbar.Operations");
        await mounted.Control.ClickAsync(repoint ? "NativeMaintenance.Operations.Repoint" : "NativeMaintenance.Operations.Remove");
        if (repoint)
        {
            await mounted.Control.SetTextAsync("NativeMaintenance.RepointPath", destination);
            await mounted.Control.ClickAsync("NativeMaintenance.Repoint.Review");
        }
        var previewTitle = repoint ? "Repoint recording" : "Remove catalog entry";
        var review = await WaitForMountedReviewAsync(mounted, requested, 1, previewTitle);
        Assert.Equal((track.Id, originalStock.NativeKey), (review.Items[0].Entity.StableId, review.Items[0].Entity.Before.NativeKey));
        var expectedCaption = repoint ? "Apply catalog path" : "Remove record only";
        var resultTitle = repoint ? "Reviewed catalog path updated" : "Reviewed catalog removal complete";
        Assert.Equal(repoint ? destination : null, review.Items[0].ProposedPath);
        await mounted.Control.FindAsync("NativeMaintenance.Apply");
        Assert.Contains(track.Path, MountedTexts(mounted.Window));
        Assert.Contains(repoint ? destination : "None", MountedTexts(mounted.Window));
        Assert.False(await mounted.Control.IsVisibleAsync("NativeMaintenance.ApproveDeletion"));
        var prefix = repoint ? "native-maintenance-repoint" : "native-maintenance-remove-catalog";
        RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, prefix + "-review.png");
        var (preview, action, heading, result) = await ApplyMountedOperationAsync(mounted, resultTitle);
        var stock = (await mounted.Owner.InspectAsync()).Items.SingleOrDefault(item => item.NativeKey == originalStock.NativeKey);
        Assert.Equal(repoint, stock is not null);
        Oracle.VerifyOperation(new(previewTitle, expectedCaption, resultTitle, [track.Id],
                [new(originalStock.NativeKey, repoint ? destination : null, original, repoint ? existing : null)], existing, unrelated),
            new(preview, action, heading, [.. result.VerifiedItems],
                [new(stock?.NativeKey ?? originalStock.NativeKey, stock?.RelativeAudioPath, await FileHashIfPresentAsync(mounted.Owner, track.Path),
                    repoint ? await FileHashIfPresentAsync(mounted.Owner, destination) : null)],
                await mounted.Owner.HashAsync(destination), await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile)));
        RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, prefix + "-result.png");
        if (!repoint)
            Removal.Verify(new($"{track.Title} · Removed", track.Path, Removal.Retained), ReadRenderedRemovalResult(mounted.Window));
        await mounted.Control.ClickAsync("NativeMaintenance.Done");
    }, token);

    internal static Task ExerciseMountedReadTagsAsync(CancellationToken token) => WithMountedJourneyAsync(async mounted =>
    {
        var track = NativeBulkMaintenanceScenario.Filtered[10];
        using (var external = TagLib.File.Create(mounted.Owner.PathOf(track.Path), TagLib.ReadStyle.None))
        {
            external.Tag.Genres = [Oracle.EmbeddedGenre];
            external.Tag.Year = 2023;
            external.Save();
        }
        var fileBefore = await mounted.Owner.HashAsync(track.Path);
        var unrelatedBefore = await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        var before = await mounted.Owner.InspectAsync();
        var exact = Assert.Single(before.Items, item => item.RelativeAudioPath == track.Path);
        Assert.Equal("Rock", exact.Genre);
        await SelectBatchTargetAsync(mounted.Library, track.Id, token);
        await mounted.Control.ClickAsync("Library.Native.OpenInspection");
        await mounted.Control.ClickAsync("Library.Native.Inspection.ReadFileTags");
        await mounted.Control.WaitAsync(() => mounted.Native.TagReview?.Direction == NativeTagEffectDirection.FileToCatalog &&
            Heading(mounted.Window) == "Read file tags into catalog" && !mounted.Native.IsWriting);
        await mounted.Control.FindAsync("NativeMaintenance.Tag.Apply");
        var review = Assert.IsType<NativeTagEffectReview>(mounted.Native.TagReview);
        var target = Assert.Single(review.Targets);
        Assert.Equal((track.Id, exact.NativeKey), (target.Entity.StableId, target.Entity.Before.NativeKey));
        var proposed = Assert.Single(target.Entity.Fields, field => field.Proposed.Name == "genre");
        Assert.Equal(("Rock", Oracle.EmbeddedGenre), (proposed.Before?.Value, proposed.Proposed.Value));
        var preview = Heading(mounted.Window)!;
        var caption = MountedActionLabel(mounted.Window, "NativeMaintenance.Tag.Apply");
        var texts = MountedTexts(mounted.Window);
        Assert.Contains("Source file", texts);
        Assert.Contains(track.Path, texts);
        var change = Assert.Single(texts, text => text == "Rock → Indie Folk");
        Assert.Equal("Rock", Assert.Single((await mounted.Owner.InspectAsync()).Items, item => item.NativeKey == exact.NativeKey).Genre);
        Assert.Equal(fileBefore, await mounted.Owner.HashAsync(track.Path));
        RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, "native-maintenance-read-tags-review.png");
        await mounted.Control.ClickAsync("NativeMaintenance.Tag.Apply");
        await mounted.Control.WaitAsync(() => mounted.Native.TagReceipt?.Status == NativeTagEffectStatus.Applied &&
            Heading(mounted.Window) == "Reviewed tag changes applied");
        await mounted.Control.FindAsync("NativeMaintenance.Tag.Done");
        var after = await mounted.Owner.InspectAsync();
        var stock = Assert.Single(after.Items, item => item.NativeKey == exact.NativeKey);
        Assert.Equal(before.Items.Length, after.Items.Length);
        var otherChanges = before.Items.Count(current => current.NativeKey != exact.NativeKey &&
            !after.Items.Any(item => item.NativeKey == current.NativeKey && ItemValues(item) == ItemValues(current) &&
                item.Genre == current.Genre && item.Fields.SequenceEqual(current.Fields)));
        Assert.Equal(ItemValues(exact), ItemValues(stock));
        Assert.Equal(exact.Fields.Where(field => field.Name is not ("genre" or "genres")),
            stock.Fields.Where(field => field.Name is not ("genre" or "genres")));
        var resultTexts = MountedTexts(mounted.Window);
        Assert.Contains("Source file", resultTexts);
        var source = Assert.Single(resultTexts, text => text == track.Path);
        Assert.Contains("Rock → Indie Folk", resultTexts);
        Oracle.VerifyReadTags(new("Read file tags into catalog", "Update catalog from file", "Reviewed tag changes applied",
                track.Path, "Rock → Indie Folk", exact.NativeKey, "Rock", Oracle.EmbeddedGenre, fileBefore, fileBefore, unrelatedBefore, unrelatedBefore, 0),
            new(preview, caption, Heading(mounted.Window)!, source, change, stock.NativeKey, exact.Genre, stock.Genre,
                fileBefore, await mounted.Owner.HashAsync(track.Path), unrelatedBefore,
                await mounted.Owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile), otherChanges));
        RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, "native-maintenance-read-tags-result.png");
        await mounted.Control.ClickAsync("NativeMaintenance.Tag.Done");

        static (string Title, string Artist, string Album, string AlbumArtist, long? AlbumKey, int Year, int Track, int Disc, string? Path)
            ItemValues(NativeEntityRecord row) => (row.Title, row.Artist, row.Album, row.AlbumArtist, row.AlbumNativeKey, row.Year,
                row.TrackNumber, row.DiscNumber, row.RelativeAudioPath);
    }, token);

    private static async Task WithMountedJourneyAsync(Func<MountedJourney, Task> journey, CancellationToken token)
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
            native.SelectCatalog(fixture.ScreenOwner, direct: null);
            var view = new LibraryView(library, playlist, shell: shell, mediaLogger: NullLogger.Instance, nativeLibraryModel: native);
            var window = new Window { Content = view, Width = 1350, Height = 920 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var control = new MaintenanceScreenControls(client, headers, token);
                await OpenNativeBatchGridAsync(control, library);
                await journey(new(control, native, library, fixture, window));
            }, token, allowedProperties: ["Text"], maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
    }

    private static async Task<NativeMaintenanceReview> WaitForMountedReviewAsync(MountedJourney mounted, NativeMaintenanceAction action, int count, string heading)
    {
        await mounted.Control.WaitAsync(() => mounted.Native.MaintenanceReview is { } review && review.Action == action &&
            review.Items.Length == count && !mounted.Native.IsWriting && Heading(mounted.Window) == heading);
        return Assert.IsType<NativeMaintenanceReview>(mounted.Native.MaintenanceReview);
    }

    private static async Task<NativeMaintenanceReview> ReviewKeepBothAsync(MountedJourney mounted, NativeMaintenanceReview original)
    {
        var collision = Assert.Single(original.Collisions);
        Assert.Equal(NativeBulkMaintenanceScenario.Filtered[0].Id, collision.ItemId);
        Assert.Equal(NativeBulkMaintenanceScenario.OccupiedNight, collision.Occupied.RelativePath);
        if (collision.Disposition == NativeMaintenanceDisposition.KeepBoth)
        {
            await mounted.Control.ClickAsync($"NativeMaintenance.Collision.{collision.ItemId:N}.Unresolved");
            await mounted.Control.WaitAsync(() => mounted.Native.MaintenanceReview?.Collisions.Single().Disposition == NativeMaintenanceDisposition.Unresolved);
        }
        Assert.False(await mounted.Control.IsEnabledAsync("NativeMaintenance.Apply"));
        var oldVersion = mounted.Native.MaintenanceReview?.Version;
        await mounted.Control.ClickAsync($"NativeMaintenance.Collision.{collision.ItemId:N}.KeepBoth");
        await mounted.Control.WaitAsync(() => mounted.Native.MaintenanceReview is { } latest && latest.Version != oldVersion &&
            latest.Collisions.Single().Disposition == NativeMaintenanceDisposition.KeepBoth);
        await mounted.Control.FindAsync("NativeMaintenance.Apply");
        var reviewed = Assert.IsType<NativeMaintenanceReview>(mounted.Native.MaintenanceReview);
        Assert.Equal(NativeBulkMaintenanceScenario.KeepBothNight, Assert.Single(reviewed.Collisions).ResolvedPath);
        Assert.Contains($"Keep both files. Use {NativeBulkMaintenanceScenario.KeepBothNight}.", MountedTexts(mounted.Window));
        return reviewed;
    }

    private static async Task<Oracle.RowsObserved> ObserveMountedPathsAsync(MountedJourney mounted)
    {
        var list = Assert.Single(mounted.Window.GetVisualDescendants().OfType<ListBox>(), item =>
            item.IsEffectivelyVisible && AutomationProperties.GetAutomationId(item) == "NativeMaintenance.Paths");
        var scroll = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
        var expected = Oracle.ExpectedPaths();
        var observed = new List<Oracle.PathRow>(expected.Length);
        var offsets = new double[3];
        Assert.Equal(expected.Length, list.Items.Count);
        for (var index = 0; index < expected.Length; index++)
        {
            list.ScrollIntoView(index);
            ListBoxItem? visible = null;
            await mounted.Control.WaitAsync(() =>
            {
                visible = list.ContainerFromIndex(index) as ListBoxItem;
                return visible is { IsEffectivelyVisible: true } && visible.TranslatePoint(new(0, 0), scroll) is { } origin &&
                    origin.Y >= -1 && origin.Y + visible.Bounds.Height <= scroll.Viewport.Height + 1;
            });
            var row = visible!.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible)
                .Select(text => Assert.IsType<string>(text.Text)).ToArray();
            Assert.Equal(3, row.Length);
            var marker = row[0].Split(". ", 2);
            const string destinationPrefix = "Resulting path: ";
            Assert.StartsWith(destinationPrefix, row[2], StringComparison.Ordinal);
            observed.Add(new(int.Parse(marker[0], System.Globalization.CultureInfo.InvariantCulture), marker[1], row[1], row[2][destinationPrefix.Length..]));
            var part = index == 0 ? 0 : index == 9 ? 1 : index == 18 ? 2 : -1;
            if (part >= 0)
            {
                offsets[part] = scroll.Offset.Y;
                RemoteControlIntegrationTests.CaptureEvidence(mounted.Window, $"native-maintenance-move-19-paths-{part + 1}.png");
            }
        }
        return new([.. observed], offsets[0], offsets[1], offsets[2]);
    }

    /// <summary>Waits for the applied result while a reviewed move continues completing its approved file pairs.</summary>
    /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-organize-remove and TEST-NATIVELIBRARY-001#ac-mock-then-bind
    /// keep the existing stall limit for each observed advance before verifying the exact result and file effects.</remarks>
    private static async Task<(string Preview, string Action, string Heading, NativeMaintenanceResult Result)> ApplyMountedOperationAsync(
        MountedJourney mounted, string resultHeading, Oracle.PathRow[]? movePaths = null)
    {
        await mounted.Control.FindAsync("NativeMaintenance.Apply");
        var preview = Heading(mounted.Window)!;
        var action = MountedActionLabel(mounted.Window, "NativeMaintenance.Apply");
        await mounted.Control.ClickAsync("NativeMaintenance.Apply");

        bool IsApplied() => mounted.Native.MaintenanceResult?.Status == NativeMaintenanceStatus.Applied &&
            Heading(mounted.Window) == resultHeading;

        if (movePaths is not null)
        {
            int CountCompletedMoves() => movePaths.Count(path => File.Exists(mounted.Owner.PathOf(path.Destination)) &&
                !File.Exists(mounted.Owner.PathOf(path.Source)));

            var completed = CountCompletedMoves();
            while (completed < movePaths.Length && !IsApplied())
            {
                var previous = completed;
                await mounted.Control.WaitAsync(() => IsApplied() || (completed = CountCompletedMoves()) > previous);
            }
        }

        await mounted.Control.WaitAsync(IsApplied);
        await mounted.Control.FindAsync("NativeMaintenance.Done");
        return (preview, action, Heading(mounted.Window)!, Assert.IsType<NativeMaintenanceResult>(mounted.Native.MaintenanceResult));
    }

    private static string MountedActionLabel(Window window, string id) =>
        Assert.IsType<string>(Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible &&
            AutomationProperties.GetAutomationId(button) == id).Content);

    private static string[] MountedTexts(Window window) =>
        [.. Assert.Single(window.GetVisualDescendants().OfType<Border>(), border =>
            border.IsEffectivelyVisible && AutomationProperties.GetAutomationId(border) == "NativeMaintenance.Dialog")
            .GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible && block.Text is not null).Select(block => block.Text!)];

    private static Removal.Result ReadRenderedRemovalResult(Window window)
    {
        var values = MountedTexts(window);
        return new(ReadValue("Catalog record"), ReadValue("Audio file"), ReadValue("Audio effect"));

        string? ReadValue(string label)
        {
            var index = Array.IndexOf(values, label);
            return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
        }
    }

    private static async Task<string?> FileHashIfPresentAsync(Fixture owner, string relative) =>
        File.Exists(owner.PathOf(relative)) ? await owner.HashAsync(relative) : null;
}

