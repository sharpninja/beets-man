using System.Security.Cryptography;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.DirectPeerAudioStageAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks receiver staging observations with independent positive and negative inputs.</summary>
/// <remarks>2026-11-30: Qualify the receiver stage assertions before implementing TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerAudioStageMockTests
{
    /// <summary>Rejects unstable transfer IDs and writes outside the reviewed command intent.</summary>
    /// <remarks>2026-11-30: Qualify the normal audio command observations before implementing TEST-PEERSYNC-001.</remarks>
    [Fact]
    public void AudioRequestKeepsItsIdentityWhileOfflineAndAfterPublication()
    {
        var operation = new Guid("35baa348-340a-4dd3-8064-543fd6c681c7");
        var accepted = new RequestObservation(operation, operation, operation, true, true, true, true, Expected);
        VerifyRequestAdmission(accepted, operation);
        RequestObservation[] faults = [accepted with { InitialTransfer = null }, accepted with { ReplayedTransfer = null },
            accepted with { AvailableTransfer = null }, accepted with { QueuedWhileOffline = false }, accepted with { ChangedIntentRejected = false },
            accepted with { WrongVersionRejected = false }, accepted with { RootRequired = false }, accepted with { AvailableBytes = Expected[..^1] }];
        foreach (var fault in faults)
            Assert.ThrowsAny<XunitException>(() => VerifyRequestAdmission(fault, operation));
    }

    /// <summary>Checks that publication assertions catch replacement, missing receipts and unsafe paths.</summary>
    /// <remarks>2026-11-30: Qualify the destination publication observations before implementation for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public void PublicationPreservesExistingFilesAndUsesVerifiedBytes()
    {
        var accepted = new PublicationObservation(Expected, [77, 55, 33], true, true, true, true, true, true);
        VerifyPublication(accepted);
        PublicationObservation[] faults = [accepted with { PublishedBytes = Expected[..^1] }, accepted with { ExistingDifferentBytes = Expected },
            accepted with { MatchedExisting = false }, accepted with { IdenticalReceiptAfterReopen = false }, accepted with { ApprovedPathKept = false },
            accepted with { EscapingPathRejected = false }, accepted with { UnverifiedFileRejected = false }, accepted with { RevokedWriteRejected = false }];
        foreach (var fault in faults)
            Assert.ThrowsAny<XunitException>(() => VerifyPublication(fault));
    }

    /// <summary>Checks that wired transfer assertions distinguish valid resume from incorrect or unauthorized effects.</summary>
    /// <remarks>2026-11-30: Qualify pinned transfer assertions before the LAN implementation for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public void PinnedAudioResumesFromTheCommittedRange()
    {
        var audio = new byte[70 * 1024];
        audio[^1] = 42;
        var accepted = new WireObservation(32 * 1024, audio.Length, audio, true, true, true, true);
        VerifyWire(accepted, audio);
        WireObservation[] faults = [accepted with { FirstCommit = 0 }, accepted with { FinalCommit = audio.Length - 1 },
            accepted with { FinalBytes = new byte[audio.Length] }, accepted with { WrongVersionRejected = false },
            accepted with { ChangedOfferRejected = false }, accepted with { WrongRangeDigestRejected = false },
            accepted with { UnapprovedScopeRejected = false }];
        foreach (var fault in faults)
            Assert.ThrowsAny<XunitException>(() => VerifyWire(fault, audio));
    }

    /// <summary>Checks that the receiving journal assertions reject every eligible incorrect effect.</summary>
    /// <remarks>2026-11-30: Qualify exact agreement and restart coverage for TEST-PEERSYNC-001.</remarks>
    [Fact]
    public void TransfersRequireTheOriginalOfferRootAndAgreement()
    {
        var prefix = Convert.ToHexString(SHA256.HashData(Expected[..3]));
        var accepted = new JournalObservation(true, true, true, 3, prefix, true, 3);
        VerifyJournal(accepted, prefix);
        JournalObservation[] faults = [accepted with { ExactReplay = false }, accepted with { ChangedOfferRejected = false },
            accepted with { WrongRootRejected = false }, accepted with { ReopenedOffset = 0 }, accepted with { ReopenedDigest = string.Empty },
            accepted with { RevokedAppendRejected = false }, accepted with { RetainedBytes = 4 }];
        foreach (var fault in faults)
            Assert.ThrowsAny<XunitException>(() => VerifyJournal(fault, prefix));
    }

    [Fact]
    public void ValidStageRetainsOnlyVerifiedBytes()
    {
        var digest = Convert.ToHexString(SHA256.HashData(Expected));
        var valid = new Observation(Expected[..3], Expected, Expected.Length, digest, true, true, true, true, true, true);
        Verify(valid, digest);

        Observation[] faults = [valid with { RetainedPrefix = Expected[..4] }, valid with { FinalBytes = Expected[..^1] },
            valid with { VerifiedBytes = 4 }, valid with { VerifiedDigest = string.Empty }, valid with { Completed = false },
            valid with { BadOffsetRejected = false }, valid with { BadChunkRejected = false }, valid with { BadLengthRejected = false },
            valid with { BadPrefixRejected = false }, valid with { BadFinalRejected = false }];
        foreach (var fault in faults)
            Assert.ThrowsAny<XunitException>(() => Verify(fault, digest));
    }
}
