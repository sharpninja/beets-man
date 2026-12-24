using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Stages verified direct-peer catalog data and publishes it under the reviewed local binding.</summary>
/// <remarks>2026-11-29: Apply each resumable storage boundary on the shared write lane for FR-PEERSYNC-001#ac-library-baseline.</remarks>
public sealed partial class DirectPeerBaselineJournal(IWriteUnitOfWork<IDirectPeerBaselineRepository> writes, Guid configuredCatalogId)
{
    /// <summary>Preserves the original review and job ID for an exact local start request.</summary>
    public Task<Outcome<DirectPeerSyncAdmission>> AdmitAsync(DirectPeerPublicIdentity local, StartDirectPeerSync request, Guid operationId,
        CancellationToken token) => writes.ExecuteAsync<DirectPeerSyncAdmission>(repository =>
    {
        if (request.AgreementId == Guid.Empty || request.LocalCatalogId == Guid.Empty || request.ExpectedAgreementRevision <= 0 ||
            request.ReceivingRootId == Guid.Empty || operationId == Guid.Empty || !Enum.IsDefined(request.CatalogChoice))
            return Invalid<DirectPeerSyncAdmission>("direct-peer-baseline-admission-invalid");
        var state = repository.Find(request.AgreementId);
        if (state is null || OtherEndpoint(state, local) is null)
            return Unavailable<DirectPeerSyncAdmission>();
        if (state.Transcript.Terms.IsCompleteNativeReplica)
            return Invalid<DirectPeerSyncAdmission>("direct-peer-native-replica-requires-native-baseline");
        var previousKind = repository.ReadAdmissionKind(local.InstanceId, operationId);
        if (previousKind is not null)
        {
            return string.Equals(previousKind, nameof(StartDirectPeerSync), StringComparison.Ordinal) &&
                repository.FindBaselineAdmission(local.InstanceId, operationId) is { } admitted && admitted.Request == request
                ? new Outcome<DirectPeerSyncAdmission>.Success(new(admitted.JobId, request.LocalCatalogId, DirectPeerSyncStage.Admitted))
                : new Outcome<DirectPeerSyncAdmission>.Conflict("direct-peer-operation-reused", null);
        }

        if (!state.IsActive)
            return Unavailable<DirectPeerSyncAdmission>();
        if (state.Revision != request.ExpectedAgreementRevision)
            return new Outcome<DirectPeerSyncAdmission>.Conflict("direct-peer-agreement-changed", state.Revision);
        var source = state.Transcript.Terms.BaselineSourceId == local.InstanceId;
        var choice = request.CatalogChoice;
        if (source != (choice == DirectPeerCatalogChoice.UseSourceCatalog) || source && request.LocalCatalogId != state.Transcript.Terms.LibraryId ||
            !repository.CatalogAvailable(request.AgreementId, configuredCatalogId, request))
            return DestinationUnavailable<DirectPeerSyncAdmission>();
        if (repository.ReadBaseline(request.AgreementId) is not null)
            return new Outcome<DirectPeerSyncAdmission>.Conflict("direct-peer-baseline-already-admitted", state.Revision);

        var job = new DirectPeerBaselineJob(operationId, request);
        repository.AddBaselineJob(local.InstanceId, job);
        return new Outcome<DirectPeerSyncAdmission>.Success(new(operationId, request.LocalCatalogId, DirectPeerSyncStage.Admitted));
    }, token);

