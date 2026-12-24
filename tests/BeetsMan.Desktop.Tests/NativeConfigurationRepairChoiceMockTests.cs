using System.Security.Cryptography;
using System.Text;
using Xunit;
using static BeetsMan.Testing.NativeConfigurationRepairAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies same-owner chosen configuration independently of native startup and Avalonia.</summary>
/// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind follows obs-native-library's approved invalid configuration path.</remarks>
public sealed class NativeConfigurationRepairChoiceMockTests
{
    private const string Candidate = "/recovery/verified.yaml";
    private const string Catalog = "/owner/library.db";
    private const string Music = "/owner/music";
    public enum ScopeRole { Local, Registered, Direct, OtherActor }

    [Theory]
    [InlineData("native-config-invalid", true)]
    [InlineData("native-config-unavailable", false)]
    [InlineData("native-config-include-unavailable", true)]
    [InlineData("native-config-include-invalid", true)]
    [InlineData("native-config-include-cycle", false)]
    [InlineData("native-effective-config-unavailable", true)]
    [InlineData("native-music-root-does-not-match", false)]
    public void ChoosingConfigurationRequiresReviewAndThenOpensTheSameOwner(string originalFailure, bool hasMigration)
    {
        var fixture = new Fixture(originalFailure, hasMigration);
        var before = fixture.Observe();
        var reviewed = Assert.IsType<Review>(fixture.Preview(Candidate));

        Assert.Equal((Candidate, Catalog, Music), (reviewed.Configuration, reviewed.Owner.Database, reviewed.Owner.Music));
        KeepsOwner(before, fixture.Observe());
        Assert.False(fixture.Open);
        Assert.False(fixture.Commit(Guid.NewGuid()));

        Assert.True(fixture.Commit(reviewed.Id));
        Assert.True(fixture.Commit(reviewed.Id));
        Repaired(before, fixture.Observe(), Candidate);
        Assert.Equal(1, fixture.BindingWrites);
        Assert.Equal(2, fixture.CandidateInspections);
    }

    [Theory]
    [InlineData("main bytes")]
    [InlineData("include bytes")]
    [InlineData("included different database")]
    [InlineData("different music root")]
    [InlineData("missing item")]
    [InlineData("different creation identity")]
    [InlineData("unusable candidate")]
    [InlineData("original fixed")]
    public void RefusesChangedEvidenceWithoutChangingTheOriginalOwner(string changed)
    {
        var fixture = new Fixture();
        var before = fixture.Observe();
        var review = Assert.IsType<Review>(fixture.Preview(Candidate));
        if (changed == "original fixed")
            fixture.OriginalFailure = null;
        else
            fixture.Source = changed switch
            {
                "main bytes" => fixture.Source with { Main = "Changed raw YAML" },
                "include bytes" => fixture.Source with { Include = "Changed included YAML" },
                "included different database" => fixture.Source with { ConfiguredCatalog = "/foreign/elsewhere.db" },
                "different music root" => fixture.Source with { ConfiguredMusic = "/foreign/music" },
                "missing item" => fixture.Source with { CreationIdentity = null },
                "different creation identity" => fixture.Source with { CreationIdentity = "different birth" },
                _ => fixture.Source with { Invalid = true }
            };
        Assert.False(fixture.Commit(review.Id));
        KeepsOwner(before, fixture.Observe());
        Assert.False(fixture.Open);
    }

    [Theory]
    [InlineData("native-catalog-unavailable", ScopeRole.Local)]
    [InlineData("native-python-unavailable", ScopeRole.Local)]
    [InlineData("native-config-invalid", ScopeRole.Registered)]
    [InlineData("native-config-invalid", ScopeRole.Direct)]
    [InlineData("native-config-invalid", ScopeRole.OtherActor)]
    [InlineData(null, ScopeRole.Local)]
    public void HealthyOrNonConfigurationScopesCannotUseThisRepair(string? reason, ScopeRole role)
    {
        var fixture = new Fixture(reason, role: role);
        var before = fixture.Observe();

        Assert.Null(fixture.Preview(Candidate));
        Assert.Equal(0, fixture.CandidateInspections);
        KeepsOwner(before, fixture.Observe());
    }

    [Fact]
    public void CancellingReviewLeavesBothPathsAndExistingMediaUntouched()
    {
        var fixture = new Fixture();
        var before = fixture.Observe();
        var first = Assert.IsType<Review>(fixture.Preview(Candidate));

        Assert.True(fixture.Cancel(first.Id));
        Assert.False(fixture.Commit(first.Id));
        Assert.False(fixture.Open);
        KeepsOwner(before, fixture.Observe());
        Assert.Equal(1, fixture.CandidateInspections);
    }

