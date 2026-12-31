using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved named EQ fixture to the desktop's actual saved profiles and inheritance resolver.</summary>
public sealed class NativeNamedEqAssignmentBindingTests
{
    /// <summary>Preserves the sibling assignment, both curves, and both media files through two actual store reopens.</summary>
    /// <remarks>2026-12-30: Bind TEST-PLAYBACKPROFILE-001#ac-eq-shared-assignment-production-reopen to LiteDB and the actual resolver.</remarks>
    [Fact]
    public async Task SavedEqProfileSupportsIndependentTrackAssignments()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-native-named-eq-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "Original.flac"), "native source bytes"u8.ToArray(), token);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "Generated.flac"), "generated media bytes"u8.ToArray(), token);
            using var owner = new PersistedEqAssignments(folder, token);
            await NativeAudioPolicyScenario.SavedEqProfileSupportsIndependentTrackAssignments(owner);
            var foreign = NativeAudioPolicyScenario.Quiet with { LibraryId = NativeAudioPolicyScenario.OtherLibrary.LibraryId };
            Assert.Equal(new AudioProfileReadback("Flat", AudioProfileSource.PlayerDefault), await owner.ResolveProfileAsync(foreign, []));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Translates the shared fixture's names and observations to real desktop EQ commands and policy reads.</summary>
    /// <remarks>2026-12-30: Exercise persistent EQ scope and media bytes for FR-PLAYBACKPROFILE-001#ac-eq-profiles.</remarks>
    private sealed class PersistedEqAssignments(DirectoryInfo folder, CancellationToken token) : ISharedEqAssignmentScenario, IDisposable
    {
        private readonly string path = Path.Combine(folder.FullName, "desktop.db");
        private readonly Dictionary<string, Guid> profiles = new(StringComparer.Ordinal);
        private LiteDbDesktopPlaylistStore database = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), true);
        private INativePlaybackPolicyStore Store => database;

        /// <inheritdoc />
        public Task<ISharedEqAssignmentScenario> ReopenEqAsync()
        {
            database.Dispose();
            database = LiteDbDesktopPlaylistStore.Open(path, false);
            return Task.FromResult<ISharedEqAssignmentScenario>(this);
        }

        /// <inheritdoc />
        public async Task<ImmutableDictionary<string, string>> ReadMediaDigestsAsync()
        {
            var result = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var name in new[] { "Original.flac", "Generated.flac" })
            {
                await using var stream = File.OpenRead(Path.Combine(folder.FullName, name));
                result.Add(name, Convert.ToHexString(await SHA256.HashDataAsync(stream, token)));
            }
            return result.ToImmutable();
        }

        /// <inheritdoc />
        public async Task SaveProfileAsync(AudioProfile profile)
        {
            var flat = Assert.Single(BuiltInPlaybackProfiles.All, item => item.Name == "Flat");
            var gains = flat.Gains.Select((band, index) => band with { GainDb = profile.Bands[index] }).ToImmutableArray();
            var proposed = new NativePlaybackProfile(Guid.NewGuid(), 0, profile.Key, gains, profile.Preamp, PlaybackProfileKind.Custom);
            var stored = Accepted(await Store.SaveProfileAsync(proposed, token));
            profiles.Add(profile.Key, stored.ProfileId);
        }

        /// <inheritdoc />
        public async Task AssignTrackAsync(AudioTrack track, string? profile)
        {
            var current = Accepted(await Store.ReadTrackAsync(track.LibraryId, track.TrackId, token));
            _ = Accepted(await Store.SaveTrackAsync(current with { EqProfileId = profile is null ? null : profiles[profile] }, token));
        }

        /// <inheritdoc />
        public async Task AssignAlbumAsync(AudioTrack track, string? profile)
        {
            var current = Accepted(await Store.ReadAlbumAsync(track.LibraryId, track.AlbumId, token));
            _ = Accepted(await Store.SaveAlbumAsync(current with { EqProfileId = profile is null ? null : profiles[profile] }, token));
        }

        /// <inheritdoc />
        public async Task<AudioProfile?> ReadProfileAsync(string profile)
        {
            var stored = Accepted(await Store.ReadProfileAsync(profiles[profile], token));
            return stored is null ? null : new(stored.Name, [.. stored.Gains.Select(band => band.GainDb)], stored.PreampDb);
        }

        /// <inheritdoc />
        public async Task<AudioProfileReadback> ResolveProfileAsync(AudioTrack track, ImmutableArray<string> genres)
        {
            var options = Accepted(await Store.ReadTrackAsync(track.LibraryId, track.TrackId, token));
            Assert.Equal((track.LibraryId, track.TrackId), (options.LibraryId, options.StableTrackId));
            var input = new NativePlaybackPolicyInput(track.LibraryId, track.TrackId, track.AlbumId, genres);
            var resolved = Accepted(await new NativePlaybackPolicyResolver(Store).ResolveAsync(input, token));
            var source = resolved.EqualizerSource switch
            {
                PlaybackProfileSource.Track => AudioProfileSource.Track,
                PlaybackProfileSource.Album => AudioProfileSource.Album,
                PlaybackProfileSource.Genre => AudioProfileSource.Genre,
                PlaybackProfileSource.PlayerDefault => AudioProfileSource.PlayerDefault,
                _ => throw new InvalidDataException($"Unexpected EQ source {resolved.EqualizerSource}.")
            };
            return new(resolved.Equalizer?.Name ?? "Flat", source);
        }

        /// <inheritdoc />
        public void Dispose() => database.Dispose();

        private static T Accepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
    }
}
