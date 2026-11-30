using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Binds tag reads, writes and publication receipts to one selected catalog and desktop origin.</summary>
/// <remarks>2026-11-30: Keep shared catalog metadata local until an edit is committed for FR-PEERSYNC-001#ac-committed-records.</remarks>
internal sealed class DirectCatalogTags(LiteDbDesktopPlaylistStore store, DirectPeerCatalogTarget target, LibraryBatchScope scope) : IDirectPeerTrackTags
{
    /// <inheritdoc />
    public Task<Outcome<TrackTagSnapshot>> ReadAsync(Guid track, CancellationToken token) => store.ReadDirectTagsAsync(target, track, token);

    /// <inheritdoc />
    public Task<Outcome<LibraryJobReceipt>> WriteAsync(Guid track, long expectedRevision, ImmutableSortedDictionary<string, string?> patch,
        Guid operation, CancellationToken token) => store.WriteDirectTagsAsync(target, scope, track, expectedRevision, patch, operation, token);

    /// <inheritdoc />
    public Task<Outcome<LibraryJobStatus>> ReadJobAsync(Guid job, CancellationToken token) => store.ReadDirectCatalogJobAsync(target, scope, job, token);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    private const string DirectTagWrite = "EditDirectPeerTrackTags";

    /// <summary>Reads tags for the selected track's exact visible shared edition.</summary>
    /// <remarks>2026-11-30: Read library metadata from durable committed editions for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<TrackTagSnapshot>> ReadDirectTagsAsync(DirectPeerCatalogTarget target, Guid trackId, CancellationToken token) =>
        InDirectCatalogAsync<TrackTagSnapshot>(target, false, (repository, _, progress) =>
        {
            var manifest = progress.Manifest!;
            var selected = ReadDirectTrack(repository, manifest, trackId);
            return selected.Change?.Entity is ReplicaTrack track ? new Outcome<TrackTagSnapshot>.Success(
                new(trackId, selected.Revision, DirectTags(repository, manifest, track))) : MissingDirectTagTrack<TrackTagSnapshot>();
        }, token, CatalogEntityKind.Track);

