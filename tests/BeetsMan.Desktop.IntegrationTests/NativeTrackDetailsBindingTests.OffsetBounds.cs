using System.Collections.Immutable;
using Avalonia.Headless;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Rejects both invalid offsets without changing the accepted recording options or scheduler handoff.</summary>
    /// <remarks>2026-12-28: Bind the approved one-tick controls and 112-second successor to FR-PLAYBACKPROFILE-001#ac-crossfade-offset and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Fact]
    public async Task OutOfRangeOffsetsPreserveAcceptedRevisionAndScheduledSuccessor()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var duration = TimeSpan.FromSeconds(120);
            var acceptedOffset = TimeSpan.FromSeconds(8);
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
                    new() { [fixture.Track] = effective.OutgoingCrossfadeOffset }, expectedStartSeconds: 112);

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
