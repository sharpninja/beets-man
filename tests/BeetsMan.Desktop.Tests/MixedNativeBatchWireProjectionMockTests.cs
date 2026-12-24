using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the existing legacy Host wire positions and durable intent for the approved ordinary subset.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit preserves exact operation identity across a mixed review and replay.</remarks>
internal static class MixedNativeBatchWireAssertions
{
    internal const string OriginalIntent = "a previously accepted contiguous legacy projection must retain its exact proved Host intent";
    internal const string OrderedProjection = "ordinary wire positions must be contiguous while preserving every approved ordinary operation in relative order";
    internal const string ReviewScope = "the Host command must preserve the exact approved batch, origin, revision, review and operation";

    /// <summary>Checks wire identity using expected logical ordinary rows and the Host's independently retained digest.</summary>
    internal static void Verify(Guid library, ApproveLibraryBatchRequest retainedExpected, ApproveLibraryBatchRequest actual, string ownerDigest)
    {
        Assert.True(retainedExpected.OriginInstanceId == actual.OriginInstanceId &&
            retainedExpected.OperationId == actual.OperationId && retainedExpected.BatchId == actual.BatchId &&
            retainedExpected.BatchRevision == actual.BatchRevision && retainedExpected.ReviewId == actual.ReviewId, ReviewScope);
        Assert.True(retainedExpected.Entries.Select(row => row.OperationId).SequenceEqual(actual.Entries.Select(row => row.OperationId)) &&
            actual.Entries.Select(row => row.Position).SequenceEqual(Enumerable.Range(1, retainedExpected.Entries.Length)), OrderedProjection);
        Assert.True(string.Equals(ExpectedFingerprint(library, retainedExpected), ownerDigest, StringComparison.Ordinal) &&
            string.Equals(ExpectedFingerprint(library, actual), ownerDigest, StringComparison.Ordinal), OriginalIntent);
    }

    /// <summary>Independently computes the established approved-library-batch/v1 Host intent fingerprint.</summary>
    internal static string ExpectedFingerprint(Guid library, ApproveLibraryBatchRequest request) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"approved-library-batch/v1/{library:N}/" + JsonSerializer.Serialize(request))));
}

/// <summary>Falsifies the independent Registered legacy Host scope, order, and fingerprint assertions.</summary>
/// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-commit retains original Hosted approval after ordinary subset projection.</remarks>
public sealed class MixedNativeBatchWireProjectionMockTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyHostIntentStaysStableForLeadingOrInterleavedOrdinaryEffects(bool interleaved)
    {
        var (library, baseline) = Reviewed();
        var first = baseline.Entries[0];
        var second = baseline.Entries[1];
        var localRoles = interleaved
            ? new[] { (Native: true, Wire: first with { OperationId = Guid.NewGuid(), Position = 1 }), (Native: false, Wire: first with { Position = 2 }),
                (Native: true, Wire: second with { OperationId = Guid.NewGuid(), Position = 3 }), (Native: false, Wire: second with { Position = 4 }) }
            : [(Native: false, Wire: first), (Native: false, Wire: second), (Native: true, Wire: first with { OperationId = Guid.NewGuid(), Position = 3 })];
        var ordinary = localRoles.Where(row => !row.Native).Select(row => row.Wire).ToArray();
        var host = new StrictHost(library);
        if (!interleaved)
            Assert.True(host.Accept(baseline));

        var projected = baseline with { Entries = [.. ordinary.Select((row, index) => row with { Position = index + 1 })] };
        Assert.True(host.Accept(projected));
        MixedNativeBatchWireAssertions.Verify(library, baseline, projected, host.Digest!);
        Assert.Equal(1, host.Publications);

        if (interleaved)
        {
            var leakedPositions = baseline with { Entries = [.. ordinary] };
            Assert.False(host.Accept(leakedPositions));
            var wrong = Assert.ThrowsAny<XunitException>(() => MixedNativeBatchWireAssertions.Verify(library, baseline, leakedPositions, host.Digest!));
            Assert.Contains(MixedNativeBatchWireAssertions.OrderedProjection, wrong.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("foreign-origin")]
    [InlineData("fresh-operation")]
    [InlineData("wrong-review")]
    [InlineData("reversed-rows")]
    [InlineData("wrong-intent-bytes")]
    public void LegacyHostPinnedOwnerRejectsChangedApprovalOrIntent(string fault)
    {
        var (library, baseline) = Reviewed();
        var host = new StrictHost(library);
        Assert.True(host.Accept(baseline));
        var changed = fault switch
        {
            "foreign-origin" => baseline with { OriginInstanceId = Guid.NewGuid() },
            "fresh-operation" => baseline with { OperationId = Guid.NewGuid() },
            "wrong-review" => baseline with { ReviewId = Guid.NewGuid() },
            "reversed-rows" => baseline with { Entries = [.. baseline.Entries.Reverse().Select((row, index) => row with { Position = index + 1 })] },
            "wrong-intent-bytes" => baseline with { Entries = [baseline.Entries[0] with {
                Change = ((ApprovedBatchChange.Playlist)baseline.Entries[0].Change) with { Name = "Unapproved title" }
            }, baseline.Entries[1]] },
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        Assert.False(host.Accept(changed));
        Assert.Equal(1, host.Publications);
        var expected = fault switch
        {
            "foreign-origin" or "fresh-operation" or "wrong-review" => MixedNativeBatchWireAssertions.ReviewScope,
            "reversed-rows" => MixedNativeBatchWireAssertions.OrderedProjection,
            _ => MixedNativeBatchWireAssertions.OriginalIntent
        };
        var error = Assert.ThrowsAny<XunitException>(() => MixedNativeBatchWireAssertions.Verify(library, baseline, changed, host.Digest!));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    private static (Guid Library, ApproveLibraryBatchRequest Request) Reviewed()
    {
        var track = Guid.NewGuid();
        ApprovedBatchChange.Playlist Playlist(string title) => new(new(PlaylistSaveSourceKind.Draft, Guid.NewGuid()), 1,
            null, null, title, [new(Guid.NewGuid(), track)]);
        return (Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 11, Guid.NewGuid(),
            [new(Guid.NewGuid(), 1, Playlist("Ocean")), new(Guid.NewGuid(), 2, Playlist("Drive"))]));
    }

    private sealed class StrictHost(Guid library)
    {
        internal string? Digest { get; private set; }
        internal int Publications { get; private set; }

        internal bool Accept(ApproveLibraryBatchRequest command)
        {
            if (!command.Entries.Select(row => row.Position).SequenceEqual(Enumerable.Range(1, command.Entries.Length)))
                return false;
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"approved-library-batch/v1/{library:N}/{JsonSerializer.Serialize(command)}")));
            if (Digest is not null)
                return string.Equals(fingerprint, Digest, StringComparison.Ordinal);
            Digest = fingerprint;
            Publications++;
            return true;
        }
    }
}