    [Fact]
    public void AStaleBindingRevisionCannotConsumeThePriorReview()
    {
        var fixture = new Fixture();
        var confirmed = Assert.IsType<Review>(fixture.Preview(Candidate));
        fixture.Binding = fixture.Binding with { Revision = fixture.Binding.Revision + 1 };
        var before = fixture.Observe();

        Assert.False(fixture.Commit(confirmed.Id));
        KeepsOwner(before, fixture.Observe());
        Assert.False(fixture.Open);
    }

    [Fact]
    public void ACommittedRepairStillRequiresExactVerifiedActivationBeforeOpening()
    {
        var fixture = new Fixture();
        var before = fixture.Observe();
        var approved = Assert.IsType<Review>(fixture.Preview(Candidate));
        fixture.BeforeActivation = () => fixture.Source = fixture.Source with { Include = "Different later include" };

        Assert.True(fixture.Commit(approved.Id));
        Assert.Equal(before.Owner with { Configuration = Candidate, Revision = before.Owner.Revision + 1 }, fixture.Observe().Owner);
        Assert.Equal(before.CatalogDigest, fixture.Observe().CatalogDigest);
        Assert.Equal(before.Media, fixture.Observe().Media);
        Assert.False(fixture.Open);
    }

    private sealed record Configuration(string Main, string Include, string? ConfiguredCatalog, string ConfiguredMusic,
        string? CreationIdentity, bool Invalid = false)
    {
        internal string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Main + "\0" + Include)));
    }

    private sealed record Review(Guid Id, Owner Owner, string Configuration, string Fingerprint);

    private sealed class Fixture(string? originalFailure = "native-config-invalid", bool hasMigration = true, ScopeRole role = ScopeRole.Local)
    {
        private readonly byte[] catalog = [9, 3, 0];
        private readonly byte[] media = [1, 5, 7];
        private Review? pending;
        private Guid? accepted;
        internal string? OriginalFailure { get; set; } = originalFailure;
        internal Owner Binding { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/owner/broken.yaml", Catalog, Music,
            hasMigration ? Guid.NewGuid() : null, 4);
        internal Configuration Source { get; set; } = new("Selected configuration", "Relative include", Catalog, Music, "expected birth");
        internal int BindingWrites { get; private set; }
        internal int CandidateInspections { get; private set; }
        internal bool Open { get; private set; }
        internal Action? BeforeActivation { get; set; }

        internal State Observe() => new(Binding, Hash(catalog), [Hash(media)], 0, BindingWrites, Open);

        internal Review? Preview(string path)
        {
            pending = null;
            if (!CanRepair() || path == Binding.Configuration || !path.StartsWith("/", StringComparison.Ordinal))
                return null;
            var observed = Inspect(path);
            if (observed is null)
                return null;
            pending = new(Guid.NewGuid(), Binding, path, observed.Fingerprint);
            return pending;
        }

        internal bool Commit(Guid id)
        {
            if (accepted == id)
                return true;
            if (pending is not { } review || id != review.Id)
                return false;
            pending = null;
            if (review.Owner != Binding || !CanRepair() || Inspect(review.Configuration) is not { } verified ||
                !string.Equals(verified.Fingerprint, review.Fingerprint, StringComparison.Ordinal))
                return false;

            Binding = Binding with { Configuration = review.Configuration, Revision = Binding.Revision + 1 };
            BindingWrites++;
            accepted = id;
            BeforeActivation?.Invoke();
            Open = !Source.Invalid && string.Equals(Source.Fingerprint, review.Fingerprint, StringComparison.Ordinal);
            return true;
        }

        internal bool Cancel(Guid id)
        {
            if (pending?.Id != id)
                return false;
            pending = null;
            return true;
        }

        private bool CanRepair() => role == ScopeRole.Local && OriginalFailure is
            ("native-config-invalid" or "native-config-unavailable" or "native-config-include-unavailable" or
             "native-config-include-invalid" or "native-config-include-cycle" or "native-effective-config-unavailable" or "native-music-root-does-not-match");

        private Configuration? Inspect(string path)
        {
            CandidateInspections++;
            return path == Candidate && !Source.Invalid && (Source.ConfiguredCatalog is null or Catalog) &&
                Source.ConfiguredMusic == Music && Source.CreationIdentity == "expected birth" ? Source : null;
        }

        private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    }
}
