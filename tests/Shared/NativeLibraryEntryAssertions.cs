using Xunit;

namespace BeetsMan.Testing;

/// <summary>Observations that can come from a native-profile fake or from the same workflow on a desktop.</summary>
/// <remarks>2026-12-05: Share TEST-NATIVELIBRARY-001#ac-mock-then-bind and FR-LIBRARY-001#ac-browse and ac-offline across providers.</remarks>
internal static class NativeLibraryEntryAssertions
{
    internal sealed record CatalogIdentity(Guid Library, Guid LocalCatalog);

    internal sealed record CatalogFiles(string Configuration, string Database, string[] Media);

    /// <summary>Records the actual configured result observed at the native owner.</summary>
    /// <remarks>2026-12-05: Observe effective configuration for TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-NATIVELIBRARY-001#ac-effective-config.</remarks>
    internal sealed record NativeConfigurationEffect(string PathRule, string ImportMode, string Provider);

    /// <summary>Represents the catalog row together with its last configured write when present.</summary>
    /// <remarks>2026-12-05: Capture the owning row after dispatch under TR-NATIVELIBRARY-ARCH-001#ac-contract.</remarks>
    internal sealed record NativeItem(int Id, int? Album, string RelativePath, string Artist, string Title, string Genre,
        NativeConfigurationEffect? ConfiguredWrite = null);

    internal sealed record OpenObservation(CatalogIdentity Identity, int[] Albums, NativeItem[] Items,
        CatalogFiles Before, CatalogFiles After, string[] NativeWrites, string[] AppStoredNativeRows);

    internal static void OpensWithoutWrites(OpenObservation actual, CatalogIdentity expectedIdentity,
        int[] existingAlbums, NativeItem[] existingItems)
    {
        Assert.Equal(expectedIdentity, actual.Identity);
        Assert.Equal(existingAlbums, actual.Albums);
        Assert.True(existingItems.SequenceEqual(actual.Items), "Open must return all native items, including singleton tracks.");
        Assert.Equal(actual.Before.Configuration, actual.After.Configuration);
        Assert.True(actual.Before.Database == actual.After.Database, "Opening must preserve the native catalog bytes.");
        Assert.Equal(actual.Before.Media, actual.After.Media);
        Assert.Empty(actual.NativeWrites);
        Assert.True(actual.AppStoredNativeRows.Length == 0, "LiteDB must not store a duplicate native catalog.");
    }

    internal sealed record EffectiveOptions(string[] Includes, string MusicRoot, string PathRule, string ImportMode, string Provider);
    internal sealed record ConfigurationReview(Guid Token, CatalogIdentity Catalog, int Revision, EffectiveOptions? Displayed);
    internal sealed record NativeWrite(string Route, CatalogIdentity Catalog, int Item, int Revision, EffectiveOptions Options);
    internal sealed record ConfigurationObservation(EffectiveOptions Effective, CatalogIdentity Catalog,
        string[] Activity, NativeWrite[] Writes, bool CanceledWrite, bool PrematureWrite, ConfigurationReview Review, NativeWrite DefaultWrite,
        NativeItem Before, NativeItem After, NativeItem DefaultApplied, string[] AppBefore, string[] AppAfter, int NativeRowsInAppOwner);

    /// <summary>Checks the scoped sender observations and the persisted effects of ordinary and reviewed writes.</summary>
    /// <remarks>2026-12-05: Require actual owner effects for TR-NATIVELIBRARY-ARCH-001#ac-contract and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
    internal static void UsesEffectiveOptions(ConfigurationObservation actual, EffectiveOptions baseline,
        EffectiveOptions expectedWriteOptions, CatalogIdentity catalog, string route, int item,
        string expectedOrdinaryPath, string expectedReviewedPath)
    {
        Assert.True(baseline.Includes.SequenceEqual(actual.Effective.Includes), "Resolve includes in effective precedence order.");
        Assert.True(actual.Effective == baseline || actual.Effective with { Includes = baseline.Includes } == baseline,
            "Retain the effective options before a reviewed override.");
        Assert.Equal(catalog, actual.Catalog);
        Assert.True(!actual.CanceledWrite && !actual.PrematureWrite &&
            actual.Activity.SequenceEqual(["options-read", "override-visible", "override-visible", "approved", "native-write"]),
            "A supported override must be visible and approved before the write.");
        var write = Assert.Single(actual.Writes);
        Assert.Equal((route, catalog, item), (write.Route, write.Catalog, write.Item));
        Assert.True(actual.Review.Catalog == catalog && actual.Review.Revision == write.Revision &&
            actual.Review.Displayed is { } preview && preview.Includes.SequenceEqual(expectedWriteOptions.Includes) &&
            preview with { Includes = expectedWriteOptions.Includes } == expectedWriteOptions,
            "The displayed review must name the exact catalog, revision and effective options before approval.");
        Assert.Equal(expectedWriteOptions.Includes, write.Options.Includes);
        Assert.True(write.Options with { Includes = expectedWriteOptions.Includes } == expectedWriteOptions,
            "Write must use the effective path, import and provider options for the selected catalog.");
        var normal = actual.DefaultWrite;
        Assert.Equal((route, catalog, item, write.Revision), (normal.Route, normal.Catalog, normal.Item, normal.Revision));
        Assert.True(normal.Options.Includes.SequenceEqual(baseline.Includes) &&
            normal.Options with { Includes = baseline.Includes } == baseline, "The normal path must use the resolved defaults.");
        Assert.True(actual.DefaultApplied == actual.Before with
            { Title = "Reviewed native title", RelativePath = expectedOrdinaryPath, ConfiguredWrite = new(baseline.PathRule, baseline.ImportMode, baseline.Provider) },
            "The ordinary native effect must use configured options.");
        Assert.Equal(actual.Before with
            { Title = "Reviewed native title", RelativePath = expectedReviewedPath, ConfiguredWrite = new(expectedWriteOptions.PathRule, expectedWriteOptions.ImportMode, expectedWriteOptions.Provider) }, actual.After);
        Assert.Equal(actual.AppBefore, actual.AppAfter);
        Assert.Equal(0, actual.NativeRowsInAppOwner);
    }

