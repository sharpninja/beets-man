using System.Collections.Immutable;
using Avalonia.Headless;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Rejects out-of-range drafts without changing the accepted handoff.</summary>
    /// <remarks>2026-12-28: Bind the approved one-tick controls and 112-second successor to FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public Task OutOfRangeOffsetsPreserveAcceptedRevisionAndScheduledSuccessor() =>
        VerifyTrackDetailsOffsetAsync(savedSeconds: 8, expectedStartSeconds: 112);

    /// <summary>Saves inclusive offsets and verifies their exact playback handoffs.</summary>
    /// <remarks>2026-12-29: Use the same Track Details Save command and scheduler assertions at both inclusive endpoints.</remarks>
    [Theory]
    [InlineData(0, 120)]
    [InlineData(120, 0)]
    public Task TrackDetailsSavesInclusiveOffsetsAndSchedulesTheExactSuccessor(int savedSeconds, int expectedStartSeconds) =>
        VerifyTrackDetailsOffsetAsync(savedSeconds, expectedStartSeconds);

    /// <summary>Starts the stored full-duration fade at zero with a playable 12-second successor.</summary>
    /// <remarks>2026-12-30: Bind the discriminating shorter-successor fixture for FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public Task TrackDetailsFullDurationOffsetStartsWithShorterPlayableSuccessor() =>
        VerifyTrackDetailsOffsetAsync(savedSeconds: 120, expectedStartSeconds: 0, successorDuration: TimeSpan.FromSeconds(12));

    /// <summary>Checks the accepted command save, unchanged revision after rejection, and exact handoff.</summary>
    /// <remarks>2026-12-29: Share the bound checks for FR-PLAYBACKPROFILE-001#ac-crossfade-offset.</remarks>
    private static async Task VerifyTrackDetailsOffsetAsync(int savedSeconds, int expectedStartSeconds,
        TimeSpan? successorDuration = null)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var duration = TimeSpan.FromSeconds(120);
            var acceptedOffset = TimeSpan.FromSeconds(savedSeconds);
            var folder = Directory.CreateTempSubdirectory("beets-track-offset-bounds-");
            try
            {
                var fixture = await OpenAsync(folder, token, mediaSeconds: 120);
                using var database = fixture.Database;
                using var model = fixture.Model;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                Assert.Equal(duration, opened.Embedded?.Duration);
                var before = fixture.Playback.State;
                await SaveOffsetAsync(acceptedOffset);
                Assert.Equal(TrackDetailsSaveDisposition.Saved, model.SaveResult?.PlaybackOptions.Disposition);

                var identity = opened.File.Identity;
                INativePlaybackPolicyStore options = database;
                var accepted = await ReadSavedAsync();
                Assert.Equal(acceptedOffset.Ticks, accepted.CrossfadeOffsetTicks);
                Assert.Equal(opened.Options.Revision + 1, accepted.Revision);
                foreach (var rejected in new[] { duration + TimeSpan.FromTicks(1), TimeSpan.FromTicks(-1) })
                {
                    await SaveOffsetAsync(rejected);
                    var result = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                    Assert.Equal(new(TrackDetailsSaveDisposition.Failed, "track-details-crossfade-out-of-range"), result.PlaybackOptions);
                    Assert.Equal(accepted, await ReadSavedAsync());
                    model.CloseCommand.Execute(null);
                    await model.OpenCommand.ExecuteAsync(fixture.Track);
                    Assert.Equal(accepted, model.Snapshot?.Options);
                    Assert.Equal(rejected.Ticks, model.FindRejectedDraft(identity)?.Options?.CrossfadeOffsetTicks);
                }
                Assert.Equal(before, fixture.Playback.State);
                Assert.Empty(fixture.Native.Requests);

                var resolver = new NativePlaybackPolicyResolver(database);
                var effective = Assert.IsType<Outcome<ResolvedNativePlaybackPolicy>.Success>(
                    await resolver.ResolveAsync(new(identity.LibraryId, fixture.Track, opened.File.Album?.Identity.StableEntityId, []), token)).Value;
                Assert.Equal(acceptedOffset, effective.OutgoingCrossfadeOffset);
                using var scheduler = new PLAYERAcceptanceTests();
                await scheduler.VerifyOffsetScheduleAsync(fixture.Track,
                    new() { [fixture.Track] = effective.OutgoingCrossfadeOffset }, expectedStartSeconds, successorDuration);

                Task SaveOffsetAsync(TimeSpan offset) =>
                    model.SaveCommand.ExecuteAsync(new TrackDetailsDraft(ImmutableDictionary<string, string?>.Empty, true, null, offset));

                async Task<NativeTrackPlaybackOptions> ReadSavedAsync() =>
                    Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Success>(await options.ReadTrackAsync(
                        identity.LibraryId, fixture.Track, token)).Value;
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
