using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies the staged catalog, committed-record, and missing-audio observations.</summary>
/// <remarks>2026-11-29: Add mock evidence for FR-PEERSYNC-001#ac-library-baseline, ac-committed-records,
/// and ac-missing-audio under TEST-PEERSYNC-001 before production binding.</remarks>
public sealed partial class DirectPeerSyncAcceptanceTests
{
    private static readonly Guid OriginalCatalog = new("17f75570-df67-4be6-94a0-450a9fd4ced8");
    private static readonly Guid Track = new("a25dffa5-03e9-4ac8-b8b8-9b026e93f9d4");
    private static readonly Guid AnotherTrack = new("46b98453-1744-43ee-a803-5af3fde91d97");
    private static readonly Guid FirstOccurrence = new("9e3628ca-e2fb-40a8-acf7-774c2460c950");
    private static readonly Guid SecondOccurrence = new("9a15e5a2-dd6d-45eb-81ba-81d8a6f8f8bd");
    private static readonly Guid Transfer = new("4640d214-e9f3-40fc-b420-b14ec0c6f363");

    /// <summary>Verifies resumable staging, stable IDs, and atomic activation for both destination choices.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LibraryBaseline_MatchesContract(bool existingCatalog) => VerifyBaseline(ObserveBaseline(existingCatalog), existingCatalog);

