using System.Collections.Immutable;
using Avalonia.Headless;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Checks that genre EQ uses one persisted priority and leaves both source tag owners untouched.</summary>
    /// <remarks>2026-12-28: Bind the approved normalized reorder, clear and disable journey to FR-PLAYBACKPROFILE-001#ac-genre-eq and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task ReorderedAndClearedGenrePrioritiesPreserveTagsAndExplicitAssignments()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-genre-priority-binding-");
            try
            {
                var context = new RequestContext(Guid.NewGuid(), null);
                var fixture = await OpenAsync(folder, token, genreTags: new(" Rock;TeChNo ", ["TECHNO ; Rock", "Unchanged embedded"]));
                var path = Path.Combine(folder.FullName, "desktop.db");
                NativeTrackDetailsSnapshot opened;
                using (fixture.Database)
                using (var model = fixture.Model)
                {
                    await model.OpenCommand.ExecuteAsync(fixture.Track);
                    opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                }
                var nativeBefore = opened.CatalogTags;
                var sourceGenres = nativeBefore.Tags["genre"].Split(';').ToImmutableArray();
                Assert.Equal([" Rock", "TeChNo "], sourceGenres.ToArray());
                var media = Assert.IsType<string>(opened.File.LocalPath);
                var originalEmbedded = ReadEmbedded();
                Assert.Equal(["TECHNO ; Rock", "Unchanged embedded"], originalEmbedded);
                var id = opened.File.Identity;
                var album = Assert.IsType<NativeTrackDetailsAlbum>(opened.File.Album);
                var input = new NativePlaybackPolicyInput(id.LibraryId, fixture.Track, album.Identity.StableEntityId, sourceGenres);
                var sibling = input with { StableTrackId = NativeAudioPolicyScenario.Loud.TrackId };
                var otherLibrary = input with { LibraryId = NativeAudioPolicyScenario.OtherLibrary.LibraryId };
                var rock = Preset("Rock");
                var techno = Preset("Techno");
                NativePlaybackPolicy ordered;
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
                {
                    _ = await SaveAsync(database, true, [new(" ROCK ", rock.ProfileId), new("techno", techno.ProfileId)]);
                    await AssertProfileAsync(database, input, PlaybackProfileSource.Genre, rock.ProfileId);
                    ordered = await SaveAsync(database, true, [new("  techno", techno.ProfileId), new("ROCK", rock.ProfileId),
                        new(" TECHNO ", techno.ProfileId), new(" Rock ", rock.ProfileId)]);
                }
                NativePlaybackPolicy cleared;
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
                {
                    var reread = Get(await ((INativePlaybackPolicyStore)database).ReadPolicyAsync(token));
                    Assert.Equal(ordered.GenreRevision, reread.GenreRevision);
                    Assert.Equal(["TECHNO", "ROCK"], reread.OrderedGenreMappings.Select(mapping => mapping.Genre).ToArray());
                    await AssertProfileAsync(database, input, PlaybackProfileSource.Genre, techno.ProfileId);
                    await VerifyTagsAsync();
                    cleared = await SaveAsync(database, true, [new("rock", rock.ProfileId)]);
                }
                NativeTrackPlaybackOptions trackAssignment;
                NativeAlbumPlaybackOptions albumAssignment;
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
                {
                    INativePlaybackPolicyStore store = database;
                    var reread = Get(await store.ReadPolicyAsync(token));
                    Assert.Equal(cleared.GenreRevision, reread.GenreRevision);
                    Assert.Equal([new PlaybackGenreMapping("ROCK", rock.ProfileId)], reread.OrderedGenreMappings.ToArray());
                    await AssertProfileAsync(database, input, PlaybackProfileSource.Genre, rock.ProfileId);
                    var flat = Preset("Flat");
                    var trackProfile = Get(await store.SaveProfileAsync(Custom(flat, NativeAudioPolicyScenario.TrackProfile), token));
                    var albumProfile = Get(await store.SaveProfileAsync(Custom(flat, NativeAudioPolicyScenario.AlbumProfile), token));
                    trackAssignment = Get(await store.SaveTrackAsync(new(id.LibraryId, fixture.Track, 0, EqProfileId: trackProfile.ProfileId), token));
                    albumAssignment = Get(await store.SaveAlbumAsync(new(id.LibraryId, album.Identity.StableEntityId, 0, albumProfile.ProfileId), token));
                    await AssertProfileAsync(database, otherLibrary, PlaybackProfileSource.Genre, rock.ProfileId);
                    await AssertProfileAsync(database, input, PlaybackProfileSource.Track, trackProfile.ProfileId);
                    await AssertProfileAsync(database, sibling, PlaybackProfileSource.Album, albumProfile.ProfileId);
                    _ = await SaveAsync(database, false, [new("rock", rock.ProfileId)]);
                }
                using (var database = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
                {
                    INativePlaybackPolicyStore store = database;
                    Assert.False(Get(await store.ReadPolicyAsync(token)).GenreEqEnabled);
                    Assert.Equal(trackAssignment, Get(await store.ReadTrackAsync(id.LibraryId, fixture.Track, token)));
                    Assert.Equal(albumAssignment, Get(await store.ReadAlbumAsync(id.LibraryId, album.Identity.StableEntityId, token)));
                    await AssertProfileAsync(database, input, PlaybackProfileSource.Track, trackAssignment.EqProfileId);
                    await AssertProfileAsync(database, sibling, PlaybackProfileSource.Album, albumAssignment.EqProfileId);
                    await AssertProfileAsync(database, otherLibrary, PlaybackProfileSource.PlayerDefault, null);
                    _ = Get(await store.SaveTrackAsync(trackAssignment with { EqProfileId = null }, token));
                    _ = Get(await store.SaveAlbumAsync(albumAssignment with { EqProfileId = null }, token));
                    await AssertProfileAsync(database, input, PlaybackProfileSource.PlayerDefault, null);
                    await VerifyTagsAsync();
                }

                async Task<NativePlaybackPolicy> SaveAsync(INativePlaybackPolicyStore store, bool enabled, ImmutableArray<PlaybackGenreMapping> mappings)
                {
                    var handler = new NativePlaybackSettingsHandlers(store);
                    var original = Get(await handler.HandleAsync(new GetNativePlaybackSettings(), context, token)).Policy;
                    return Get(await handler.HandleAsync(new SaveNativePlaybackSettings(original,
                        original with { GenreEqEnabled = enabled, OrderedGenreMappings = mappings }),
                        new(context, Guid.NewGuid()), token)).Policy;
                }

                async Task VerifyTagsAsync()
                {
                    var actual = Get(await fixture.Native.HandleAsync(new GetTrackTags(fixture.Track), context, token));
                    Assert.Equal(nativeBefore.CatalogRevision, actual.CatalogRevision);
                    Assert.Equal(nativeBefore.Tags["genre"], actual.Tags["genre"]);
                    Assert.Equal(originalEmbedded, ReadEmbedded());
                    Assert.Empty(fixture.Native.Requests);
                }

                string[] ReadEmbedded()
                {
                    using var file = TagLib.File.Create(media);
                    return [.. file.Tag.Genres];
                }
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);

        static T Get<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
        static NativePlaybackProfile Preset(string name) =>
            Assert.Single(BuiltInPlaybackProfiles.All, item => string.Equals(item.Name, name, StringComparison.Ordinal));
        static NativePlaybackProfile Custom(NativePlaybackProfile basis, AudioProfile fixture) =>
            basis with
            {
                ProfileId = Guid.NewGuid(), Name = fixture.Key, Revision = 0, Kind = PlaybackProfileKind.Custom, PreampDb = fixture.Preamp,
                Gains = basis.Gains.Select((band, index) => band with { GainDb = fixture.Bands[index] }).ToImmutableArray()
            };
        async Task AssertProfileAsync(INativePlaybackPolicyStore store, NativePlaybackPolicyInput input, PlaybackProfileSource source, Guid? profile)
        {
            var result = Get(await new NativePlaybackPolicyResolver(store).ResolveAsync(input, token));
            Assert.Equal(source, result.EqualizerSource);
            Assert.Equal(profile, result.Equalizer?.ProfileId);
            if (profile is { } key)
                Assert.Equal(Get(await store.ReadProfileAsync(key, token))?.Gains.ToArray(), result.Equalizer?.Gains.ToArray());
        }
    }

    /// <summary>Keeps the independent native and embedded tag inputs from the approved genre scenario.</summary>
    /// <remarks>2026-12-28: Bind exact genre strings under TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    private sealed record GenreTags(string Catalog, string[] Embedded);
}
