using Xunit;
using Import = BeetsMan.Testing.NativeImportModeAssertions;

namespace BeetsMan.Testing;

/// <summary>Checks the rendered mixed intake and exact archive-only repair against independent native and file reads.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind verify the approved archive result in use case 20029.</remarks>
internal static class NativeMixedArchiveMountAssertions
{
    internal sealed record ResultRow(string Source, string Outcome, string Detail);
    internal sealed record MemberRow(string Name, string Destination);

    internal static void VerifyDuplicateMarker(bool explicitlyApproved, bool? storedMarker, bool reopenedMarker, string caption)
    {
        Assert.True(storedMarker == (explicitlyApproved ? true : null),
            "[duplicate-marker-persistence] Only the approved explicit duplicate skip has a persisted marker.");
        Assert.True(reopenedMarker == explicitlyApproved,
            "[duplicate-marker-readback] An absent duplicate marker reopens as false.");
        Assert.True(caption == (explicitlyApproved ? "Skipped" : "Duplicate kept"),
            "[duplicate-marker-caption] The explicit skip and generic duplicate have distinct captions.");
    }

    internal static void VerifyFirstResult(ResultRow[] rows)
    {
        Assert.Equal(new[] { "Open Water", "Winter Signals", "archive.zip", "northbound.flac" }, rows.Select(row => row.Source));
        Assert.True(rows[1].Outcome == "Skipped", "[explicit-duplicate-skip-label] The approved duplicate choice must display Skipped.");
        Assert.Equal(new[] { "Imported", "Skipped", "Failed", "Retagged" }, rows.Select(row => row.Outcome));
        Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Detail)));
    }

    internal static void VerifyOnlyTwoRenderedMembers(MemberRow[] rows)
    {
        MemberRow[] expected =
        [
            new(Import.ZipMember1, Import.ZipTarget1["library/".Length..]),
            new(Import.ZipMember2, Import.ZipTarget2["library/".Length..])
        ];
        Assert.True(expected.SequenceEqual(rows), "[archive-rendered-scope] Review must show both exact archive members and no earlier source.");
    }

    internal static void VerifyCombinedResult(ResultRow[] first, ResultRow[] combined, string heading)
    {
        VerifyFirstResult(first);
        Assert.Equal("Retry complete", heading);
        Assert.True(first.Select(row => row.Source).SequenceEqual(combined.Select(row => row.Source)),
            "[combined-order] The combined result must retain the original source order.");
        Assert.True(first.Where(row => row.Source != "archive.zip").SequenceEqual(combined.Where(row => row.Source != "archive.zip")),
            "[prior-mounted-outcomes] The earlier rendered Imported, Skipped and Retagged results must stay intact.");
        Assert.True(combined[2].Outcome == "Imported" && combined[2].Detail.Contains("2 tracks added", StringComparison.Ordinal),
            "[archive-mounted-import] The repaired archive must show exactly two imported tracks.");
    }

    internal static void VerifyNativeAndFiles(Import.State failed, Import.State repaired, Import.State reviewed, Import.State imported,
        Import.Result[] before, Import.Result[] combined, Import.State afterClose)
    {
        Import.VerifyRepairedArchive(failed, repaired);
        Import.VerifyUnchanged(repaired, reviewed);
        Assert.True(before[1].Disposition == Import.Status.Duplicate && before[1].ItemKeys is { Length: 1 },
            "[native-duplicate-owner] Skipping the duplicate must retain its exact existing stock item.");
        Assert.True(repaired.Catalog.All(item => imported.Catalog.Contains(item)),
            "[prior-native-records] Retrying the archive must preserve every prior stock Item.");
        Assert.True(repaired.Files.All(file => imported.Files.Contains(file)),
            "[prior-local-bytes] Retrying the archive must preserve every prior local file.");
        Import.VerifyArchiveRetry(repaired, imported, before, combined, afterClose);
    }
}
