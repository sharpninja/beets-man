using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectNativeImportMediaOriginAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks exact source authority and pinned-range observations against a test-owned delivery lane.</summary>
/// <remarks>2026-12-13: TEST-LIBRARYREPLICA-001#ac-mock-then-bind keeps request authorization, manifest identity and file verification independently observable.</remarks>
public sealed class DirectNativeImportMediaOriginMockTests
{
    [Theory]
    [InlineData("Exact", true, true)]
    [InlineData("RevokedAfterFirst", true, false)]
    [InlineData("ChangedSecondRange", true, false)]
    [InlineData("ForeignRecipient", false, false)]
    [InlineData("ForeignCatalog", false, false)]
    [InlineData("UnknownChild", false, false)]
    [InlineData("FrameDigestChanged", false, false)]
    [InlineData("ApprovalChanged", false, false)]
    [InlineData("HeldChild", false, false)]
    [InlineData("DiskChangedBeforeOpen", false, false)]
    public void OriginServesOnlyTheExactAuthorizedNativeGeneration(string defect, bool offered, bool continued)
    {
        var pending = new OriginFixture();
        Verify(new(pending.Scope, pending.Item, pending.Bytes, offered, continued), pending.Read(defect));
    }

    [Fact]
    public void RejectsASecondRangeAfterAuthorityWasWithdrawn()
    {
        var pending = new OriginFixture();
        var unsafeObservation = pending.Read("Exact");
        var mismatch = Assert.Throws<TrueException>(() => Verify(new(pending.Scope, pending.Item, pending.Bytes, true, false), unsafeObservation));
        Assert.Contains(StatusGuard, mismatch.Message);
    }

    private sealed class OriginFixture
    {
        internal NativeReplicaMediaScope Scope { get; } = new(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
            Guid.NewGuid(), new string('A', 64), new string('B', 64));
        internal Guid Item { get; } = Guid.NewGuid();
        internal byte[] Bytes { get; } = NewFile();
        private readonly Guid enrolledRecipient = Guid.NewGuid();

        internal Observation Read(string defect)
        {
            var requested = defect switch
            {
                "ForeignCatalog" => Scope with { LocalCatalogId = Guid.NewGuid() },
                "UnknownChild" => Scope with { Baseline = Scope.Baseline with { OperationId = Guid.NewGuid() } },
                "FrameDigestChanged" => Scope with { SourceManifestDigest = new string('C', 64) },
                "ApprovalChanged" => Scope with { MetadataApprovalDigest = new string('D', 64) },
                _ => Scope
            };
            var reader = defect is "ForeignRecipient" ? Guid.NewGuid() : enrolledRecipient;
            var issued = defect is not "HeldChild";
            var disk = Bytes.ToArray();
            if (defect is "DiskChangedBeforeOpen")
                disk[0] ^= 1;
            var sha = Convert.ToHexString(SHA256.HashData(Bytes));
            if (!issued || requested != Scope || reader != enrolledRecipient || !SHA256.HashData(disk).SequenceEqual(Convert.FromHexString(sha)))
                return new(null, [], []);
            var manifest = new NativeReplicaMediaManifest(1, requested, [new(NativeReplicaMedia.FileId(requested, RelativePath),
                RelativePath, disk.Length, sha, [Item])]);
            var accepted = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
            var first = disk[..Boundary];
            if (defect is "ChangedSecondRange")
                disk[Boundary] ^= 1;
            var remaining = defect is not "RevokedAfterFirst" && disk.AsSpan(Boundary).SequenceEqual(Bytes.AsSpan(Boundary))
                ? disk[Boundary..] : [];
            return new(accepted, first, remaining);
        }
    }
}
