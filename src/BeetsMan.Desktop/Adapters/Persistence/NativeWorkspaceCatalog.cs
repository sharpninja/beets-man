using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Projects a scoped native snapshot for the existing Library browsing and playback readers.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open and FR-LIBRARY-001#ac-browse and ac-offline keep native metadata in beets and preserve unavailable audio rows.</remarks>
internal sealed class NativeWorkspaceCatalog(INativeLibraryBindingStore store, INativeLibraryWorker worker)
{
    /// <summary>Loads one consistent native inspection and resolves stable item and album identities.</summary>
    /// <param name="binding">The exact owning profile and native locations.</param>
    /// <param name="token">Cancels before the key transaction commits.</param>
    /// <returns>Transient catalog rows, or the reason the owner could not be verified.</returns>
    internal async Task<Outcome<NativeWorkspaceRows>> ReadAsync(NativeLibraryBinding binding, CancellationToken token,
        bool allowNewMappings = true, string? expectedConfigurationFingerprint = null)
    {
        var locations = new NativeLibraryLocations(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
        var reply = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations,
            VerifyConfigurationRepair: expectedConfigurationFingerprint is not null), token).ConfigureAwait(false);
        if (reply is not { Status: NativeWorkerStatus.Success, Inspection: { } inspection })
            return new Outcome<NativeWorkspaceRows>.DependencyFailure(reply.Code ?? "native-catalog-unavailable",
                reply.Status is not (NativeWorkerStatus.Invalid or NativeWorkerStatus.Unsupported));
        if (expectedConfigurationFingerprint is not null &&
            !string.Equals(expectedConfigurationFingerprint, inspection.ConfigurationFingerprint, StringComparison.Ordinal))
            return new Outcome<NativeWorkspaceRows>.Conflict("native-configuration-repair-stale", binding.Revision);
        if (!inspection.Capabilities.ReadCatalog ||
            !string.Equals(inspection.Capabilities.CapabilityDigest, binding.CapabilityDigest, StringComparison.Ordinal))
            return new Outcome<NativeWorkspaceRows>.Conflict("native-adapter-capability-changed", binding.Revision);

