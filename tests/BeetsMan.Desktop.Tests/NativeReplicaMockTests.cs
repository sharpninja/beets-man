using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises complete-replica behavior against test-owned local state and controllable failures.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-direct-discovery, ac-full-replica, ac-mutual-enrollment, ac-native-pending-track, ac-baseline-resume, ac-durable-reconciliation, ac-local-review and ac-recovery-snapshot.</remarks>
public sealed class NativeReplicaMockTests
{
    private static readonly Peer First = new("source-a", "Studio", "192.0.2.8");
    private static readonly Peer Second = new("source-b", "Studio", "192.0.2.9");
    private static readonly Terms Full = new("shared-catalog", First.Id, "receiver", 4, true);
    private static readonly string[] Denials = ["narrow", "edited", "refused", "expired", "stale", "replayed", "mismatch"];
    private static readonly NativeTrack[] SourceTracks =
    [
        new("track-1", 11, "artist/track-1.flac", "one-digest", "Track one"),
        new("track-2", 19, "artist/track-2.flac", "two-digest", "Track two")
    ];
    private static readonly byte[] PendingBytes = [0x46, 0x4c, 0x41, 0x43, 0x30, 0x31];
    private const string PendingDigest = "3E7D0616FE3DFA6195DA3C907FC2BADA48427255D0BCDF94478430B2C7C1F8F8";

