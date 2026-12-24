using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Locates the native catalog owned by the ordinary profile or the selected Direct agreement.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities creates drafts in the owning scope on the active LiteDB transaction.</remarks>
    private static PlaylistDraftCatalogScope? ActiveDraftCatalog(ILiteDatabase database, Guid? directAgreement)
    {
        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        if (directAgreement is null)
        {
            var profile = database.GetCollection<BsonDocument>("store_schema").FindById("store");
            var current = profile is not null && profile["StoreId"].IsGuid ? bindings.FindById(profile["StoreId"].AsGuid) : null;
            return current is not null && ReadNativeBinding(current) is { MigrationReviewId: not null } binding
                ? new(binding.LibraryId, binding.LocalCatalogId) : null;
        }

        var agreement = database.GetCollection<BsonDocument>("direct_peer_agreements").FindById(directAgreement.Value);
        if (agreement is null || !agreement["LibraryId"].IsGuid || !agreement["LocalCatalogId"].IsGuid ||
            !agreement["State"].IsString || !string.Equals(agreement["State"].AsString, "Active", StringComparison.Ordinal))
            return null;
        var recorded = new PlaylistDraftCatalogScope(agreement["LibraryId"].AsGuid, agreement["LocalCatalogId"].AsGuid);
        return ContainsDraftCatalog(bindings, recorded) ? recorded : null;
    }

    /// <summary>Resolves against the persisted catalog and keeps every occurrence when the evidence is incomplete.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection never associates an unreviewed legacy draft with the currently selected catalog.</remarks>
    private static PlaylistDraft ResolveDraftCatalog(ILiteDatabase database, PlaylistDraft draft, PlaylistDraftCatalogScope? activeCatalog)
    {
        if (draft.CatalogScope is not { } recorded)
            return draft with
            {
                ScopeState = activeCatalog is null ? PlaylistDraftScopeState.Legacy : PlaylistDraftScopeState.Unresolved,
                NativeOccurrences = []
            };

        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        if (!ContainsDraftCatalog(bindings, recorded))
            return draft with { ScopeState = PlaylistDraftScopeState.Unresolved, NativeOccurrences = [] };

        var keys = database.GetCollection<BsonDocument>(NativeEntityKeys);
        var occurrences = ImmutableArray.CreateBuilder<PlaylistDraftNativeOccurrence>(draft.Entries.Length);
        HashSet<Guid>? retired = null;
        foreach (var occurrence in draft.Entries)
        {
            var item = Resolve(NativeEntityKind.Item, occurrence.TrackId);
            NativeEntityKey? album = null;
            if (occurrence.AlbumContextId is { } context && (album = Resolve(NativeEntityKind.Album, context)) is null)
                return draft with { ScopeState = PlaylistDraftScopeState.Unresolved, NativeOccurrences = [] };
            if (item is not null)
                occurrences.Add(new(occurrence.EntryId, item, album));
            else if (!(retired ??= ReadInheritedRetiredPlaylistReferences(database, recorded.LibraryId, recorded.LocalCatalogId)).Contains(occurrence.TrackId))
                return draft with { ScopeState = PlaylistDraftScopeState.Unresolved, NativeOccurrences = [] };
        }
        return draft with
        {
            ScopeState = recorded == activeCatalog ? PlaylistDraftScopeState.Verified : PlaylistDraftScopeState.DifferentCatalog,
            NativeOccurrences = occurrences.Count == draft.Entries.Length ? occurrences.MoveToImmutable() : occurrences.ToImmutable()
        };

        NativeEntityKey? Resolve(NativeEntityKind kind, Guid stable)
        {
            var row = keys.FindById(NativeEntityKeyId(recorded.LibraryId, kind, stable));
            return row is not null && ReadNativeKey(row) is { } key && key.LocalCatalogId == recorded.LocalCatalogId ? key : null;
        }
    }

    private static bool ContainsDraftCatalog(ILiteCollection<BsonDocument> bindings, PlaylistDraftCatalogScope recorded)
    {
        var row = bindings.FindOne(Query.EQ("LocalCatalogId", recorded.LocalCatalogId));
        return row is not null && ReadNativeBinding(row)?.LibraryId == recorded.LibraryId;
    }
}
