using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the exact accepted dataset retained by a pending or failed Library navigation.</summary>
/// <remarks>2026-12-15: FR-DESKTOPNAV-001#ac-latest-navigation, FR-LIBRARY-001#ac-browse and FR-NATIVELIBRARY-001#ac-native-query keep foreign rows outside the active result.</remarks>
internal static class RetainedMusicDatasetAssertions
{
    private static readonly Guid FirstResult = Guid.Parse("d45a0000-0000-0000-0000-000000000001");
    private static readonly Guid SecondResult = Guid.Parse("d45a0000-0000-0000-0000-000000000002");
    private static readonly Guid RecoveredResult = Guid.Parse("d45a0000-0000-0000-0000-000000000003");
    internal const string FailureCode = "grid-unavailable";

    internal static void VerifyEntitySchema(bool schemaChanged, string? actual, string expected)
    {
        Assert.True(schemaChanged, "The grouped grid must accept the entity column schema.");
        Assert.True(actual == expected, "The entity list must expose its own columns.");
    }

    internal static (Dataset First, Dataset Second) Cases(string scenario)
    {
        var a = Guid.Parse("d45b0000-0000-0000-0000-000000000001");
        var b = Guid.Parse("d45b0000-0000-0000-0000-000000000002");
        var owner = new NativeCatalogScope(a, b, 7);
        var native = new Dataset(CatalogCategory.Tracks, new(), owner, ["artist:Cedar", "title+"]);
        return scenario switch
        {
            "artist" => (new(CatalogCategory.Albums, new(ArtistId: a)), new(CatalogCategory.Albums, new(ArtistId: b))),
            "album" => (new(CatalogCategory.Tracks, new(AlbumId: a)), new(CatalogCategory.Tracks, new(AlbumId: b))),
            "text" => (new(CatalogCategory.Search, new(Text: "Cedar")), new(CatalogCategory.Search, new(Text: "Birch"))),
            "native terms" => (native, native with { Terms = ["artist:Birch", "title+"] }),
            "native order" => (native, native with { Terms = ["title+", "artist:Cedar"] }),
            "native owner" => (native, native with { Owner = owner with { BindingRevision = 8 } }),
            "native versus browse" => (native, new(CatalogCategory.Tracks, new())),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
    }

    internal static void Verify((Dataset First, Dataset Second) paths, Observation observation)
    {
        var expected = Expected(paths);
        Assert.Equal(expected.First, observation.First);
        Assert.True(observation.PendingUnseen == expected.PendingUnseen, "A new dataset must open without unrelated rows.");
        Assert.True(observation.FailedUnseen == expected.FailedUnseen, "A failed unseen dataset must remain empty.");
        Assert.Equal(expected.Second, observation.Second);
        Assert.True(observation.RevisitingPrior == expected.RevisitingPrior, "Revisiting a different last-successful dataset must start empty.");
        Assert.True(observation.Returning.Result == expected.Returning.Result && observation.Returning.Row == expected.Returning.Row,
            "A sort must retain the accepted rows of the exact dataset.");
        Assert.True(!observation.Returning.Actionable && !observation.Returning.Selectable, "A retained result must not allow grid actions.");
        Assert.True(observation.AfterLate == expected.AfterLate, "A superseded result must not replace the retained dataset.");
        Assert.Equal(expected.FailedReturning, observation.FailedReturning);
        Assert.True(observation.ExactRetry, "Retry must resubmit the exact current request.");
        Assert.Equal(expected.Recovered, observation.Recovered);
        Assert.True(observation.LoggedFailures.SequenceEqual(expected.LoggedFailures, StringComparer.Ordinal),
            "The current failures must be logged once in their destinations.");
    }

    internal static (Guid Result, string Title) Result(int order) => order switch
    {
        0 => (FirstResult, "Accepted first dataset"),
        1 => (SecondResult, "Accepted second dataset"),
        2 => (RecoveredResult, "Recovered current dataset"),
        _ => throw new ArgumentOutOfRangeException(nameof(order))
    };

    internal static Observation Expected((Dataset First, Dataset Second) paths)
    {
        Projection Resolved(int order)
        {
            var row = Result(order);
            return new(row.Result, row.Title, true, true, null);
        }

        var accepted = Resolved(1);
        var retained = accepted with { Actionable = false, Selectable = false };
        var unseen = new Projection(null, null, false, false, null);
        return new(Resolved(0), unseen, unseen with { Failure = FailureCode }, accepted, unseen, retained, retained,
            retained with { Failure = FailureCode }, true, Resolved(2), [paths.Second.LogDestination, paths.Second.LogDestination]);
    }

    internal sealed record Dataset(CatalogCategory Category, CatalogFilter Filter, NativeCatalogScope? Owner = null,
        ImmutableArray<string> Terms = default)
    {
        internal string LogDestination => Owner is null ? Category.ToString() : nameof(OpenNativeMusicGrid);
    }

    internal sealed record Projection(Guid? Result, string? Row, bool Actionable, bool Selectable, string? Failure);
    internal sealed record Observation(Projection First, Projection PendingUnseen, Projection FailedUnseen, Projection Second,
        Projection RevisitingPrior, Projection Returning, Projection AfterLate, Projection FailedReturning, bool ExactRetry,
        Projection Recovered, string[] LoggedFailures);
}
