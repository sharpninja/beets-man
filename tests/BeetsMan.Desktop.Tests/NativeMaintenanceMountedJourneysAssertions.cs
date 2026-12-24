using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies mounted native maintenance and file-to-catalog journeys with independent catalog and file witnesses.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and ac-native-update-write, TEST-NATIVELIBRARY-001#ac-mock-then-bind, use case 20029.</remarks>
internal static class NativeMaintenanceMountedJourneysAssertions
{
    internal const string PathGuard = "The mounted path list must show every approved pair in order across its viewports.";
    internal const string SelectionGuard = "The narrowed approval must contain Night Drive alone without changing the full selection.";
    internal const string StockGuard = "Only the approved native identity and path may be changed.";
    internal const string MediaGuard = "The operation must preserve exactly the approved media bytes and untouched files.";
    internal const string DirectionGuard = "The mounted file-to-catalog review and result must identify the source and approved catalog values.";
    internal const string TagGuard = "File-to-catalog updates only the selected stock field and never changes the embedded file.";
    internal const string EmbeddedGenre = "Indie Folk";

    internal sealed record PathRow(int Position, string Title, string Source, string Destination);
    internal sealed record RowsObserved(PathRow[] Rows, double FirstOffset, double MiddleOffset, double LastOffset);
    internal sealed record PathEffect(long NativeKey, string? CatalogPath, string? SourceHash, string? DestinationHash);
    internal sealed record OperationObserved(string Preview, string ApplyAction, string Result, Guid[] Verified, PathEffect[] Records,
        string OccupiedHash, string UnrelatedHash);
    internal sealed record TagObserved(string Preview, string Action, string Result, string Source, string RenderedChange,
        long NativeKey, string CatalogBefore, string CatalogAfter, string FileBefore, string FileAfter, string UnrelatedBefore,
        string UnrelatedAfter, long OtherFieldsChanged);

    internal static PathRow[] ExpectedPaths() => [.. NativeBulkMaintenanceScenario.Filtered.Select((track, index) =>
        new PathRow(index + 1, track.Title, track.Path,
            index == 0 ? NativeBulkMaintenanceScenario.KeepBothNight : $"Organized/{track.Album}/{track.Number:00} {track.Title}.flac"))];

    internal static void VerifyPaths(RowsObserved actual)
    {
        Assert.True(actual.Rows.SequenceEqual(ExpectedPaths()) && actual.FirstOffset >= 0 &&
            actual.MiddleOffset > actual.FirstOffset && actual.LastOffset > actual.MiddleOffset, PathGuard);
    }

    internal static void VerifyNarrowed(Guid[] narrowed, IReadOnlyList<Guid> full)
    {
        var expected = NativeBulkMaintenanceScenario.Filtered;
        Assert.True(narrowed.SequenceEqual([expected[0].Id]) && full.SequenceEqual(expected.Select(track => track.Id)), SelectionGuard);
    }

    internal static void VerifyOperation(OperationObserved expected, OperationObserved actual)
    {
        Assert.True((expected.Preview, expected.ApplyAction, expected.Result) == (actual.Preview, actual.ApplyAction, actual.Result) &&
            expected.Verified.SequenceEqual(actual.Verified) &&
            expected.Records.Select(record => (record.NativeKey, record.CatalogPath)).SequenceEqual(
                actual.Records.Select(record => (record.NativeKey, record.CatalogPath))), StockGuard);
        Assert.True(expected.Records.Select(record => (record.SourceHash, record.DestinationHash)).SequenceEqual(
                actual.Records.Select(record => (record.SourceHash, record.DestinationHash))) &&
            expected.OccupiedHash == actual.OccupiedHash && expected.UnrelatedHash == actual.UnrelatedHash, MediaGuard);
    }

    internal static void VerifyReadTags(TagObserved expected, TagObserved actual)
    {
        Assert.True((expected.Preview, expected.Action, expected.Result, expected.Source, expected.RenderedChange) ==
            (actual.Preview, actual.Action, actual.Result, actual.Source, actual.RenderedChange), DirectionGuard);
        Assert.True((expected.NativeKey, expected.CatalogBefore, expected.CatalogAfter) ==
            (actual.NativeKey, actual.CatalogBefore, actual.CatalogAfter) && expected.FileBefore == actual.FileBefore &&
            actual.FileBefore == actual.FileAfter && expected.UnrelatedBefore == actual.UnrelatedBefore &&
            actual.UnrelatedBefore == actual.UnrelatedAfter && actual.OtherFieldsChanged == 0, TagGuard);
    }
}