    /// <summary>Publishes the reviewed catalog metadata and its job receipt in one transaction.</summary>
    /// <remarks>2026-11-30: Keep audio unchanged and replay the original edit for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task<Outcome<LibraryJobReceipt>> WriteDirectTagsAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid trackId,
        long expectedRevision, ImmutableSortedDictionary<string, string?> patch, Guid operation, CancellationToken token) =>
        InDirectCatalogAsync<LibraryJobReceipt>(target, true, (repository, local, progress) =>
        {
            var operations = PendingRecords();
            var intent = JsonSerializer.Serialize(new { target, trackId, expectedRevision, patch });
            if (operations.FindById(OperationId(new(scope.OriginInstanceId, operation))) is { } prior)
            {
                var replay = ReadRatingReceipt<LibraryJobStatus>(prior, scope, DirectTagWrite, intent);
                return replay is Outcome<LibraryJobStatus>.Success previous ? DirectJobReceipt(previous.Value) :
                    DirectCatalogFailure<LibraryJobStatus, LibraryJobReceipt>(replay);
            }

            var manifest = progress.Manifest!;
            var selected = ReadDirectTrack(repository, manifest, trackId);
            if (selected.Change is not { Entity: ReplicaTrack })
                return MissingDirectTagTrack<LibraryJobReceipt>();
            if (selected.Revision != expectedRevision)
                return new Outcome<LibraryJobReceipt>.Conflict("stale-track-tags", selected.Revision);
            if (selected.HasConflict)
                return new Outcome<LibraryJobReceipt>.Conflict("direct-peer-record-review-required", selected.Revision);

            var artists = new Dictionary<Guid, CatalogFeedChange>();
            var planned = PlanDirectTags(repository, manifest, selected.Change, patch, artists);
            if (planned is not Outcome<CatalogFeedChange>.Success change)
                return DirectCatalogFailure<CatalogFeedChange, LibraryJobReceipt>(planned);
            var trackRevision = selected.Revision;
            if (change.Value != selected.Change)
            {
                foreach (var value in artists.Values.Append(change.Value))
                {
                    var appended = DirectPeerRecordJournal.AppendInTransaction(repository, target.AgreementId, local, operation, value);
                    if (appended is not Outcome<DirectPeerRecordOperation>.Success)
                        return DirectCatalogFailure<DirectPeerRecordOperation, LibraryJobReceipt>(appended);
                }
                trackRevision = checked(trackRevision + 1);
            }
            var result = new LibraryJobStatus(operation, target.LocalCatalogId, 1, LibraryJobPhase.Published, CatalogRevision: trackRevision);
            SaveRatingReceipt(operations, scope, operation, DirectTagWrite, intent, result);
            return DirectJobReceipt(result);
        }, token, CatalogEntityKind.Track);

    /// <summary>Reads a locally published shared catalog job without contacting a host or peer.</summary>
    /// <remarks>2026-11-30: Maintain stable tag and removal job retrieval across restarts for FR-BEETS-001#ac-recover.</remarks>
    internal Task<Outcome<LibraryJobStatus>> ReadDirectCatalogJobAsync(DirectPeerCatalogTarget target, LibraryBatchScope scope, Guid job,
        CancellationToken token) => InDirectCatalogAsync<LibraryJobStatus>(target, false, (_, _, _) =>
    {
        var row = PendingRecords().FindById(OperationId(new(scope.OriginInstanceId, job)));
        if (row is null || row["LibraryId"].AsGuid != scope.LibraryId || row["CommandType"].AsString is not (DirectTagWrite or DirectRemovalWrite) ||
            !row["RatingReceipt"].IsString || JsonSerializer.Deserialize<LibraryJobStatus>(row["RatingReceipt"].AsString) is not { } status ||
            status.JobId != job || status.LibraryId != target.LocalCatalogId || status.Phase != LibraryJobPhase.Published)
            return new Outcome<LibraryJobStatus>.Invalid([new("library-job-unavailable")]);
        return new Outcome<LibraryJobStatus>.Success(status);
    }, token, CatalogEntityKind.Track);

    private static Outcome<CatalogFeedChange> PlanDirectTagStage(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        LibraryBatchChange.TrackTags edit, long revision, CatalogFeedChange? current, Dictionary<Guid, CatalogFeedChange> artists)
    {
        if (current?.Entity is not ReplicaTrack track)
            return MissingDirectTagTrack<CatalogFeedChange>();
        if (edit.ExpectedRevision != revision || !edit.Before.SequenceEqual(DirectTags(repository, manifest, track, artists)
                .ToImmutableSortedDictionary(StringComparer.Ordinal)))
            return new Outcome<CatalogFeedChange>.Conflict("stale-track-tags", revision);
        return PlanDirectTags(repository, manifest, current, edit.Changes, artists);
    }

    private static Outcome<CatalogFeedChange> PlanDirectTags(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        CatalogFeedChange current, ImmutableSortedDictionary<string, string?> patch, Dictionary<Guid, CatalogFeedChange> draftArtists)
    {
        var track = (ReplicaTrack)current.Entity!;
        var artistId = track.ArtistId;
        if (patch.TryGetValue("artist", out var artist) && !string.Equals(NonEmpty(artist), ArtistName(repository, manifest, artistId, draftArtists), StringComparison.Ordinal))
        {
            artistId = null;
            if (NonEmpty(artist) is { } name)
            {
                var match = FindDirectArtist(repository, manifest, name, draftArtists);
                if (match is not Outcome<Guid>.Success named)
                    return DirectCatalogFailure<Guid, CatalogFeedChange>(match);
                artistId = named.Value;
            }
        }

        var title = Text("title", track.Title) ?? string.Empty;
        return new Outcome<CatalogFeedChange>.Success(current with
        {
            Entity = track with
            {
                Title = title,
                SortTitle = string.Equals(title, track.Title, StringComparison.Ordinal) ? track.SortTitle : title,
                ArtistId = artistId,
                Genre = Text("genre", track.Genre),
                HasAlbumTag = track.HasAlbumTag || patch.ContainsKey("album"),
                AlbumTag = Text("album", track.AlbumTag),
                HasAlbumArtistTag = track.HasAlbumArtistTag || patch.ContainsKey("albumartist"),
                AlbumArtistTag = Text("albumartist", track.AlbumArtistTag),
                Year = Number("year", track.Year),
                TrackNumber = Number("track", track.TrackNumber),
                DiscNumber = Number("disc", track.DiscNumber)
            }
        });

        string? Text(string field, string? previous) => patch.TryGetValue(field, out var value) ? NonEmpty(value) : previous;
        int? Number(string field, int? previous) => patch.TryGetValue(field, out var value) ? value is null ? null :
            int.Parse(value, CultureInfo.InvariantCulture) : previous;
    }

    private static ImmutableDictionary<string, string> DirectTags(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest,
        ReplicaTrack track, IReadOnlyDictionary<Guid, CatalogFeedChange>? draftArtists = null)
    {
        var album = track.AlbumId is { } id ? DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, new(CatalogEntityKind.Album, id)).Change?.Entity
            as ReplicaAlbum : null;
        var tags = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        Add("title", track.Title);
        Add("artist", ArtistName(repository, manifest, track.ArtistId, draftArtists));
        Add("album", track.HasAlbumTag ? track.AlbumTag : album?.Title);
        Add("albumartist", track.HasAlbumArtistTag ? track.AlbumArtistTag : ArtistName(repository, manifest, album?.AlbumArtistId, draftArtists));
        Add("genre", track.Genre);
        Add("year", PositiveNumber(track.Year));
        Add("track", PositiveNumber(track.TrackNumber));
        Add("disc", PositiveNumber(track.DiscNumber));
        return tags.ToImmutable();

        void Add(string key, string? value)
        {
            if (NonEmpty(value) is { } text)
                tags.Add(key, text);
        }
    }

    private static Outcome<Guid> FindDirectArtist(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest, string name,
        Dictionary<Guid, CatalogFeedChange> draftArtists)
    {
        var matching = repository.ListBaselineOffsets(manifest).Keys.Union(repository.ListModifiedRecords(manifest))
            .Where(key => key.Kind == CatalogEntityKind.Artist).Select(key => key.RecordId).Union(draftArtists.Keys)
            .Where(id => string.Equals(ArtistName(repository, manifest, id, draftArtists), name, StringComparison.Ordinal)).Take(2).ToArray();
        if (matching.Length > 1)
            return new Outcome<Guid>.Conflict("tag-catalog-artist-ambiguous", null);
        if (matching.Length == 1)
            return new Outcome<Guid>.Success(matching[0]);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"BeetsMan.DirectPeer.Artist.v1/{manifest.LibraryId:N}/{name}"));
        var id = new Guid(hash.AsSpan(0, 16), bigEndian: true);
        var current = DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, new(CatalogEntityKind.Artist, id));
        if (id == Guid.Empty || draftArtists.ContainsKey(id) || current.HasConflict || current.Change?.Entity is not null)
            return new Outcome<Guid>.Conflict("tag-catalog-artist-ambiguous", null);
        draftArtists.Add(id, new(CatalogEntityKind.Artist, CatalogEntityOperation.Upsert, id, new ReplicaArtist(name, name)));
        return new Outcome<Guid>.Success(id);
    }

    private static string? ArtistName(IDirectPeerRecordRepository repository, DirectPeerBaselineManifest manifest, Guid? id,
        IReadOnlyDictionary<Guid, CatalogFeedChange>? draftArtists) => id is not { } artist ? null :
        (draftArtists?.GetValueOrDefault(artist)?.Entity as ReplicaArtist)?.Name ??
        (DirectPeerRecordJournal.ReadSelectedRecordInTransaction(repository, manifest, new(CatalogEntityKind.Artist, artist)).Change?.Entity as ReplicaArtist)?.Name;

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    private static string? PositiveNumber(int? value) => value > 0 ? value.Value.ToString(CultureInfo.InvariantCulture) : null;
    private static Outcome<LibraryJobReceipt> DirectJobReceipt(LibraryJobStatus status) => new Outcome<LibraryJobReceipt>.Success(
        new(status.JobId, status.LibraryId, status.Revision));
    private static Outcome<T>.Invalid MissingDirectTagTrack<T>() => new([new("library-track-unavailable")]);
}