        var observed = await store.ReadNativeEntityKeysAsync(binding.LibraryId, binding.LocalCatalogId, token).ConfigureAwait(false);
        if (observed is not Outcome<ImmutableArray<NativeEntityKey>>.Success { Value: var keys })
            return KeyFailure(observed);
        var reserved = keys.ToDictionary(key => (key.EntityKind, key.NativeKey));
        var current = new Dictionary<(NativeEntityKind, long), NativeEntityKey>();
        var additions = ImmutableArray.CreateBuilder<NativeEntityKeyUpdate>();
        foreach (var record in inspection.Albums.Concat(inspection.Items))
        {
            token.ThrowIfCancellationRequested();
            var nativeIdentity = (record.Kind, record.NativeKey);
            if (record.NativeKey <= 0 || current.ContainsKey(nativeIdentity))
                return new Outcome<NativeWorkspaceRows>.Conflict("native-catalog-key-invalid", binding.Revision);
            if (reserved.TryGetValue(nativeIdentity, out var key))
            {
                if (!string.Equals(key.NativeIdentityDigest, record.IdentityDigest, StringComparison.Ordinal))
                    return new Outcome<NativeWorkspaceRows>.Conflict("native-catalog-key-replaced", key.LastObservedRevision);
            }
            else
            {
                if (!allowNewMappings)
                    return new Outcome<NativeWorkspaceRows>.Conflict("native-catalog-key-unverified", binding.Revision);
                key = new(binding.LibraryId, record.Kind, StableKey(binding.LocalCatalogId,
                    FormattableString.Invariant($"{(int)record.Kind}:{record.NativeKey}:{record.IdentityDigest}")), binding.LocalCatalogId,
                    record.NativeKey, 1, record.IdentityDigest);
                additions.Add(new(key, null));
            }
            current.Add(nativeIdentity, key);
        }
        if (additions.Count != 0)
        {
            var saved = await store.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision, additions.ToImmutable(), token).ConfigureAwait(false);
            if (saved is not Outcome<ImmutableArray<NativeEntityKey>>.Success)
                return KeyFailure(saved);
        }

        var artists = new Dictionary<Guid, BsonDocument>();
        var albums = new Dictionary<Guid, BsonDocument>();
        var tracks = new Dictionary<Guid, BsonDocument>();
        var ratingTargets = new Dictionary<Guid, NativeTrackRatingTarget>();
        var nativeRecords = new List<NativeReplicaBaselineEntry>(current.Count);
        foreach (var native in inspection.Albums)
        {
            token.ThrowIfCancellationRequested();
            var key = current[(NativeEntityKind.Album, native.NativeKey)];
            nativeRecords.Add(new(key.StableEntityId, null, native));
            var artist = string.IsNullOrEmpty(native.AlbumArtist) ? native.Artist : native.AlbumArtist;
            albums.Add(key.StableEntityId, new BsonDocument
            {
                ["_id"] = key.StableEntityId,
                ["Title"] = native.Title,
                ["AlbumArtistId"] = Artist(artist),
                ["Genre"] = native.Genre,
                ["Year"] = native.Year,
                ["SourceRevision"] = key.LastObservedRevision
            });
        }
        foreach (var native in inspection.Items)
        {
            token.ThrowIfCancellationRequested();
            var key = current[(NativeEntityKind.Item, native.NativeKey)];
            ratingTargets.Add(key.StableEntityId, new(binding.LibraryId, binding.LocalCatalogId, key.StableEntityId,
                key.NativeKey, key.NativeIdentityDigest));
            var stableAlbum = native.AlbumNativeKey is { } albumKey && current.TryGetValue((NativeEntityKind.Album, albumKey), out var parent)
                ? parent.StableEntityId : (Guid?)null;
            nativeRecords.Add(new(key.StableEntityId, stableAlbum, native));
            var album = stableAlbum is { } stable ? new BsonValue(stable) : BsonValue.Null;
            tracks.Add(key.StableEntityId, new BsonDocument
            {
                ["_id"] = key.StableEntityId,
                ["Title"] = native.Title,
                ["ArtistId"] = Artist(native.Artist),
                ["AlbumId"] = album,
                ["TagAlbum"] = native.Album,
                ["TagAlbumArtist"] = native.AlbumArtist,
                ["Genre"] = native.Genre,
                ["Year"] = native.Year,
                ["TrackNumber"] = native.TrackNumber,
                ["DiscNumber"] = native.DiscNumber,
                ["DurationTicks"] = Duration(native.DurationSeconds),
                ["RelativePath"] = native.RelativeAudioPath is { } path ? new BsonValue(path) : BsonValue.Null,
                ["SourceRevision"] = key.LastObservedRevision
            });
        }
        return new Outcome<NativeWorkspaceRows>.Success(new(binding, new LocalCatalogMedia(binding.MusicRoot), artists, albums, tracks, ratingTargets,
            [.. nativeRecords]));

        BsonValue Artist(string name)
        {
            if (string.IsNullOrEmpty(name))
                return BsonValue.Null;
            var id = ArtistId(binding.LibraryId, name);
            artists.TryAdd(id, new BsonDocument { ["_id"] = id, ["Name"] = name });
            return new BsonValue(id);
        }
    }

    internal static Guid ArtistId(Guid library, string name) => StableKey(library, "artist:" + name.ToUpperInvariant());

    private static Guid StableKey(Guid scope, string identity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(scope.ToString("N", CultureInfo.InvariantCulture) + ":" + identity));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static BsonValue Duration(double seconds) => double.IsFinite(seconds) && seconds is >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
        ? new BsonValue(TimeSpan.FromSeconds(seconds).Ticks) : BsonValue.Null;

    private static Outcome<NativeWorkspaceRows> KeyFailure(Outcome<ImmutableArray<NativeEntityKey>> failure) => failure switch
    {
        Outcome<ImmutableArray<NativeEntityKey>>.Invalid invalid => new Outcome<NativeWorkspaceRows>.Invalid(invalid.Issues),
        Outcome<ImmutableArray<NativeEntityKey>>.Conflict conflict => new Outcome<NativeWorkspaceRows>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<ImmutableArray<NativeEntityKey>>.Cancelled => new Outcome<NativeWorkspaceRows>.Cancelled(),
        Outcome<ImmutableArray<NativeEntityKey>>.DependencyFailure dependency => new Outcome<NativeWorkspaceRows>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("The native mapping operation did not report a failure.")
    };
}

/// <summary>Holds transient browse records and the file resolver for one verified native catalog.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-entities keeps catalog records outside the owning LiteDB repositories.</remarks>
internal sealed record NativeWorkspaceRows(NativeLibraryBinding Binding, LocalCatalogMedia Media,
    Dictionary<Guid, BsonDocument> Artists, Dictionary<Guid, BsonDocument> Albums, Dictionary<Guid, BsonDocument> Tracks,
    IReadOnlyDictionary<Guid, NativeTrackRatingTarget> RatingTargets, ImmutableArray<NativeReplicaBaselineEntry> NativeRecords);
