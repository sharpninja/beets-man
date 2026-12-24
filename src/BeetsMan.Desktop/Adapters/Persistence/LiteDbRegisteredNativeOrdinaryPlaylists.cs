using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    private sealed record RegisteredOrdinaryPlaylistGuard(bool Held, ImmutableHashSet<Guid> Ignored);

    /// <summary>Detects a competing legacy Host effect before applying any change from an ordinary feed position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains both local and Host editions while allowing an exact observed predecessor to advance.</remarks>
    private Outcome<RegisteredOrdinaryPlaylistGuard> GuardRegisteredOrdinaryPlaylists(RegisteredNativeEditAuthority owner, CatalogFeedRevision ordinary)
    {
        var scope = RegisteredPlaylistScope(owner);
        var playlistEffects = ordinary.Changes.Where(change => change.Kind == CatalogEntityKind.Playlist).ToArray();
        if (playlistEffects.Length == 0)
            return new Outcome<RegisteredOrdinaryPlaylistGuard>.Success(new(false, ImmutableHashSet<Guid>.Empty));
        var outbox = ReadRegisteredPlaylistOutbox(scope);
        if (outbox is null)
            return new Outcome<RegisteredOrdinaryPlaylistGuard>.DependencyFailure("registered-native-playlist-outbox-unavailable", false);

        var ignored = ImmutableHashSet.CreateBuilder<Guid>();
        foreach (var effect in playlistEffects)
        {
            if (IsRegisteredPlaylistSettlementCovered(scope, effect.RecordId, ordinary.Revision))
            {
                ignored.Add(effect.RecordId);
                continue;
            }
            var outstanding = outbox.Where(row => row.Receipt is null || row.Receipt.HostPosition > ordinary.Revision)
                .SelectMany(row => row.Delivery.Changes).Where(change => change.Accepted.PlaylistId == effect.RecordId).ToArray();
            if (outstanding.Length == 0)
                continue;
            if (effect.Entity is ReplicaPlaylist playlist)
            {
                var edition = new RegisteredNativePlaylistEdition(effect.RecordId, playlist.PlaylistRevision, playlist.Name, [.. playlist.Entries]);
                if (outstanding.Any(change => RegisteredNativePlaylistProtocol.Digest(edition) == change.PreviousDigest))
                {
                    ignored.Add(effect.RecordId);
                    continue;
                }
            }

            var key = FormattableString.Invariant($"{RegisteredPlaylistNamespace(scope)}/held-ordinary-playlist/{ordinary.Revision}/{effect.RecordId:N}");
            var row = new BsonDocument
            {
                ["_id"] = key, ["LibraryId"] = scope.LibraryId, ["AgreementId"] = scope.AgreementId, ["OriginInstanceId"] = scope.OriginInstanceId,
                ["OperationId"] = ordinary.OperationId, ["StableEntityId"] = effect.RecordId,
                ["CommandType"] = RegisteredPlaylistConflict, ["State"] = "Conflicted", ["RegisteredPlaylistScope"] = WriteRegisteredPlaylistScope(scope),
                ["Payload"] = new BsonDocument
                {
                    ["Version"] = 1, ["HostPosition"] = ordinary.Revision, ["HostOriginInstanceId"] = ordinary.OriginInstanceId,
                    ["Effect"] = ProjectCatalogDocument(scope.LibraryId, ordinary.Revision, effect),
                    ["Local"] = ReadLocalPlaylist(scope.LibraryId, effect.RecordId) is { } localEdition ? localEdition : BsonValue.Null
                }
            };
            var pending = PendingRecords();
            if (pending.FindById(key) is { } saved)
            {
                if (!saved.Equals(row))
                    return new Outcome<RegisteredOrdinaryPlaylistGuard>.Conflict("registered-native-playlist-held-effect-changed", owner.Position);
            }
            else
                pending.Insert(row);
            return new Outcome<RegisteredOrdinaryPlaylistGuard>.Success(new(true, ImmutableHashSet<Guid>.Empty));
        }
        return new Outcome<RegisteredOrdinaryPlaylistGuard>.Success(new(false, ignored.ToImmutable()));
    }
}
