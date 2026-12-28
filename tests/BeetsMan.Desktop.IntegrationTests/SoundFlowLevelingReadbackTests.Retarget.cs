using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.MediaSetup;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class SoundFlowLevelingReadbackTests
{
    /// <summary>Applies and disables leveling on the same prepared player without replacing or resuming it.</summary>
    /// <remarks>2026-12-28: Bind the accepted live Settings behavior for FR-PLAYBACKPROFILE-001#ac-loudness and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LevelingApplyAndDisableUpdateThePreparedPausedPlayer(bool hasCachedLoudness)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-live-leveling-");
        try
        {
            var source = Path.Combine(folder.FullName, "quiet.wav");
            SoundFlowSeekIntegrationTests.WriteWave(source, frequency: 1000, amplitude: 3000);
            var sourceDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source, token)));
            var discovery = new FfmpegRuntimeDiscovery(new FfmpegProcessProbe());
            var analyzer = new FfmpegPlaybackLoudnessAnalyzer(discovery, DesktopStartup.EnumerateFfmpegCandidates().ToArray(),
                NullLogger.Instance);
            var measurement = Assert.IsType<PlaybackLoudnessMeasurement>(await analyzer.MeasureAsync(source, token));
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "app.db"), allowCreate: true);
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            var liveAnalysis = new ObservedLoudness(analyzer);
            using var decks = new SoundFlowDecks(engine, mixer, format, static () => { }, loudnessAnalysis: liveAnalysis);
            var handler = new NativePlaybackSettingsHandlers(store, decks);
            var request = new RequestContext(Guid.NewGuid(), null);
            var track = NativeAudioPolicyScenario.Quiet;
            var resolver = new NativePlaybackPolicyResolver(store, analyzer);
            var before = Success(await handler.HandleAsync(new GetNativePlaybackSettings(), request, token)).Policy;
            if (hasCachedLoudness)
                _ = Success(await ((INativePlaybackPolicyStore)store).SaveTrackAsync(new(track.LibraryId, track.TrackId, 0,
                    IntegratedLufs: measurement.IntegratedLufs), token));
            var initial = Success(await resolver.ResolveAsync(new(track.LibraryId, track.TrackId, track.AlbumId, []), token, source));
            Assert.Equal(hasCachedLoudness ? measurement.IntegratedLufs : (double?)null, initial.LevelingSource?.IntegratedLufs);
            Assert.Null(initial.SourceTruePeakDb);
            var prepared = Success(await decks.PrepareAsync(DeckId.A, track.TrackId, source, TimeSpan.FromMilliseconds(80),
                TransportStatus.Paused, initial, token));
            var player = Assert.Single(mixer.Components.OfType<SoundPlayer>());
            var draft = before with { LoudnessEnabled = true, TargetLufs = -18 };
            Assert.Null(decks.ReadAppliedLeveling());
            Assert.Equal(1f, player.Volume);

            var enabled = await ApplyAsync(before, draft);
            await VerifyAsync(-18);
            var firstMeasurement = Assert.Single(liveAnalysis.Measurements);
            Assert.Equal(source, firstMeasurement.Path);
            var enabledReadback = Assert.IsType<AppliedPlaybackLeveling>(decks.ReadAppliedLeveling());
            var enabledTransport = Success(await decks.ReadAsync(DeckId.A, track.TrackId, token));
            var expectedGain = -18 - measurement.IntegratedLufs;
            Assert.True(expectedGain > 0 && measurement.TruePeakDb + expectedGain < 0);
            VerifyLiveEnable(new(player, TransportStatus.Paused, prepared.Position, measurement.TruePeakDb, expectedGain, expectedGain),
                new(Assert.Single(mixer.Components.OfType<SoundPlayer>()), enabledTransport.Status, enabledTransport.Position,
                    firstMeasurement.Measurement?.TruePeakDb, enabledReadback.RequestedGainDb, enabledReadback.AppliedGainDb));
            var target = await ApplyAsync(enabled, enabled with { TargetLufs = -16 });
            await VerifyAsync(-16);
            Assert.Single(liveAnalysis.Measurements);

            var conflict = await handler.HandleAsync(new SaveNativePlaybackSettings(enabled, enabled with { TargetLufs = -14 }),
                new(request, Guid.NewGuid()), token);
            Assert.IsType<Outcome<NativePlaybackSettingsSnapshot>.Conflict>(conflict);
            await VerifyAsync(-16);

            var disabled = await ApplyAsync(target, target with { LoudnessEnabled = false });
            Assert.Equal(-16, disabled.TargetLufs);
            Assert.Null(decks.ReadAppliedLeveling());
            Assert.Equal(1f, player.Volume);
            await VerifyPlayerAsync();
            Assert.Equal(sourceDigest, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source, token))));

            async Task<NativePlaybackPolicy> ApplyAsync(NativePlaybackPolicy original, NativePlaybackPolicy proposed) =>
                Success(await handler.HandleAsync(new SaveNativePlaybackSettings(original, proposed), new(request, Guid.NewGuid()), token)).Policy;

            async Task VerifyAsync(double targetLufs)
            {
                var read = Assert.IsType<AppliedPlaybackLeveling>(decks.ReadAppliedLeveling());
                Assert.Equal((DeckId.A, track.TrackId, targetLufs), (read.Deck, read.TrackId, read.TargetLufs));
                Assert.Equal(targetLufs - measurement.IntegratedLufs, read.RequestedGainDb, precision: 6);
                Assert.Equal(targetLufs - measurement.IntegratedLufs, read.AppliedGainDb, precision: 6);
                Assert.InRange(player.Volume, Math.Pow(10, read.AppliedGainDb / 20) - 0.00001, Math.Pow(10, read.AppliedGainDb / 20) + 0.00001);
                await VerifyPlayerAsync();
            }

            async Task VerifyPlayerAsync()
            {
                Assert.Same(player, Assert.Single(mixer.Components.OfType<SoundPlayer>()));
                var current = Success(await decks.ReadAsync(DeckId.A, track.TrackId, token));
                Assert.Equal(TransportStatus.Paused, current.Status);
                Assert.Equal(prepared.Position, current.Position);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Records measurements made by the prepared deck while using the native analyzer.</summary>
    private sealed class ObservedLoudness(IPlaybackLoudnessAnalyzer analyzer) : IPlaybackLoudnessAnalyzer
    {
        /// <summary>Gets the recordings and native measurements requested by the deck.</summary>
        public List<(string Path, PlaybackLoudnessMeasurement? Measurement)> Measurements { get; } = [];

        /// <inheritdoc />
        public async Task<PlaybackLoudnessMeasurement?> MeasureAsync(string localPath, CancellationToken token)
        {
            var measured = await analyzer.MeasureAsync(localPath, token).ConfigureAwait(false);
            Measurements.Add((localPath, measured));
            return measured;
        }
    }

    /// <summary>Fences late measurements by player and saved policy and measures a new recording at the accepted target.</summary>
    /// <remarks>2026-12-28: Bind the empty, unsupported, replaced-player and late-measurement branches for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task LateMeasurementsRespectTheCurrentPlayerAndPolicy()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-leveling-lifetime-");
        try
        {
            var first = Path.Combine(folder.FullName, "first.wav");
            var replacement = Path.Combine(folder.FullName, "replacement.wav");
            SoundFlowSeekIntegrationTests.WriteWave(first, frequency: 440, amplitude: 1500);
            SoundFlowSeekIntegrationTests.WriteWave(replacement, frequency: 660, amplitude: 3000);
            var analyzer = new PendingLoudness();
            var disabled = NativePlaybackPolicy.Default;
            var enabled = disabled with { LoudnessEnabled = true, TargetLufs = -18 };
            var missingPeak = ResolvedNativePlaybackPolicy.Default with { LevelingSource = new(-24) };
            var knownPeak = missingPeak with { LevelingSource = new(-28), SourceTruePeakDb = -20 };
            var position = TimeSpan.FromMilliseconds(80);
            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            using var decks = new SoundFlowDecks(engine, mixer, format, static () => { }, loudnessAnalysis: analyzer);

            await decks.ApplyLevelingAsync(enabled);
            VerifyNeutral();
            Assert.Empty(mixer.Components.OfType<SoundPlayer>());
            await PrepareAsync(Guid.NewGuid(), first, ResolvedNativePlaybackPolicy.Default);
            VerifyNeutral();
            Assert.Equal(1f, Assert.Single(mixer.Components.OfType<SoundPlayer>()).Volume);
            Assert.Equal(0, analyzer.Requests);

            await decks.ApplyLevelingAsync(disabled);
            await PrepareAsync(Guid.NewGuid(), first, missingPeak);
            var oldPlayer = Assert.Single(mixer.Components.OfType<SoundPlayer>());
            var oldApply = decks.ApplyLevelingAsync(enabled);
            var oldMeasurement = await analyzer.NextAsync(token);
            Assert.Equal(first, oldMeasurement.Path);
            var replacementTrack = Guid.NewGuid();
            await PrepareAsync(replacementTrack, replacement, knownPeak);
            var newPlayer = Assert.Single(mixer.Components.OfType<SoundPlayer>());
            Assert.NotSame(oldPlayer, newPlayer);
            oldMeasurement.Complete(new(-40, -30));
            await oldApply.WaitAsync(TimeSpan.FromSeconds(15), token);
            await VerifyGainAsync(replacementTrack, newPlayer, 10);

            await decks.ApplyLevelingAsync(disabled);
            await PrepareAsync(Guid.NewGuid(), first, missingPeak);
            var staleApply = decks.ApplyLevelingAsync(enabled);
            var staleMeasurement = await analyzer.NextAsync(token);
            Assert.Equal(first, staleMeasurement.Path);
            await decks.ApplyLevelingAsync(disabled);
            staleMeasurement.Complete(new(-40, -30));
            await staleApply.WaitAsync(TimeSpan.FromSeconds(15), token);
            VerifyNeutral();
            Assert.Equal(1f, Assert.Single(mixer.Components.OfType<SoundPlayer>()).Volume);

            await PrepareAsync(Guid.NewGuid(), first, ResolvedNativePlaybackPolicy.Default);
            await decks.ApplyLevelingAsync(enabled);
            VerifyNeutral();
            Assert.Equal(2, analyzer.Requests);
            var nextTrack = Guid.NewGuid();
            var prepare = PrepareAsync(nextTrack, replacement, missingPeak);
            var currentMeasurement = await analyzer.NextAsync(token);
            Assert.Equal(replacement, currentMeasurement.Path);
            currentMeasurement.Complete(new(-24, -20));
            await prepare.WaitAsync(TimeSpan.FromSeconds(15), token);
            await VerifyGainAsync(nextTrack, Assert.Single(mixer.Components.OfType<SoundPlayer>()), 6);
            Assert.Equal(3, analyzer.Requests);

            async Task PrepareAsync(Guid track, string path, ResolvedNativePlaybackPolicy policy) =>
                _ = Success(await decks.PrepareAsync(DeckId.A, track, path, position, TransportStatus.Paused, policy, token));

            void VerifyNeutral() => Assert.Null(decks.ReadAppliedLeveling());

            async Task VerifyGainAsync(Guid track, SoundPlayer owner, double gain)
            {
                var frame = Assert.IsType<AppliedPlaybackLeveling>(decks.ReadAppliedLeveling());
                Assert.Equal((DeckId.A, track, -18d, gain, gain),
                    (frame.Deck, frame.TrackId, frame.TargetLufs, frame.RequestedGainDb, frame.AppliedGainDb));
                Assert.Same(owner, Assert.Single(mixer.Components.OfType<SoundPlayer>()));
                var observed = Success(await decks.ReadAsync(DeckId.A, track, token));
                Assert.Equal(TransportStatus.Paused, observed.Status);
                Assert.InRange(observed.Position, position - TimeSpan.FromMilliseconds(1), position + TimeSpan.FromMilliseconds(1));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Supplies individually controlled measurements at the playback analyzer boundary.</summary>
    private sealed class PendingLoudness : IPlaybackLoudnessAnalyzer
    {
        private readonly System.Threading.Channels.Channel<MeasurementRequest> pending =
            System.Threading.Channels.Channel.CreateUnbounded<MeasurementRequest>();
        private int requests;

        /// <summary>Gets the number of requests issued by the mixer owner.</summary>
        internal int Requests => Volatile.Read(ref requests);

        /// <inheritdoc />
        public Task<PlaybackLoudnessMeasurement?> MeasureAsync(string localPath, CancellationToken token)
        {
            var result = new TaskCompletionSource<PlaybackLoudnessMeasurement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Increment(ref requests);
            Assert.True(pending.Writer.TryWrite(new(localPath, result)));
            return result.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        }

        /// <summary>Reads the next request so its completion can be ordered relative to the player and policy changes.</summary>
        internal Task<MeasurementRequest> NextAsync(CancellationToken token) =>
            pending.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);
    }

    /// <summary>Identifies the recording and result of one pending fixture measurement.</summary>
    private sealed record MeasurementRequest(string Path, TaskCompletionSource<PlaybackLoudnessMeasurement?> Result)
    {
        /// <summary>Completes the captured analyzer request.</summary>
        internal void Complete(PlaybackLoudnessMeasurement result) => Result.SetResult(result);
    }

    /// <summary>Changes the enabled target across a restart and verifies both decks render from the new policy.</summary>
    /// <remarks>2026-12-28: Bind the enabled retarget, mixer readback and source/generated byte preservation for FR-PLAYBACKPROFILE-001#ac-loudness and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task EnabledTargetChangeSurvivesReopenAndUpdatesBothRenderingDecks()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-enabled-retarget-");
        try
        {
            var source = Path.Combine(folder.FullName, "source-quiet.wav");
            var loudInput = Path.Combine(folder.FullName, "input-loud.wav");
            var generated = Path.Combine(folder.FullName, "generated-loud.flac");
            var databasePath = Path.Combine(folder.FullName, "playback.db");
            SoundFlowSeekIntegrationTests.WriteWave(source, frequency: 1000, amplitude: 3000);
            SoundFlowSeekIntegrationTests.WriteWave(loudInput, frequency: 1000, amplitude: 12000);
            var discovery = new FfmpegRuntimeDiscovery(new FfmpegProcessProbe());
            var candidates = DesktopStartup.EnumerateFfmpegCandidates().ToArray();
            var runtime = Assert.IsType<DiscoveredFfmpeg>(await discovery.DiscoverAsync(candidates, token));
            var converted = await MediaToolProcess.RunAsync(runtime.Files.ExecutablePath,
                ["-nostdin", "-hide_banner", "-v", "error", "-i", loudInput, "-c:a", "flac", generated],
                static (stream, ct) => MediaToolProcess.ReadTextAsync(stream, 1024, ct), token);
            Assert.True(converted.ExitCode == 0, converted.Diagnostic);
            var originalHash = await DigestAsync(source);
            var generatedHash = await DigestAsync(generated);
            Assert.NotEqual(originalHash, generatedHash);
            var analyzer = new FfmpegPlaybackLoudnessAnalyzer(discovery, candidates, NullLogger.Instance);
            var quietMeasured = Assert.IsType<PlaybackLoudnessMeasurement>(await analyzer.MeasureAsync(source, token));
            var loudMeasured = Assert.IsType<PlaybackLoudnessMeasurement>(await analyzer.MeasureAsync(generated, token));
            Assert.InRange(loudMeasured.IntegratedLufs - quietMeasured.IntegratedLufs, 11.8, 12.2);
            var quiet = NativeAudioPolicyScenario.Quiet;
            var loud = NativeAudioPolicyScenario.Loud;
            NativePlaybackPolicy changed;

            using (var database = LiteDbDesktopPlaylistStore.Open(databasePath, allowCreate: true))
            {
                var initial = await SaveTargetAsync(database, -18);
                await ReadCurrentGainAsync(database, quiet, source, quietMeasured, initial);
                await ReadCurrentGainAsync(database, loud, generated, loudMeasured, initial);
                changed = await SaveTargetAsync(database, -16);
                Assert.True(changed.LoudnessEnabled);
                Assert.Equal(initial.TargetRevision + 1, changed.TargetRevision);
                INativePlaybackPolicyStore store = database;
                Assert.Equal(initial.TargetRevision, Success(await store.ReadTrackAsync(quiet.LibraryId, quiet.TrackId, token)).GainTargetRevision);
                Assert.Equal(initial.TargetRevision, Success(await store.ReadTrackAsync(loud.LibraryId, loud.TrackId, token)).GainTargetRevision);
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(databasePath, allowCreate: false);
            var saved = Success(await ((INativePlaybackPolicyStore)reopened).ReadPolicyAsync(token));
            Assert.True(saved.LoudnessEnabled);
            Assert.Equal(-16, saved.TargetLufs);
            Assert.Equal(changed.TargetRevision, saved.TargetRevision);
            var outgoing = await ReadCurrentGainAsync(reopened, quiet, source, quietMeasured, saved);
            var incoming = await ReadCurrentGainAsync(reopened, loud, generated, loudMeasured, saved);

            using var engine = SoundFlowDecks.CreateEngine();
            var format = AudioFormat.Dvd;
            using var mixer = new Mixer(engine, format);
            const int maximumEqBoost = 24;
            var overlap = PlaybackMixSettings.Default with { CrossfaderPosition = 0.5, EqualizerBands = [0, 0, 0, 0, 0, 12, 12, 0, 0, 0] };
            using var decks = new SoundFlowDecks(engine, mixer, format, static () => { }, overlap);
            _ = Success(await decks.PrepareAsync(DeckId.A, quiet.TrackId, source, TimeSpan.Zero, TransportStatus.Playing, outgoing, token));
            _ = Success(await decks.PrepareAsync(DeckId.B, loud.TrackId, generated, TimeSpan.Zero, TransportStatus.Playing, incoming, token));
            _ = Success(await decks.ApplyMixAsync(overlap with { CrossfaderPosition = 0.49 }, false, token));
            VerifyDeck(DeckId.A, quiet.TrackId, quietMeasured, blend: 0.49);
            _ = Success(await decks.ApplyMixAsync(overlap, false, token));
            VerifyDeck(DeckId.B, loud.TrackId, loudMeasured, blend: 0.5);
            var samples = new float[format.SampleRate * format.Channels / 10];
            mixer.Process(samples, format.Channels);
            Assert.All(samples, sample => Assert.True(float.IsFinite(sample)));
            Assert.InRange(samples.Skip(samples.Length / 2).Max(sample => Math.Abs(sample)), 0.02f, 1f);
            Assert.Equal(originalHash, await DigestAsync(source));
            Assert.Equal(generatedHash, await DigestAsync(generated));

            async Task<NativePlaybackPolicy> SaveTargetAsync(INativePlaybackPolicyStore store, double target)
            {
                var handler = new NativePlaybackSettingsHandlers(store);
                var request = new RequestContext(Guid.NewGuid(), null);
                var current = Success(await handler.HandleAsync(new GetNativePlaybackSettings(), request, token)).Policy;
                return Success(await handler.HandleAsync(new SaveNativePlaybackSettings(current,
                    current with { LoudnessEnabled = true, TargetLufs = target }), new(request, Guid.NewGuid()), token)).Policy;
            }

            async Task<ResolvedNativePlaybackPolicy> ReadCurrentGainAsync(INativePlaybackPolicyStore store, AudioTrack track,
                string mediaPath, PlaybackLoudnessMeasurement measured, NativePlaybackPolicy policy)
            {
                var resolved = Success(await new NativePlaybackPolicyResolver(store, analyzer).ResolveAsync(
                    new(track.LibraryId, track.TrackId, track.AlbumId, []), token, mediaPath));
                var requested = policy.TargetLufs - measured.IntegratedLufs;
                Assert.Equal(policy.TargetLufs, resolved.LoudnessTargetLufs);
                Assert.Equal(requested, resolved.RequestedGainDb, precision: 6);
                var written = Success(await store.ReadTrackAsync(track.LibraryId, track.TrackId, token));
                Assert.Equal(measured.IntegratedLufs, written.IntegratedLufs);
                Assert.Equal(requested, written.GainOffsetDb);
                Assert.Equal(policy.TargetRevision, written.GainTargetRevision);
                return resolved;
            }

            void VerifyDeck(DeckId deck, Guid track, PlaybackLoudnessMeasurement measured, double blend)
            {
                var read = Assert.IsType<AppliedPlaybackLeveling>(decks.ReadAppliedLeveling());
                Assert.Equal((deck, track, -16d), (read.Deck, read.TrackId, read.TargetLufs));
                var requested = -16 - measured.IntegratedLufs;
                Assert.Equal(requested, read.RequestedGainDb, precision: 6);
                var quietPeak = Math.Pow(10, (quietMeasured.TruePeakDb - 16 - quietMeasured.IntegratedLufs) / 20);
                var loudPeak = Math.Pow(10, (loudMeasured.TruePeakDb - 16 - loudMeasured.IntegratedLufs) / 20);
                var ceiling = ((1 - blend) * quietPeak + blend * loudPeak) * Math.Pow(10, maximumEqBoost / 20d);
                Assert.True(ceiling > 1);
                Assert.True(read.HeadroomLimited);
                Assert.Equal(requested - 20 * Math.Log10(ceiling), read.AppliedGainDb, precision: 6);
            }

            async Task<string> DigestAsync(string path)
            {
                await using var file = File.OpenRead(path);
                return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
