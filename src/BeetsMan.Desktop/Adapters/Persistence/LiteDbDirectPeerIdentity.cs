using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Owns the singleton direct peer public identity inside the existing local store lane.</summary>
/// <remarks>2026-11-29: Persist the public pin and platform reference for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IWriteUnitOfWork<IDirectPeerIdentityRepository>
{
    Task<Outcome<TResult>> IWriteUnitOfWork<IDirectPeerIdentityRepository>.ExecuteAsync<TResult>(
        Func<IDirectPeerIdentityRepository, Outcome<TResult>> write, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(write);
        return OnLaneAsync(() => TransactPeerIdentity(write, token), token);
    }

    private Outcome<TResult> TransactPeerIdentity<TResult>(Func<IDirectPeerIdentityRepository, Outcome<TResult>> write, CancellationToken token)
    {
        try
        {
            return Transact(() =>
            {
                var repository = new DirectPeerIdentityRepository(database);
                try { return write(repository); }
                finally { repository.Close(); }
            }, token);
        }
        catch (InvalidDataException)
        {
            return new Outcome<TResult>.DependencyFailure("direct-peer-identity-store-invalid", false);
        }
    }

    private sealed class DirectPeerIdentityRepository(ILiteDatabase database) : IDirectPeerIdentityRepository
    {
        private readonly ILiteCollection<BsonDocument> identities = database.GetCollection<BsonDocument>("direct_peer_identity");
        private readonly int thread = Environment.CurrentManagedThreadId;
        private bool active = true;

        public DirectPeerIdentityRecord? Find()
        {
            Check();
            var document = identities.FindById("device");
            if (document is null && database.GetCollection<BsonDocument>("direct_peer_proposals").Count() > 0)
                throw new InvalidDataException("Stored direct peer proposals have no pinned local identity.");
            return document is null ? null : ReadDirectIdentity(document);
        }

        public void Add(DirectPeerIdentityRecord identity)
        {
            Check();
            identities.Insert(WriteDirectIdentity(identity));
        }

        public void Close() => active = false;

        private void Check()
        {
            if (!active || Environment.CurrentManagedThreadId != thread)
                throw new InvalidOperationException("The direct peer identity repository is scoped to its active transaction.");
        }
    }

    private static BsonDocument WriteDirectIdentity(DirectPeerIdentityRecord record) => new()
    {
        ["_id"] = "device",
        ["InstanceId"] = record.Identity.InstanceId,
        ["PublicKey"] = record.Identity.SubjectPublicKeyInfo.ToArray(),
        ["KeyReference"] = record.KeyReference,
        ["Revision"] = record.Revision
    };

    private static DirectPeerIdentityRecord ReadDirectIdentity(BsonDocument document)
    {
        var identity = ReadPeerId(document["InstanceId"]);
        var key = ReadPeerBytes(document["PublicKey"]);
        if (identity == Guid.Empty || key.IsEmpty || !document["KeyReference"].IsString ||
            !document["Revision"].IsInt64 || document["Revision"].AsInt64 != 1)
            throw new InvalidDataException("Stored direct peer identity is invalid.");
        return new(new(identity, key), document["KeyReference"].AsString, document["Revision"].AsInt64);
    }
}
