using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader : IQueryHandler<OpenMusicGrid, MusicGridResult>,
    IQueryHandler<ReadMusicGridRange, MusicGridRange>, IQueryHandler<ResolveMusicGridSelection, MusicGridSelection>
{
    private readonly MusicGridCatalogIndex musicGrid = new();

    /// <inheritdoc />
    public async Task<Outcome<MusicGridResult>> HandleAsync(OpenMusicGrid query, RequestContext context, CancellationToken token)
    {
        if (!MusicGridCatalogIndex.IsValid(query))
            return new Outcome<MusicGridResult>.Invalid([new("invalid-music-grid-criteria")]);

        var attempt = musicGrid.BeginOpen(query.SurfaceId, context.OriginInstanceId);
        if (await RefreshRegisteredReadAsync<MusicGridResult>(token).ConfigureAwait(false) is { } failure)
            return failure;
        return await store.ReadAsync<MusicGridResult>(database =>
        {
            var local = ReadLocalMaintenance(context.OriginInstanceId);
            var native = Volatile.Read(ref nativeCatalog);
            return OpenGrid(musicGrid, query, context.OriginInstanceId, attempt, GridRevision(database, local, native), isOffline(),
                ReadCatalogDocuments(database, local, native), Availability(native), token);
        }, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Outcome<MusicGridRange>> HandleAsync(ReadMusicGridRange query, RequestContext context, CancellationToken token) =>
        store.ReadAsync<MusicGridRange>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            return musicGrid.Read(query, context.OriginInstanceId, GridRevision(database, ReadLocalMaintenance(context.OriginInstanceId), native),
                Availability(native), token);
        }, token);

    /// <inheritdoc />
    public Task<Outcome<MusicGridSelection>> HandleAsync(ResolveMusicGridSelection query, RequestContext context, CancellationToken token) =>
        store.ReadAsync<MusicGridSelection>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            return musicGrid.Resolve(query, context.OriginInstanceId, GridRevision(database, ReadLocalMaintenance(context.OriginInstanceId), native),
                Availability(native), token);
        }, token);

    internal static Outcome<MusicGridResult> OpenSharedGrid(MusicGridCatalogIndex index, OpenMusicGrid query, Guid? origin, Guid attempt,
        DirectCatalogBrowseState state, IReadOnlyDictionary<CatalogCategory, Dictionary<Guid, BsonDocument>> rows,
        MusicGridAvailability availability, CancellationToken token) =>
        OpenGrid(index, query, origin, attempt, SharedGridRevision(state), state.Offline,
            CatalogDocuments.FromSnapshot(rows, state.Local), availability, token);

    internal static MusicGridCatalogRevision SharedGridRevision(DirectCatalogBrowseState state) =>
        new(state.CatalogId, state.Revision, state.Local.Origin, state.Local.Revision, state.AgreementId, state.SnapshotId);

    private MusicGridCatalogRevision GridRevision(ILiteDatabase database, LocalMaintenanceCatalog local, NativeCatalogState? native) =>
        new(libraryId, CatalogRevision(database, native), local.Origin, local.Revision, native?.Agreement, native?.Snapshot ?? native?.Rows.Binding.LocalCatalogId);

    private MusicGridAvailability Availability(NativeCatalogState? native) =>
        (id, path) => ResolveNativeMedia(native, id, path).Availability;

    private static Outcome<MusicGridResult> OpenGrid(MusicGridCatalogIndex index, OpenMusicGrid request, Guid? origin, Guid attempt,
        MusicGridCatalogRevision revision, bool offline, CatalogDocuments documents, MusicGridAvailability availability, CancellationToken token)
    {
        var browse = new BrowseCatalog(request.Category, request.Filter,
            request.Filter.PlaylistId is not null && request.Category == CatalogCategory.Tracks
                ? request.Sort with { PreservePlaylistOccurrences = true }
                : request.Sort);
        var ordered = GroupRows(OrderRows(documents, browse, token), request.Sort.Grouping);
        var rows = ImmutableArray.CreateBuilder<IndexedMusicGridRow>();
        var groups = ImmutableArray.CreateBuilder<MusicGridGroup>();
        var isTrack = request.Category is not (CatalogCategory.Artists or CatalogCategory.Albums or CatalogCategory.Playlists);
        var grouped = request.Sort.Grouping != CatalogGrouping.None;
        IComparable? previous = null;
        var groupStart = 0;
        foreach (var row in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (grouped)
            {
                var key = GroupValue(row, request.Sort.Grouping);
                if (rows.Count > 0 && CatalogValueComparer.Instance.Compare(previous, key) != 0)
                {
                    AddGroup();
                    groupStart = rows.Count;
                }
                previous = key;
            }
            var value = Materialize(documents, request.Category, row, static (_, _) => TrackAvailability.Unknown);
            rows.Add(new(new(new(row.Id, row.PlaylistEntryId), value), isTrack, isTrack ? ReadText(row.Document, "RelativePath") : null));
        }
        if (grouped && rows.Count > 0)
            AddGroup();
        return index.Open(request, origin, attempt, revision, offline, rows.ToImmutable(), groups.ToImmutable(), availability, token);

        void AddGroup()
        {
            var title = Convert.ToString(previous, CultureInfo.InvariantCulture);
            groups.Add(new(groups.Count, string.IsNullOrEmpty(title) ? "Unknown" : title, groupStart, rows.Count - groupStart));
        }
    }

}