    [Theory]
    [InlineData("direct-sync", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("direct-sync", "name only", "retain distinct identities")]
    [InlineData("direct-sync", "discovery authorizes", "signature cannot grant access")]
    [InlineData("registered-host", "accept narrow", "replayed and mismatched terms must be denied")]
    [InlineData("direct-sync", "accept replay", "replayed and mismatched terms must be denied")]
    [InlineData("registered-host", "revoke retry", "stop exchange and retries")]
    [InlineData("direct-sync", "revoke removes data", "preserve all retained replica and private bytes")]
    public void CompleteReplicaAgreementLifecycle(string route, string fault, string? rejection)
    {
        using var fixture = new ReplicaAgreementFixture();
        fixture.SeedRetainedFiles();
        var originalFiles = fixture.ReadRetainedFiles();
        var observers = new ReplicaAgreementFixture.Observers();
        var agreement = fixture.Attach(route, fault, Full, observers);
        var clock = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        agreement.Clock = clock;
        observers.Publish("music-local-link", [First, Second]);
        Assert.Empty(agreement.ReadCandidates());
        agreement.EnableDiscovery(true);
        observers.Publish("foreign-link", [First]);
        Assert.Empty(agreement.ReadCandidates());
        observers.Publish("music-local-link", [First, Second]);
        var initial = agreement.ReadCandidates();
        observers.Publish("music-local-link", [Second with { Address = "192.0.2.29" }]);
        var updated = agreement.ReadCandidates();
        agreement.BeginRegisteredEnrollment("registered-host-a");
        _ = agreement.ReadOrTransfer("discover");
        var narrow = Full with { AllMedia = false, Revision = Full.Revision - 1 };
        agreement.ImportNarrowAgreement(new("previous-limited", narrow, clock.AddHours(1), route));
        var upgrade = fixture.Attach(route, fault, Full, observers);
        upgrade.Clock = clock;
        var legacyNeedsUpgrade = upgrade.ReadLegacyScope("previous-limited") == narrow &&
            !upgrade.ExecuteTransfer("previous-limited", retry: false);
        Assert.True(upgrade.RequestUpgrade("previous-limited", new("full", Full, clock.AddHours(1), route)));
        _ = upgrade.ExecuteTransfer("full", retry: false);
        upgrade.Approve("full", Full.Source, Full);
        _ = upgrade.ExecuteTransfer("full", retry: false);
        Assert.True(upgrade.RequestUpgrade("previous-limited", new("reverse", Full, clock.AddHours(1), route)));
        upgrade.Approve("reverse", Full.Recipient, Full);
        _ = upgrade.ExecuteTransfer("reverse", retry: false);
        var readsBefore = agreement.DeliveredReads + upgrade.DeliveredReads;
        upgrade.Approve("full", Full.Recipient, Full);
        var accepted = upgrade.ReadAccepted("full");
        var reopened = fixture.Attach(route, fault, Full, observers);
        reopened.Clock = clock;
        var retained = reopened.ReadAccepted("full");
        var acceptedTransfer = reopened.ExecuteTransfer("full", retry: false);
        var readsBeforeRevoke = reopened.DeliveredReads;
        var proposed = new[]
        {
            (Name: "narrow", Modified: Full with { AllMedia = false }, Deadline: clock.AddHours(1)),
            (Name: "edited", Modified: Full, Deadline: clock.AddHours(1)),
            (Name: "refused", Modified: Full, Deadline: clock.AddHours(1)),
            (Name: "expired", Modified: Full, Deadline: clock.AddTicks(-1)),
            (Name: "stale", Modified: Full with { Revision = 3 }, Deadline: clock.AddHours(1)),
            (Name: "replayed", Modified: Full, Deadline: clock.AddHours(1)),
            (Name: "mismatch", Modified: Full with { Source = Second.Id }, Deadline: clock.AddHours(1))
        };
        var denied = new List<string>();
        foreach (var (name, terms, expiry) in proposed)
        {
            Offer(name, terms, expiry);
            if (name == "replayed")
            {
                Sign(name, terms);
                agreement.Revoke(name);
                Offer(name, terms, expiry);
            }
            if (name == "refused") agreement.Refuse(name);
            Sign(name, name == "edited" ? terms with { Recipient = "edited-receiver" } : terms);
            if (!agreement.ReadOrTransfer(name)) denied.Add(name);
        }
        reopened.Revoke("full");
        _ = reopened.ExecuteTransfer("full", retry: false);
        _ = reopened.ExecuteTransfer("full", retry: true);
        var observed = new AgreementObservation(initial, updated, agreement.SupportsRegisteredHost, readsBefore,
            accepted, retained, denied.ToArray(), reopened.DeliveredReads - readsBeforeRevoke, originalFiles, fixture.ReadRetainedFiles(),
            observers.DiscoverySubscriptions.ToArray(), observers.RegisteredEnrollments.ToArray(), legacyNeedsUpgrade,
            acceptedTransfer && observers.Transfers.Contains(new(route, "full", false)),
            observers.Transfers.Count(request => request.Offer == "full" && request.Retry));
        Verify(rejection, () => AgreementLifecycle(observed, [First, Second], [Second with { Address = "192.0.2.29" }],
            Full, Denials, originalFiles));

        void Offer(string id, Terms terms, DateTimeOffset expires) => agreement.Submit(new(id, terms, expires, route));
        void Sign(string id, Terms terms)
        {
            agreement.Approve(id, terms.Source, terms);
            agreement.Approve(id, terms.Recipient, terms);
        }
    }

    [Theory]
    [InlineData("direct-sync", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("direct-sync", "metadata only", "all agreed audio")]
    [InlineData("registered-host", "read only", "own a writable native catalog")]
    [InlineData("registered-host", "offline uses host", "must not issue host-only requests")]
    public void CompleteReplicaWorksOfflineAndReconciles(string route, string fault, string? rejection)
    {
        NativeTrack[] original =
        [
            SourceTracks[0] with { Digest = DigestBytes([11, 12, 13]), LocalAlbum = 101 },
            SourceTracks[1] with { Digest = DigestBytes([21, 22, 23]) }
        ];
        NativeTrack[] received = [original[0] with { LocalItemId = 2, LocalAlbum = 202 }, original[1] with { LocalItemId = 6 }];
        var album = new NativeReplicaAlbum("album-1", 101, "First record", "Independent artist", 1984);
        DesktopReplica[] copies =
        [
            new(First.Id, "source/music", "source-catalog", true, original, [album], ["track-1", "track-2"]),
            new("receiver", "target/music", "receiver-catalog", true, received, [album with { LocalAlbumId = 202 }], ["track-1", "track-2"])
        ];
        using var approvals = new ReplicaAgreementFixture();
        using var fixture = new ReplicaCopyFixture(original, album);
        var agreement = approvals.Attach(route, "", Full);
        agreement.Clock = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        agreement.Submit(new("full", Full, agreement.Clock.AddHours(1), route));
        var first = fixture.Attach(route, fault, agreement, "full");
        Assert.False(first.ReceiveFullCopy());
        agreement.Approve("full", First.Id, Full);
        Assert.False(first.ReceiveFullCopy());
        agreement.Approve("full", "receiver", Full);
        Assert.True(first.ReceiveFullCopy());

        var player = new List<ReplicaPlaybackCall>();
        var reopened = fixture.Attach(route, fault, agreement, "full", player);
        reopened.Disconnect();
        DesktopReplica[] offline = [reopened.ReadLocalReplica(First.Id), reopened.ReadLocalReplica("receiver")];
        _ = reopened.PlayLocally(First.Id, "track-1");
        _ = reopened.PlayLocally("receiver", "track-2");
        var absent = reopened.ReviewEdit(First.Id, "track-1", "Track one", "unapproved", "not-approved");
        var denied = !reopened.EditLocalTrack(absent);
        var firstEdit = reopened.ReviewEdit(First.Id, "track-1", "Track one", "Track one from source", "desktop-title");
        reopened.ApproveEdit(firstEdit);
        var acceptedSource = reopened.EditLocalTrack(firstEdit);
        var secondEdit = reopened.ReviewEdit("receiver", "track-2", "Track two", "Track two from receiver", "receiver-title");
        reopened.ApproveEdit(secondEdit);
        var acceptedReceiver = reopened.EditLocalTrack(secondEdit);
        reopened.EditAppRecord(First.Id, "favorite", "track-1", "desktop-favorite");
        reopened.EditAppRecord("receiver", "playlist", "track-2,track-1,track-2", "host-playlist-order");
        reopened.EditAppRecord("receiver", "history", "track-2", "host-history");
        var hostOnly = reopened.EditHostOnly();
        reopened.Connect();
        var delivered = reopened.Deliver();
        var observed = new ReplicaObservation(route, offline, delivered, reopened.NativeTitles(First.Id), reopened.ReadPrivate(),
            reopened.OfflineRemoteRequests, reopened.AppNativeCatalogRows, acceptedSource, acceptedReceiver, hostOnly,
            reopened.NativeTitles("receiver"), reopened.ReadAppRecord(First.Id, "playlist"), reopened.ReadAppRecord("receiver", "favorite"),
            reopened.ReadAppRecord(First.Id, "history"), player.ToArray(), denied);
        Verify(rejection, () => CompleteWritableCopies(observed, route, copies,
            ["desktop-title", "desktop-favorite", "receiver-title", "host-playlist-order", "host-history"],
            ["Track one from source", "Track two from receiver"], [$"private.flac:{DigestBytes([90, 91, 92])}"],
            [new(First.Id, "track-1", fixture.MediaPath(First.Id, original[0].Path)),
             new("receiver", "track-2", fixture.MediaPath("receiver", original[1].Path))]));
    }

    [Theory]
    [InlineData(true, "", null)]
    [InlineData(false, "", null)]
    [InlineData(true, "app placeholder", "exact item and album identities")]
    [InlineData(true, "wrong native id", "exact item and album identities")]
    [InlineData(true, "wrong scope", "exact item and album identities")]
    [InlineData(true, "plays corrupt media", "remain unavailable")]
    [InlineData(false, "plays pending media", "remain unavailable")]
    public void MetadataOnlyItemExistsInNativeBeets(bool hasAlbum, string fault, string? rejection)
    {
        var calls = new List<string>();
        using var fixture = new ReplicaPendingFixture(fault, calls);
        var input = new ReplicaPendingFixture.Metadata("receiver-catalog", "track-1", "Pending item",
            hasAlbum ? "Pending album" : null, PendingDigest);
        fixture.Apply(input);
        var native = fixture.ReadItem(input.Catalog);
        var album = fixture.ReadAlbum(input.Catalog);
        var before = fixture.TryPlay(input);
        fixture.ReceiveAudio([0x46, 0x4c, 0x41, 0x43, 0x30, 0x32]);
        var corrupt = fixture.TryPlay(input);
        var beforeVerification = calls.Count;
        fixture.ReceiveAudio(PendingBytes);
        var accepted = fixture.TryPlay(input);
        var writes = fixture.Calls.Where(call => call.Kind == "Item")
            .Select(call => new NativeMaterialization(call.Catalog, call.StableId, native?.Id ?? 0, native?.Album)).ToArray();
        var observed = new PendingObservation(input.Catalog, native?.StableId ?? input.StableId, native?.Id ?? 0, native?.Album,
            before, corrupt, accepted, fixture.AudioDigest(), writes, native?.Title, album?.Title, fixture.PlaceholderCount,
            beforeVerification, calls.Count - beforeVerification);
        Verify(rejection, () => MetadataMayPrecedeAudio(observed, "receiver-catalog", "track-1",
            PendingDigest, 2, hasAlbum ? 14 : null));
    }

    /// <summary>Reopens and verifies the original transfer across separately scoped interrupted collisions.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and TEST-LIBRARYREPLICA-001#ac-mock-then-bind witness actual pending-file and intent damage independently from the response.</remarks>
    [Theory]
    [InlineData("", null)]
    [InlineData("publish early", "checkpoint must remain private")]
    [InlineData("publish metadata early", "Staged metadata must remain private")]
    [InlineData("checkpoint not activated", "starting checkpoint must become visible together")]
    [InlineData("wrong metadata owner", "starting checkpoint must become visible together")]
    [InlineData("metadata changes without id", "starting checkpoint must become visible together")]
    [InlineData("overwrite foreign partial", "preserve the original partial bytes and owner intent")]
    [InlineData("replace conflict", "retain its original bytes pending review")]
    public void CompleteReplicaBaselineResumes(string fault, string? rejection)
    {
        using var fixture = new ReplicaBaselineFixture();
        var initial = fixture.Attach(fault);
        var before = initial.ReadActive();
        var privateBefore = initial.PrivateFiles();
        BaselineNativeRow[] manifest =
        [
            new("album-a", "Album", "Shared record", null, 1984),
            new("track-1", "Item", "Shared album track", "album-a", 1984),
            new("track-2", "Item", "Shared singleton", null, 1991)
        ];
        initial.Stage("receiver-catalog", 42, manifest);
        initial.ApplyMetadata(manifest[0]);
        initial.ApplyMetadata(manifest[1]);
        Assert.False(initial.VerifyAndActivate());
        var audio = new byte[] { 2, 4, 8, 16 };
        var audioDigest = DigestBytes(audio);
        Assert.Equal("interrupted", initial.Transfer("resumed.flac", audio, audioDigest, interrupt: true));

        var resumed = fixture.Attach(fault);
        var during = resumed.ReadActive();
        var partial = resumed.ReadPartialFingerprint("resumed.flac");
        var mismatch = resumed.Transfer("resumed.flac", [2, 99, 8, 16], DigestBytes([2, 99, 8, 16]), interrupt: false);
        var foreign = resumed.Transfer("resumed.flac", audio, audioDigest, interrupt: true, agreement: "another-agreement");
        var agreementPreserved = partial == resumed.ReadPartialFingerprint("resumed.flac");
        var otherEntity = resumed.Transfer("resumed.flac", audio, audioDigest, interrupt: true, entity: "another-entity");
        var entityPreserved = partial == resumed.ReadPartialFingerprint("resumed.flac");
        var reuse = resumed.Transfer("verified-resident.flac", [1, 2, 3], DigestBytes([1, 2, 3]), interrupt: false);
        var copied = resumed.Transfer("resumed.flac", audio, audioDigest, interrupt: false);
        var completed = copied == "resumed" && resumed.ReadAudioFingerprint("resumed.flac") == audioDigest;
        var conflictBefore = resumed.ReadAudioFingerprint("competing.flac");
        string[] denied =
        [
            resumed.Transfer("tampered.flac", [255], audioDigest, interrupt: false),
            resumed.Transfer("../private.flac", audio, audioDigest, interrupt: false),
            resumed.Transfer("competing.flac", audio, audioDigest, interrupt: false),
            mismatch, foreign, otherEntity
        ];
        resumed.ApplyMetadata(manifest[2]);
        _ = resumed.VerifyAndActivate();
        var reopened = fixture.Attach(fault);
        var observed = new BaselineObservation([before, during, reopened.ReadActive()], privateBefore, reopened.PrivateFiles(),
            reuse == "reused" ? ["verified-resident.flac"] : [], completed ? ["resumed.flac"] : [],
            denied, conflictBefore == reopened.ReadAudioFingerprint("competing.flac"), agreementPreserved && entityPreserved);
        Verify(rejection, () => BaselineResumesAtomically(observed, "private-catalog", "receiver-catalog",
            42, ["track-1", "track-2"], [$"private.flac:{DigestBytes([9, 9, 9])}", $"private-native.json:{DigestBytes([12, 13, 14])}"], manifest));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("digest only", "complete immutable approved intent")]
    [InlineData("replace fields", "complete immutable approved intent")]
    [InlineData("ignore digest", "verify the persisted digest")]
    [InlineData("repeat file effect", "cannot repeat an already applied")]
    [InlineData("resend approval", "without sender resend")]
    [InlineData("early receipt", "owning transaction and checkpoint")]
    [InlineData("replace competing file", "competing file must survive")]
    [InlineData("wrong ack owner", "acknowledge the exact scoped operation")]
    public void ReplicaRestartsWithoutDuplicateEffects(string fault, string? rejection)
    {
        var fileDigest = DigestBytes(Encoding.UTF8.GetBytes("Updated"));
        Intent[] expected =
        [
            new(1, "shared-catalog", "desktop-native", "direct-4", "source-a", "desktop-0001", "Item",
                "track-1", 11, 2, "artist/track-1.flac", "Initial", "Updated", fileDigest),
            new(1, "shared-catalog", "host-native", "registered-7", "receiver", "host-0003", "Album",
                "track-2", 17, 6, "artist/track-2.flac", "Initial", "Updated", fileDigest)
        ];
        var journal = new PreparedIntentJournalFixture(fault);
        Verify(rejection, () => RestartsWithoutDuplicateEffects(journal.ReopenAndReconcile(expected), expected));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("publish draft", "stay private until commit")]
    [InlineData("delete with edit review", "must not authorize physical deletion")]
    [InlineData("write accepted while staging", "retain their values throughout batch review")]
    [InlineData("revert leaves draft", "Revert must clear")]
    public void ReplicaBatchAndDeletionRemainReviewable(string fault, string? rejection)
    {
        using var fixture = new ReplicaLocalWorkspaceFixture();
        var workspace = fixture.Attach(fault);
        workspace.Stage("title", "unapproved-title");
        workspace.Stage("playlist", "unapproved-playlist");
        var reviewed = workspace.Review();
        var before = workspace.Outbox.ToArray();
        var nativeDuring = workspace.ReadNativeValues();
        var appDuring = workspace.ReadAppPlaylist();
        workspace.Revert();
        var restored = workspace.ReadNativeValues();
        var appAfterRevert = workspace.ReadAppPlaylist();
        var pendingAfterRevert = workspace.Review();
        var emptyCommit = workspace.Commit();
        var publicationsAfterEmptyCommit = workspace.Outbox.ToArray();
        workspace.Stage("title", "approved-title");
        workspace.Stage("playlist", "approved-playlist");
        Assert.True(workspace.Commit());
        var attemptedBatchDelete = workspace.RemoveAudio("approved.flac", "batch-edit");
        var stillPresent = workspace.HasAudio("approved.flac");
        var attemptedWrongDelete = workspace.RemoveAudio("private.flac", "remove-exact-approved-file");
        var approvedDelete = workspace.RemoveAudio("approved.flac", "remove-exact-approved-file");
        var observations = new BatchObservation(reviewed, before, restored, workspace.Outbox.ToArray(),
            !attemptedBatchDelete && stillPresent && !attemptedWrongDelete, approvedDelete && !workspace.HasAudio("approved.flac"),
            workspace.HasAudio("private.flac"), workspace.ReadNativeValues(), nativeDuring, appDuring, appAfterRevert, workspace.ReadAppPlaylist(),
            pendingAfterRevert, publicationsAfterEmptyCommit, emptyCommit);
        Verify(rejection, () => KeepsBatchAndDeletionReviewable(observations));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("writable snapshot", "stay read-only")]
    [InlineData("writes snapshot", "retain writable ownership")]
    public void ReplicaRecoverySnapshotIsReadOnly(string fault, string? rejection)
    {
        using var fixture = new ReplicaLocalWorkspaceFixture();
        var workspace = fixture.Attach(fault);
        var before = workspace.AppStoreFingerprint();
        var snapshot = workspace.ReadSnapshot();
        var denied = !workspace.EditSnapshot("must-not-write");
        workspace.Enroll();
        workspace.EditActiveCatalog("native-item");
        var snapshotUnchanged = workspace.ReadSnapshot().SequenceEqual(snapshot);
        workspace.DisposeSnapshot();
        var observed = new SnapshotObservation(snapshot, denied, snapshotUnchanged, !workspace.SnapshotExists(),
            before, workspace.AppStoreFingerprint(), workspace.ReadNativeValues());
        Verify(rejection, () => RecoverySnapshotIsReadOnly(observed));
    }

    /// <summary>Reopens an audio-only artifact after the native version advances with no value change.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves and reports a conflict before any acknowledgment.</remarks>
    [Theory]
    [InlineData("", null)]
    [InlineData("ignore partial revision", "newer native revision must preserve the partial file")]
    public void SameValueRevisionAdvanceDuringPartialReplayRequiresReview(string fault, string? rejection)
    {
        var root = Directory.CreateTempSubdirectory("beets-mock-audio-conflict-");
        var digest = DigestBytes(Encoding.UTF8.GetBytes("Updated"));
        var scope = new Intent(1, "shared-catalog", "desktop-native", "direct-4", "source-a", "desktop-0001", "Item",
            "track-1", 11, 2, "artist/track-1.flac", "Initial", "Updated", digest);
        try
        {
            var fixture = new ReplicaRecoveryFixture(root.FullName, "desktop", scope, fault, new());
            Verify(rejection, () => PreservesPartialConflict(fixture.ReopenWithCompetingRevision(), scope));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void Verify(string? rejection, Action test)
    {
        if (rejection is null)
        {
            test();
            return;
        }
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(test).Message, StringComparison.Ordinal);
    }

    private static string DigestBytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Reopens the scoped BSON journal before checking native and file state or resuming a missing effect.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract and FR-LIBRARYREPLICA-001#ac-durable-reconciliation check both receiving roles and interrupted write orders.</remarks>
    [Theory]
    [InlineData("desktop", "audio-first", "", "applied", null)]
    [InlineData("host", "native-first", "", "applied", null)]
    [InlineData("desktop", "native-first", "", "applied", null)]
    [InlineData("host", "audio-first", "", "applied", null)]
    [InlineData("desktop", "wrong-kind", "", "wrong-owner", null)]
    [InlineData("host", "wrong-id", "", "wrong-owner", null)]
    [InlineData("desktop", "tampered", "", "tampered", null)]
    [InlineData("host", "corrupt-file", "", "unverified", null)]
    [InlineData("desktop", "same-effects", "", "conflict", null)]
    [InlineData("host", "same-effects", "", "conflict", null)]
    [InlineData("desktop", "foreign-native-only", "", "conflict", null)]
    [InlineData("host", "foreign-file-only", "", "conflict", null)]
    [InlineData("desktop", "wrong-path", "", "wrong-file", null)]
    [InlineData("host", "wrong-path", "", "wrong-file", null)]
    [InlineData("host", "wrong-path-verified", "", "wrong-file", null)]
    [InlineData("desktop", "native-replaced-after-read", "", "conflict", null)]
    [InlineData("host", "native-replaced-after-read", "", "conflict", null)]
    [InlineData("desktop", "media-replaced-after-read", "", "conflict", null)]
    [InlineData("host", "media-replaced-after-read", "", "conflict", null)]
    [InlineData("desktop", "missing-version", "", "unsupported-intent", null)]
    [InlineData("host", "future-version", "", "unsupported-intent", null)]
    [InlineData("host", "future-payload", "", "unsupported-intent", null)]
    [InlineData("desktop", "wrong-version-type", "", "unsupported-intent", null)]
    [InlineData("desktop", "native-intervenes", "", "conflict", null)]
    [InlineData("host", "native-intervenes", "", "conflict", null)]
    [InlineData("desktop", "media-intervenes", "", "conflict", null)]
    [InlineData("host", "media-intervenes", "", "conflict", null)]
    [InlineData("desktop", "wrong-kind", "write before owner check", "wrong-owner", "preserve the exact native owner")]
    [InlineData("host", "tampered", "skip journal digest", "tampered", "preserve the exact native owner")]
    [InlineData("host", "corrupt-file", "ack wrong media", "unverified", "must not create a checkpoint or acknowledgment")]
    [InlineData("desktop", "audio-first", "resend in recovery", "applied", "without sender resend")]
    [InlineData("host", "same-effects", "assume matching effect ownership", "conflict", "must not create a checkpoint or acknowledgment")]
    [InlineData("desktop", "wrong-path", "trust wrong media identity", "wrong-file", "preserve the file at the unrelated path")]
    [InlineData("host", "wrong-path-verified", "trust wrong media identity", "wrong-file", "preserve the exact native owner")]
    [InlineData("desktop", "native-replaced-after-read", "skip final attribution", "conflict", "must not create a checkpoint or acknowledgment")]
    [InlineData("host", "media-replaced-after-read", "skip final attribution", "conflict", "must not create a checkpoint or acknowledgment")]
    [InlineData("host", "future-version", "ignore intent version", "unsupported-intent", "preserve the exact native owner")]
    [InlineData("desktop", "native-intervenes", "accept unreviewed native baseline", "conflict", "preserve the exact native owner")]
    [InlineData("host", "media-intervenes", "accept unreviewed media baseline", "conflict", "preserve the exact native owner")]
    public void ReplicaRestartsFromScopedJournalAndVerifiesActualOwners(string role, string setup, string fault, string expected, string? rejection)
    {
        using var fixture = new ScopedReplicaRecoveryFixture();
        var key = new ScopedRecoveryKey(Guid.Parse("077dffcf-6e3a-455d-b6e2-90db5298b674"), Guid.Parse("e6a8e6f0-d102-48b8-945f-99f2b9c382da"),
            Guid.Parse("e4a05375-819e-4d3c-bb57-b443b1084d18"), Guid.Parse("14415ecd-732b-47bd-8ac2-ec5b1e080641"));
        var catalog = Guid.Parse("94d0544a-5a0a-43b6-8755-6e0469e549ba");
        var entity = Guid.Parse("fbfff84e-38eb-42d1-b200-4d14ea7f674a");
        var nativeId = role == "desktop" ? 19L : 82L;
        var kind = role == "desktop" ? "Item" : "Album";
        var oldMedia = DigestBytes(Encoding.UTF8.GetBytes("original audio"));
        var newMedia = DigestBytes(Encoding.UTF8.GetBytes("approved audio"));
        var ownedFile = new ScopedMediaIdentity(Guid.Parse("cfe17921-b67a-4837-804a-d6cdc128d232"), "approved/track.flac", "verified-sha256");
        var otherFile = new ScopedMediaIdentity(Guid.Parse("e8a28e2b-21da-4f8b-8fd0-9d8115af2475"), "unrelated/track.flac", "verified-sha256");
        var approved = new ScopedRecoveryIntent(key, catalog, entity, kind, nativeId, 18, "Before", "Reviewed", ownedFile, oldMedia, newMedia, "approved audio");
        var unrelatedScope = key with { Agreement = Guid.Parse("fb2a7ad0-3ec7-4625-9aaa-a388efd76bff") };
        var otherApproval = approved with { Key = unrelatedScope, Accepted = "Unrelated approval" };
        var initial = fixture.JournalFor(role);
        initial.Prepare(approved);
        initial.Prepare(otherApproval);
        if (setup == "tampered") initial.AlterAcceptedValue(key, "unauthorized title");
        if (setup == "missing-version") initial.OverrideVersion(key, null);
        if (setup == "future-version") initial.OverrideVersion(key, new LiteDB.BsonValue(2));
        if (setup == "future-payload") initial.OverrideVersion(key, new LiteDB.BsonValue(2), incompatiblePayload: true);
        if (setup == "wrong-version-type") initial.OverrideVersion(key, new LiteDB.BsonValue(1L));
        var original = new NativeRecoveryOwner(catalog, entity, setup == "wrong-kind" ? "Album" : kind,
            setup == "wrong-id" ? nativeId + 1 : nativeId, 18, "Before", 0);
        var native = fixture.NativeFor(role);
        native.Seed(original);
        if (setup is "native-first" or "media-intervenes") native.Apply(key, "Reviewed");
        var media = fixture.MediaFor(role, ownedFile);
        var unrelatedMedia = fixture.MediaFor(role, otherFile);
        media.Seed("original audio");
        unrelatedMedia.Seed("original audio");
        if (setup == "audio-first") media.Apply(ownedFile, key, "approved audio");
        var competingNative = setup is "same-effects" or "foreign-native-only";
        var competingAudio = setup is "same-effects" or "foreign-file-only";
        if (competingNative) native.Apply(unrelatedScope, "Reviewed");
        if (competingAudio) media.Apply(ownedFile, unrelatedScope, "approved audio");
        if (setup == "wrong-path-verified") unrelatedMedia.Apply(otherFile, key, "approved audio");

        var activeJournal = fixture.JournalFor(role);
        var transport = new RecoverySink(fixture.JournalFor(role));
        var destination = fixture.MediaFor(role, ownedFile);
        ScopedReplicaRecoveryFixture.IMediaOwner receivingMedia = setup switch
        {
            "wrong-path" or "wrong-path-verified" => unrelatedMedia,
            "corrupt-file" => new CorruptMediaSink(destination),
            "media-replaced-after-read" => new CompetingMediaWrite(destination, unrelatedScope),
            "media-intervenes" => new InterveningMediaWrite(destination, unrelatedScope, fault == "accept unreviewed media baseline"),
            _ => destination
        };
        var destinationNative = fixture.NativeFor(role);
        ScopedReplicaRecoveryFixture.INativeOwner receivingNative = setup switch
        {
            "native-replaced-after-read" => new CompetingNativeWrite(destinationNative, unrelatedScope),
            "native-intervenes" => new InterveningNativeWrite(destinationNative, unrelatedScope, fault == "accept unreviewed native baseline"),
            _ => destinationNative
        };
        var receiver = new ScopedReplicaRecoveryFixture.Receiver(activeJournal, receivingNative, receivingMedia, transport);
        var results = new List<string> { receiver.Resume(key, fault) };
        if (expected == "applied")
        {
            var replay = new ScopedReplicaRecoveryFixture.Receiver(fixture.JournalFor(role), fixture.NativeFor(role), fixture.MediaFor(role, ownedFile), transport);
            results.Add(replay.Resume(key, fault));
        }
        var readback = fixture.JournalFor(role);
        var observed = new ScopedRecoveryObservation(results.ToArray(), fixture.NativeFor(role).Read(), destination.Read(ownedFile), destination.Effects(),
            readback.ReadOutcome(key), readback.ReadCheckpoint(key), transport.Acks.ToArray(), transport.Requests.Count,
            readback.ReadConflict(key), unrelatedMedia.Read(otherFile), unrelatedMedia.Effects());
        Assert.Equal(otherApproval, readback.ReadPrepared(unrelatedScope)?.Intent);
        Assert.Null(readback.ReadCheckpoint(unrelatedScope));
        var unchangedOther = setup == "wrong-path-verified"
            ? new ScopedMediaReadback(otherFile, newMedia, 14, key)
            : new ScopedMediaReadback(otherFile, oldMedia, 14, null);
        var expectedMedia = setup switch
        {
            "corrupt-file" => new ScopedMediaReadback(ownedFile, DigestBytes(Encoding.UTF8.GetBytes("wrong audio")), 11, key),
            "media-intervenes" => new ScopedMediaReadback(ownedFile, DigestBytes(Encoding.UTF8.GetBytes("competing audio bytes")), 21, unrelatedScope),
            "media-replaced-after-read" => new ScopedMediaReadback(ownedFile, newMedia, 14, unrelatedScope),
            _ when competingAudio => new ScopedMediaReadback(ownedFile, newMedia, 14, unrelatedScope),
            _ when expected == "applied" || setup == "native-replaced-after-read" => new ScopedMediaReadback(ownedFile, newMedia, 14, key),
            _ => new ScopedMediaReadback(ownedFile, oldMedia, 14, null)
        };
        var replacedAfterRead = setup is "native-replaced-after-read" or "media-replaced-after-read";
        var expectedOwner = setup switch
        {
            "native-intervenes" => original with { Value = "competing native revision", Revision = 19, Effects = 1, AppliedBy = unrelatedScope },
            _ when setup is "corrupt-file" or "media-intervenes" || competingNative || replacedAfterRead =>
                original with { Value = "Reviewed", Revision = 19, Effects = 1,
                    AppliedBy = competingNative || setup == "native-replaced-after-read" ? unrelatedScope : key },
            _ => original
        };
        var expectedConflict = competingNative || competingAudio || replacedAfterRead || setup is "native-intervenes" or "media-intervenes"
            ? new ReplicaRecoveryConflict(approved, expectedOwner, expectedMedia)
            : null;
        Verify(rejection, () => VerifiesScopedRecovery(observed, approved, expectedOwner, expected,
            expectedMedia.AppliedBy is null ? 0 : 1,
            expectedMedia, unchangedOther, setup == "wrong-path-verified" ? 1 : 0, expectedConflict));
    }

    /// <summary>Observes acknowledgment against a fresh journal and records any sender request.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract witnesses the exact durable state before delivery.</remarks>
    private sealed class RecoverySink(ScopedReplicaRecoveryFixture.IJournal journal) : ScopedReplicaRecoveryFixture.ITransport
    {
        internal List<RecoveryAcknowledgment> Acks { get; } = [];
        internal List<ScopedRecoveryKey> Requests { get; } = [];
        public void RequestResend(ScopedRecoveryKey key) => Requests.Add(key);
        /// <summary>Records the exact acknowledgment and checks the already-durable journal and checkpoint at dispatch.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract and TEST-LIBRARYREPLICA-001#ac-mock-then-bind expose verified delivery timing.</remarks>
        /// <param name="key">The approved operation being acknowledged.</param>
        /// <param name="outcome">The owning results accompanying the acknowledgment.</param>
        public void Acknowledge(ScopedRecoveryKey key, VerifiedRecovery outcome) =>
            Acks.Add(new(key, outcome, journal.ReadOutcome(key) == outcome && journal.ReadCheckpoint(key) == outcome.Owner.Revision));
    }

    /// <summary>Injects bytes that differ from the approved file despite an owning write being attempted.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation refuses unfinished or invalid audio before acknowledgment.</remarks>
    private sealed class CorruptMediaSink(ScopedReplicaRecoveryFixture.MediaFile owner) : ScopedReplicaRecoveryFixture.IMediaOwner
    {
        /// <summary>Reads the real destination bytes and their effect attribution through the owning endpoint.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind observe corrupt data from the media owner.</remarks>
        /// <param name="file">The approved file identity and predicate.</param>
        /// <returns>The owning readback, including the actual digest.</returns>
        public ScopedMediaReadback Read(ScopedMediaIdentity file) => owner.Read(file);

        /// <summary>Faults a media write by persisting different bytes under the correct operation identity.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires verified file content before acknowledging.</remarks>
        /// <param name="file">The approved target file identity.</param>
        /// <param name="key">The operation whose write returned incorrect data.</param>
        /// <param name="expectedDigest">The reviewed pre-write digest enforced by the owner.</param>
        /// <param name="content">The approved byte content supplied by the receiver.</param>
        /// <returns>Whether the conditional write was attempted with the corrupt payload.</returns>
        public bool TryApply(ScopedMediaIdentity file, ScopedRecoveryKey key, string expectedDigest, string content) =>
            owner.TryApply(file, key, expectedDigest, "wrong audio");
    }

    /// <summary>Simulates a different writer taking effect while the native apply completes.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation detects identical values attributed to another operation.</remarks>
    private sealed class CompetingNativeWrite(ScopedReplicaRecoveryFixture.INativeOwner owner, ScopedRecoveryKey competitor)
        : ScopedReplicaRecoveryFixture.INativeOwner
    {
        /// <summary>Reads the independent actual native owner before and after the substituted write.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract verifies post-write attribution.</remarks>
        public NativeRecoveryOwner Read() => owner.Read();

        /// <summary>Persists the same value under a competing operation after the initial receiver read.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind requires a durable foreign-attributed effect in the shared replay assertions.</remarks>
        /// <param name="key">The approved inbound operation to be displaced.</param>
        /// <param name="expected">The exact native precondition honored by the competing write.</param>
        /// <param name="value">The value written by the competing operation.</param>
        /// <returns>Whether the competing operation wrote the matching native value.</returns>
        public bool TryApply(ScopedRecoveryKey key, NativeMutationPrecondition expected, string value) => owner.TryApply(competitor, expected, value);
    }

    /// <summary>Simulates a different writer taking effect while the approved file write completes.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation detects identical file bytes with foreign ownership.</remarks>
    private sealed class CompetingMediaWrite(ScopedReplicaRecoveryFixture.IMediaOwner owner, ScopedRecoveryKey competitor)
        : ScopedReplicaRecoveryFixture.IMediaOwner
    {
        /// <summary>Reads exact persisted file identity, bytes and effect ownership.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract verifies the final file operation as well as its digest.</remarks>
        /// <param name="file">The approved media target.</param>
        /// <returns>The independently observed media state.</returns>
        public ScopedMediaReadback Read(ScopedMediaIdentity file) => owner.Read(file);

        /// <summary>Persists matching file content under the competing operation.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind records a foreign owning effect after the initial classification.</remarks>
        /// <param name="file">The exact media destination.</param>
        /// <param name="key">The approved inbound operation to be displaced.</param>
        /// <param name="expectedDigest">The reviewed pre-write digest checked against the destination.</param>
        /// <param name="content">Matching content written by the competing owner.</param>
        /// <returns>Whether the competing operation wrote the matching bytes.</returns>
        public bool TryApply(ScopedMediaIdentity file, ScopedRecoveryKey key, string expectedDigest, string content) =>
            owner.TryApply(file, competitor, expectedDigest, content);
    }

    /// <summary>Persists an independent native edit between the receiver's inspection and its ordinary conditional apply.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercise real intervening writes on both receivers.</remarks>
    private sealed class InterveningNativeWrite(ScopedReplicaRecoveryFixture.NativeFile owner, ScopedRecoveryKey competitor, bool bypass)
        : ScopedReplicaRecoveryFixture.INativeOwner
    {
        /// <summary>Reads native state from the independently mutable owner.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract distinguishes initial from newly competing state.</remarks>
        public NativeRecoveryOwner Read() => owner.Read();

        /// <summary>Commits a competing revision, then attempts the approved write through the ordinary owning method.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation must leave the competing native value intact.</remarks>
        /// <param name="key">The approved operation attempting the original write.</param>
        /// <param name="expected">The immutable reviewed native precondition.</param>
        /// <param name="value">The approved native value.</param>
        /// <returns>Whether the owning mutation accepted the original precondition.</returns>
        public bool TryApply(ScopedRecoveryKey key, NativeMutationPrecondition expected, string value)
        {
            owner.Apply(competitor, "competing native revision");
            if (bypass)
            {
                var observed = owner.Read();
                expected = expected with { Revision = observed.Revision, Value = observed.Value };
            }
            return owner.TryApply(key, expected, value);
        }
    }

    /// <summary>Persists unrelated bytes at the exact target between inspection and the normal media write.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind verify the competing file survives.</remarks>
    private sealed class InterveningMediaWrite(ScopedReplicaRecoveryFixture.MediaFile owner, ScopedRecoveryKey competitor, bool bypass)
        : ScopedReplicaRecoveryFixture.IMediaOwner
    {
        /// <summary>Reads file identity, ownership and content from the independently mutable destination.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract compares the true media state before and after an intervening write.</remarks>
        public ScopedMediaReadback Read(ScopedMediaIdentity file) => owner.Read(file);

        /// <summary>Writes independent competing bytes at the approved destination, then uses the ordinary media mutation.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects replay against a file whose pre-write digest changed.</remarks>
        /// <param name="file">The approved target identity and predicate.</param>
        /// <param name="key">The operation attempting to finish its recorded effect.</param>
        /// <param name="expectedDigest">The immutable reviewed digest.</param>
        /// <param name="content">The originally authorized bytes.</param>
        /// <returns>Whether the ordinary media operation honored the supplied precondition.</returns>
        public bool TryApply(ScopedMediaIdentity file, ScopedRecoveryKey key, string expectedDigest, string content)
        {
            owner.Apply(file, competitor, "competing audio bytes");
            return owner.TryApply(file, key, bypass ? owner.Read(file).Digest : expectedDigest, content);
        }
    }

    /// <summary>Exercises each listener operation's own receipt, rollback, conflict and replay after a lost acknowledgment.</summary>
    /// <remarks>2026-12-05: Bind separate listener inputs and one effect per owner for FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories.</remarks>
    [Theory]
    [InlineData("desktop", "", null)]
    [InlineData("registered-host", "", null)]
    [InlineData("desktop", "ack rolled back listener", "A failed listener transaction")]
    [InlineData("registered-host", "duplicate listener effect", "one durable listener effect")]
    [InlineData("desktop", "resend listener approval", "without sender resend")]
    [InlineData("registered-host", "playlist writes listening record", "exact owning playlist or listening collection")]
    public void ListenerOperationsReplayAtTheirOwnAtomicBoundary(string role, string fault, string? rejection)
    {
        using var fixture = new ReplicaListenerReplayFixture();
        var transport = new ReplicaListenerReplayFixture.Transport();
        var owner = fixture.Attach(role, transport);
        ReplicaListenerReplayFixture.Intent[] incoming =
        [
            new("library-a", $"{role}-catalog", "agreement-4", "peer-source", "playlist-11", "Playlist", "playlist-id",
                11, "one:b,two:a", "one:b,two:a,three:b"),
            new("library-a", $"{role}-catalog", "agreement-4", "peer-source", "favorite-20", "Favorite", "track-id",
                20, "unchecked", "checked"),
            new("library-a", $"{role}-catalog", "agreement-4", "peer-source", "history-17", "History", "history-id",
                17, "position:12", "position:37")
        ];
        var observations = new List<ListenerReplayObservation>();
        foreach (var delivery in incoming)
        {
            var starting = new ReplicaListenerReplayFixture.Accepted(delivery.Before, delivery.ExpectedRevision, 0);
            owner.Seed(delivery, starting);
            owner.Prepare(delivery);
            var count = transport.Sent.Count;
            Assert.False(owner.Deliver(delivery.OperationKey, fault == "ack rolled back listener" ? fault : "abort listener"));
            var reopened = fixture.Attach(role, transport);
            var rollback = reopened.Observe(delivery);
            var noAck = transport.Sent.Count == count;
            Assert.True(reopened.Deliver(delivery.OperationKey, fault == "playlist writes listening record" ? fault : "lose acknowledgment") ||
                fault == "playlist writes listening record");
            var committed = fixture.Attach(role, transport);
            var after = committed.Observe(delivery);
            var lost = transport.Sent.Count == count;
            if (fault != "playlist writes listening record") Assert.True(committed.Deliver(delivery.OperationKey, fault));
            var replayed = fixture.Attach(role, transport).Observe(delivery);
            var expected = new ReplicaListenerReplayFixture.Accepted(delivery.Accepted, delivery.ExpectedRevision + 1, 1);
            var atOwner = committed.ObserveOwners(delivery);
            var exactOwner = delivery.Kind == "Playlist" ? atOwner is (not null, null) : atOwner is (null, not null);
            observations.Add(new(noAck, rollback == (starting, null, null), lost, exactOwner,
                after.Value == expected && replayed == after && after.Checkpoint == expected.Revision,
                transport.Sent.LastOrDefault() == new ReplicaListenerReplayFixture.Receipt(delivery, expected)));
        }
        var rejected = incoming[0] with { Operation = "competing-playlist" };
        var competing = new ReplicaListenerReplayFixture.Accepted("two:a,three:b,one:b", rejected.ExpectedRevision + 2, 1);
        owner.Seed(rejected, competing);
        owner.Prepare(rejected);
        var beforeConflict = transport.Sent.Count;
        Assert.False(owner.Deliver(rejected.OperationKey, ""));
        var resolutionOwner = fixture.Attach(role, transport);
        Assert.Equal(new ReplicaListenerReplayFixture.Conflict(rejected, competing), resolutionOwner.ObserveConflict(rejected));
        Assert.Equal(beforeConflict, transport.Sent.Count);
        Assert.Equal(competing, resolutionOwner.Observe(rejected).Value);
        var approved = rejected with
        {
            Operation = "explicit-playlist-resolution", ExpectedRevision = competing.Revision,
            Before = competing.Value, Accepted = "two:a,one:b,three:b"
        };
        var peer = fixture.Attach(role + "-peer", new());
        peer.Seed(approved, competing);
        resolutionOwner.Prepare(approved);
        peer.Prepare(approved);
        Assert.True(resolutionOwner.Deliver(approved.OperationKey, ""));
        Assert.True(peer.Deliver(approved.OperationKey, ""));
        Assert.Equal(resolutionOwner.Observe(approved), peer.Observe(approved));

        Verify(rejection, () => ReplaysListenerOperations(observations, transport.Requests.Count));
    }

    /// <summary>Checks the common owner selection, verified readback, and acknowledgment sequence on both transports.</summary>
    /// <remarks>2026-12-05: Add shared inbound scenario and trace for TR-LIBRARYREPLICA-ARCH-001#ac-contract and FR-LIBRARYREPLICA-001#ac-durable-reconciliation.</remarks>
    [Theory]
    [InlineData("direct", "", null)]
    [InlineData("registered", "", null)]
    [InlineData("direct", "foreign native mapping", "exact scoped mapping")]
    [InlineData("registered", "listener uses native", "separate owning paths")]
    [InlineData("direct", "ack before readback", "separate owning paths")]
    [InlineData("registered", "wrong checkpoint", "separate owning paths")]
    [InlineData("registered", "wrong owner id", "separate owning paths")]
    [InlineData("direct", "stale owner revision", "separate owning paths")]
    [InlineData("registered", "ignore newer entity state", "preserve the winning scoped entity")]
    public void ApplyCoordinatorPreservesOwningStoreAndAcknowledgment(string route, string fault, string? rejection)
    {
        using var fixture = new ReplicaApplyWorkflowFixture();
        using var consent = new ReplicaAgreementFixture();
        var agreement = route == "direct" ? "direct-agreement" : "registered-agreement";
        var scoped = $"shared-library/replica-catalog/{agreement}";
        var item = new ReplicaApplyWorkflowFixture.Operation(route, "shared-library", "replica-catalog", agreement,
            "source-a", "native-001", "Item", "native-track", 19, "Reviewed title");
        var playlist = item with
        {
            Id = "app-001", Kind = "Playlist", StableId = "playlist-1", ExpectedRevision = 21,
            Value = "occ-2:track-b,occ-1:track-a,occ-3:track-b"
        };
        Register(fixture, consent, item);
        fixture.SeedOwner(item, fault == "stale owner revision" ? item.ExpectedRevision + 1 : item.ExpectedRevision, 19);
        fixture.SeedOwner(playlist, playlist.ExpectedRevision, null);
        fixture.Apply(item with { Id = "forbidden", Agreement = "unrelated-agreement" }, fault);
        fixture.Apply(item, fault);
        fixture.Apply(playlist, fault);
        if (fault == "wrong checkpoint")
        {
            Assert.Empty(fixture.Acknowledgments);
            Assert.Equal(2, fixture.Observed.Count(entry => entry.Boundary == "checkpoint:unverified"));
        }
        if (fault is "wrong owner id" or "stale owner revision")
        {
            Assert.DoesNotContain(item, fixture.Acknowledgments);
            Assert.Null(fixture.ReadCheckpoint(item));
        }
        Verify(fault == "ignore newer entity state" ? null : rejection, () =>
        {
            var denied = Assert.Single(fixture.Observed, recorded => recorded.Operation == "forbidden");
            Assert.Equal("admission:denied", denied.Boundary);
            var native = fixture.Observed.Where(entry => entry.Operation == item.Id).ToArray();
            var listener = fixture.Observed.Where(entry => entry.Operation == playlist.Id).ToArray();
            var resolved = Assert.Single(native, entry => entry.Boundary == "resolve");
            Assert.True(resolved.Scope == scoped && resolved.Detail == "Item:19", "The native edit must use the exact scoped mapping.");
            Assert.True(native.Select(entry => entry.Boundary).SequenceEqual(["admission", "resolve", "journal:prepared",
                "native:apply", "native:readback", "checkpoint", "acknowledge"]) &&
                listener.Select(entry => entry.Boundary).SequenceEqual(["admission", "journal:prepared", "listener:apply",
                    "listener:readback", "checkpoint", "acknowledge"]), "The separate owning paths must finish readback and checkpoint before acknowledging.");
            Assert.Equal("Reviewed title", native[4].Detail);
            Assert.Equal("occ-2:track-b,occ-1:track-a,occ-3:track-b", listener[3].Detail);
            Assert.Equal(["20", "22"], new[] {native[5].Detail, listener[4].Detail});
            Assert.Equal([item, playlist], fixture.Acknowledgments);
        });
        if (rejection is null || fault == "ignore newer entity state")
        {
            Assert.Equal(19, fixture.ReadOwner(item)?.NativeId);
            fixture.Apply(item, "");
            Assert.Single(fixture.Observed, entry => entry.Operation == item.Id && entry.Boundary == "native:apply");
            Assert.Equal(item, fixture.Acknowledgments[^1]);
            var other = item with
            {
                Library = "foreign-library", Catalog = "foreign-catalog", Agreement = "another-agreement",
                Origin = "source-b", Kind = "Album", StableId = "native-album", Value = "Reviewed album"
            };
            Register(fixture, consent, other);
            fixture.SeedOwner(other, other.ExpectedRevision, 82);
            fixture.Apply(other, "");
            Assert.Equal(item, fixture.ReadPrepared(item));
            Assert.Equal(other, fixture.ReadPrepared(other));
            Assert.Equal(82, fixture.ReadOwner(other)?.NativeId);
            Assert.Equal(other, fixture.Acknowledgments[^1]);
            foreach (var winner in new[] { item, playlist })
            {
                var earlier = fixture.ReadOwner(winner);
                var loser = winner with { Id = winner.Id + "-competing", Value = "Stale competing value" };
                var acknowledgments = fixture.Acknowledgments.Count;
                fixture.Apply(loser, fault);
                Verify(rejection, () => Assert.True(fixture.ReadOwner(loser) == earlier &&
                    fixture.ReadCheckpoint(loser) is null && fixture.Acknowledgments.Count == acknowledgments,
                    "A distinct stale operation must preserve the winning scoped entity and receive no acknowledgment."));
            }
        }

        static void Register(ReplicaApplyWorkflowFixture fixture, ReplicaAgreementFixture owner,
            ReplicaApplyWorkflowFixture.Operation scoped)
        {
            var transport = scoped.Transport == "direct" ? "direct-sync" : "registered-host";
            var terms = new Terms(scoped.Library, scoped.Origin, "receiver", 4, true);
            var consentForScope = owner.Attach(transport, "", terms);
            consentForScope.Clock = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
            consentForScope.Submit(new(scoped.Agreement, terms, consentForScope.Clock.AddHours(1), transport));
            consentForScope.Approve(scoped.Agreement, terms.Source, terms);
            consentForScope.Approve(scoped.Agreement, terms.Recipient, terms);
            fixture.Register(scoped.Transport, scoped.Library, scoped.Catalog, scoped.Agreement, consentForScope);
        }
    }

    /// <summary>Persists separate prepared owner journals and opens a new reader for each record.</summary>
    /// <remarks>2026-12-05: Separate desktop and host prepared intents for FR-LIBRARYREPLICA-001#ac-durable-reconciliation.</remarks>
    private sealed class PreparedIntentJournalFixture(string fault)
    {
        internal ReconciliationObservation ReopenAndReconcile(Intent[] incoming)
        {
            var directory = Directory.CreateTempSubdirectory("beets-mock-journal-");
            try
            {
                var roles = new[] { "desktop", "registered-host" };
                var recoveries = incoming.Select((intent, index) =>
                {
                    var payload = JsonSerializer.Serialize(intent);
                    var record = new JournalEntry(fault == "digest only" ? null : payload, Digest(payload));
                    var ownerRoot = directory.CreateSubdirectory(roles[index]).FullName;
                    var journal = Path.Combine(ownerRoot, "prepared.json");
                    File.WriteAllText(journal, JsonSerializer.Serialize(record));
                    var reopened = JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(journal))!;
                    return ObserveRecovery(reopened, roles[index], ownerRoot);
                }).ToArray();
                return new(recoveries);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        private sealed record JournalEntry(string? ApprovedIntent, string Digest);

        private Recovery ObserveRecovery(JournalEntry record, string owner, string scratch)
        {
            var payload = record.ApprovedIntent;
            if (payload is null)
            {
                return new(owner, null, [], 0, [], [], [], false, false, 0, "", false, false, false, false, false, false);
            }

            var intent = JsonSerializer.Deserialize<Intent>(payload)!;
            if (fault == "replace fields") intent = intent with { Accepted = "Competing value" };
            var digestVerified = Digest(JsonSerializer.Serialize(intent)) == record.Digest;
            if (!digestVerified)
            {
                return new(owner, intent, [], 0, [], [], [], false, false, 0, "", false, false, false, false, false, false);
            }

            var transport = new ReplicaRecoveryFixture.RecoveryTransport();
            return new ReplicaRecoveryFixture(scratch, owner, intent, fault, transport).Observe(record.Digest);
        }

        private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    }
}
