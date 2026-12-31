using System.Collections.Immutable;
using System.Globalization;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Identifies a native library album or a library-independent audio disc layout.</summary>
/// <remarks>2026-12-29: Scope persisted choices to the album source for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public abstract record AlbumSourceCheckScope
{
    /// <summary>Identifies a stable album independently of any projection of its library.</summary>
    public sealed record NativeAlbum(Guid LibraryId, Guid StableAlbumId) : AlbumSourceCheckScope;

    /// <summary>Identifies a disc independently of its drive or the active library.</summary>
    public sealed record AudioDisc(string DiscLayoutDigest) : AlbumSourceCheckScope;
}

/// <summary>Describes one explicit selection change to save with its playback checkpoint.</summary>
/// <remarks>2026-12-29: Keep repeated native members distinct and use native disc track numbers for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public sealed record AlbumSourceCheckEdit(AlbumSourceCheckScope Source, string ChoiceKey, Guid EntryId, bool IsChecked)
{
    /// <summary>Combines the stable track and member identities without collapsing repeated album occurrences.</summary>
    public static string NativeChoice(Guid trackId, Guid memberId) => $"{trackId:N}:{memberId:N}";

    /// <summary>Keys the choice by the track's native disc number.</summary>
    public static string DiscChoice(int number) => number.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Reads the local saved selections for one exact album source.</summary>
/// <remarks>2026-12-29: Load without requiring a prior playback session for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public interface IAlbumSourceCheckStore
{
    /// <summary>Returns explicitly saved choices, or an empty map for an unconfigured source.</summary>
    Task<Outcome<ImmutableDictionary<string, bool>>> ReadAlbumSourceChecksAsync(AlbumSourceCheckScope source, CancellationToken token);
}

public sealed partial class PlaybackSessionHandlers
{
    /// <summary>Reads source choices when the playback store supports durable album sources.</summary>
    /// <remarks>2026-12-29: Preserve checkpoint-only stores for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    private Task<Outcome<ImmutableDictionary<string, bool>>> ReadAlbumSourceChecksAsync(AlbumSourceCheckScope source, CancellationToken token) =>
        checkpointStore is IAlbumSourceCheckStore store ? store.ReadAlbumSourceChecksAsync(source, token) :
            Task.FromResult<Outcome<ImmutableDictionary<string, bool>>>(new Outcome<ImmutableDictionary<string, bool>>.Success(
                ImmutableDictionary<string, bool>.Empty));
}
