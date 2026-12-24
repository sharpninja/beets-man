using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks a Direct authored import offer and the bytes admitted before and after a later read.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and FR-NATIVELIBRARY-001#ac-import-retag bind the original media generation to one authorized child.</remarks>
internal static class DirectNativeImportMediaOriginAssertions
{
    internal const string StatusGuard = "Only the admitted original Direct file may supply bytes under current authority.";
    internal const string RelativePath = "Album/Track.flac";
    internal const int Boundary = NativeReplicaMedia.RangeBytes;

    internal sealed record Case(NativeReplicaMediaScope Scope, Guid StableItem, byte[] Bytes, bool Offered, bool Continued,
        string Path = RelativePath);
    internal sealed record Observation(NativeApprovedReplicaMedia? Offer, byte[] First, byte[] Remaining);

    internal static byte[] NewFile() => [.. Enumerable.Range(0, Boundary + 9).Select(index => (byte)(index % 251))];

    internal static void Verify(Case expected, Observation observed)
    {
        Assert.True(expected.Offered == (observed.Offer is not null && observed.First.Length > 0) &&
            expected.Continued == (observed.Remaining.Length > 0), StatusGuard);
        if (!expected.Offered)
        {
            Assert.Null(observed.Offer);
            Assert.Empty(observed.First);
            return;
        }
        var actual = observed.Offer!;
        Assert.True(NativeReplicaMedia.IsApproved(actual));
        Assert.Equal(expected.Scope, actual.Manifest.Scope);
        var file = Assert.Single(actual.Manifest.Files);
        Assert.Equal(new[] { expected.StableItem }, file.StableItemIds);
        Assert.Equal(expected.Path, file.RelativePath);
        Assert.Equal(expected.Bytes.Length, file.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected.Bytes)), file.Sha256);
        Assert.Equal(NativeReplicaMedia.FileId(expected.Scope, expected.Path), file.FileId);
        Assert.Equal(expected.Bytes[..Boundary], observed.First);
        if (expected.Continued)
            Assert.Equal(expected.Bytes[Boundary..], observed.Remaining);
    }
}
