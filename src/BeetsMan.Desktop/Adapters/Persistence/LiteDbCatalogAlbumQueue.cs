using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader : IQueryHandler<ReadNativeAlbumQueue, NativeAlbumQueueSource>
{
    /// <summary>Reads complete native album membership from the admitted catalog projection.</summary>
    /// <remarks>2026-12-29: Use durable Item identities and full disc and track order for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    public async Task<Outcome<NativeAlbumQueueSource>> HandleAsync(ReadNativeAlbumQueue query, RequestContext context, CancellationToken token)
    {
        if (await RefreshRegisteredReadAsync<NativeAlbumQueueSource>(token).ConfigureAwait(false) is { } failure)
            return failure;
        return await store.ReadAsync<NativeAlbumQueueSource>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            var direct = batchScope?.NativeDirectCatalog;
            if (native is null || context.DirectCatalog != direct ||
                direct is { } target &&
                (native.Agreement != target.AgreementId || context.OriginInstanceId != batchScope?.OriginInstanceId))
                return new Outcome<NativeAlbumQueueSource>.Conflict("album-catalog-changed", null);
            var binding = native.Rows.Binding;
            var catalog = ReadCatalogDocuments(database, ReadLocalMaintenance(context.OriginInstanceId), native);
            if (catalog.Lookup(CatalogCategory.Albums, query.AlbumId) is not { } album)
                return new Outcome<NativeAlbumQueueSource>.Invalid([new("queue-album-unavailable")]);
            var members = catalog.Match(CatalogCategory.Tracks, "AlbumId", query.AlbumId)
                .Where(row => catalog.IncludesTrack(row["_id"].AsGuid))
                .Select(row => new NativeAlbumQueueMember(row["_id"].AsGuid, row["_id"].AsGuid,
                    OrderNumber(row["DiscNumber"], 1), OrderNumber(row["TrackNumber"], int.MaxValue)));
            return new Outcome<NativeAlbumQueueSource>.Success(new(
                new(new(binding.LibraryId, binding.LocalCatalogId), query.AlbumId, album["Title"].AsString, direct), [.. members]));
        }, token).ConfigureAwait(false);
    }

    /// <summary>Provides predictable playback order for unnumbered native items.</summary>
    /// <remarks>2026-12-29: Preserve disc and track ordering for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    private static int OrderNumber(BsonValue number, int absent) => number.IsNumber && number.AsInt32 > 0 ? number.AsInt32 : absent;
}
