using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class SoundFlowLevelingReadbackTests
{
    /// <summary>Uses saved policy, the actual mixer and the real Now Playing view to verify the limited gain.</summary>
    /// <remarks>2026-12-27: Bind the shared TEST-PLAYBACKPROFILE-001#ac-mock-then-bind assertions through the production audio and presentation owners.</remarks>
    [Fact]
    public async Task NowPlayingShowsTheGainAppliedDuringRealEqualizedOverlap()
    {
        var token = TestContext.Current.CancellationToken;
        var observed = new AudioCallbackObserver();
        var folder = Directory.CreateTempSubdirectory("beets-live-leveling-");
        try
        {
            const int amplitude = 24000;
            var path = Path.Combine(folder.FullName, "overlap.wav");
            SoundFlowSeekIntegrationTests.WriteWave(path, frequency: 1000, amplitude: amplitude);
            var original = await File.ReadAllBytesAsync(path, token);
            var library = Guid.NewGuid();
            var outgoing = Guid.NewGuid();
            var incoming = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            using var database = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "profile.db"), allowCreate: true);
            var options = new ObservedPolicyStore(database, observed);
            var baseline = Success(await options.ReadPolicyAsync(token));
            var policy = Success(await options.SavePolicyAsync(baseline, baseline with { LoudnessEnabled = true, TargetLufs = -18 }, token));
            var equalizer = new NativePlaybackProfile(Guid.NewGuid(), 0, "Tone",
                [.. BuiltInPlaybackProfiles.BandCenters.Select(frequency => new PlaybackProfileBand(frequency, frequency == 1000 ? 6 : 0))],
                0, PlaybackProfileKind.Custom);
            _ = Success(await options.SaveProfileAsync(equalizer, token));
            _ = Success(await options.SaveTrackAsync(new(library, outgoing, 0, EqProfileId: equalizer.ProfileId), token));
            _ = Success(await options.SaveTrackAsync(new(library, incoming, 0, EqProfileId: equalizer.ProfileId), token));
            var analysis = new FixtureLoudness(observed, 20 * Math.Log10(amplitude / 32768.0));
            var resolver = new NativePlaybackPolicyResolver(options, analysis);
            var first = Success(await resolver.ResolveAsync(new(library, outgoing, null, []), token, path));
            var second = Success(await resolver.ResolveAsync(new(library, incoming, null, []), token, path));
            Assert.Equal(policy.TargetRevision, Success(await options.ReadTrackAsync(library, incoming, token)).GainTargetRevision);

            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, static () => { },
                PlaybackMixSettings.Default with { CrossfaderPosition = 0.5 });
            var playingA = Success(await decks.PrepareAsync(DeckId.A, outgoing, path, TimeSpan.Zero, TransportStatus.Playing, first, token));
            var playingB = Success(await decks.PrepareAsync(DeckId.B, incoming, path, TimeSpan.Zero, TransportStatus.Playing, second, token));
            var appliedEq = Assert.IsType<AppliedPlaybackEqualizer>(decks.ReadAppliedEqualizer());
            Assert.Equal(equalizer.ProfileId, appliedEq.ProfileId);
            var samples = new float[format.SampleRate * format.Channels / 10];
            var peak = observed.InCallback(() =>
            {
                mixer.Process(samples, format.Channels);
                return samples.Skip(samples.Length / 2).Max(sample => Math.Abs(sample));
            });

            var handler = new PlaybackSessionHandlers(new(sessionId, 0, new(0, [], false), PlaybackCapabilities.Transport,
                TransportStatus.Playing, outgoing, Decks: [playingA, playingB]), DeckId.A, decks);
            var dispatcher = handler.Register(new()).Build();
            var state = Success(await dispatcher.QueryAsync(new GetPlaybackState(sessionId), new(Guid.NewGuid(), null), token));
            var applied = Assert.IsType<AppliedPlaybackLeveling>(state.AppliedLeveling);
            Assert.Equal(incoming, applied.TrackId);
            Assert.True(applied.HeadroomLimited);
            Verify(new(applied.Deck, applied.TargetLufs, applied.RequestedGainDb, applied.AppliedGainDb, peak), observed);
            Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
            await VerifyNowPlayingAsync(dispatcher, state, token);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Verifies that the listener sees the target, gain and explanation on the actual Now Playing view.</summary>
    /// <remarks>2026-12-27: Require visible headroom feedback for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    private static Task<bool> VerifyNowPlayingAsync(IRequestDispatcher dispatcher, PlaybackState state, CancellationToken token) =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly).Dispatch(async () =>
        {
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var window = Guid.NewGuid();
            using var model = new PlaybackViewModel(services, new PlaybackPresentation(state.SessionId));
            using var shell = new ShellViewModel(services, window, new(window, 0, new(Workspace.NowPlaying),
                PresentationMode.Normal, PresentationMode.Normal, state.SessionId, []));
            var view = new NowPlayingView(model, shell, _ => null);
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(new Window { Content = view, Width = 1060, Height = 670 },
                async (_, _, _) =>
                {
                    await model.ReceiveAsync(state);
                    var text = Assert.Single(view.GetLogicalDescendants().OfType<TextBlock>(),
                        block => AutomationProperties.GetAutomationId(block) == "Player.NowPlaying.Leveling");
                    Assert.True(text.IsVisible);
                    Assert.Contains("Deck B", text.Text, StringComparison.Ordinal);
                    Assert.Contains("LUFS", text.Text, StringComparison.Ordinal);
                    Assert.Contains("dB requested", text.Text, StringComparison.Ordinal);
                    Assert.Contains("dB applied (headroom limited)", text.Text, StringComparison.Ordinal);
                    await model.ReceiveAsync(state with { AppliedLeveling = null, Revision = state.Revision + 1 });
                    Assert.False(text.IsVisible);
                }, token);
            return true;
        }, token);

    /// <summary>Supplies an exact measurement based on the fixture waveform and records its control context.</summary>
    private sealed class FixtureLoudness(AudioCallbackObserver observed, double peakDb) : IPlaybackLoudnessAnalyzer
    {
        /// <inheritdoc />
        public Task<PlaybackLoudnessMeasurement?> MeasureAsync(string localPath, CancellationToken token)
        {
            observed.Record(AudioActivity.MediaFile);
            return Task.FromResult<PlaybackLoudnessMeasurement?>(new(-24, peakDb));
        }
    }

    /// <summary>Observes calls at the policy boundary while using the real repository.</summary>
    private sealed class ObservedPolicyStore(INativePlaybackPolicyStore store, AudioCallbackObserver observed) : INativePlaybackPolicyStore
    {
        /// <inheritdoc />
        public Task<Outcome<NativePlaybackPolicy>> ReadPolicyAsync(CancellationToken token) =>
            Observe(AudioActivity.Repository, () => store.ReadPolicyAsync(token));

        /// <inheritdoc />
        public Task<Outcome<NativePlaybackPolicy>> SavePolicyAsync(NativePlaybackPolicy original, NativePlaybackPolicy proposed,
            CancellationToken token) => Observe(AudioActivity.Repository, () => store.SavePolicyAsync(original, proposed, token));

        /// <inheritdoc />
        public Task<Outcome<ImmutableArray<NativePlaybackProfile>>> ListProfilesAsync(CancellationToken token) =>
            Observe(AudioActivity.Profile, () => store.ListProfilesAsync(token));

        /// <inheritdoc />
        public Task<Outcome<NativePlaybackProfile?>> ReadProfileAsync(Guid profileId, CancellationToken token) =>
            Observe(AudioActivity.Profile, () => store.ReadProfileAsync(profileId, token));

        /// <inheritdoc />
        public Task<Outcome<NativePlaybackProfile>> SaveProfileAsync(NativePlaybackProfile proposed, CancellationToken token) =>
            Observe(AudioActivity.Repository, () => store.SaveProfileAsync(proposed, token));

        /// <inheritdoc />
        public Task<Outcome<NativeTrackPlaybackOptions>> ReadTrackAsync(Guid libraryId, Guid stableTrackId, CancellationToken token) =>
            Observe(AudioActivity.Repository, () => store.ReadTrackAsync(libraryId, stableTrackId, token));

        /// <inheritdoc />
        public Task<Outcome<NativeTrackPlaybackOptions>> SaveTrackAsync(NativeTrackPlaybackOptions proposed, CancellationToken token) =>
            Observe(AudioActivity.Repository, () => store.SaveTrackAsync(proposed, token));

        /// <inheritdoc />
        public Task<Outcome<NativeAlbumPlaybackOptions>> ReadAlbumAsync(Guid libraryId, Guid stableAlbumId, CancellationToken token) =>
            Observe(AudioActivity.Repository, () => store.ReadAlbumAsync(libraryId, stableAlbumId, token));

        /// <inheritdoc />
        public Task<Outcome<NativeAlbumPlaybackOptions>> SaveAlbumAsync(NativeAlbumPlaybackOptions proposed, CancellationToken token,
            NativeEntityKey? expectedAlbum = null) => Observe(AudioActivity.Repository, () => store.SaveAlbumAsync(proposed, token, expectedAlbum));

        /// <summary>Records the call before forwarding it to its production owner.</summary>
        private Task<T> Observe<T>(AudioActivity activity, Func<Task<T>> operation)
        {
            observed.Record(activity);
            return operation();
        }
    }

    /// <summary>Returns the verified result from the real path.</summary>
    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
}