    /// <summary>Reports the durable resume position without exposing unactivated catalog records.</summary>
    public Task<Outcome<DirectPeerBaselineProgress?>> ReadAsync(Guid agreementId, DirectPeerPublicIdentity local, CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerBaselineProgress?>(repository =>
        {
            var state = repository.Find(agreementId);
            if (state is not { HasReciprocalConsent: true } || OtherEndpoint(state, local) is null)
                return Unavailable<DirectPeerBaselineProgress?>();
            var progress = repository.ReadBaseline(agreementId);
            return new Outcome<DirectPeerBaselineProgress?>.Success(progress is not null && state.Revocation is not null
                ? progress with { Stage = DirectPeerSyncStage.Revoked } : progress);
        }, token);

    /// <summary>Authenticates the source, rejects changed replays, and moves the offset only after durable validation.</summary>
    public Task<Outcome<DirectPeerBaselineProgress>> StageAsync(DirectPeerBaselinePage page, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedSource, CancellationToken token) => writes.ExecuteAsync<DirectPeerBaselineProgress>(repository =>
    {
        if (!DirectPeerBaselineProtocol.IsValid(page))
            return Invalid<DirectPeerBaselineProgress>("direct-peer-baseline-page-invalid");
        var manifest = page.Manifest;
        if (ReceiveAuthority(repository, manifest, local, authenticatedSource) is not { } terms ||
            repository.ReadBaseline(manifest.AgreementId) is not { } progress || progress.Job.Request.CatalogChoice == DirectPeerCatalogChoice.UseSourceCatalog)
            return Unavailable<DirectPeerBaselineProgress>();
        if (progress.Manifest is not null && progress.Manifest != manifest)
            return SnapshotConflict("direct-peer-baseline-snapshot-mismatch", progress);
        if (page.Offset > progress.VerifiedRows)
            return SnapshotConflict("direct-peer-baseline-offset-mismatch", progress);

        for (var index = 0; index < page.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var offset = page.Offset + index;
            var payload = page.Rows[index];
            if (offset < progress.VerifiedRows)
            {
                if (repository.FindBaselineRow(manifest, offset, terms.RecordKinds) is not { } existing ||
                    !existing.Payload.AsSpan().SequenceEqual(payload.AsSpan()))
                    return SnapshotConflict("direct-peer-baseline-row-mismatch", progress);
                continue;
            }
            if (DirectPeerBaselineProtocol.Decode(manifest, terms.RecordKinds, payload) is not { } row)
                return Invalid<DirectPeerBaselineProgress>("direct-peer-baseline-row-invalid");
            repository.InsertBaselineRow(manifest, offset, new(row, payload));
        }

        var offsetAfterPage = page.Offset + page.Rows.Length;
        if (progress.Manifest is not null && offsetAfterPage <= progress.VerifiedRows)
            return new Outcome<DirectPeerBaselineProgress>.Success(progress);
        var complete = offsetAfterPage == manifest.RowCount;
        if (complete && !Verify(repository, manifest, terms.RecordKinds, token))
            return SnapshotConflict("direct-peer-baseline-digest-mismatch", progress);

        var stage = complete ? DirectPeerSyncStage.VerifiedBaseline : DirectPeerSyncStage.StagingBaseline;
        repository.SaveBaseline(manifest, offsetAfterPage, stage);
        return new Outcome<DirectPeerBaselineProgress>.Success(progress with { Manifest = manifest, VerifiedRows = offsetAfterPage, Stage = stage });
    }, token);

    /// <summary>Rechecks authority, exact rows, and the local destination before atomically publishing the baseline.</summary>
    public Task<Outcome<DirectPeerBaselineProgress>> ActivateAsync(DirectPeerBaselineManifest manifest, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity authenticatedSource, CancellationToken token) => writes.ExecuteAsync<DirectPeerBaselineProgress>(repository =>
    {
        if (!DirectPeerBaselineProtocol.IsValid(manifest) || ReceiveAuthority(repository, manifest, local, authenticatedSource) is not { } terms ||
            repository.ReadBaseline(manifest.AgreementId) is not { } progress)
            return Unavailable<DirectPeerBaselineProgress>();
        if (progress.Manifest != manifest)
            return SnapshotConflict("direct-peer-baseline-snapshot-mismatch", progress);
        if (progress.Stage == DirectPeerSyncStage.Incremental)
            return new Outcome<DirectPeerBaselineProgress>.Success(progress);
        if (progress.Stage != DirectPeerSyncStage.VerifiedBaseline)
            return SnapshotConflict("direct-peer-baseline-incomplete", progress);
        if (!repository.CatalogAvailable(manifest.AgreementId, configuredCatalogId, progress.Job.Request))
            return DestinationUnavailable<DirectPeerBaselineProgress>();
        if (!Verify(repository, manifest, terms.RecordKinds, token))
            return SnapshotConflict("direct-peer-baseline-digest-mismatch", progress);
        repository.ActivateBaseline(progress.Job, manifest);
        return new Outcome<DirectPeerBaselineProgress>.Success(repository.ReadBaseline(manifest.AgreementId)
            ?? throw new InvalidDataException("The activated direct peer baseline is missing."));
    }, token);

    /// <summary>Reads an exact catalog page only from the published binding, including a retained catalog after revocation.</summary>
    public Task<Outcome<ImmutableArray<CatalogSnapshotRecord>>> ReadPublishedRowsAsync(Guid agreementId, DirectPeerPublicIdentity local, int offset,
        int limit, CancellationToken token) => writes.ExecuteAsync<ImmutableArray<CatalogSnapshotRecord>>(repository =>
    {
        var state = repository.Find(agreementId);
        if (state is not { HasReciprocalConsent: true } || OtherEndpoint(state, local) is null)
            return Unavailable<ImmutableArray<CatalogSnapshotRecord>>();
        if (offset < 0 || limit is < 1 or > CatalogFeedProtocol.MaximumPageSize)
            return Invalid<ImmutableArray<CatalogSnapshotRecord>>("direct-peer-baseline-page-invalid");
        if (repository.ReadBaseline(agreementId) is not { BoundCatalogId: not null, Manifest: { } manifest })
            return new Outcome<ImmutableArray<CatalogSnapshotRecord>>.Success([]);
        var result = ImmutableArray.CreateBuilder<CatalogSnapshotRecord>(Math.Min(limit, Math.Max(0, manifest.RowCount - offset)));
        while (result.Count < result.Capacity)
        {
            token.ThrowIfCancellationRequested();
            var row = repository.FindBaselineRow(manifest, offset + result.Count, state.Transcript.Terms.RecordKinds);
            if (row is null)
                throw new InvalidDataException("A published direct peer catalog row is missing.");
            result.Add(row.Record);
        }
        return new Outcome<ImmutableArray<CatalogSnapshotRecord>>.Success(result.MoveToImmutable());
    }, token);

    private static DirectPeerTerms? ReceiveAuthority(IDirectPeerBaselineRepository repository, DirectPeerBaselineManifest manifest,
        DirectPeerPublicIdentity target, DirectPeerPublicIdentity source)
    {
        var state = repository.Find(manifest.AgreementId);
        if (state is null || state.Transcript.Terms.IsCompleteNativeReplica ||
            !state.AllowsPeer(manifest.AgreementId, target, source, state.TermsDigest))
            return null;
        var terms = state.Transcript.Terms;
        return manifest.SourceId == source.InstanceId && manifest.TargetId == target.InstanceId && manifest.LibraryId == terms.LibraryId &&
            manifest.SourceId == terms.BaselineSourceId ? terms : null;
    }

    private static DirectPeerPublicIdentity? OtherEndpoint(DirectPeerAgreementState state, DirectPeerPublicIdentity local)
    {
        var peer = state.Transcript.Initiator.InstanceId == local.InstanceId ? state.Transcript.Responder : state.Transcript.Initiator;
        return state.ContainsPeerPair(local, peer) ? peer : null;
    }

    private static bool Verify(IDirectPeerBaselineRepository repository, DirectPeerBaselineManifest manifest, DirectPeerRecordKinds allowed,
        CancellationToken token)
    {
        try { return string.Equals(DirectPeerBaselineProtocol.Digest(manifest, ReadRows()), manifest.Digest, StringComparison.Ordinal); }
        catch (InvalidDataException) { return false; }

        IEnumerable<ImmutableArray<byte>> ReadRows()
        {
            HashSet<(CatalogEntityKind, Guid)> identities = [];
            for (var offset = 0; offset < manifest.RowCount; offset++)
            {
                token.ThrowIfCancellationRequested();
                var row = repository.FindBaselineRow(manifest, offset, allowed);
                if (row is null || !identities.Add((row.Record.Change.Kind, row.Record.Change.RecordId)))
                    throw new InvalidDataException("The direct peer snapshot contains missing or duplicate records.");
                yield return row.Payload;
            }
        }
    }

    private static Outcome<T>.Invalid Invalid<T>(string code) => new([new(code)]);
    private static Outcome<T>.Invalid Unavailable<T>() => Invalid<T>("direct-peer-baseline-authority-unavailable");
    private static Outcome<T>.Invalid DestinationUnavailable<T>() => Invalid<T>("direct-peer-baseline-destination-unavailable");
    private static Outcome<DirectPeerBaselineProgress>.Conflict SnapshotConflict(string code, DirectPeerBaselineProgress progress) =>
        new(code, progress.VerifiedRows);
}
