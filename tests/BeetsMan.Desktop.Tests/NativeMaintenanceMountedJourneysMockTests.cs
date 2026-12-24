using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeMaintenanceMountedJourneysAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Tests independent mounted observations and rejecting controls before binding stock UI evidence.</summary>
/// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind and FR-NATIVELIBRARY-001#ac-organize-remove and ac-native-update-write.</remarks>
public sealed class NativeMaintenanceMountedJourneysMockTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("old viewport", PathGuard)]
    [InlineData("wrong destination", PathGuard)]
    [InlineData("reordered tail", PathGuard)]
    public void PathReviewObservesAllOrderedPairsBeyondTheViewport(string? fault, string? guard)
    {
        var seed = NativeBulkMaintenanceScenario.Filtered;
        var rendered = seed.Select((row, index) => new PathRow(index + 1, row.Title, row.Path,
            Path.Combine("Organized", row.Album, index == 0 ? "01 Night Drive (2).flac" : Path.GetFileName(row.Path))
                .Replace(Path.DirectorySeparatorChar, '/'))).ToArray();
        if (fault == "wrong destination") rendered[0] = rendered[0] with { Destination = NativeBulkMaintenanceScenario.OccupiedNight };
        if (fault == "reordered tail") (rendered[17], rendered[18]) = (rendered[18], rendered[17]);
        var captured = new RowsObserved(rendered, 0, fault == "old viewport" ? 0 : 410, 830);
        Check(() => VerifyPaths(captured), guard);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingleBranchCannotLoseOrExpandTheOriginalSelection(bool expand)
    {
        var stable = NativeBulkMaintenanceScenario.Filtered.Select(track => track.Id).ToArray();
        Check(() => VerifyNarrowed(expand ? [stable[0], stable[1]] : [stable[0]], stable), expand ? SelectionGuard : null);
    }

    [Theory]
    [InlineData("Move", null, null)]
    [InlineData("Move", "occupied overwritten", MediaGuard)]
    [InlineData("Move", "wrong native key", StockGuard)]
    [InlineData("Repoint", null, null)]
    [InlineData("Repoint", "source removed", MediaGuard)]
    [InlineData("Remove", null, null)]
    [InlineData("Remove", "audio deleted", MediaGuard)]
    public void AppliedActionsKeepSeparateStockAndPhysicalEffects(string operation, string? fault, string? guard)
    {
        var track=NativeBulkMaintenanceScenario.Filtered[0];
        const string data = "approved original";
        const string occupied = "occupied bytes";
        var source=track.Path;
        var destination=operation == "Move" ? NativeBulkMaintenanceScenario.KeepBothNight : NativeBulkMaintenanceScenario.OccupiedNight;
        var (preview, apply, result)=operation switch
        {
            "Move" => ("Move recording", "Move reviewed file", "Reviewed move complete"),
            "Repoint" => ("Repoint recording", "Apply catalog path", "Reviewed catalog path updated"),
            _ => ("Remove catalog entry", "Remove record only", "Reviewed catalog removal complete")
        };
        var expected=new OperationObserved(preview,apply,result,[track.Id],
            [new(track.NativeKey, operation == "Remove" ? null : destination, operation == "Move" ? null : data,
                operation == "Remove" ? null : data)], operation == "Repoint" ? data : occupied,"unrelated");
        var catalog=new Dictionary<long,string> { [track.NativeKey]=source };
        var files=new Dictionary<string,string>{[source]=data,[NativeBulkMaintenanceScenario.OccupiedNight]=operation == "Repoint" ? data : occupied,
            [NativeBulkMaintenanceScenario.OtherFile]="unrelated"};
        if (operation == "Move")
        {
            files[destination]=files[source];
            files.Remove(source);
        }
        if (operation == "Remove") catalog.Remove(track.NativeKey);
        else catalog[track.NativeKey]=destination;
        if (fault == "occupied overwritten") files[NativeBulkMaintenanceScenario.OccupiedNight]=data;
        if (fault is "source removed" or "audio deleted") files.Remove(source);
        var actual=new OperationObserved(preview,apply,result,[track.Id],
            [new(fault == "wrong native key" ? track.NativeKey + 1 : track.NativeKey, catalog.GetValueOrDefault(track.NativeKey),
                files.GetValueOrDefault(source), operation == "Remove" ? null : files.GetValueOrDefault(destination))],
            files[NativeBulkMaintenanceScenario.OccupiedNight], files[NativeBulkMaintenanceScenario.OtherFile]);
        Check(() => VerifyOperation(expected,actual),guard);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("opposite direction", DirectionGuard)]
    [InlineData("preview values reversed", DirectionGuard)]
    [InlineData("file changed", TagGuard)]
    [InlineData("wrong stock field", TagGuard)]
    public void ReadTagsUpdatesOnlyTheExactStockField(string? fault,string? guard)
    {
        var track=NativeBulkMaintenanceScenario.Filtered[10];
        var expected=new TagObserved("Read file tags into catalog","Update catalog from file","Reviewed tag changes applied",track.Path,
            "Rock → Indie Folk",track.NativeKey,"Rock",EmbeddedGenre,"same embedded bytes","same embedded bytes","unrelated","unrelated",0);
        var stock=new Dictionary<long,string>{[track.NativeKey]="Rock"};
        var file=new Dictionary<string,string>{[track.Path]="same embedded bytes",[NativeBulkMaintenanceScenario.OtherFile]="unrelated"};
        var embeddedGenre=EmbeddedGenre;
        var before=stock[track.NativeKey];
        if (fault != "opposite direction") stock[track.NativeKey]=embeddedGenre;
        var fileBefore=file[track.Path];
        if (fault == "file changed") file[track.Path]="different bytes";
        var actual=new TagObserved(fault == "opposite direction" ? "Write catalog tags to file" : "Read file tags into catalog",
            "Update catalog from file","Reviewed tag changes applied",track.Path,
            fault == "preview values reversed" ? $"{embeddedGenre} → {before}" : $"{before} → {embeddedGenre}",
            track.NativeKey,before,stock[track.NativeKey],fileBefore,file[track.Path],file[NativeBulkMaintenanceScenario.OtherFile],
            file[NativeBulkMaintenanceScenario.OtherFile],fault == "wrong stock field" ? 1 : 0);
        Check(() => VerifyReadTags(expected,actual),guard);
    }

    private static void Check(Action assertions,string? expectedRejection)
    {
        if (expectedRejection is null) assertions();
        else Assert.Contains(expectedRejection,Assert.Throws<TrueException>(assertions).Message,StringComparison.Ordinal);
    }
}
