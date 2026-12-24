using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

internal sealed record SelectedDirectNativeCatalog(NativeLibraryBinding Binding, Guid SnapshotId, Guid LocalInstanceId, bool IsSource, bool IsActive);

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Opens the exact native metadata owner of the selected Direct agreement.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica permits local browse after metadata publication, including during audio transfer or after revocation.</remarks>
    internal Task<Outcome<SelectedDirectNativeCatalog?>> ReadDirectNativeCatalogAsync(DirectPeerCatalogTarget target,
        bool writable, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<SelectedDirectNativeCatalog?>(repository =>
            ResolveDirectNativeCatalog(repository, target, writable, token), token), token);

    private Outcome<SelectedDirectNativeCatalog?> ResolveDirectNativeCatalog(DirectPeerAgreements repository, DirectPeerCatalogTarget target,
        bool writable, CancellationToken token)
    {
        var state = repository.Find(target.AgreementId);
        if (state is not { Transcript.Terms.IsCompleteNativeReplica: true })
            return new Outcome<SelectedDirectNativeCatalog?>.Success(null);
        var localRow = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
        if (target.LocalCatalogId == Guid.Empty || !state.HasReciprocalConsent || localRow is null)
            return NativeCatalogUnavailable("native-replica-catalog-unavailable");
        var local = ReadDirectIdentity(localRow).Identity;
        var peer = state.Transcript.Initiator.InstanceId == local.InstanceId ? state.Transcript.Responder : state.Transcript.Initiator;
        if (!state.ContainsPeerPair(local, peer))
            return NativeCatalogUnavailable("native-replica-catalog-unavailable");
        if (writable && !state.IsActive)
            return new Outcome<SelectedDirectNativeCatalog?>.Conflict("direct-peer-agreement-revoked", state.Revision);

        var library = state.Transcript.Terms.LibraryId;
        var enrollment = database.GetCollection<BsonDocument>(NativeReplicaBindings).FindById(NativeReplicaEnrollmentId(library, target.AgreementId));
        if (enrollment is null)
            return new Outcome<SelectedDirectNativeCatalog?>.DependencyFailure("native-replica-metadata-pending", true);
        var approvedRevision = state.Revision - (state.IsActive ? 0 : 1);
        if (enrollment["LocalCatalogId"].AsGuid != target.LocalCatalogId || enrollment["PeerInstanceId"].AsGuid != peer.InstanceId ||
            !MatchesDirectNativeEnrollment(enrollment, state) ||
            ReadNativeMediaOwner(target.LocalCatalogId, library) is not { } binding)
            return NativeCatalogUnavailable("native-replica-catalog-binding-changed");

        var source = state.Transcript.Terms.BaselineSourceId == local.InstanceId;
        var admissions = database.GetCollection<BsonDocument>("direct_peer_admissions").Find(Query.EQ("ProposalId", target.AgreementId));
        foreach (var row in admissions)
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(row["IntentDigest"].AsString, state.TermsDigest, StringComparison.Ordinal) ||
                !row["Result"].IsDocument)
                continue;
            var evidence = row["Result"].AsDocument;
            if (source && string.Equals(row["RequestKind"].AsString, DirectNativeSourceReceiptCommand, StringComparison.Ordinal) &&
                evidence["SourceInstanceId"].AsGuid == local.InstanceId && evidence["RecipientInstanceId"].AsGuid == peer.InstanceId &&
                evidence["LibraryId"].AsGuid == library && evidence["AgreementRevision"].AsInt64 == approvedRevision &&
                evidence["SnapshotId"].IsGuid)
                return new Outcome<SelectedDirectNativeCatalog?>.Success(new(binding, evidence["SnapshotId"].AsGuid, local.InstanceId, true, state.IsActive));
            if (!source && string.Equals(row["RequestKind"].AsString, DirectNativeAdmissionCommand, StringComparison.Ordinal) &&
                evidence["LocalInstanceId"].AsGuid == local.InstanceId && evidence["LocalCatalogId"].AsGuid == target.LocalCatalogId &&
                evidence["ExpectedAgreementRevision"].AsInt64 == approvedRevision && evidence["JobId"].IsGuid &&
                NativeAdmissionPublished(local.InstanceId, target.AgreementId, evidence["JobId"].AsGuid))
                return new Outcome<SelectedDirectNativeCatalog?>.Success(new(binding, evidence["JobId"].AsGuid, local.InstanceId, false, state.IsActive));
        }

        return new Outcome<SelectedDirectNativeCatalog?>.DependencyFailure("native-replica-metadata-pending", true);
    }

    private static Outcome<SelectedDirectNativeCatalog?> NativeCatalogUnavailable(string code) =>
        new Outcome<SelectedDirectNativeCatalog?>.Invalid([new(code)]);

    private static bool MatchesDirectNativeEnrollment(BsonDocument enrollment, DirectPeerAgreementState state) =>
        enrollment["ApprovalRevision"].AsInt64 == state.Revision &&
        string.Equals(enrollment["State"].AsString, state.IsActive ? "Active" : "Revoked", StringComparison.Ordinal) &&
        string.Equals(enrollment["Transport"].AsString, "Direct", StringComparison.Ordinal) &&
        string.Equals(enrollment["ApprovedScopeDigest"].AsString, state.TermsDigest, StringComparison.Ordinal);
}
