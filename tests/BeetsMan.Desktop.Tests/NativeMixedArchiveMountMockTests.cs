using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using Import = BeetsMan.Testing.NativeImportModeAssertions;
using Mount = BeetsMan.Testing.NativeMixedArchiveMountAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the same mixed archive observations before binding the oracle to real mounted controls.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
public sealed class NativeMixedArchiveMountMockTests
{
    [Theory]
    [InlineData(true, true, true, "Skipped", null)]
    [InlineData(false, null, false, "Duplicate kept", null)]
    [InlineData(true, null, true, "Skipped", "duplicate-marker-persistence")]
    [InlineData(false, true, true, "Skipped", "duplicate-marker-persistence")]
    [InlineData(false, null, true, "Skipped", "duplicate-marker-readback")]
    [InlineData(true, true, false, "Duplicate kept", "duplicate-marker-readback")]
    [InlineData(true, true, true, "Duplicate kept", "duplicate-marker-caption")]
    [InlineData(false, null, false, "Skipped", "duplicate-marker-caption")]
    public void OnlyExplicitApprovedDuplicateSkipPreservesItsCaptionAfterReadback(bool approvedSkip, bool? written, bool reopened,
        string caption, string? rejection)
    {
        // This independently authored store input represents the prior format and the optional revision of the same result.
        using var payload = JsonDocument.Parse(written is true ? """
            {"Disposition":"Duplicate","Diagnostic":"native-import-duplicate","ExplicitDuplicateSkip":true}
            """ : """
            {"Disposition":"Duplicate","Diagnostic":"native-import-duplicate"}
            """);
        var stored = payload.RootElement.TryGetProperty("ExplicitDuplicateSkip", out var field) ? field.GetBoolean() : (bool?)null;
        void Verify() => Mount.VerifyDuplicateMarker(approvedSkip, stored, reopened, caption);
        if (rejection is null) Verify();
        else Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("generic duplicate", "explicit-duplicate-skip-label")]
    [InlineData("unrelated member", "archive-rendered-scope")]
    [InlineData("reordered output", "combined-order")]
    [InlineData("dropped prior detail", "prior-mounted-outcomes")]
    [InlineData("short archive result", "archive-mounted-import")]
    [InlineData("lost native duplicate", "native-duplicate-owner")]
    [InlineData("rewritten earlier item", "prior-native-records")]
    [InlineData("rewritten earlier bytes", "prior-local-bytes")]
    public void MixedMountRequiresExplicitOutcomesAndArchiveOnlyRetry(string fault, string? rejection)
    {
        var rig = new PriorResults(fault);
        void Verify()
        {
            Mount.VerifyFirstResult(rig.FirstRows);
            Mount.VerifyOnlyTwoRenderedMembers(rig.ObservedMembers);
            Mount.VerifyCombinedResult(rig.FirstRows, rig.FinalRows, "Retry complete");
            Mount.VerifyNativeAndFiles(rig.Failed, rig.Repaired, rig.Reviewed, rig.Imported, rig.InitialOwnerResults, rig.FinalOwnerResults, rig.Imported);
        }
        if (rejection is null) Verify();
        else Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    private sealed class PriorResults(string fault)
    {
        private static readonly Import.CatalogItem[] PriorItems =
        [
            new(811, "library/Juniper/Winter Signals/orbit.flac", "Orbit", "Winter Signals", 45),
            new(915, "library/Loose/northbound.flac", "Northbound", null),
            new(960, "library/Aster/Open Water (2025)/First Light.flac", "First Light (2025)", "Open Water (2025)", 71)
        ];
        private static readonly Import.CatalogAlbum[] PriorAlbums =
        [new(45, "Winter Signals", "Juniper"), new(71, "Open Water (2025)", "Aster and the Coast")];
        private static readonly Import.AudioFile[] PriorFiles =
        [
            new("library/Juniper/Winter Signals/orbit.flac", "Orbit", "initial duplicate bytes"),
            new("library/Loose/northbound.flac", "Northbound", "exact pre-retag audio bytes"),
            new("library/Aster/Open Water (2025)/First Light.flac", "First Light demo", "copied audio bytes")
        ];

        internal Mount.ResultRow[] FirstRows =>
        [
            new("Open Water", "Imported", "One track added from the chosen release"),
            new("Winter Signals", fault == "generic duplicate" ? "Duplicate kept" : "Skipped", "Earlier duplicate decision"),
            new("archive.zip", "Failed", "The selected ZIP is unreadable"),
            new("northbound.flac", "Retagged", "Updated the existing catalog item")
        ];

        internal Mount.MemberRow[] ObservedMembers => fault == "unrelated member"
            ? [new("quiet.flac", "Private/quiet.flac"), new("02 Still.flac", "Mara/Second Hand/02 Still.flac")]
            : [new("01 One More.flac", "Mara/Second Hand/01 One More.flac"), new("02 Still.flac", "Mara/Second Hand/02 Still.flac")];

        internal Mount.ResultRow[] FinalRows
        {
            get
            {
                var result = FirstRows;
                result[2] = new("archive.zip", "Imported", fault == "short archive result" ? "1 track added" : "2 tracks added to Second Hand");
                if (fault == "reordered output") (result[1], result[2]) = (result[2], result[1]);
                if (fault == "dropped prior detail") result[3] = result[3] with { Detail = "Retag operation unknown" };
                return result;
            }
        }

        internal Import.State Failed => new(PriorItems, [.. PriorFiles, new("intake/archive.zip", "", "broken zip")], PriorAlbums);
        internal Import.State Repaired => new(PriorItems, [.. PriorFiles, new("intake/archive.zip", "", "repaired zip")], PriorAlbums);
        internal Import.State Reviewed => Repaired;

        internal Import.State Imported
        {
            get
            {
                var earlier = Repaired with { Catalog = [.. PriorItems] };
                if (fault == "rewritten earlier item") earlier.Catalog[0] = earlier.Catalog[0] with { Title = "Unrelated rewrite" };
                if (fault == "rewritten earlier bytes") earlier.Files[0] = earlier.Files[0] with { Payload = "Changed bytes at the same path" };
                return new([.. earlier.Catalog, new(971, "library/Mara/Second Hand/01 One More.flac", "One More", "Second Hand", 60),
                        new(972, "library/Mara/Second Hand/02 Still.flac", "Still", "Second Hand", 60)],
                    [.. earlier.Files, new("library/Mara/Second Hand/01 One More.flac", "One More", "B289C334FAB2EB431A22CF548D2B0B3F28893563F6D6F2FAF00CEB93F3B6EE4A"),
                        new("library/Mara/Second Hand/02 Still.flac", "Still", "19DD7BF030E515C5B3E08CE28A93EDF1623DA4721A86D869FCD70C61935C6AFB")],
                    [.. earlier.Albums, new(60, "Second Hand", "Mara Vale")]);
            }
        }

        internal Import.Result[] InitialOwnerResults =>
        [
            new("Open Water", Import.Status.Imported, ["library/Aster/Open Water (2025)/First Light.flac"], 71, [960]),
            new("Winter Signals", Import.Status.Duplicate, [], 45, fault == "lost native duplicate" ? [] : [811]),
            new("archive.zip", Import.Status.Failed, []),
            new("northbound.flac", Import.Status.Retagged, ["library/Loose/northbound.flac"], null, [915])
        ];

        internal Import.Result[] FinalOwnerResults
        {
            get
            {
                var result = InitialOwnerResults;
                result[2] = new("archive.zip", Import.Status.Imported,
                    ["library/Mara/Second Hand/01 One More.flac", "library/Mara/Second Hand/02 Still.flac"], 60, [971, 972]);
                return result;
            }
        }
    }
}
