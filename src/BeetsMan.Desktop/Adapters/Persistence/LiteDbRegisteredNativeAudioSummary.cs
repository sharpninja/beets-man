using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reports historical verified receipts from an exact admitted manifest without restarting transfer or probing the Host.</summary>
    private RegisteredNativeReplicaAudioSummary? ReadRegisteredSetupAudio(StartRegisteredNativeReplicaAudio command, CancellationToken token)
    {
        if (ReadRegisteredNativeAudioGrant(command) is not { } grant)
            return null;
        var owner = RegisteredAudioOwnerKey(grant);
        var admission = database.GetCollection<BsonDocument>(RegisteredAudioAdmissions).FindById(owner);
        if (admission is null || !admission["FileCount"].IsInt32 || !admission["ManifestDigest"].IsString)
            return null;
        var expected = admission["FileCount"].AsInt32;
        var digest = admission["ManifestDigest"].AsString;
        if (expected < 0 || !NativeReplicaMedia.IsDigest(digest) || !admission.Equals(RegisteredAudioAdmissionDocument(grant, digest, expected)))
            return null;

        var rows = database.GetCollection<BsonDocument>(RegisteredAudioTransfers).Find(Query.EQ("Identity.Owner", owner)).ToArray();
        if (rows.Length != expected)
            return null;
        var leases = new RegisteredAudioLease[rows.Length];
        var scope = grant.Request.Scope;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (ReadRegisteredAudioSummaryLease(row, owner, scope, digest) is not { } evidence ||
                evidence.Ordinal < 0 || evidence.Ordinal >= leases.Length || leases[evidence.Ordinal] is not null)
                return null;
            leases[evidence.Ordinal] = evidence.Lease;
        }

        var manifest = new NativeReplicaMediaManifest(1, scope, leases.Select(lease => lease.File).ToArray());
        if (!NativeReplicaMedia.IsApproved(new(manifest, digest)))
            return null;
        var receipts = database.GetCollection<BsonDocument>(RegisteredAudioFiles);
        var verified = 0;
        foreach (var lease in leases)
        {
            token.ThrowIfCancellationRequested();
            if (!RegisteredRevocationText(lease.Transfer, "State", "Available"))
                continue;
            foreach (var item in lease.File.StableItemIds)
            {
                var receipt = RegisteredAudioFileReceipt(grant, lease, item, owner);
                if (receipts.FindById(receipt["_id"]) is not { } stored || !stored.Equals(receipt) || !MediaTrackOwned(scope, item))
                    return null;
            }
            verified++;
        }
        return new(digest, verified, expected);
    }

    private static (int Ordinal, RegisteredAudioLease Lease)? ReadRegisteredAudioSummaryLease(BsonDocument row, BsonDocument owner,
        NativeReplicaMediaScope scope, string digest)
    {
        if (!row["Identity"].IsDocument || !row["_id"].IsDocument)
            return null;
        var identity = row["Identity"].AsDocument;
        if (!identity["FileId"].IsGuid || !identity["RelativePath"].IsString || !identity["Length"].IsInt64 ||
            !identity["Sha256"].IsString || !identity["StableItemIds"].IsArray || !identity["Ordinal"].IsInt32 ||
            identity["StableItemIds"].AsArray.Any(item => !item.IsGuid))
            return null;
        var file = new NativeReplicaMediaFile(identity["FileId"].AsGuid, identity["RelativePath"].AsString,
            identity["Length"].AsInt64, identity["Sha256"].AsString, identity["StableItemIds"].AsArray.Select(item => item.AsGuid).ToArray());
        if (!NativeReplicaMedia.IsSafeRelativePath(file.RelativePath) || file.FileId != NativeReplicaMedia.FileId(scope, file.RelativePath) ||
            !row["_id"].AsDocument.Equals(RegisteredAudioTransferKey(owner, file.FileId)))
            return null;
        var ordinal = identity["Ordinal"].AsInt32;
        var key = new NativeReplicaMediaFileKey(scope, digest, file.FileId);
        var expected = RegisteredAudioTransferIdentity(owner, key, file, ordinal);
        return ReadRegisteredAudioCheckpoint(row, key, expected, file) is { } checkpoint ? (ordinal, new(row, checkpoint, file)) : null;
    }
}
