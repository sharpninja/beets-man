using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectOwnedPartialRevisionAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed class DirectOwnedPartialRevisionMockTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("wrong-file-id")]
    [InlineData("foreign-scope")]
    [InlineData("wrong-relative-path")]
    [InlineData("moved-stage")]
    [InlineData("moved-marker")]
    [InlineData("foreign-marker")]
    [InlineData("advanced-checkpoint")]
    [InlineData("truncated-prefix")]
    [InlineData("wrong-checkpoint-digest")]
    [InlineData("wrong-file-digest")]
    [InlineData("published-early")]
    [InlineData("changed-other-transfer")]
    [InlineData("replaced-approval")]
    [InlineData("unexpected-native-revision")]
    [InlineData("wrote-native")]
    [InlineData("acknowledged")]
    [InlineData("advanced-cursor")]
    public void IndependentlyRejectsBrokenOwnedPartialEvidence(string? defect)
    {
        var scope = new NativeReplicaMediaScope(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
            Guid.NewGuid(), Digest('A'), Digest('B'));
        var first = Prefix(scope, "same.flac", 'C');
        var other = Prefix(scope, "other.flac", 'D');
        var before = new ReopenedConflict(first, other, Digest('E'), "", 42, 0, 0, false, 0);
        var reopened = before with { HeldApprovalDigest = Digest('E'), HeldRevision = 43 };
        var affected = defect switch
        {
            "wrong-file-id" => first with { File = first.File with { FileId = Guid.NewGuid() } },
            "foreign-scope" => first with { File = first.File with { Scope = scope with { LocalCatalogId = Guid.NewGuid() } } },
            "wrong-relative-path" => first with { RelativePath = "other.flac" },
            "moved-stage" => first with { StagePath = other.StagePath },
            "moved-marker" => first with { OwnerPath = other.OwnerPath },
            "foreign-marker" => first with { OwnerMarker = other.OwnerMarker },
            "advanced-checkpoint" => first with { CheckpointOffset = first.CheckpointOffset + 1 },
            "truncated-prefix" => first with { FileLength = first.FileLength - 1 },
            "wrong-checkpoint-digest" => first with { CheckpointDigest = Digest('F') },
            "wrong-file-digest" => first with { FileDigest = Digest('F') },
            "published-early" => first with { Published = true },
            _ => first
        };
        reopened = defect switch
        {
            "changed-other-transfer" => reopened with { Other = other with { FileDigest = Digest('F') } },
            "replaced-approval" => reopened with { HeldApprovalDigest = Digest('F') },
            "unexpected-native-revision" => reopened with { HeldRevision = 44 },
            "wrote-native" => reopened with { NativeWrites = 1 },
            "acknowledged" => reopened with { HasAcknowledgment = true },
            "advanced-cursor" => reopened with { Cursor = 1 },
            _ => reopened with { Affected = affected }
        };

        if (defect is null) PreservesOwnedPrefixes(before, reopened, first, other, Digest('E'), 42);
        else Assert.ThrowsAny<XunitException>(() => PreservesOwnedPrefixes(before, reopened, first, other, Digest('E'), 42));
    }

    private static OwnedPrefix Prefix(NativeReplicaMediaScope scope, string name, char digest)
    {
        var key = new NativeReplicaMediaFileKey(scope, Digest('F'), NativeReplicaMedia.FileId(scope, name));
        return new(key, name, $"private/{name}.part", $"ownership/{name}.part", key, 32, 32, Digest(digest), Digest(digest), false);
    }

    private static string Digest(char value) => new(value, 64);
}
