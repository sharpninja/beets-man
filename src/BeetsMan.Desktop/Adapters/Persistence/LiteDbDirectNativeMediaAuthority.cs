using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string NativeMediaSourceCommand = "DirectNativeSourceMediaManifest";
    private const string NativeMediaReceiverCommand = "DirectNativeReceiverMediaManifest";

    /// <summary>Returns the current source owner and its first retained manifest identity, if one was already published.</summary>
    internal Task<Outcome<DirectNativeMediaSourcePlan>> ReadDirectNativeMediaSourcePlanAsync(DirectNativeMediaRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<DirectNativeMediaSourcePlan>(repository =>
        {
            if (DirectNativeMediaSourceGrant(repository, request, local, recipient) is not { } grant)
                return NativeMediaAuthorityDenied<DirectNativeMediaSourcePlan>();
            var row = NativeMediaManifestRow(request, local, NativeMediaSourceCommand);
            if (row is null) return new Outcome<DirectNativeMediaSourcePlan>.Success(new(grant.ApprovedRoot, null));
            var digest = RetainedMediaDigest(row);
            return digest is not null && IsNativeDigest(digest) && MediaManifestMatches(row, request, NativeMediaSourceCommand, digest, grant.ApprovedRoot)
                ? new Outcome<DirectNativeMediaSourcePlan>.Success(new(grant.ApprovedRoot, digest)) : NativeMediaAuthorityDenied<DirectNativeMediaSourcePlan>();
        }, token), token);

    /// <summary>Resolves the current source owner only after authenticating the exact receiver's retained native echo.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment rechecks current consent, the native owner and the approved media manifest before each source read.</remarks>
    internal Task<Outcome<string>> ReadDirectNativeMediaSourceRootAsync(DirectNativeMediaRequest request, string? manifestDigest,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<string>(repository =>
        {
            var grant = DirectNativeMediaSourceGrant(repository, request, local, recipient);
            if (grant is null || manifestDigest is not null && !MediaManifestMatches(NativeMediaManifestRow(request, local, NativeMediaSourceCommand),
                    request, NativeMediaSourceCommand, manifestDigest, grant.ApprovedRoot))
                return NativeMediaAuthorityDenied<string>();
            return new Outcome<string>.Success(grant.ApprovedRoot);
        }, token), token);

    /// <summary>Retains the original authored media manifest digest for the acknowledged receiver baseline.</summary>
    internal Task<Outcome<bool>> PinDirectNativeMediaSourceManifestAsync(DirectNativeMediaRequest request, string approvedRoot, string digest,
        int fileCount, DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) => OnLaneAsync(() =>
        TransactPeerAgreement<bool>(repository =>
        {
            var grant = DirectNativeMediaSourceGrant(repository, request, local, recipient);
            if (grant is null || !SameAudioRoot(grant.ApprovedRoot, approvedRoot) || !IsNativeDigest(digest) || fileCount < 0)
                return NativeMediaAuthorityDenied<bool>();
            var row = NativeMediaManifestRow(request, local, NativeMediaSourceCommand);
            if (row is not null)
                return MediaManifestMatches(row, request, NativeMediaSourceCommand, digest, approvedRoot) && row["Result"]["FileCount"].AsInt32 == fileCount
                    ? new Outcome<bool>.Success(true) : new Outcome<bool>.Conflict("native-media-source-manifest-changed", null);
            NativeMediaAdmissions().Insert(NativeMediaManifestDocument(request, local, NativeMediaSourceCommand, approvedRoot, digest, fileCount));
            return new Outcome<bool>.Success(true);
        }, token), token);

    /// <summary>Checks receiver consent against both the durable activation and the authenticated source confirmation.</summary>
    internal Task<Outcome<string>> ReadDirectNativeMediaReceiverRootAsync(DirectNativeMediaRequest request, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity source, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<string>(repository =>
        DirectNativeMediaReceiverGrant(repository, request, local, source) is { } grant ? new Outcome<string>.Success(grant.ApprovedRoot) :
            NativeMediaAuthorityDenied<string>(), token), token);

    private NativeMediaGrant? DirectNativeMediaSourceGrant(DirectPeerAgreements repository, DirectNativeMediaRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient)
    {
        var scope = request.Scope;
        var key = scope.Baseline;
        var state = repository.Find(key.AgreementId);
        if (!NativeMediaConsent(state, request, local, recipient, local.InstanceId) ||
            NativeMediaAdmissions().FindById($"{recipient.InstanceId:N}:{key.OperationId:N}") is not { } row ||
            !NativeMediaAdmissionMatches(row, DirectNativeSourceReceiptCommand, request) || row["Result"].AsDocument is not { } echo ||
            echo["SourceInstanceId"].AsGuid != local.InstanceId || echo["RecipientInstanceId"].AsGuid != recipient.InstanceId ||
            echo["SnapshotId"].AsGuid != key.OperationId || echo["LibraryId"].AsGuid != key.LibraryId ||
            echo["ReceiverCatalogId"].AsGuid != scope.LocalCatalogId || echo["AgreementRevision"].AsInt64 != state!.Revision ||
            !string.Equals(echo["ManifestDigest"].AsString, scope.SourceManifestDigest, StringComparison.Ordinal) ||
            !string.Equals(echo["MetadataApprovalDigest"].AsString, scope.MetadataApprovalDigest, StringComparison.Ordinal)) return null;

        var enrolled = NativeMediaEnrollment(request, state!, recipient.InstanceId);
        if (enrolled is null || ReadNativeMediaOwner(enrolled["LocalCatalogId"].AsGuid, key.LibraryId) is not { } binding) return null;
        return new NativeMediaGrant(binding.MusicRoot, Guid.Empty);
    }

    private NativeMediaGrant? DirectNativeMediaReceiverGrant(DirectPeerAgreements repository, DirectNativeMediaRequest request,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity source)
    {
        var scope = request.Scope;
        var key = scope.Baseline;
        var state = repository.Find(key.AgreementId);
        if (!NativeMediaConsent(state, request, local, source, source.InstanceId) ||
            NativeMediaAdmissions().FindById($"{local.InstanceId:N}:{key.OperationId:N}") is not { } row ||
            !NativeMediaAdmissionMatches(row, DirectNativeAdmissionCommand, request) || row["Result"].AsDocument is not { } admitted ||
            admitted["LocalInstanceId"].AsGuid != local.InstanceId || admitted["JobId"].AsGuid != key.OperationId ||
            admitted["LocalCatalogId"].AsGuid != scope.LocalCatalogId || admitted["ExpectedAgreementRevision"].AsInt64 != state!.Revision ||
            !admitted["SourceConfirmed"].IsBoolean || !admitted["SourceConfirmed"].AsBoolean || !admitted["ReceivingRootId"].IsGuid ||
            AudioRoots().FindById(admitted["ReceivingRootId"].AsGuid) is not { } root ||
            NativeMediaEnrollment(request, state!, source.InstanceId) is not { } enrolled || enrolled["LocalCatalogId"].AsGuid != scope.LocalCatalogId)
            return null;

        if (ReadNativeMediaPublication(request, local.InstanceId) is not { } publication ||
            ReadNativeMediaOwner(scope.LocalCatalogId, key.LibraryId) is not { } binding || publication["ProfileId"].AsGuid != binding.ProfileId)
            return null;
        var approved = ReadAudioRoot(root);
        return SameAudioRoot(approved.AbsolutePath, binding.MusicRoot) ? new NativeMediaGrant(approved.AbsolutePath, approved.Id) : null;
    }

    private BsonDocument? ReadNativeMediaPublication(DirectNativeMediaRequest request, Guid local)
    {
        var scope = request.Scope;
        var key = scope.Baseline;
        var publication = $"direct/{key.AgreementId:N}/{OperationId(new(local, key.OperationId))}";
        var pending = database.GetCollection<BsonDocument>("pending_operations").FindById(publication);
        if (pending is null || pending["LibraryId"].AsGuid != key.LibraryId || pending["DirectAgreementId"].AsGuid != key.AgreementId ||
            pending["OperationId"].AsGuid != key.OperationId || pending["OriginInstanceId"].AsGuid != local ||
            !string.Equals(pending["CommandType"].AsString, DirectNativeBaselineCommand, StringComparison.Ordinal) ||
            !string.Equals(pending["State"].AsString, "Accepted", StringComparison.Ordinal) ||
            !string.Equals(pending["IntentDigest"].AsString, scope.MetadataApprovalDigest, StringComparison.Ordinal) ||
            !pending["NativeBaselineReceipt"].IsDocument) return null;
        var receipt = pending["NativeBaselineReceipt"].AsDocument;
        return receipt["LocalCatalogId"].AsGuid == scope.LocalCatalogId &&
            string.Equals(receipt["SourceManifestDigest"].AsString, scope.SourceManifestDigest, StringComparison.Ordinal) ? receipt : null;
    }

    private NativeLibraryBinding? ReadNativeMediaOwner(Guid catalog, Guid library) =>
        database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LocalCatalogId", catalog)) is { } row &&
        ReadNativeBinding(row) is { } binding && binding.LibraryId == library && binding.LocalCatalogId == catalog ? binding : null;

    private BsonDocument? NativeMediaEnrollment(DirectNativeMediaRequest request, DirectPeerAgreementState state, Guid peer)
    {
        var key = request.Scope.Baseline;
        var row = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(key.LibraryId, key.AgreementId));
        return row is not null && row["PeerInstanceId"].AsGuid == peer && row["ApprovalRevision"].AsInt64 == state.Revision &&
            string.Equals(row["ApprovedScopeDigest"].AsString, request.ApprovedScopeDigest, StringComparison.Ordinal) &&
            string.Equals(row["Transport"].AsString, "Direct", StringComparison.Ordinal) && string.Equals(row["State"].AsString, "Active", StringComparison.Ordinal)
            ? row : null;
    }

    private static bool NativeMediaConsent(DirectPeerAgreementState? state, DirectNativeMediaRequest request, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity peer, Guid source) => state is { Transcript.Terms.IsCompleteNativeReplica: true } &&
        request.Scope.Baseline.OriginInstanceId == source && state.Transcript.Terms.BaselineSourceId == source &&
        state.Transcript.Terms.LibraryId == request.Scope.Baseline.LibraryId &&
        state.AllowsPeer(request.Scope.Baseline.AgreementId, local, peer, request.ApprovedScopeDigest);

    private static bool NativeMediaAdmissionMatches(BsonDocument row, string command, DirectNativeMediaRequest request) =>
        string.Equals(row["RequestKind"].AsString, command, StringComparison.Ordinal) && row["ProposalId"].AsGuid == request.Scope.Baseline.AgreementId &&
        string.Equals(row["IntentDigest"].AsString, request.ApprovedScopeDigest, StringComparison.Ordinal) && row["Result"].IsDocument;

    private static Outcome<T> NativeMediaAuthorityDenied<T>() => new Outcome<T>.Conflict("native-media-authority-changed", null);

    private sealed record NativeMediaGrant(string ApprovedRoot, Guid ReceivingRootId);
}
