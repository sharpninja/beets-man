using System.Collections.Immutable;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed class NativeCatalogRepairMockTests
{
    public enum RejectedSource { WrongCreation, MissingKey, Duplicate, Extra, NoPositiveKeys, OldAvailable, WrongOldFailure }
    public enum ChangedAtApply { OriginalReappeared, CandidateReplaced, CandidateUnavailable, BindingChanged, MappingChanged, CandidateSettingsChanged }

    /// <summary>Reattaches the same exact catalog and reopens its original app references without performing owner writes.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and ac-native-readonly-open preserve the stable owner and migration lineage through the approved alternate path.</remarks>
    [Fact]
    public void SameOwnerRelocationChangesOnlyItsCatalogPathAndBindingRevision()
    {
        var fixture = new RepairOwner();
        var original = fixture.Binding;
        var mappings = fixture.StoreKeys;
        var references = fixture.References;
        var review = Assert.IsType<Review>(fixture.Preview(RepairOwner.Relocated));
        Assert.Equal((2, 1), (review.VerifiedItems, review.VerifiedAlbums));
        Assert.Equal(original, fixture.Binding);
        Assert.Equal(0, fixture.StoreWrites);
        Assert.Equal(["inspect old", "inspect relocated"], fixture.Events);

        var accepted = Assert.IsType<Binding>(fixture.Apply(review.Id));
        Assert.Equal(original with { CatalogPath = RepairOwner.Relocated, Revision = original.Revision + 1 }, accepted);
        Assert.Equal(accepted, fixture.Apply(review.Id));
        Assert.Equal(accepted, fixture.Reopen());
        Assert.Equal(mappings, fixture.StoreKeys);
        Assert.Equal(references, fixture.References);
        Assert.Equal((1, 0), (fixture.StoreWrites, fixture.NativeWrites));
        Assert.Equal(["inspect old", "inspect relocated", "inspect old", "inspect relocated", "binding CAS", "inspect relocated"], fixture.Events);
    }

    /// <summary>Only the positive independently observed identity set can authorize an unavailable binding's candidate.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract rejects a different, empty, malformed or ambiguous candidate without orphaning app references.</remarks>
    [Theory]
    [InlineData(RejectedSource.WrongCreation)]
    [InlineData(RejectedSource.MissingKey)]
    [InlineData(RejectedSource.Duplicate)]
    [InlineData(RejectedSource.Extra)]
    [InlineData(RejectedSource.NoPositiveKeys)]
    [InlineData(RejectedSource.OldAvailable)]
    [InlineData(RejectedSource.WrongOldFailure)]
    public void RejectsAnUnprovedCandidateOrAnOriginalThatDoesNotNeedReattachment(RejectedSource failure)
    {
        var fixture = new RepairOwner();
        var before = fixture.Binding;
        fixture.AdjustBeforePreview(failure);
        Assert.Null(fixture.Preview(RepairOwner.Relocated));
        Assert.Null(fixture.Apply(Guid.NewGuid()));
        Assert.Equal(before, fixture.Binding);
        Assert.Equal((0, 0), (fixture.StoreWrites, fixture.NativeWrites));
    }

    /// <summary>Accepts missing reservations only with exact current owning retirement evidence and remaining live identities.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation rejects stale retirements, resurrected backup rows and an owner without any positive candidate identity.</remarks>
    [Theory]
    [InlineData("verified", true)]
    [InlineData("stale", false)]
    [InlineData("resurrected", false)]
    [InlineData("only-retirements", false)]
    public void RetirementRequiresExactCurrentOwnedProofAndPositiveLiveIdentity(string scenario, bool expected)
    {
        var fixture = new RepairOwner();
        var original = fixture.Binding;
        fixture.Retire(scenario);
        var read = fixture.Preview(RepairOwner.Relocated);
        if (expected)
        {
            var review = Assert.IsType<Review>(read);
            Assert.Equal((1, 1), (review.VerifiedItems, review.VerifiedAlbums));
            Assert.Equal(RepairOwner.Relocated, Assert.IsType<Binding>(fixture.Apply(review.Id)).CatalogPath);
        }
        else
        {
            Assert.Null(read);
            Assert.Equal(original, fixture.Binding);
        }
    }

    /// <summary>Revalidates both roles and the complete owning comparison after preview and before writing the binding.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rejects stale binding revisions, changed identities and changed candidate observations.</remarks>
    [Theory]
    [InlineData(ChangedAtApply.OriginalReappeared)]
    [InlineData(ChangedAtApply.CandidateReplaced)]
    [InlineData(ChangedAtApply.CandidateUnavailable)]
    [InlineData(ChangedAtApply.BindingChanged)]
    [InlineData(ChangedAtApply.MappingChanged)]
    [InlineData(ChangedAtApply.CandidateSettingsChanged)]
    public void AChangedOwnerOrCandidateInvalidatesTheExactPreview(ChangedAtApply change)
    {
        var fixture = new RepairOwner();
        var review = Assert.IsType<Review>(fixture.Preview(RepairOwner.Relocated));
        var references = fixture.References;
        fixture.AdjustBeforeApply(change);
        var competing = fixture.Binding;

        Assert.Null(fixture.Apply(review.Id));
        Assert.Equal(competing, fixture.Binding);
        Assert.Equal(references, fixture.References);
        Assert.Equal((0, 0), (fixture.StoreWrites, fixture.NativeWrites));
    }

    /// <summary>Cancellation leaves the existing selection and references intact and requires a fresh identity review.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience supports the approved return to catalog selection before committing.</remarks>
    [Fact]
    public void CancelOrRefuseTheOriginalPathBeforeASecondReview()
    {
        var fixture = new RepairOwner();
        var original = fixture.Binding;
        Assert.Null(fixture.Preview(original.CatalogPath));
        var canceled = Assert.IsType<Review>(fixture.Preview(RepairOwner.Relocated));
        Assert.True(fixture.Cancel(canceled.Id));
        Assert.Null(fixture.Apply(canceled.Id));
        Assert.Equal(original, fixture.Binding);
        Assert.Equal(0, fixture.StoreWrites);
        var next = Assert.IsType<Review>(fixture.Preview(RepairOwner.Relocated));
        Assert.NotEqual(canceled.Id, next.Id);
        Assert.Equal(RepairOwner.Relocated, Assert.IsType<Binding>(fixture.Apply(next.Id)).CatalogPath);
        Assert.Equal(1, fixture.StoreWrites);
    }

    private sealed record Binding(Guid Profile, Guid Library, Guid LocalCatalog, Guid MigrationReview, string ConfigPath, string CatalogPath,
        string MusicRoot, long Revision);

    private sealed record Identity(string Kind, long Key, string Creation);

    private sealed record StoredKey(Guid Stable, Identity Identity, long Revision);

    private sealed record StockSnapshot(string SettingDigest, ImmutableArray<Identity> Identities);

    private sealed record Review(Guid Id, Binding Existing, string Path, StockSnapshot Candidate, ImmutableArray<StoredKey> Witnesses,
        ImmutableArray<Guid> Retired,
        int VerifiedItems, int VerifiedAlbums);

    private sealed class RepairOwner
    {
        internal const string Relocated = "/synthetic/other/native.db";
        private const string Before = "/synthetic/configured/native.db";
        private const string Missing = "native-catalog-unavailable";
        private string? oldFailure = Missing;
        private StockSnapshot? candidate;
        private Review? pending;
        private (Guid Review, Binding Accepted)? saved;
        private readonly Dictionary<Guid, long> confirmedRetirements = [];

        internal RepairOwner()
        {
            StoreKeys = [new(Guid.NewGuid(), new("Item", 5, "first identity"), 3), new(Guid.NewGuid(), new("Item", 8, "second identity"), 9),
                new(Guid.NewGuid(), new("Album", 5, "album identity"), 2)];
            candidate = new("verified settings", [.. StoreKeys.Select(key => key.Identity)]);
            References = [BindReference("playlist", StoreKeys[0]), BindReference("queue", StoreKeys[1]), BindReference("history", StoreKeys[0])];
        }

        internal Binding Binding { get; private set; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "/synthetic/beets.yaml", Before, "/synthetic/music", 12);
        internal ImmutableArray<StoredKey> StoreKeys { get; private set; }
        internal ImmutableArray<string> References { get; }
        internal List<string> Events { get; } = [];
        internal int NativeWrites { get; private set; }
        internal int StoreWrites { get; private set; }

        /// <summary>Uses read-only observations of the exact current and candidate roles before exposing review.</summary>
        /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind avoids accepting a similar catalog from a different owner.</remarks>
        internal Review? Preview(string path)
        {
            pending = null;
            if (path == Binding.CatalogPath || InspectOld() != Missing || InspectCandidate(path) is not { } observed ||
                !ProvesIdentity(observed.Identities))
                return null;
            pending = new(Guid.NewGuid(), Binding, path, observed, StoreKeys, Retired(), observed.Identities.Count(identity => identity.Kind == "Item"),
                observed.Identities.Count(identity => identity.Kind == "Album"));
            return pending;
        }

        /// <summary>Rechecks old unavailability, candidate proof and binding/key compare-and-set on the exact approved operation.</summary>
        /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind verifies same-owner reopening and replay after a completed repair.</remarks>
        internal Binding? Apply(Guid id)
        {
            if (saved is { } completed && completed.Review == id)
                return completed.Accepted == Binding ? completed.Accepted : null;
            if (pending is not { } review || review.Id != id || review.Existing != Binding || InspectOld() != Missing ||
                InspectCandidate(review.Path) is not { } latest || latest.SettingDigest != review.Candidate.SettingDigest ||
                !latest.Identities.SequenceEqual(review.Candidate.Identities) || !StoreKeys.SequenceEqual(review.Witnesses) ||
                !Retired().SequenceEqual(review.Retired) || !ProvesIdentity(latest.Identities))
                return null;
            Binding = review.Existing with { CatalogPath = review.Path, Revision = review.Existing.Revision + 1 };
            StoreWrites++;
            Events.Add("binding CAS");
            pending = null;
            saved = (id, Binding);
            return Binding;
        }

        internal bool Cancel(Guid id)
        {
            if (pending?.Id != id) return false;
            pending = null;
            return true;
        }

        internal Binding? Reopen() => InspectCandidate(Binding.CatalogPath) is { } live && ProvesIdentity(live.Identities) ? Binding : null;

        /// <summary>Separates exact current retirement evidence from a stale tombstone or matching old database image.</summary>
        /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind supplies positive and deliberate negative revision evidence.</remarks>
        internal void Retire(string scenario)
        {
            if (scenario == "only-retirements")
            {
                foreach (var key in StoreKeys)
                    confirmedRetirements.Add(key.Stable, key.Revision);
                candidate = candidate! with { Identities = [] };
                return;
            }
            var item = StoreKeys[0];
            confirmedRetirements.Add(item.Stable, scenario == "stale" ? item.Revision - 1 : item.Revision);
            if (scenario != "resurrected")
                candidate = candidate! with { Identities = candidate.Identities.Remove(item.Identity) };
        }

        internal void AdjustBeforePreview(RejectedSource failure)
        {
            var ready = candidate!;
            switch (failure)
            {
                case RejectedSource.WrongCreation: candidate = ready with { Identities = ready.Identities.SetItem(0, new("Item", 5, "foreign identity")) }; break;
                case RejectedSource.MissingKey: candidate = ready with { Identities = ready.Identities.RemoveAt(1) }; break;
                case RejectedSource.Duplicate: candidate = ready with { Identities = ready.Identities.SetItem(1, ready.Identities[0]) }; break;
                case RejectedSource.Extra: candidate = ready with { Identities = ready.Identities.Add(new("Item", 99, "unproved identity")) }; break;
                case RejectedSource.NoPositiveKeys: StoreKeys = []; candidate = ready with { Identities = [] }; break;
                case RejectedSource.OldAvailable: oldFailure = null; break;
                case RejectedSource.WrongOldFailure: oldFailure = "native-config-unavailable"; break;
            }
        }

        internal void AdjustBeforeApply(ChangedAtApply change)
        {
            if (change == ChangedAtApply.OriginalReappeared) oldFailure = null;
            if (change == ChangedAtApply.CandidateReplaced) AdjustBeforePreview(RejectedSource.WrongCreation);
            if (change == ChangedAtApply.CandidateUnavailable) candidate = null;
            if (change == ChangedAtApply.BindingChanged) Binding = Binding with { Revision = Binding.Revision + 1 };
            if (change == ChangedAtApply.MappingChanged) StoreKeys = StoreKeys.SetItem(0, StoreKeys[0] with { Revision = StoreKeys[0].Revision + 1 });
            if (change == ChangedAtApply.CandidateSettingsChanged) candidate = candidate! with { SettingDigest = "different settings" };
        }

        private string? InspectOld()
        {
            Events.Add("inspect old");
            return oldFailure;
        }

        private StockSnapshot? InspectCandidate(string path)
        {
            Events.Add("inspect relocated");
            return path == Relocated ? candidate : null;
        }

        private ImmutableArray<Guid> Retired() => [.. StoreKeys.Where(key => confirmedRetirements.TryGetValue(key.Stable, out var revision) &&
            key.Revision == revision).Select(key => key.Stable)];

        private bool ProvesIdentity(ImmutableArray<Identity> actual)
        {
            var retired = Retired();
            var expected = StoreKeys.Where(key => !retired.Contains(key.Stable)).ToArray();
            return expected.Length > 0 && expected.Length == actual.Length &&
                actual.DistinctBy(row => (row.Kind, row.Key)).Count() == actual.Length && expected.All(row => actual.Contains(row.Identity));
        }

        private static string BindReference(string type, StoredKey identity) => $"{type}/{identity.Stable:N}";
    }
}
