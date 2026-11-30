using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Contains a queued pull, its authenticated source and the receiver's local directory.</summary>
/// <remarks>2026-11-30: Resume a durable request through discovery for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed record DirectPeerPendingAudio(DirectPeerAudioPull Pull, DirectPeerPublicIdentity Peer, string Root);

/// <summary>Stores approved roots and durable direct audio admissions on the desktop write lane.</summary>
/// <remarks>2026-11-30: Retain request identity and local ownership for FR-PEERSYNC-001#ac-missing-audio.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IDirectPeerAudioWorkspace
{
    private const string AudioRequestKind = nameof(RequestDirectPeerAudio);

    /// <inheritdoc />
    public Task<Outcome<DirectPeerReceivingRoot>> ApproveReceivingRootAsync(string path, CancellationToken token) => OnLaneAsync(() =>
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return InvalidAudioRoot<DirectPeerReceivingRoot>();

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            using var opened = DirectPeerAudioDestination.Open(root, "beetsman-root-check", createDirectories: false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return InvalidAudioRoot<DirectPeerReceivingRoot>();
        }

        return TransactPeerAgreement<DirectPeerReceivingRoot>(_ =>
        {
            var roots = AudioRoots();
            var existing = roots.FindAll().Select(ReadAudioRoot).FirstOrDefault(item => SameAudioRoot(item.AbsolutePath, root));
            if (existing is not null)
                return new Outcome<DirectPeerReceivingRoot>.Success(existing);
            var approved = new DirectPeerReceivingRoot(Guid.NewGuid(), root);
            roots.Insert(new BsonDocument { ["_id"] = approved.Id, ["Path"] = approved.AbsolutePath });
            return new Outcome<DirectPeerReceivingRoot>.Success(approved);
        }, token);
    }, token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectPeerReceivingRoot>>> ReadReceivingRootsAsync(CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<ImmutableArray<DirectPeerReceivingRoot>>(_ => new Outcome<ImmutableArray<DirectPeerReceivingRoot>>.Success(
            [.. AudioRoots().FindAll().Select(ReadAudioRoot).OrderBy(root => root.AbsolutePath, StringComparer.Ordinal)]), token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectPeerAudioTrackReview>> ReviewAudioAsync(DirectPeerPublicIdentity local, GetDirectPeerAudioTrack request,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectPeerAudioTrackReview>(repository =>
        {
            var reviewed = PrepareAudioRequest(repository, local, request.AgreementId, request.TrackId, Guid.Empty);
            return reviewed is Outcome<AudioRequestReview>.Success ready ? new Outcome<DirectPeerAudioTrackReview>.Success(ready.Value.Review) :
                DirectCatalogFailure<AudioRequestReview, DirectPeerAudioTrackReview>(reviewed);
        }, token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectPeerAudioAdmission>> RequestAudioAsync(DirectPeerPublicIdentity local, RequestDirectPeerAudio request, Guid operationId,
        CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<DirectPeerAudioAdmission>(repository =>
    {
        if (operationId == Guid.Empty || request.AgreementId == Guid.Empty || request.TrackId == Guid.Empty || request.ExpectedAgreementRevision <= 0 ||
            request.ReviewedMediaVersion is not { OriginId: var origin, OperationId: var version } || origin == Guid.Empty || version == Guid.Empty)
            return new Outcome<DirectPeerAudioAdmission>.Invalid([new("direct-peer-audio-request-invalid")]);
        if (repository.ReadAdmissionKind(local.InstanceId, operationId) is { } kind)
            return kind == AudioRequestKind && repository.ReadAudioRequest(local.InstanceId, operationId) == request ?
                new Outcome<DirectPeerAudioAdmission>.Success(QueuedAudio(request, operationId)) :
                new Outcome<DirectPeerAudioAdmission>.Conflict("direct-peer-operation-reused", null);

        var candidate = PrepareAudioRequest(repository, local, request.AgreementId, request.TrackId, operationId);
        if (candidate is not Outcome<AudioRequestReview>.Success accepted)
            return DirectCatalogFailure<AudioRequestReview, DirectPeerAudioAdmission>(candidate);
        var reviewed = accepted.Value.Review;
        if (reviewed.AgreementRevision != request.ExpectedAgreementRevision)
            return new Outcome<DirectPeerAudioAdmission>.Conflict("direct-peer-agreement-revision-changed", reviewed.AgreementRevision);
        if (reviewed.MediaVersion != request.ReviewedMediaVersion)
            return new Outcome<DirectPeerAudioAdmission>.Conflict("direct-peer-audio-version-changed", accepted.Value.TrackRevision);
        repository.AddAudioRequest(local.InstanceId, operationId, request);
        return new Outcome<DirectPeerAudioAdmission>.Success(QueuedAudio(request, operationId));
    }, token), token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectPeerAudioAdmission>>> ReadAudioTransfersAsync(Guid localId, Guid? agreementId, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<DirectPeerAudioAdmission>>(repository =>
            new Outcome<ImmutableArray<DirectPeerAudioAdmission>>.Success([.. repository.ListAudioRequests(localId, agreementId)
                .Select(item => ProjectAudioRequest(repository, item.Request, item.Id, item.FailureCode))]), token), token);

    /// <summary>Recovers requests whose sender and track version still match the approved scope.</summary>
    /// <remarks>2026-11-30: Revalidate authority before starting each attempt for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal Task<Outcome<ImmutableArray<DirectPeerPendingAudio>>> PendingAudioRequestsAsync(DirectPeerPublicIdentity local, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<ImmutableArray<DirectPeerPendingAudio>>(repository =>
        {
            var pending = ImmutableArray.CreateBuilder<DirectPeerPendingAudio>();
            foreach (var (id, request, fail) in repository.ListAudioRequests(local.InstanceId, agreementId: null))
            {
                if (ProjectAudioRequest(repository, request, id, fail).Status is not
                    (DirectPeerAudioStatus.Queued or DirectPeerAudioStatus.Staging or DirectPeerAudioStatus.Publishing))
                    continue;

                var review = PrepareAudioRequest(repository, local, request.AgreementId, request.TrackId, id);
                if (review is Outcome<AudioRequestReview>.Success accepted && accepted.Value.Review.MediaVersion == request.ReviewedMediaVersion)
                    pending.Add(accepted.Value.Pending);
                else
                    repository.FailAudioRequest(local.InstanceId, id, AudioFailureCode(review) ?? "direct-peer-audio-version-changed");
            }
            return new Outcome<ImmutableArray<DirectPeerPendingAudio>>.Success(pending.ToImmutable());
        }, token), token);

    /// <summary>Records a permanent worker failure while retaining any verified transfer bytes.</summary>
    /// <remarks>2026-11-30: Project a terminal reason for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal Task<Outcome<bool>> FailAudioRequestAsync(Guid localId, Guid operationId, string code, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<bool>(repository =>
        {
            repository.FailAudioRequest(localId, operationId, code);
            return new Outcome<bool>.Success(true);
        }, token), token);

    private Outcome<AudioRequestReview> PrepareAudioRequest(DirectPeerAgreements repository, DirectPeerPublicIdentity local, Guid agreement,
        Guid track, Guid operation)
    {
        if (agreement == Guid.Empty || track == Guid.Empty || repository.Find(agreement) is not { IsActive: true } state ||
            repository.ReadBaseline(agreement) is not { Stage: DirectPeerSyncStage.Incremental, PeerConfirmed: true, Manifest: { } manifest } baseline)
            return new Outcome<AudioRequestReview>.Invalid([new("direct-peer-audio-authority-unavailable")]);
        var source = state.Transcript.Initiator.InstanceId == local.InstanceId ? state.Transcript.Responder : state.Transcript.Initiator;
        if (!state.AllowsPeer(agreement, local, source, state.TermsDigest) || !AllowsSourceAudio(state, source.InstanceId))
            return new Outcome<AudioRequestReview>.Invalid([new("direct-peer-audio-authority-unavailable")]);
        if (baseline.Job.Request.ReceivingRootId is not { } rootId || AudioRoots().FindById(rootId) is not { } rootRow)
            return new Outcome<AudioRequestReview>.Invalid([new("direct-peer-audio-root-required", "ReceivingRootId")]);
        var selected = ReadDirectTrack(repository, manifest, track);
        if (selected is not { HasConflict: false, Change.Entity: ReplicaTrack item, Version: { } version } ||
            !DirectPeerAudioDestination.IsSafeRelativePath(item.RelativePath))
            return new Outcome<AudioRequestReview>.Conflict("direct-peer-audio-version-changed", selected.Revision);
        return new Outcome<AudioRequestReview>.Success(new(new(agreement, state.Revision, track, version, rootId), selected.Revision,
            new(new(new(agreement, state.TermsDigest, track, version), operation, manifest.LibraryId, rootId, item.RelativePath),
                source, ReadAudioRoot(rootRow).AbsolutePath)));
    }

    /// <summary>Returns a permanent error code from a typed audio request or exchange result.</summary>
    /// <remarks>2026-11-30: Preserve retryable requests for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal static string? AudioFailureCode<T>(Outcome<T> result) => result switch
    {
        Outcome<T>.Conflict issue => issue.Code,
        Outcome<T>.Invalid { Issues: [{ Code: var code }] } when code != "direct-peer-audio-offer-unavailable" => code,
        Outcome<T>.DependencyFailure { Retryable: false } issue => issue.Code,
        _ => null
    };

    private DirectPeerAudioAdmission ProjectAudioRequest(DirectPeerAgreements repository, RequestDirectPeerAudio request, Guid id, string? failure)
    {
        var initial = QueuedAudio(request, id);
        var row = database.GetCollection<BsonDocument>("direct_peer_transfers").FindById(AudioScopeKey(request.AgreementId, id));
        var state = row is null || !Enum.TryParse<DirectPeerAudioStatus>(row["State"].AsString, out var saved) ? initial.Status : saved;
        var total = row?["TotalBytes"].AsInt64;
        if (state == DirectPeerAudioStatus.Available && row is not null &&
            row["PublishedAs"].AsString.Equals(nameof(DirectPeerAudioStatus.Existing), StringComparison.Ordinal))
            state = DirectPeerAudioStatus.Existing;
        if (state is DirectPeerAudioStatus.Available or DirectPeerAudioStatus.Existing)
            return initial with { Status = state, VerifiedBytes = total ?? 0, TotalBytes = total, ContentDigest = row?["ContentDigest"].AsString };
        if (repository.Find(request.AgreementId)?.Revocation is not null)
            state = DirectPeerAudioStatus.Cancelled;
        else if (failure is not null)
            state = DirectPeerAudioStatus.Failed;
        return initial with { Status = state, VerifiedBytes = row?["VerifiedBytes"].AsInt64 ?? 0, TotalBytes = total,
            ContentDigest = row?["ContentDigest"].AsString, FailureCode = state == DirectPeerAudioStatus.Failed ? failure : null };
    }

    private ILiteCollection<BsonDocument> AudioRoots() => database.GetCollection<BsonDocument>("direct_peer_audio_roots");

    private static DirectPeerReceivingRoot ReadAudioRoot(BsonDocument row)
    {
        if (!row["Path"].IsString || !Path.IsPathFullyQualified(row["Path"].AsString))
            throw new InvalidDataException("Stored audio root has an invalid path.");
        return new(ReadPeerId(row["_id"]), row["Path"].AsString);
    }

    private static Outcome<T>.Invalid InvalidAudioRoot<T>() => new([new("direct-peer-audio-root-invalid", "AbsolutePath")]);

    private static DirectPeerAudioAdmission QueuedAudio(RequestDirectPeerAudio request, Guid operation) =>
        new(request.AgreementId, request.TrackId, operation, DirectPeerAudioStatus.Queued, 0, null, null);

    private sealed record AudioRequestReview(DirectPeerAudioTrackReview Review, long TrackRevision, DirectPeerPendingAudio Pending);

    private sealed partial class DirectPeerAgreements
    {
        internal RequestDirectPeerAudio ReadAudioRequest(Guid localId, Guid id)
        {
            Check();
            return ReadAudioRequest(admissions.FindById(AdmissionKey(localId, id)));
        }

        internal void AddAudioRequest(Guid localId, Guid id, RequestDirectPeerAudio request)
        {
            Check();
            admissions.Insert(new BsonDocument
            {
                ["_id"] = AdmissionKey(localId, id), ["RequestKind"] = AudioRequestKind, ["ProposalId"] = request.AgreementId,
                ["TrackId"] = request.TrackId, ["ExpectedRevision"] = request.ExpectedAgreementRevision,
                ["VersionOriginId"] = request.ReviewedMediaVersion.OriginId, ["VersionOperationId"] = request.ReviewedMediaVersion.OperationId
            });
        }

        internal IEnumerable<(Guid Id, RequestDirectPeerAudio Request, string? FailureCode)> ListAudioRequests(Guid localId, Guid? agreementId)
        {
            Check();
            var prefix = $"{localId:N}:";
            foreach (var row in admissions.FindAll())
            {
                if (!string.Equals(row["RequestKind"].AsString, AudioRequestKind, StringComparison.Ordinal) ||
                    !row["_id"].AsString.StartsWith(prefix, StringComparison.Ordinal) ||
                    agreementId is { } scope && row["ProposalId"].AsGuid != scope)
                    continue;
                if (!Guid.TryParseExact(row["_id"].AsString.AsSpan(prefix.Length), "N", out var id) || id == Guid.Empty)
                    throw new InvalidDataException("Stored audio request has an invalid operation identity.");
                yield return (id, ReadAudioRequest(row), row["FailureCode"].IsString ? row["FailureCode"].AsString : null);
            }
        }

        internal void FailAudioRequest(Guid localId, Guid id, string code)
        {
            Check();
            var row = admissions.FindById(AdmissionKey(localId, id));
            if (row is null || !string.Equals(row["RequestKind"].AsString, AudioRequestKind, StringComparison.Ordinal) || row["FailureCode"].IsString)
                return;
            row["FailureCode"] = code;
            admissions.Update(row);
        }

        private static RequestDirectPeerAudio ReadAudioRequest(BsonDocument? row)
        {
            if (row is null || !string.Equals(row["RequestKind"].AsString, AudioRequestKind, StringComparison.Ordinal) ||
                !row["ExpectedRevision"].IsInt64 || row["ExpectedRevision"].AsInt64 <= 0)
                throw new InvalidDataException("Stored direct peer audio request is invalid.");
            return new(ReadPeerId(row["ProposalId"]), row["ExpectedRevision"].AsInt64, ReadPeerId(row["TrackId"]),
                new(ReadPeerId(row["VersionOriginId"]), ReadPeerId(row["VersionOperationId"])));
        }
    }
}