    internal sealed record LegacyReference(string Kind, int LegacyId, int? ChosenNativeId, int? Rating, string State);
    internal sealed record LegacyReview(Guid Token, CatalogIdentity Catalog, LegacyReference[] Proposed, LegacyReference[] Unresolved);
    internal sealed record LegacyMigrationObservation(bool SelectRequired, LegacyReference[] BeforeApproval,
        LegacyReference[] Accepted, LegacyReference[] Unresolved, LegacyReference[] OriginalAfter, int PublicationCount,
        LegacyReview Display, bool ChangedCatalogRejected, bool DestinationOwnersPreserved);

    /// <summary>Verifies exact reviewed mappings, unresolved values and both retained owners after an invalidated review.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TEST-NATIVELIBRARY-001#ac-mock-then-bind reject a stale approval or any unowned change.</remarks>
    /// <param name="actual">The independent review and durable owner observations.</param>
    /// <param name="original">The original legacy records that must remain intact.</param>
    /// <param name="accepted">The exact approved mapping results.</param>
    /// <param name="unresolved">The legacy records that could not be mapped safely.</param>
    internal static void MigratesOnlyReviewedReferences(LegacyMigrationObservation actual, LegacyReference[] original,
        LegacyReference[] accepted, LegacyReference[] unresolved)
    {
        Assert.True(actual.SelectRequired, "A folder-index profile must prompt for native selection.");
        Assert.True(actual.BeforeApproval.Length == 0, "Unreviewed app references must not migrate.");
        Assert.Equal(original, actual.OriginalAfter);
        Assert.True(accepted.SequenceEqual(actual.Accepted), "Migrate only the exact approved unique references and rating values.");
        Assert.True(unresolved.SequenceEqual(actual.Unresolved), "Unresolved references must keep their legacy identities and values.");
        Assert.True(accepted.SequenceEqual(actual.Display.Proposed) && unresolved.SequenceEqual(actual.Display.Unresolved),
            "The migration review must display every proposed and unresolved reference.");
        Assert.True(actual.ChangedCatalogRejected, "The reviewed migration must reject a changed catalog.");
        Assert.True(actual.DestinationOwnersPreserved, "Rejected review must preserve both catalog owners.");
        Assert.Equal(0, actual.PublicationCount);
    }

    internal sealed record ActionContrast(double Normal, double Hover, double Pressed);
    internal sealed record StartupLocations(string Configuration, string Database, string Music);
    internal sealed record SetupObservation(string Theme, string Route, string? RecoveryCode,
        string Brand, bool IconVisible, Uri Repository, ActionContrast Action, int CatalogWrites, bool WaitPointer, Uri[] BrowserRequests,
        CatalogIdentity? ActiveCatalog);

