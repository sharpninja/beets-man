using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies the exact user-visible approvals for pending guided import, native maintenance and tag effects.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-review and TEST-LIBRARY-003 reject a missing target, field change or physical disposition.</remarks>
public sealed class NativeLibraryBatchReviewTests
{
    private static readonly string[][] Expected =
    [
        ["Import audio", "AddSet · Copy · Keep both", "Drift.flac → Jetty/Drift (2).flac"],
        ["Move audio", "Home.flac → Live/Home (2).flac", "Keep both · Live/Home.flac"],
        ["Read file tags into the catalog", "Home · title: Home → Low Tide"]
    ];

    /// <summary>Exercises the assertions against an independent typed response and individually incomplete responses.</summary>
    [Fact]
    public void MockRejectsMissingRowsChangedTargetsAndConflatedTagDirections()
    {
        var pending = PendingChanges();
        Verify(pending.Select(MockReview));
        Assert.ThrowsAny<XunitException>(() => Verify(pending.Take(2).Select(MockReview)));
        Assert.ThrowsAny<XunitException>(() => Verify(Wrong(2, ["Write catalog tags to audio", "Home · title: Home → Low Tide"])));
        Assert.ThrowsAny<XunitException>(() => Verify(Wrong(1, ["Move audio", "Home.flac → Live/Home.flac"])));
        Assert.ThrowsAny<XunitException>(() => Verify(Wrong(0, ["Import audio", "AddSet · Copy · Replace", "Drift.flac → Jetty/Drift (2).flac"])));
        Assert.ThrowsAny<XunitException>(() => Verify(Wrong(2, ["Read file tags into the catalog", "Home · title: Low Tide → Home"])));

        IEnumerable<string[]> Wrong(int index, string[] response) =>
            pending.Select((change, order) => index == order ? response : MockReview(change));
    }

    /// <summary>Binds the same fixtures and assertions to the batch dialog's native change presentation.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-review preserves the mock-first exact approved review text.</remarks>
    [Fact]
    public void DialogPresentationListsAllPendingNativeChanges() =>
        Verify(PendingChanges().Select(change =>
        {
            var (title, lines) = LibraryBatchControls.DescribeNativeManagementChange(change);
            return lines.Prepend(title).ToArray();
        }));

    /// <summary>Verifies what the approval dialog displays in retained entry and detail order.</summary>
    private static void Verify(IEnumerable<string[]> actual)
    {
        Assert.Collection(actual, rows => Assert.Equal(Expected[0], rows), rows => Assert.Equal(Expected[1], rows),
            rows => Assert.Equal(Expected[2], rows));
    }

    /// <summary>Supplies independent text before the real batch dialog formatter is bound.</summary>
    private static string[] MockReview(LibraryBatchChange change) => change switch
    {
        LibraryBatchChange.NativeImport => ["Import audio", "AddSet · Copy · Keep both", "Drift.flac → Jetty/Drift (2).flac"],
        LibraryBatchChange.NativeMaintenance => ["Move audio", "Home.flac → Live/Home (2).flac", "Keep both · Live/Home.flac"],
        LibraryBatchChange.NativeTagEffect => ["Read file tags into the catalog", "Home · title: Home → Low Tide"],
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };

    /// <summary>Captures separately versioned pending changes with relative fixture paths.</summary>
    private static LibraryBatchChange[] PendingChanges()
    {
        var library = Guid.NewGuid();
        var local = Guid.NewGuid();
        var origin = Guid.NewGuid();
        var profile = Guid.NewGuid();
        var scope = new NativeMaintenanceScope(library, local, origin, profile, 7, null, null);
        var binding = new NativeLibraryBinding(profile, library, local, "config.yaml", "catalog.db", "music", "digest", null, 7);
        var observed = new NativeMaintenanceObservation(12, "catalog", "configuration");
        var source = new NativeImportSelectedSource(Guid.NewGuid(), 0, "AddSet");
        var participant = Guid.NewGuid();
        var before = new NativeEntityRecord(NativeEntityKind.Item, 3, "Home", "North Pier", "Harbor", "North Pier", 2,
            "Home.flac", "Jazz", 2003, 3, 1, 184, "identity", []);
        var recording = before with { Title = "Drift", RelativeAudioPath = "Jetty/Drift (2).flac" };
        var draft = new NativeImportSourceIntent(source, "AddSet", null, [new(participant, 0, "Drift.flac", "media", 319)],
            new(source.Id, NativeGuidedImportMode.Copy, ImportChoiceKind.KeepTags, Collision: NativeImportCollisionChoice.KeepBoth),
            new(NativeGuidedImportMode.Copy, "configuration", [new(participant, 0, "media", 319, ".flac", recording)], null));
        var moved = new NativeMaintenanceEntity(Guid.NewGuid(), 4, before, []);
        var field = new NativeMaintenanceFieldDelta(new("title", NativeFieldKind.Text, "Home"), new("title", NativeFieldKind.Text, "Low Tide"));
        var collision = new NativeMaintenanceMedia("Live/Home.flac", 309, "occupied", "incumbent");
        return
        [
            new LibraryBatchChange.NativeImport(new(new(binding, Guid.NewGuid(), origin, null), new(Guid.NewGuid(), 2, Guid.NewGuid(), "review"), [draft])),
            new LibraryBatchChange.NativeMaintenance(new(scope, new(Guid.NewGuid(), 2, observed, "review"),
                NativeMaintenanceAction.Move, [], [], [new(moved, null, new("Home.flac", 400, "source", "file"), "Live/Home.flac", collision)],
                [new(moved.StableId, collision, "Live/Home (2).flac", NativeMaintenanceDisposition.KeepBoth, 2)]), null),
            new LibraryBatchChange.NativeTagEffect(new(scope, Guid.NewGuid(), 2, NativeTagEffectDirection.FileToCatalog, observed,
                [new(moved with { Fields = [field] }, new("Home.flac", 400, "source", "file"))]))
        ];
    }
}
