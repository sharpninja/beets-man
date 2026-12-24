using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks scoped persisted identities independently of a concrete repository.</summary>
/// <remarks>2026-12-05: Share TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-SETTINGS-002#ac-ui-whitespace-desktop and ac-fluent-settings-desktop.</remarks>
internal static class NativeReplicaMappingAssertions
{
    internal sealed record Occurrence(Guid Entry, Guid Track, Guid? AlbumContext);
    internal sealed record Lookup(string Library, string LocalCatalog, string Kind, Guid Stable, long Native);
    internal sealed record ResolveDraftObservation(string? Library, string? LocalCatalog, Guid? Playlist,
        Occurrence[] Stored, Lookup[] Lookups, bool Unresolved);

    internal static void RetainsDraftScope(ResolveDraftObservation actual, string? library, string? catalog,
        Occurrence[] expected, Lookup[] lookups)
    {
        Assert.Null(actual.Playlist);
        Assert.True(actual.Stored.SequenceEqual(expected), "Draft rows must preserve the original occurrence and the optional album context.");
        Assert.True(actual.Library == library && actual.LocalCatalog == catalog, "Draft reopen must use its recorded native catalog binding.");
        Assert.Equal(library is null, actual.Unresolved);
        Assert.True(actual.Lookups.SequenceEqual(lookups), "Resolve the scoped Item and separate Album, and leave unresolved drafts intact.");
    }

    internal sealed record RatingIntent(Guid Track, Guid Operation, int? Rating, int NativeRevision, string State);
    internal sealed record RatingScope(Guid Library, Guid LocalCatalog, Guid Track);
    internal sealed record RatingReview(Guid? Approval, string Outcome);
    internal sealed record AcceptedRating(RatingScope Key, Guid Receipt, int? Value, int NativeRevision);

    /// <summary>Describes the independently reopened pieces of one rating transaction.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories requires the rating, mapping revision, receipt and applicable host feed position together.</remarks>
    internal sealed record RatingOwnerObservation(AcceptedRating? Rating, int? MappedRevision, RatingIntent? Receipt, long? FeedPosition);

    /// <summary>Asserts exact rating readback across interruption, commit and unrelated destination keys.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and TR-RECORDS-ARCH-001#ac-litedb-repositories share the rating owner witness.</remarks>
    internal static void RetainsScopedRatingTransaction(RatingOwnerObservation interrupted, RatingOwnerObservation committed,
        AcceptedRating? otherAfter, AcceptedRating otherBefore, RatingOwnerObservation expected)
    {
        Assert.Equal(new RatingOwnerObservation(null, null, null, null), interrupted);
        Assert.True(otherAfter == otherBefore, "A migrated rating must preserve an unrelated accepted key.");
        Assert.True(committed == expected, "A committed rating must retain scoped value, mapped revision, receipt and host feed position.");
    }

    internal sealed record RatingMigrationObservation(RatingIntent[] AcceptedAfterRestart, string[] Readbacks, int AppliedEffects,
        string[] UnresolvedChoices, int[] OriginalRatings, string[] CatalogAndMediaAfter, int Publications,
        AcceptedRating? Current, bool DeniedWrites, bool StaleAfterApprovalRejected, bool DestinationConflictRejected);

    internal static void RetainsRatingAuthority(RatingMigrationObservation actual, RatingIntent[] expected,
        int[] originalRatings, string[] originalBytes, RatingScope key)
    {
        Assert.True(actual.StaleAfterApprovalRejected, "Prepared review must refuse native revision changes after approval.");
        Assert.True(actual.AcceptedAfterRestart.SequenceEqual(expected), "Persist the exact mapped item, operation, native revision and accepted value or clear.");
        Assert.True(actual.AppliedEffects == 2, "Interrupted migration and retry must retain one effect per operation.");
        Assert.True(actual.DestinationConflictRejected, "Prepared migration must preserve a destination changed after the review.");
        Assert.Equal(["same-destination", "already-applied", "readback-complete"], actual.Readbacks);
        Assert.Equal(["conflicting-destination", "ambiguous-native-item", "stale-review", "canceled"], actual.UnresolvedChoices);
        Assert.Equal(originalRatings, actual.OriginalRatings);
        Assert.Equal(originalBytes, actual.CatalogAndMediaAfter);
        Assert.Equal(0, actual.Publications);
        Assert.True(actual.DeniedWrites, "Stale, conflicting, ambiguous and canceled reviews must not write any rating.");
        Assert.Equal(new AcceptedRating(key, expected[^1].Operation, null, expected[^1].NativeRevision), actual.Current);
    }

