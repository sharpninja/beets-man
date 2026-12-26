using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the native tag publication proof against independent Windows file observations.</summary>
/// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001
/// distinguish reused, mutated and incorrectly identified destinations from an approved replacement.</remarks>
public sealed class NativeTagPublicationIdentityMockTests
{
    private static readonly NativeMaintenanceMedia Original = new(
        "artist/track.flac", 300, new string('A', 64), "win:volume:old-file:original-creation");

    private static readonly NativeMaintenanceMedia Candidate = new(
        "artist/track.flac", 320, new string('B', 64), "win:volume:new-file:original-creation");

    /// <summary>Accepts a distinct file with the same proof before commit and after reopening.</summary>
    [Fact]
    public void AcceptsTheExactReopenedReplacement()
    {
        var independentReadback = new NativeMaintenanceMedia(
            "artist/track.flac", 320, new string('B', 64), "win:volume:new-file:original-creation");

        NativeTagPublicationAssertions.Verify(Original, Candidate, independentReadback, Candidate);
    }

    /// <summary>Rejects differing creation timestamps even when the file index and bytes match.</summary>
    [Fact]
    public void RejectsThePreCommitIdentityBeforeWindowsInheritsTheOldCreationTime()
    {
        var preparedWithNewCreation = Candidate with { OwnerIdentity = "win:volume:new-file:new-creation" };

        Assert.ThrowsAny<XunitException>(() =>
            NativeTagPublicationAssertions.Verify(Original, preparedWithNewCreation, Candidate, Candidate));
    }

    /// <summary>Rejects proving a different object, digest, size, or path as the replacement.</summary>
    /// <param name="mismatch">The independently altered part of the readback proof.</param>
    [Theory]
    [InlineData("owner")]
    [InlineData("bytes")]
    [InlineData("size")]
    [InlineData("path")]
    public void RejectsWrongReadback(string mismatch)
    {
        var reopened = mismatch switch
        {
            "owner" => Candidate with { OwnerIdentity = "win:volume:other-file:original-creation" },
            "bytes" => Candidate with { Sha256 = new string('C', 64) },
            "size" => Candidate with { Length = 319 },
            "path" => Candidate with { RelativePath = "artist/other.flac" },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };

        Assert.ThrowsAny<XunitException>(() =>
            NativeTagPublicationAssertions.Verify(Original, Candidate, reopened, Candidate));
    }

    /// <summary>Rejects an accepted result that names the earlier file instead of the verified replacement.</summary>
    [Fact]
    public void RejectsReturningTheOriginalProof()
    {
        Assert.ThrowsAny<XunitException>(() =>
            NativeTagPublicationAssertions.Verify(Original, Candidate, Candidate, Original));
    }

    /// <summary>Accepts the original creation timestamp for the exact prepared Windows file and bytes.</summary>
    [Fact]
    public void AcceptsThePublishedWindowsFileFromAnEarlierProof()
    {
        var earlierProof = Candidate with { OwnerIdentity = "win:volume:new-file:new-creation" };

        NativeTagPublicationAssertions.VerifyWindowsRecovery(Original, earlierProof, Candidate, Candidate);
    }

    /// <summary>Rejects a mismatched file index, unexpected timestamp, or changed bytes during recovery.</summary>
    /// <param name="mismatch">The independently altered part of the restored proof.</param>
    [Theory]
    [InlineData("owner")]
    [InlineData("creation")]
    [InlineData("bytes")]
    public void RejectsTheWrongWindowsRecoveryProof(string mismatch)
    {
        var earlierProof = Candidate with { OwnerIdentity = "win:volume:new-file:new-creation" };
        var readback = mismatch switch
        {
            "owner" => Candidate with { OwnerIdentity = "win:volume:other-file:original-creation" },
            "creation" => Candidate with { OwnerIdentity = "win:volume:new-file:other-creation" },
            "bytes" => Candidate with { Sha256 = new string('C', 64) },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };

        Assert.ThrowsAny<XunitException>(() =>
            NativeTagPublicationAssertions.VerifyWindowsRecovery(Original, earlierProof, readback, readback));
    }}
