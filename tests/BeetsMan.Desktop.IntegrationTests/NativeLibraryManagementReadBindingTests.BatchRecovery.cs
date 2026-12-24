using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Recovers the same sorted native result after a real private batch stage rejects its previous selection token.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query, FR-LIBRARY-002#ac-batch-local and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeBatchStageReopensStaleSelectionWithoutReplayingTheAction()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync(enableRefresh: true);
        var services = new PresentationServices(fixture.Routes, new InlineQueryScheduler(), fixture.Context.OriginInstanceId);
        var owner = Guid.NewGuid();
        using var library = new LibraryViewModel(services, owner, new PlaybackPresentation(Guid.NewGuid()));
        library.Activate(owner);
        var initialMode = Accepted(await fixture.Routes.QueryAsync(new GetLibraryBatchMode(), fixture.Context, fixture.Token));
        var mode = Accepted(await fixture.Routes.SendAsync(new SetLibraryBatchMode(true, initialMode.Revision),
            new(fixture.Context, Guid.NewGuid()), fixture.Token));
        Assert.True(mode.IsEnabled);
        string[] criteria = ["artist:Cedar", "title+"];
        var sort = new CatalogSort(CatalogSortKey.Rating, Descending: true);
        var query = new OpenNativeMusicGrid(Guid.NewGuid(), fixture.Scope, NativeEntityKind.Item, [.. criteria], 2)
        {
            DisplaySort = sort
        };
        Assert.True(await library.NavigateNativeMusicGridAsync(query, fixture.Token));
        var original = Assert.IsType<MusicGridResult>(library.MusicResult);
        var target = Assert.Single(fixture.Mappings.Values, key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == 101).StableEntityId;
        var before = Accepted(await fixture.Routes.QueryAsync(new GetTrackRating(target), fixture.Context, fixture.Token));
        var pending = Accepted(await fixture.Routes.SendAsync(new SetTrackRating(target, before.TrackRevision, 4),
            new(fixture.Context, Guid.NewGuid()), fixture.Token));
        Assert.NotNull(pending.Stage);
        var callCount = fixture.Calls.Count;
        var request = new MusicGridSelectionInput(original.ResultId, [new(target)], []);
        var oldSelection = await library.ResolveMusicSelectionAsync(request, fixture.Token);
        var current = Assert.IsType<MusicGridResult>(library.MusicResult);
        var criteriaReadback = Assert.IsType<NativeMusicGridCriteria>(current.NativeQuery);
        var reopenedQueries = fixture.Calls.Skip(callCount).Count(call => call.Request.Operation == NativeWorkerOperation.Query);
        var selected = Assert.IsType<MusicGridSelection>(await library.ResolveMusicSelectionAsync(request with { ResultId = current.ResultId },
            fixture.Token));
        NativeBatchGridRecoveryAssertions.Verify(new(original.SurfaceId, original.ResultId, current.SurfaceId, current.ResultId,
            [.. criteriaReadback.Terms], criteriaReadback.DisplaySort, reopenedQueries, oldSelection?.Rows.Single().Key.CatalogId,
            selected.ResultId, Assert.Single(selected.Rows).Key.CatalogId), criteria, sort, target);
    }
}