    internal sealed record SettingCard(string Category, string Value, bool Available, bool Focusable);
    internal sealed record LibrarySetting(string Catalog, string ImportMode, bool Artwork);
    internal sealed record ActionBounds(string AutomationId, double Left, double Width, double Viewport)
    {
        internal bool Fits => Left >= 0 && Width > 0 && Left + Width <= Viewport;
    }
    internal sealed record SettingsObservation(SettingCard[] BeforeResize, SettingCard[] AfterResize,
        string Whitespace, bool RequiresWait, string Theme, int Width,
        LibrarySetting Inherited, LibrarySetting DraftAfterResize, LibrarySetting Reopened,
        int WritesBeforeDecision, LibrarySetting[] Writes, bool ActionsVisible, bool BusyReleased, string Focus,
        bool HostPreserved, double CardPadding, bool ResetCanceled, bool Expanded, string CancelFocus,
        string MountedDensity, string ReopenedDensity, double PaddingAfterCanceledReset, ActionBounds[] ActionsBefore,
        ActionBounds[] ActionsAfter, double[] DensityTransitions, bool StaleDensityRejected);

    internal static void RetainsAdaptiveSettings(SettingsObservation actual, SettingCard[] expected, string theme, int width, bool apply)
    {
        Assert.Equal(expected, actual.BeforeResize);
        Assert.True(expected.SequenceEqual(actual.AfterResize), "Adaptive Settings must preserve each changed card's value, availability and focus target.");
        Assert.Equal((theme, width), (actual.Theme, actual.Width));
        Assert.Equal("Spacious", actual.Whitespace);
        Assert.True(actual.RequiresWait && actual.BusyReleased, "A logically blocked Settings scope must retain its busy feedback and restore its commands.");
        Assert.True(actual.ActionsVisible, "The resized Library card must keep both actions visible.");
        Assert.Equal("Settings.Library.ApplyOverride", actual.Focus);
        Assert.Equal("Settings.Library.CancelOverride", actual.CancelFocus);
        Assert.True(actual.Expanded, "The review expander must stay open during resize.");
        Assert.True(actual.ActionsBefore.Length == 2 && actual.ActionsAfter.Length == 2 &&
            actual.ActionsBefore.Concat(actual.ActionsAfter).All(action => action.Fits),
            "Both review actions must remain horizontally inside the Library viewport.");
        Assert.Equal(actual.ActionsBefore.Select(action => action.AutomationId), actual.ActionsAfter.Select(action => action.AutomationId));
        Assert.True(actual.StaleDensityRejected && actual.DensityTransitions.SequenceEqual([20d, 16d, 16d, 20d]),
            "Accepted preferences must publish spacing to the mounted Library card, preserving its value after a stale response.");
        Assert.True(actual.HostPreserved && actual.ResetCanceled, "Local settings and a canceled reset must preserve the registered host preference.");
        Assert.Equal(("Spacious", "Spacious", 20d, 20d),
            (actual.MountedDensity, actual.ReopenedDensity, actual.CardPadding, actual.PaddingAfterCanceledReset));
        var inherited = new LibrarySetting("original-catalog", "Copy", true);
        var proposed = inherited with { ImportMode = "In place" };
        Assert.Equal(inherited, actual.Inherited);
        Assert.True(actual.DraftAfterResize == proposed, "Resize must preserve the proposed mode and artwork on the same catalog.");
        Assert.True(actual.WritesBeforeDecision == 0, "Resizing a proposal must never write before Apply.");
        Assert.True(actual.Reopened == (apply ? proposed : inherited), "Reopen must reflect the Apply or Cancel decision on the same catalog.");
        Assert.Equal(apply ? [proposed] : [], actual.Writes);
    }

    internal sealed record CollectionShape(string Symbol, string Role, string Name, string Key,
        string[] Fields, string[] References);

    internal static void MatchesReplicaMapper(CollectionShape[] actual, CollectionShape[] expected)
    {
        Assert.Equal(expected.Length, actual.Length);
        foreach (var specification in expected)
        {
            var observed = Assert.Single(actual, shape => shape.Symbol == specification.Symbol);
            Assert.True((observed.Role, observed.Name) == (specification.Role, specification.Name), "The mapper role and collection must match the C4 inventory.");
            Assert.True(observed.Key == specification.Key, "Persist the compound document key in its approved order.");
            Assert.True(observed.Fields.Order(StringComparer.Ordinal).SequenceEqual(specification.Fields.Order(StringComparer.Ordinal)),
                "Persist the exact scoped BSON fields.");
            Assert.True(observed.References.Order(StringComparer.Ordinal).SequenceEqual(specification.References.Order(StringComparer.Ordinal)),
                "The mapper's outbound relationships must match their scoped C4 keys.");
        }
    }
}