    internal static void PreservesStartup(SetupObservation splash, SetupObservation actual, SetupObservation completed,
        string theme, string route, string? recoveryCode, CatalogIdentity validated, StartupLocations[] requested,
        StartupLocations[] observed, SetupObservation? retry, SetupObservation? retryPending, string retryRecoveryCode = "catalog-unavailable")
    {
        Assert.True((theme, route, recoveryCode) == (actual.Theme, actual.Route, actual.RecoveryCode),
            "Startup must route to the themed destination and show its exact recovery state.");
        Assert.Equal("splash", splash.Route);
        Assert.True(splash.Brand == "Beets Man" && splash.IconVisible && splash.Repository == actual.Repository,
            "The initial splash must carry brand, icon and repository link.");
        Assert.Equal("Beets Man", actual.Brand);
        Assert.True(actual.IconVisible, "Startup must show the application icon.");
        Assert.Equal(new Uri("https://github.com/sharpninja/beets-man"), actual.Repository);
        Assert.True(splash.BrowserRequests.SequenceEqual([splash.Repository]), "The repository action must dispatch the exact URL once.");
        Assert.True(actual.Action.Normal >= 4.5 && actual.Action.Hover >= 4.5 && actual.Action.Pressed >= 4.5,
            "The setup action must be legible in normal, hover and pressed states.");
        Assert.True(splash.WaitPointer && !actual.WaitPointer && !completed.WaitPointer,
            "Setup must show the system wait pointer only while interaction is blocked.");
        Assert.Equal("workspace", completed.Route);
        Assert.Equal(validated, completed.ActiveCatalog);
        Assert.True(requested.SequenceEqual(observed), "Every selected startup location must reach the current native owner in order.");
        if (retry is not null)
        {
            Assert.True(retryPending?.WaitPointer == true, "Repair validation must show the wait pointer while blocked.");
            Assert.True(!retry.WaitPointer, "Repair must release the wait pointer when the result is available.");
            Assert.True((retry.Route, retry.RecoveryCode) == ("repair", retryRecoveryCode),
                "A failed Browse must stay in repair and show the cause.");
            Assert.Null(retry.ActiveCatalog);
        }
        Assert.True(splash.CatalogWrites == 0 && actual.CatalogWrites == 0 && completed.CatalogWrites == 0,
            "Startup and repair must keep setup read-only.");
    }

    internal sealed record PlaylistOccurrence(int OccurrenceId, int NativeTrack);
    internal sealed record PlaybackRequest(int Item, string? RelativePath, bool Started);
    internal sealed record PlayerDispatch(CatalogIdentity Catalog, int Item, string AbsolutePath);
    internal sealed record CatalogMediaState(int Item, string State);
    internal sealed record BrowseObservation(string[] Artists, int[] Albums, int[] Tracks,
        string[] Playlists, PlaylistOccurrence[] PlaylistEntries, int[] Search, PlaybackRequest[] PlaybackActions,
        CatalogIdentity Catalog, PlayerDispatch[] Dispatches);

    internal static void PreservesBrowse(BrowseObservation actual, CatalogIdentity expected, int[] tracks,
        PlaylistOccurrence[] entries, int[] search, PlaybackRequest[] playback, PlayerDispatch[] dispatches)
    {
        Assert.Equal(expected, actual.Catalog);
        Assert.True(tracks.SequenceEqual(actual.Tracks), "Browse must preserve the complete native catalog, including singletons.");
        Assert.Equal(["Cedar", "Juniper"], actual.Artists);
        Assert.Equal([21], actual.Albums);
        Assert.Equal(["Driving"], actual.Playlists);
        Assert.True(entries.SequenceEqual(actual.PlaylistEntries),
            "Saved playlists must preserve repeated entries and their distinct occurrence IDs in order.");
        Assert.Equal(search, actual.Search);
        Assert.True(playback.SequenceEqual(actual.PlaybackActions), "Only playable tracks in the selected catalog may start playback.");
        Assert.True(dispatches.SequenceEqual(actual.Dispatches), "Playback dispatch must reach the player for the exact scoped file.");
    }

    internal sealed record OfflineObservation(CatalogIdentity Catalog, int[] CachedItems, int[] PlayableItems,
        int[] PendingItems, int HostRequests, int PeerReads, int LocalWrites, PlaybackRequest[] PlaybackActions, PlayerDispatch[] Dispatches);

    internal static void PreservesOfflineBehavior(OfflineObservation actual, CatalogIdentity catalog, int present, int pending, string localFile)
    {
        Assert.Equal(catalog, actual.Catalog);
        Assert.True(actual.PlayableItems.SequenceEqual([present]), "Only verified in-scope audio may be playable offline.");
        Assert.True(actual.PendingItems.SequenceEqual([pending]), "Pending media must remain visible but unavailable for playback.");
        Assert.Equal([pending, present], actual.CachedItems);
        Assert.True(actual.HostRequests == 0 && actual.PeerReads == 0, "Offline catalog must stay local.");
        Assert.Equal(0, actual.LocalWrites);
        Assert.Equal([new(present, "single.flac", true), new(pending, null, false), new(91, null, false)], actual.PlaybackActions);
        Assert.True(actual.Dispatches.SequenceEqual([new(catalog, present, localFile)]),
            "Offline playback dispatch must use the exact verified local root.");
    }
}
