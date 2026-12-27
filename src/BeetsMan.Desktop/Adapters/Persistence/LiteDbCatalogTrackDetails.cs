using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbCatalogReader : INativeTrackDetailsSource
{
    /// <inheritdoc />
    /// <remarks>2026-12-27: Resolve the exact native Item and permitted media in the active owner view for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    public Task<Outcome<NativeTrackDetailsFile>> ReadDetailsFileAsync(Guid trackId, RequestContext context, CancellationToken token) =>
        store.ReadAsync<NativeTrackDetailsFile>(database =>
        {
            var native = Volatile.Read(ref nativeCatalog);
            // 2026-12-27: Reuse the exact admitted Direct view and local origin for FR-PLAYBACKPROFILE-001#ac-track-details.
            var direct = batchScope?.NativeDirectCatalog;
            if (native is null || context.DirectCatalog != direct ||
                (direct is { } target && (native.Agreement != target.AgreementId ||
                    native.Rows.Binding.LocalCatalogId != target.LocalCatalogId || context.OriginInstanceId != batchScope?.OriginInstanceId)))
                return new Outcome<NativeTrackDetailsFile>.Invalid([new("track-details-native-owner-unavailable")]);
            var binding = native.Rows.Binding;
            var identity = store.ReadRecordingItem(new(binding.LibraryId, binding.LocalCatalogId), trackId);
            var projection = ReadCatalogDocuments(database, ReadLocalMaintenance(context.OriginInstanceId), native);
            if (identity is null || !native.Rows.Tracks.ContainsKey(trackId) || !projection.IncludesTrack(trackId) ||
                projection.Lookup(CatalogCategory.Tracks, trackId) is not { } row)
                return new Outcome<NativeTrackDetailsFile>.Invalid([new("track-details-native-item-unavailable")]);

            var (availability, path) = ResolveMedia(projection, native, trackId, verifyContent: true);
            NativeTrackDetailsAlbum? album = null;
            if (row["AlbumId"].IsGuid && native.Rows.Albums.TryGetValue(row["AlbumId"].AsGuid, out var albumRow) &&
                store.ReadPlaybackNativeKey(new(binding.LibraryId, binding.LocalCatalogId), NativeEntityKind.Album, row["AlbumId"].AsGuid) is { } albumKey)
                album = new(albumKey, ReadText(albumRow, "Title") ?? "Album");
            var record = native.Rows.NativeRecords.FirstOrDefault(entry => entry.StableEntityId == trackId &&
                entry.Record.Kind == NativeEntityKind.Item && entry.Record.NativeKey == identity.NativeKey &&
                string.Equals(entry.Record.IdentityDigest, identity.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase))?.Record;
            return new Outcome<NativeTrackDetailsFile>.Success(new(identity, ReadText(row, "Title") ?? string.Empty,
                availability == TrackAvailability.Downloaded ? path : null, album, ReadExtendedCatalogTags(record)));
        }, token);

    /// <summary>Projects only supported extended values from the exact native Item.</summary>
    /// <remarks>2026-12-27: Keep catalog values independent of file tags under FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    private static ImmutableDictionary<string, string> ReadExtendedCatalogTags(NativeEntityRecord? record)
    {
        var tags = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var (key, _) in TrackDetailsExtendedTags.Fields)
        {
            var value = record?.Fields.FirstOrDefault(field => string.Equals(field.Name, key, StringComparison.Ordinal))?.Value;
            if (!string.IsNullOrEmpty(value))
                tags.Add(key, value);
        }
        return tags.ToImmutable();
    }
}