    /// <summary>Verifies that early, invalid, or identity-changing snapshot effects cannot satisfy the contract.</summary>
    [Theory]
    [InlineData("early binding")]
    [InlineData("lost resume offset")]
    [InlineData("changed digest accepted")]
    [InlineData("rewritten track identity")]
    [InlineData("publication without checkpoint")]
    [InlineData("unrelated catalog replaced")]
    public void BaselineRejectsInvalidObservations(string defect)
    {
        var good = ObserveBaseline(existingCatalog: true);
        var bad = defect switch
        {
            "early binding" => good with { AfterPartial = good.AfterActivation },
            "lost resume offset" => good with { ResumedOffset = 0 },
            "changed digest accepted" => good with { Rejection = "accepted" },
            "rewritten track identity" => good with { ActivatedTracks = [Track, Library] },
            "publication without checkpoint" => good with { AfterActivation = good.AfterActivation with { ThroughSequence = null } },
            "unrelated catalog replaced" => good with { OriginalTracks = [Track, AnotherTrack] },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        Assert.ThrowsAny<XunitException>(() => VerifyBaseline(bad, existingCatalog: true));
    }

    /// <summary>Verifies reciprocal committed delivery, receipt ordering, and conflict resolution.</summary>
    [Fact]
    public void CommittedRecords_MatchesContract() => VerifyRecords(ObserveRecords());

    /// <summary>Verifies that loss of direction, commit isolation, identity, or versions breaks the assertions.</summary>
    [Theory]
    [InlineData("batch escapes before commit")]
    [InlineData("missing reverse delivery")]
    [InlineData("acknowledges rollback")]
    [InlineData("replays effect")]
    [InlineData("changed duplicate accepted")]
    [InlineData("playlist collapses repeated track")]
    [InlineData("loses concurrent version")]
    [InlineData("resolves different values")]
    public void RecordsRejectInvalidObservations(string defect)
    {
        var good = ObserveRecords();
        var bad = defect switch
        {
            "batch escapes before commit" => good with { StagedVisibleToPeer = true },
            "missing reverse delivery" => good with { Origins = [Linux] },
            "acknowledges rollback" => good with { AfterFault = good.AfterFault with { Acknowledged = 28 } },
            "replays effect" => good with { Replay = good.Replay with { Effects = 2 } },
            "changed duplicate accepted" => good with { DuplicateChangedIntent = "accepted" },
            "playlist collapses repeated track" => good with { Entries = [good.Entries[0]] },
            "loses concurrent version" => good with { HeldVersions = ["windows:two"] },
            "resolves different values" => good with { LinuxResolved = "original" },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        Assert.ThrowsAny<XunitException>(() => VerifyRecords(bad));
    }

    /// <summary>Verifies that only missing approved audio publishes, preserving existing files and exact bytes.</summary>
    [Fact]
    public void MissingAudio_MatchesContract() => VerifyAudio(ObserveAudio());

    /// <summary>Verifies the assertions reject permission, resume, path and publication failures.</summary>
    [Theory]
    [InlineData("omits reciprocal permission")]
    [InlineData("resends matching audio")]
    [InlineData("accepts path escape")]
    [InlineData("resumes at unverified offset")]
    [InlineData("accepts corrupted bytes")]
    [InlineData("overwrites destination")]
    [InlineData("revoked job publishes")]
    [InlineData("replayed publication writes twice")]
    public void AudioRejectsInvalidObservations(string defect)
    {
        var good = ObserveAudio();
        var bad = defect switch
        {
            "omits reciprocal permission" => good with { Forbidden = "available" },
            "resends matching audio" => good with { MatchingRequests = 1 },
            "accepts path escape" => good with { UnsafeDestination = "available" },
            "resumes at unverified offset" => good with { ResumedOffset = 4097 },
            "accepts corrupted bytes" => good with { Corrupted = "available" },
            "overwrites destination" => good with { ExistingDigest = "new-file" },
            "revoked job publishes" => good with { Revoked = "available" },
            "replayed publication writes twice" => good with { Publications = 2 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        Assert.ThrowsAny<XunitException>(() => VerifyAudio(bad));
    }

    private static void VerifyBaseline(Baseline actual, bool existingCatalog)
    {
        Assert.Equal(new CatalogBinding(existingCatalog ? OriginalCatalog : null, null), actual.AfterPartial);
        Assert.Equal(1, actual.ResumedOffset);
        Assert.Equal("snapshot-mismatch", actual.Rejection);
        Assert.Equal(actual.AfterPartial, actual.AfterRejection);
        Assert.Equal(new CatalogBinding(Library, 27), actual.AfterActivation);
        Assert.Equal(new[] { Track, AnotherTrack }, actual.ActivatedTracks);
        Assert.Equal(existingCatalog ? new[] { OriginalCatalog } : [], actual.OriginalTracks);
    }

    private static Baseline ObserveBaseline(bool existingCatalog)
    {
        CatalogBinding old = new(existingCatalog ? OriginalCatalog : null, null);
        var peer = new ScriptedPeer(new("Stage first page and interrupt", old), new("Restart transfer", 1),
            new("Send changed manifest", "snapshot-mismatch"), new("Read current binding", old),
            new("Publish verified snapshot", new CatalogBinding(Library, 27)),
            new("Read activated track IDs", new[] { Track, AnotherTrack }), new("Read other catalog", existingCatalog ? new[] { OriginalCatalog } : []));
        return new(peer.Apply<CatalogBinding>("Stage first page and interrupt"), peer.Apply<int>("Restart transfer"),
            peer.Apply<string>("Send changed manifest"), peer.Apply<CatalogBinding>("Read current binding"),
            peer.Apply<CatalogBinding>("Publish verified snapshot"), peer.Apply<Guid[]>("Read activated track IDs"), peer.Apply<Guid[]>("Read other catalog"));
    }

    private static void VerifyRecords(Records actual)
    {
        Assert.False(actual.StagedVisibleToPeer);
        Assert.Equal(new[] { Linux, Windows }, actual.Origins);
        Assert.Equal(new Delivery(27, 27, 0), actual.AfterFault);
        Assert.Equal(new Delivery(28, 28, 1), actual.AfterCommit);
        Assert.Equal(actual.AfterCommit, actual.Replay);
        Assert.Equal("operation-intent-mismatch", actual.DuplicateChangedIntent);
        Assert.Equal(new[] { new OrderedEntry(FirstOccurrence, Track), new OrderedEntry(SecondOccurrence, Track) }, actual.Entries);
        Assert.Equal(new[] { "linux:one", "windows:two" }, actual.HeldVersions.OrderBy(head => head, StringComparer.Ordinal));
        Assert.Equal("reviewed-merge", actual.WindowsResolved);
        Assert.Equal(actual.WindowsResolved, actual.LinuxResolved);
    }

    private static Records ObserveRecords()
    {
        Delivery durable = new(28, 28, 1);
        var peer = new ScriptedPeer(new("Stage offline local batch", false), new("Commit and exchange both origins", new[] { Linux, Windows }),
            new("Interrupt receive before commit", new Delivery(27, 27, 0)), new("Retry and commit once", durable), new("Repeat delivered operation", durable),
            new("Repeat with changed payload", "operation-intent-mismatch"),
            new("Read playlist order", new[] { new OrderedEntry(FirstOccurrence, Track), new OrderedEntry(SecondOccurrence, Track) }),
            new("Read concurrent heads", new[] { "windows:two", "linux:one" }), new("Read Linux merge", "reviewed-merge"), new("Read Windows merge", "reviewed-merge"));
        return new(peer.Apply<bool>("Stage offline local batch"), peer.Apply<Guid[]>("Commit and exchange both origins"),
            peer.Apply<Delivery>("Interrupt receive before commit"), peer.Apply<Delivery>("Retry and commit once"),
            peer.Apply<Delivery>("Repeat delivered operation"), peer.Apply<string>("Repeat with changed payload"),
            peer.Apply<OrderedEntry[]>("Read playlist order"), peer.Apply<string[]>("Read concurrent heads"),
            peer.Apply<string>("Read Linux merge"), peer.Apply<string>("Read Windows merge"));
    }

    private static void VerifyAudio(Audio actual)
    {
        Assert.Equal("audio-direction-denied", actual.Forbidden);
        Assert.Equal(0, actual.MatchingRequests);
        Assert.Equal("unsafe-destination", actual.UnsafeDestination);
        Assert.Equal(4096, actual.ResumedOffset);
        Assert.Equal("digest-mismatch", actual.Corrupted);
        Assert.Equal("local-file", actual.ExistingDigest);
        Assert.Equal("agreement-revoked", actual.Revoked);
        Assert.Equal(new AudioFile(Transfer, "Artist/Album/Track.flac", "verified-file"), actual.Available);
        Assert.Equal(1, actual.Publications);
    }

    private static Audio ObserveAudio()
    {
        var peer = new ScriptedPeer(new("Request forbidden direction", "audio-direction-denied"), new("Request matching audio", 0),
            new("Review unsafe destination", "unsafe-destination"), new("Restart after verified chunk", 4096),
            new("Receive changed bytes", "digest-mismatch"), new("Verify existing destination bytes", "local-file"),
            new("Publish under revoked scope", "agreement-revoked"), new("Publish verified file", new AudioFile(Transfer, "Artist/Album/Track.flac", "verified-file")),
            new("Recover after exact publication", 1));
        return new(peer.Apply<string>("Request forbidden direction"), peer.Apply<int>("Request matching audio"), peer.Apply<string>("Review unsafe destination"),
            peer.Apply<int>("Restart after verified chunk"), peer.Apply<string>("Receive changed bytes"), peer.Apply<string>("Verify existing destination bytes"),
            peer.Apply<string>("Publish under revoked scope"), peer.Apply<AudioFile>("Publish verified file"), peer.Apply<int>("Recover after exact publication"));
    }

    /// <summary>Observes catalog identity and its checkpoint together.</summary>
    private sealed record CatalogBinding(Guid? Catalog, long? ThroughSequence);

    /// <summary>Keeps prepublication and final observations separate.</summary>
    private sealed record Baseline(CatalogBinding AfterPartial, int ResumedOffset, string Rejection, CatalogBinding AfterRejection,
        CatalogBinding AfterActivation, Guid[] ActivatedTracks, Guid[] OriginalTracks);

    /// <summary>Records durable receive and acknowledgment positions with the effect count.</summary>
    private sealed record Delivery(long Through, long Acknowledged, int Effects);

    /// <summary>Distinguishes multiple occurrences of the same track.</summary>
    private sealed record OrderedEntry(Guid Entry, Guid Track);

    /// <summary>Records delivery, playlist identity, and explicit conflict resolution on both peers.</summary>
    private sealed record Records(bool StagedVisibleToPeer, Guid[] Origins, Delivery AfterFault, Delivery AfterCommit, Delivery Replay,
        string DuplicateChangedIntent, OrderedEntry[] Entries, string[] HeldVersions, string LinuxResolved, string WindowsResolved);

    /// <summary>Records the published transfer, validated relative path, and content identity.</summary>
    private sealed record AudioFile(Guid Id, string Destination, string Digest);

    /// <summary>Records byte verification and file state at the transfer boundaries.</summary>
    private sealed record Audio(string Forbidden, int MatchingRequests, string UnsafeDestination, int ResumedOffset, string Corrupted,
        string ExistingDigest, string Revoked, AudioFile Available, int Publications);
}
