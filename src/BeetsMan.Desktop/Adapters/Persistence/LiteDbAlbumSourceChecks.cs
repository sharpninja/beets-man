using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Persists local selection choices by source in the desktop catalog database.</summary>
/// <remarks>2026-12-29: Separate source choices from session ownership for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public sealed partial class LiteDbDesktopPlaylistStore : IAlbumSourceCheckStore
{
    private const string AlbumSourceChecksCollection = "album_source_checks";

    /// <inheritdoc />
    public Task<Outcome<ImmutableDictionary<string, bool>>> ReadAlbumSourceChecksAsync(AlbumSourceCheckScope source,
        CancellationToken token) => OnLaneAsync<ImmutableDictionary<string, bool>>(() =>
        new Outcome<ImmutableDictionary<string, bool>>.Success(ReadAlbumSourceChoices(FindAlbumSourceChecks(source))), token);

    /// <summary>Finds the row for the exact library and album or exact disc layout.</summary>
    private BsonDocument? FindAlbumSourceChecks(AlbumSourceCheckScope source) =>
        database.GetCollection<BsonDocument>(AlbumSourceChecksCollection).FindById(AlbumSourceKey(source));

    /// <summary>Encodes the discriminated source without including the projection, drive, or playback session.</summary>
    private static string AlbumSourceKey(AlbumSourceCheckScope source) => source switch
    {
        AlbumSourceCheckScope.NativeAlbum native => $"native:{native.LibraryId:N}:{native.StableAlbumId:N}",
        AlbumSourceCheckScope.AudioDisc disc => $"disc:{disc.DiscLayoutDigest}",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    /// <summary>Reads explicit choices as a map, retaining enabled choices that supersede legacy unchecked entries.</summary>
    private static ImmutableDictionary<string, bool> ReadAlbumSourceChoices(BsonDocument? row) => row is null
        ? ImmutableDictionary<string, bool>.Empty
        : row["Choices"].AsArray.Select(choice => choice.AsDocument)
            .ToImmutableDictionary(choice => choice["Key"].AsString, choice => choice["IsChecked"].AsBoolean, StringComparer.Ordinal);

    /// <summary>Validates that the write intent belongs to a selection in the proposed checkpoint.</summary>
    private static bool ValidAlbumSourceCheck(PlaybackCheckpoint proposed)
    {
        if (proposed.AlbumSourceCheckEdit is not { } edit)
            return true;
        if (proposed.Queue.FirstOrDefault(entry => entry.EntryId == edit.EntryId) is not { } selected || selected.IsChecked != edit.IsChecked)
            return false;
        return edit.Source switch
        {
            AlbumSourceCheckScope.NativeAlbum native => proposed.NativeAlbum is { } album &&
                native.LibraryId == album.Catalog.LibraryId && native.StableAlbumId == album.AlbumId &&
                string.Equals(edit.ChoiceKey, AlbumSourceCheckEdit.NativeChoice(selected.TrackId, selected.EntryId), StringComparison.Ordinal),
            AlbumSourceCheckScope.AudioDisc disc => string.Equals(disc.DiscLayoutDigest, proposed.OpticalLayoutDigest, StringComparison.Ordinal) &&
                int.TryParse(edit.ChoiceKey, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 &&
                string.Equals(edit.ChoiceKey, AlbumSourceCheckEdit.DiscChoice(number), StringComparison.Ordinal),
            _ => false
        };
    }

    /// <summary>Upserts the changed choice within the same write transaction as the playback checkpoint.</summary>
    private void SaveAlbumSourceCheck(AlbumSourceCheckEdit edit)
    {
        var existing = FindAlbumSourceChecks(edit.Source);
        var choices = ReadAlbumSourceChoices(existing);
        if (choices.TryGetValue(edit.ChoiceKey, out var saved) && saved == edit.IsChecked)
            return;
        var next = choices.SetItem(edit.ChoiceKey, edit.IsChecked);
        database.GetCollection<BsonDocument>(AlbumSourceChecksCollection).Upsert(new BsonDocument
        {
            ["_id"] = AlbumSourceKey(edit.Source),
            ["Revision"] = checked((existing?["Revision"].AsInt64 ?? 0) + 1),
            ["Choices"] = new BsonArray(next.OrderBy(choice => choice.Key, StringComparer.Ordinal).Select(choice => new BsonDocument
            {
                ["Key"] = choice.Key,
                ["IsChecked"] = choice.Value
            }))
        });
    }
}
