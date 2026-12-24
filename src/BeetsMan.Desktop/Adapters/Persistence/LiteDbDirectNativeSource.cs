using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectNativeSourceReceiptCommand = "ConfirmDirectNativeReplicaBaseline";

    /// <summary>Persists the exact receiver owner readback while rechecking the same active signed complete scope.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and ac-mutual-enrollment require a retained receiver receipt before describing or opening replica audio.</remarks>
    internal Task<Outcome<bool>> ConfirmDirectNativeBaselineRecipientAsync(DirectNativeBaselinePull pull, DirectNativeSourceBinding source,
        DirectNativePeerBaselineReceipt receipt, DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        OnLaneAsync(() => TransactPeerAgreement<bool>(repository =>
        {
            var state = repository.Find(pull.AgreementId);
            if (state is not { Transcript.Terms.IsCompleteNativeReplica: true } ||
                !state.AllowsPeer(pull.AgreementId, local, recipient, pull.ScopeDigest) || state.Revision != source.AgreementRevision ||
                state.Transcript.Terms.BaselineSourceId != local.InstanceId || state.Transcript.Terms.LibraryId != source.Binding.LibraryId ||
                receipt.LocalCatalogId == Guid.Empty || pull.SnapshotId == Guid.Empty || !IsNativeDigest(receipt.ManifestDigest) ||
                !IsNativeDigest(receipt.ApprovalDigest))
                return new Outcome<bool>.Invalid([new("native-replica-source-authority-unavailable")]);
            var id = $"{recipient.InstanceId:N}:{pull.SnapshotId:N}";
            var admissions = database.GetCollection<BsonDocument>("direct_peer_admissions");
            var observed = new BsonDocument
            {
                ["SourceInstanceId"] = local.InstanceId, ["RecipientInstanceId"] = recipient.InstanceId, ["SnapshotId"] = pull.SnapshotId,
                ["LibraryId"] = source.Binding.LibraryId, ["ReceiverCatalogId"] = receipt.LocalCatalogId, ["ManifestDigest"] = receipt.ManifestDigest,
                ["MetadataApprovalDigest"] = receipt.ApprovalDigest, ["AgreementRevision"] = state.Revision
            };
            if (admissions.FindById(id) is { } saved)
                return string.Equals(saved["RequestKind"].AsString, DirectNativeSourceReceiptCommand, StringComparison.Ordinal) &&
                    saved["ProposalId"].AsGuid == pull.AgreementId && string.Equals(saved["IntentDigest"].AsString, pull.ScopeDigest, StringComparison.Ordinal) &&
                    saved["Result"].AsDocument.Equals(observed)
                    ? new Outcome<bool>.Success(true)
                    : new Outcome<bool>.Conflict("native-replica-receiver-receipt-changed", null);
            admissions.Insert(new BsonDocument
            {
                ["_id"] = id, ["RequestKind"] = DirectNativeSourceReceiptCommand, ["ProposalId"] = pull.AgreementId,
                ["IntentDigest"] = pull.ScopeDigest, ["Result"] = observed
            });
            return new Outcome<bool>.Success(true);
        }, token), token);

    /// <summary>Identifies the actual local source binding only after rechecking both signed Direct parties and the complete scope.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment neither discovery nor a legacy projection grants native source access.</remarks>
    internal Task<Outcome<DirectNativeSourceBinding>> ReadDirectNativeSourceAsync(Guid agreement, string scopeDigest,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token, bool enroll = false) =>
        OnLaneAsync(() => TransactPeerAgreement<DirectNativeSourceBinding>(repository =>
        {
            var authority = repository.Find(agreement);
            if (authority is not { Transcript.Terms.IsCompleteNativeReplica: true } ||
                !authority.AllowsPeer(agreement, local, recipient, scopeDigest) || authority.Transcript.Terms.BaselineSourceId != local.InstanceId)
                return new Outcome<DirectNativeSourceBinding>.Invalid([new("native-replica-source-authority-unavailable")]);
            var owner = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindOne(Query.EQ("LibraryId", authority.Transcript.Terms.LibraryId));
            if (owner is null || ReadNativeBinding(owner) is not { } binding)
                return new Outcome<DirectNativeSourceBinding>.DependencyFailure("native-replica-source-binding-unavailable", true);
            var replicas = database.GetCollection<BsonDocument>(NativeReplicaBindings);
            var id = NativeReplicaEnrollmentId(binding.LibraryId, agreement);
            var saved = replicas.FindById(id);
            if (saved is null)
            {
                if (!enroll)
                    return new Outcome<DirectNativeSourceBinding>.Invalid([new("native-replica-source-not-enrolled")]);
                replicas.Insert(new BsonDocument
                {
                    ["_id"] = id, ["LocalCatalogId"] = binding.LocalCatalogId, ["PeerInstanceId"] = recipient.InstanceId,
                    ["Transport"] = "Direct", ["ApprovedScopeDigest"] = authority.TermsDigest,
                    ["ApprovalRevision"] = authority.Revision, ["State"] = "Active"
                });
            }
            else if (!saved["LocalCatalogId"].IsGuid || saved["LocalCatalogId"].AsGuid != binding.LocalCatalogId ||
                !saved["PeerInstanceId"].IsGuid || saved["PeerInstanceId"].AsGuid != recipient.InstanceId ||
                !saved["ApprovalRevision"].IsInt64 || saved["ApprovalRevision"].AsInt64 != authority.Revision ||
                !saved["ApprovedScopeDigest"].IsString || !string.Equals(saved["ApprovedScopeDigest"].AsString, scopeDigest, StringComparison.Ordinal) ||
                !saved["State"].IsString || !string.Equals(saved["State"].AsString, "Active", StringComparison.Ordinal))
                return new Outcome<DirectNativeSourceBinding>.Conflict("native-replica-source-enrollment-changed", authority.Revision);
            return new Outcome<DirectNativeSourceBinding>.Success(new(binding, authority.Revision, authority.TermsDigest));
        }, token), token);

    /// <summary>Reads the exact accepted app-owned record families for the verified native metadata snapshot.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica does not disclose private drafts, unrelated catalog rows, or unresolved legacy references.</remarks>
    internal Task<Outcome<DirectNativeSourceListenerSnapshot>> ReadDirectNativeSourceListenersAsync(DirectNativeSourceBinding source,
        NativeWorkspaceRows native, CancellationToken token) => ReadAsync<DirectNativeSourceListenerSnapshot>(database =>
    {
        var binding = source.Binding;
        if (native.Binding != binding ||
            database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(binding.ProfileId) is not { } row || ReadNativeBinding(row) != binding)
            return new Outcome<DirectNativeSourceListenerSnapshot>.Conflict("native-replica-source-binding-changed", null);
        var retired = ReadDirectRetiredPlaylistReferences(binding, native, token);
        if (retired is null)
            return new Outcome<DirectNativeSourceListenerSnapshot>.DependencyFailure("native-replica-source-recovery-pending", true);
        var output = ImmutableArray.CreateBuilder<CatalogSnapshotRecord>();
        foreach (var kind in new[] { CatalogEntityKind.Playlist, CatalogEntityKind.Favorite, CatalogEntityKind.Play, CatalogEntityKind.SharedDefault })
        {
            var records = database.GetCollection<BsonDocument>(CatalogProjectionName(kind)).Find(Query.EQ("LibraryId", binding.LibraryId))
                .Where(saved => saved["Deleted"] != true && (kind == CatalogEntityKind.Playlist ||
                    saved["Kind"].IsString && string.Equals(saved["Kind"].AsString, kind.ToString(), StringComparison.Ordinal)));
            foreach (var saved in records.OrderBy(record => record["_id"].AsGuid))
            {
                token.ThrowIfCancellationRequested();
                if (!saved["SourceRevision"].IsNumber || saved["SourceRevision"].AsInt64 <= 0)
                    continue;
                var value = kind == CatalogEntityKind.SharedDefault
                    ? new ReplicaSharedDefault(saved["PreferenceKey"].AsString, saved["RegistryVersion"].AsInt32,
                        saved["DurationTicks"].IsNumber ? saved["DurationTicks"].AsInt64 : null,
                        saved["Flag"].IsBoolean ? saved["Flag"].AsBoolean : null,
                        saved["Text"].IsString ? saved["Text"].AsString : null)
                    : DirectPeerAgreements.ReadBaselineEntity(kind, saved);
                var included = value switch
                {
                    ReplicaPlaylist playlist => playlist.Entries.All(entry => (native.Tracks.ContainsKey(entry.TrackId) || retired.Contains(entry.TrackId)) &&
                        (entry.AlbumContextId is not { } album || native.Albums.ContainsKey(album))),
                    ReplicaFavorite favorite => native.Tracks.ContainsKey(favorite.TrackId),
                    ReplicaPlay play => native.Tracks.ContainsKey(play.TrackId),
                    _ => true
                };
                if (included)
                    output.Add(new(saved["SourceRevision"].AsInt64, new(kind, CatalogEntityOperation.Upsert, saved["_id"].AsGuid, value)));
            }
        }
        foreach (var (track, target) in native.RatingTargets.OrderBy(pair => pair.Key))
        {
            token.ThrowIfCancellationRequested();
            if (ReadNativeRatingForBrowse(target)?.Accepted is { } rating)
                output.Add(new(rating.AcceptedTrackRevision,
                    new(CatalogEntityKind.TrackRating, CatalogEntityOperation.Upsert, track, new ReplicaNativeTrackRating(rating))));
        }
        var listeners = output.ToImmutable();
        return new Outcome<DirectNativeSourceListenerSnapshot>.Success(new(listeners,
            NativeReplicaBaselineProtocol.UsedRetiredItemIds(listeners, retired)));
    }, token);
}

/// <summary>Identifies one verified native source and the scope attached to its current Direct approval.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment separates authenticated source selection from catalog and audio access.</remarks>
internal sealed record DirectNativeSourceBinding(NativeLibraryBinding Binding, long AgreementRevision, string ScopeDigest);

/// <summary>Pairs the complete accepted listener snapshot with the exact retired Items it references.</summary>
internal sealed record DirectNativeSourceListenerSnapshot(ImmutableArray<CatalogSnapshotRecord> Records, Guid[]? Retired);
