using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Host.Tests;

/// <summary>Exercises Registered author, Host, and recipient evidence before their real media generation transport is bound.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARYREPLICA-001#ac-durable-reconciliation, ac-mutual-enrollment, and ac-native-pending-track bind exact source media, recipient availability, and safe eventual replacement.</remarks>
public sealed class RegisteredEditMediaHandoffMockTests
{
    [Fact]
    public void RegisteredMetadataPublishesAheadOfPrivateAudioSeal()
    {
        CheckMetadataBeforeAudio(new Handoff());
    }

    [Theory]
    [InlineData("foreign-library")]
    [InlineData("wrong-registered-author")]
    [InlineData("wrong-agreement")]
    [InlineData("wrong-snapshot")]
    [InlineData("wrong-catalog")]
    [InlineData("wrong-author-position")]
    [InlineData("wrong-host-position")]
    [InlineData("wrong-operation")]
    [InlineData("wrong-approval")]
    [InlineData("wrong-item")]
    [InlineData("wrong-relative-path")]
    [InlineData("out-of-order")]
    [InlineData("wrong-range-digest")]
    [InlineData("wrong-range-length")]
    public void RegisteredUploadRejectsAlteredAuthorityAndChunksWithoutAdvancingPrefix(string change)
    {
        var transfer = new Handoff();
        CommitAuthorMetadata(transfer);
        var key = Fixture.Author;
        var range = Fixture.First;
        (key, range) = change switch
        {
            "foreign-library" => (key with { Library = 700 }, range),
            "wrong-registered-author" => (key with { Instance = 700 }, range),
            "wrong-agreement" => (key with { Agreement = 700 }, range),
            "wrong-snapshot" => (key with { Snapshot = 700 }, range),
            "wrong-catalog" => (key with { Catalog = 700 }, range),
            "wrong-author-position" => (key with { Position = 700 }, range),
            "wrong-host-position" => (key, range),
            "wrong-operation" => (key with { Operation = 700 }, range),
            "wrong-approval" => (key with { OriginalApproval = "unrelated-approval" }, range),
            "wrong-item" => (key with { StableItem = 700 }, range),
            "wrong-relative-path" => (key with { RelativePath = "foreign/other.flac" }, range),
            "out-of-order" => (key, Fixture.Last),
            "wrong-range-digest" => (key, range with { Digest = Fixture.PreviousDigest }),
            "wrong-range-length" => (key, Fixture.Chunk(0, Fixture.Incoming[..5])),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        var expected = change is "out-of-order" or "wrong-range-digest" or "wrong-range-length" ? TransferStatus.Conflict : TransferStatus.Denied;
        Assert.Equal(expected, transfer.Upload(key, range, string.Equals(change, "wrong-host-position", StringComparison.Ordinal) ? 700 : Fixture.HostPosition));
        Assert.Equal((0, Fixture.Digest([])), transfer.HostCheckpoint);
        Assert.Equal(Fixture.HostPosition, transfer.FeedPosition);
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.First));
    }

    [Fact]
    public void RegisteredUploadReplaysExactRangeAndRejectsDifferentBytesAtTheSameOffset()
    {
        var transfer = new Handoff();
        CommitAuthorMetadata(transfer);
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.First));
        var beforeReplay = transfer.HostCheckpoint;
        transfer = transfer.Reopen();
        Assert.Equal(TransferStatus.Replay, transfer.Upload(Fixture.Author, Fixture.First));
        var altered = Fixture.First.Bytes.ToArray();
        altered[4] ^= 0x20;
        Assert.Equal(TransferStatus.Conflict, transfer.Upload(Fixture.Author, Fixture.Chunk(0, altered)));
        Assert.Equal((NativeReplicaMedia.RangeBytes, Fixture.First.Digest), beforeReplay);
        Assert.Equal(beforeReplay, transfer.HostCheckpoint);
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.Last));
        Assert.Equal(TransferStatus.Accepted, transfer.SealHostAudio());
        Assert.Equal(Fixture.IncomingDigest, transfer.HostCheckpoint.Digest);
    }

    [Fact]
    public void RegisteredUploadFinalDigestMustMatchCompleteStagedBytes()
    {
        var transfer = new Handoff();
        CommitAuthorMetadata(transfer);
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.First));
        var alternative = Fixture.Chunk(Fixture.Last.Offset, [7, 8, 9]);
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, alternative));
        Assert.Equal(TransferStatus.Conflict, transfer.SealHostAudio());
        Assert.Equal(Fixture.HostPosition, transfer.FeedPosition);
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, Fixture.Last.Offset));
        Assert.Equal(Fixture.Incoming.Length, transfer.HostCheckpoint.Bytes);
    }

    [Fact]
    public void RegisteredUploadRevocationKeepsTheRetainedPrefixPrivateAfterReopen()
    {
        var transfer = new Handoff();
        CommitAuthorMetadata(transfer);
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.First));
        transfer.RevokeAuthor();
        transfer = transfer.Reopen();
        Assert.Equal(TransferStatus.Denied, transfer.Upload(Fixture.Author, Fixture.Last));
        Assert.Equal(TransferStatus.Denied, transfer.SealHostAudio());
        Assert.Equal((NativeReplicaMedia.RangeBytes, Fixture.First.Digest), transfer.HostCheckpoint);
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
    }

    [Fact]
    public void RegisteredRangeIsAvailableOnlyToTheCurrentRecipientAndCommittedPosition()
    {
        CheckAuthorizedOnwardRange(new Handoff());
    }

    [Fact]
    public void RegisteredMetadataReadbackKeepsSamePathAudioPendingUntilVerifiedOnDisk()
    {
        CheckRecipientGenerationFence(new Handoff());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegisteredReplacementRetainsACompetingFileEvenWhenItRepeatsPreviousBytes(bool matchesOldDigest)
    {
        var transfer = new Handoff();
        FinishUpload(transfer);
        Assert.Equal(TransferStatus.Accepted, transfer.ReadBackRecipientMetadata(Fixture.Recipient, Fixture.HostPosition));
        var competing = new LocalFile(OwnerIdentity: 400, matchesOldDigest ? Fixture.Previous : Fixture.Competing);
        transfer.SubstituteLocalAudio(competing);
        TransferBothRanges(transfer);
        Assert.Equal(TransferStatus.Conflict, transfer.PublishLocal());
        Assert.Equal(competing, transfer.LocalAudio);
        Assert.Equal(Fixture.IncomingDigest, transfer.RecipientCheckpoint.Digest);
        Assert.Equal(Fixture.HostPosition, transfer.MetadataCursor);
        Assert.False(transfer.Playable);
    }

    [Fact]
    public void RegisteredLatestGenerationCanTransferWhileEarlierCommittedMediaIsStillUnavailable()
    {
        var earlier = new Handoff();
        CommitAuthorMetadata(earlier);
        Assert.Null(earlier.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));

        var newestAuthor = Fixture.Author with { Operation = 17, Position = 18, OriginalApproval = "author-approval-17" };
        var nextPosition = Fixture.HostPosition + 1;
        byte[] latestBytes = [17, 18, 19];
        var latest = new Handoff(author: newestAuthor, hostPosition: nextPosition, incoming: latestBytes);
        CommitAuthorMetadata(latest);
        Assert.Equal(TransferStatus.Accepted, latest.ReadBackRecipientMetadata(Fixture.Recipient, nextPosition));
        Assert.False(latest.Playable);
        Assert.Equal(TransferStatus.Denied, latest.Upload(Fixture.Author, Fixture.Chunk(0, latestBytes), nextPosition));
        Assert.Equal(TransferStatus.Accepted, latest.Upload(newestAuthor, Fixture.Chunk(0, latestBytes), nextPosition));
        Assert.Equal(TransferStatus.Accepted, latest.SealHostAudio());
        var read = Assert.IsType<Range>(latest.ReadRange(Fixture.Recipient, nextPosition, 0));
        Assert.Equal(latestBytes, read.Bytes);
        Assert.Null(earlier.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
    }

    [Theory]
    [InlineData(UnsafeHandoff.ServePartialAudio)]
    [InlineData(UnsafeHandoff.ServeAfterRevocation)]
    [InlineData(UnsafeHandoff.ReusePriorPlayableReceipt)]
    public void IndependentAssertionsRejectUnsafeRegisteredMediaOwners(UnsafeHandoff fault)
    {
        var fake = new Handoff(fault);
        var error = Record.Exception(() =>
        {
            switch (fault)
            {
                case UnsafeHandoff.ServePartialAudio: CheckMetadataBeforeAudio(fake); break;
                case UnsafeHandoff.ServeAfterRevocation: CheckAuthorizedOnwardRange(fake); break;
                case UnsafeHandoff.ReusePriorPlayableReceipt: CheckRecipientGenerationFence(fake); break;
                default: throw new ArgumentOutOfRangeException(nameof(fault));
            }
        });
        Assert.NotNull(error);
        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(error);
    }

    private static void CheckMetadataBeforeAudio(Handoff transfer)
    {
        Assert.Equal(TransferStatus.Denied, transfer.Upload(Fixture.Author, Fixture.First));
        transfer.CommitAuthor();
        Assert.Equal(TransferStatus.Denied, transfer.Upload(Fixture.Author, Fixture.First));
        Assert.Equal(TransferStatus.Accepted, transfer.CommitHostMetadata());
        Assert.Equal(Fixture.HostPosition, transfer.FeedPosition);
        Assert.Equal(TransferStatus.Accepted, transfer.ReadBackRecipientMetadata(Fixture.Recipient, Fixture.HostPosition));
        Assert.False(transfer.Playable);
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.First));
        Assert.Equal(TransferStatus.Pending, transfer.SealHostAudio());
        Assert.Equal(Fixture.HostPosition, transfer.FeedPosition);
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.Last));
        Assert.Equal(TransferStatus.Accepted, transfer.SealHostAudio());
    }

    private static void CheckAuthorizedOnwardRange(Handoff transfer)
    {
        FinishUpload(transfer);
        Assert.Null(transfer.ReadRange(Fixture.Recipient with { Snapshot = 800 }, Fixture.HostPosition, 0));
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition + 1, 0));
        var received = Assert.IsType<Range>(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
        Assert.Equal(Fixture.First.Bytes, received.Bytes);
        Assert.Equal(Fixture.First.Digest, received.Digest);
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, Fixture.Last.Offset, revokeAfterRead: true));
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
    }

    private static void CheckRecipientGenerationFence(Handoff transfer)
    {
        CommitAuthorMetadata(transfer);
        Assert.True(transfer.Playable);
        Assert.Equal(TransferStatus.Accepted, transfer.ReadBackRecipientMetadata(Fixture.Recipient, Fixture.HostPosition));
        Assert.Equal(Fixture.HostPosition, transfer.MetadataCursor);
        Assert.Equal(Fixture.Author.StableItem, transfer.RecipientStableItem);
        Assert.Equal(Fixture.Author.RelativePath, transfer.RecipientPath);
        Assert.Equal(Fixture.Previous, transfer.LocalAudio.Bytes);
        Assert.False(transfer.Playable);
        Assert.Null(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
        CompleteAudio(transfer);
        TransferBothRanges(transfer);
        Assert.Equal(TransferStatus.Accepted, transfer.PublishLocal());
        Assert.Equal(Fixture.IncomingDigest, Fixture.Digest(transfer.LocalAudio.Bytes));
        Assert.Equal(Fixture.Incoming, transfer.LocalAudio.Bytes);
        Assert.NotEqual(Fixture.PriorFileIdentity, transfer.LocalAudio.OwnerIdentity);
        Assert.True(transfer.Playable);
        Assert.Equal(TransferStatus.Replay, transfer.Reopen().PublishLocal());
    }

    private static void FinishUpload(Handoff transfer)
    {
        CommitAuthorMetadata(transfer);
        CompleteAudio(transfer);
    }

    private static void CommitAuthorMetadata(Handoff transfer)
    {
        transfer.CommitAuthor();
        Assert.Equal(TransferStatus.Accepted, transfer.CommitHostMetadata());
    }

    private static void CompleteAudio(Handoff transfer)
    {
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.First));
        Assert.Equal(TransferStatus.Accepted, transfer.Upload(Fixture.Author, Fixture.Last));
        Assert.Equal(TransferStatus.Accepted, transfer.SealHostAudio());
    }

    private static void TransferBothRanges(Handoff transfer)
    {
        var first = Assert.IsType<Range>(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, 0));
        var last = Assert.IsType<Range>(transfer.ReadRange(Fixture.Recipient, Fixture.HostPosition, Fixture.Last.Offset));
        Assert.Equal(TransferStatus.Accepted, transfer.Download(Fixture.Recipient, Fixture.HostPosition, first));
        Assert.Equal(TransferStatus.Replay, transfer.Download(Fixture.Recipient, Fixture.HostPosition, first));
        Assert.Equal(TransferStatus.Pending, transfer.PublishLocal());
        Assert.Equal(TransferStatus.Accepted, transfer.Download(Fixture.Recipient, Fixture.HostPosition, last));
    }

    public enum UnsafeHandoff { None, ServePartialAudio, ServeAfterRevocation, ReusePriorPlayableReceipt }

    private enum TransferStatus { Accepted, Replay, Pending, Denied, Conflict }

    private sealed record AuthorScope(int Library, int Instance, int Agreement, int Snapshot, int Catalog, int Operation,
        int Position, string OriginalApproval, int StableItem, string RelativePath);

    private sealed record RecipientScope(int Library, int Instance, int Agreement, int Snapshot, int Catalog);

    private sealed record Range(int Offset, byte[] Bytes, string Digest);

    private sealed record LocalFile(int OwnerIdentity, byte[] Bytes);

    private static class Fixture
    {
        internal const long HostPosition = 12;
        internal const int PriorFileIdentity = 33;
        internal static readonly AuthorScope Author = new(1, 2, 3, 4, 5, 6, 7, "author-approval-6", 8, "approved/recording.flac");
        internal static readonly RecipientScope Recipient = new(1, 22, 23, 24, 25);
        internal static readonly byte[] Incoming = [.. Enumerable.Range(0, NativeReplicaMedia.RangeBytes + 3).Select(index => (byte)(index % 251))];
        internal static readonly byte[] Previous = [11, 12, 13, 14];
        internal static readonly byte[] Competing = [22, 23, 24, 25];
        internal static string IncomingDigest => Digest(Incoming);
        internal static string PreviousDigest => Digest(Previous);
        internal static Range First => Chunk(0, Incoming[..NativeReplicaMedia.RangeBytes]);
        internal static Range Last => Chunk(NativeReplicaMedia.RangeBytes, Incoming[NativeReplicaMedia.RangeBytes..]);

        internal static Range Chunk(int offset, byte[] bytes) => new(offset, bytes, Digest(bytes));
        internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }

    private sealed class DurableHandoff
    {
        internal List<byte> Uploaded { get; } = [];
        internal List<byte> Downloaded { get; } = [];
        internal bool AuthorCommitted { get; set; }
        internal bool AuthorCurrent { get; set; } = true;
        internal bool RecipientCurrent { get; set; } = true;
        internal bool PublishedLocally { get; set; }
        internal bool HostAudioSealed { get; set; }
        internal long? FeedPosition { get; set; }
        internal long? MetadataCursor { get; set; }
        internal int? RecipientStableItem { get; set; }
        internal string? RecipientPath { get; set; }
        internal LocalFile LocalAudio { get; set; } = new(Fixture.PriorFileIdentity, Fixture.Previous);
    }

    private sealed class Handoff(UnsafeHandoff fault = UnsafeHandoff.None, DurableHandoff? retained = null,
        AuthorScope? author = null, long hostPosition = Fixture.HostPosition, byte[]? incoming = null)
    {
        private readonly DurableHandoff ledger = retained ?? new();
        private readonly AuthorScope authorKey = author ?? Fixture.Author;
        private readonly byte[] expectedBytes = incoming ?? Fixture.Incoming;

        internal long? FeedPosition => ledger.FeedPosition;
        internal long? MetadataCursor => ledger.MetadataCursor;
        internal int? RecipientStableItem => ledger.RecipientStableItem;
        internal string? RecipientPath => ledger.RecipientPath;
        internal LocalFile LocalAudio => ledger.LocalAudio;
        internal (int Bytes, string Digest) HostCheckpoint => (ledger.Uploaded.Count, Fixture.Digest([.. ledger.Uploaded]));
        internal (int Bytes, string Digest) RecipientCheckpoint => (ledger.Downloaded.Count, Fixture.Digest([.. ledger.Downloaded]));
        internal bool Playable => MetadataCursor is null || ledger.PublishedLocally || fault == UnsafeHandoff.ReusePriorPlayableReceipt;

        internal void CommitAuthor() => ledger.AuthorCommitted = true;
        internal void RevokeAuthor() => ledger.AuthorCurrent = false;
        internal Handoff Reopen() => new(fault, ledger, authorKey, hostPosition, expectedBytes);
        internal void SubstituteLocalAudio(LocalFile file) => ledger.LocalAudio = file;

        internal TransferStatus Upload(AuthorScope key, Range part, long position = Fixture.HostPosition) =>
            ledger.AuthorCommitted && ledger.AuthorCurrent && key == authorKey && FeedPosition == position
                ? Append(ledger.Uploaded, part) : TransferStatus.Denied;

        internal TransferStatus CommitHostMetadata()
        {
            if (!ledger.AuthorCommitted || !ledger.AuthorCurrent) return TransferStatus.Denied;
            if (FeedPosition.HasValue) return TransferStatus.Replay;
            ledger.FeedPosition = hostPosition;
            return TransferStatus.Accepted;
        }

        internal TransferStatus SealHostAudio()
        {
            if (!ledger.AuthorCurrent || !FeedPosition.HasValue) return TransferStatus.Denied;
            if (ledger.Uploaded.Count != expectedBytes.Length)
            {
                if (fault == UnsafeHandoff.ServePartialAudio) ledger.HostAudioSealed = true;
                return TransferStatus.Pending;
            }
            if (!string.Equals(HostCheckpoint.Digest, Fixture.Digest(expectedBytes), StringComparison.Ordinal))
                return TransferStatus.Conflict;
            ledger.HostAudioSealed = true;
            return TransferStatus.Accepted;
        }

        internal Range? ReadRange(RecipientScope scope, long position, int offset, bool revokeAfterRead = false)
        {
            if (!ledger.RecipientCurrent || scope != Fixture.Recipient || position != FeedPosition || !ledger.HostAudioSealed || offset < 0 || offset >= ledger.Uploaded.Count ||
                offset % NativeReplicaMedia.RangeBytes != 0) return null;
            var bytes = ledger.Uploaded.GetRange(offset, Math.Min(NativeReplicaMedia.RangeBytes, ledger.Uploaded.Count - offset)).ToArray();
            if (revokeAfterRead) ledger.RecipientCurrent = false;
            return ledger.RecipientCurrent || fault == UnsafeHandoff.ServeAfterRevocation ? Fixture.Chunk(offset, bytes) : null;
        }

        internal TransferStatus ReadBackRecipientMetadata(RecipientScope scope, long position)
        {
            if (!ledger.RecipientCurrent || scope != Fixture.Recipient || position != FeedPosition) return TransferStatus.Denied;
            ledger.RecipientStableItem = authorKey.StableItem;
            ledger.RecipientPath = authorKey.RelativePath;
            ledger.MetadataCursor = position;
            return TransferStatus.Accepted;
        }

        internal TransferStatus Download(RecipientScope scope, long position, Range part) =>
            ledger.RecipientCurrent && scope == Fixture.Recipient && MetadataCursor == position ? Append(ledger.Downloaded, part) : TransferStatus.Denied;

        internal TransferStatus PublishLocal()
        {
            if (!ledger.RecipientCurrent || MetadataCursor is null) return TransferStatus.Denied;
            if (ledger.PublishedLocally) return TransferStatus.Replay;
            if (ledger.Downloaded.Count != expectedBytes.Length) return TransferStatus.Pending;
            if (!string.Equals(RecipientCheckpoint.Digest, Fixture.Digest(expectedBytes), StringComparison.Ordinal) ||
                LocalAudio.OwnerIdentity != Fixture.PriorFileIdentity ||
                !string.Equals(Fixture.Digest(LocalAudio.Bytes), Fixture.PreviousDigest, StringComparison.Ordinal)) return TransferStatus.Conflict;
            ledger.LocalAudio = new(Fixture.PriorFileIdentity + 1, [.. ledger.Downloaded]);
            ledger.PublishedLocally = true;
            return TransferStatus.Accepted;
        }

        private TransferStatus Append(List<byte> stage, Range part)
        {
            if (part.Offset < 0 || part.Offset >= expectedBytes.Length || part.Offset % NativeReplicaMedia.RangeBytes != 0 ||
                part.Bytes.Length != Math.Min(NativeReplicaMedia.RangeBytes, expectedBytes.Length - part.Offset) ||
                !string.Equals(part.Digest, Fixture.Digest(part.Bytes), StringComparison.Ordinal) || part.Offset > stage.Count)
                return TransferStatus.Conflict;
            if (part.Offset < stage.Count)
                return stage.GetRange(part.Offset, part.Bytes.Length).SequenceEqual(part.Bytes) ? TransferStatus.Replay : TransferStatus.Conflict;
            stage.AddRange(part.Bytes);
            return TransferStatus.Accepted;
        }
    }
}
