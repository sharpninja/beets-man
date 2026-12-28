using System.Collections.Immutable;
using Avalonia.Headless;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Verifies each partial save against two independent revisions and the exact Direct agreement.</summary>
    /// <remarks>2026-12-28: Bind stale owner drafts, refresh, and reopen to FR-PLAYBACKPROFILE-001#ac-track-details and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialSaveRetainsOnlyTheStaleStageForTheSameAgreement(bool staleOptions)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-partial-save-");
            try
            {
                var otherAgreement = Guid.NewGuid();
                var switchAgreement = false;
                var fixture = await OpenAsync(folder, token, direct: true, observeAgreement: original =>
                    original is { } owner
                        ? new DirectPeerCatalogTarget(switchAgreement ? otherAgreement : owner.AgreementId, owner.LocalCatalogId)
                        : null);
                using var database = fixture.Database;
                using var model = fixture.Model;
                INativePlaybackPolicyStore store = database;
                fixture.Native.PublishEdits = true;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                var paused = Assert.IsType<PlaybackState>(fixture.Playback.State);
                Assert.Equal(TransportStatus.Paused, paused.Status);
                Assert.Equal(fixture.Occurrence, paused.ActiveQueueEntryId);

                const string proposedGenre = "Alternative Rock";
                const string externalGenre = "Jazz";
                var proposedOffset = TimeSpan.FromSeconds(1);
                var externalOffset = TimeSpan.FromMilliseconds(500);
                var tagChanges = ImmutableDictionary<string, string?>.Empty.Add("genre", proposedGenre);
                if (staleOptions)
                {
                    var independentWrite = await store.SaveTrackAsync(opened.Options with
                    {
                        CrossfadeOffsetTicks = externalOffset.Ticks
                    }, token);
                    Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Success>(independentWrite);
                }
                else
                {
                    fixture.Native.ChangeGenre(externalGenre);
                }

                await model.SaveCommand.ExecuteAsync(new TrackDetailsDraft(tagChanges, true, null, proposedOffset));
                var result = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                Assert.Equal(staleOptions ? TrackDetailsSaveDisposition.Saved : TrackDetailsSaveDisposition.Stale, result.NativeTags.Disposition);
                Assert.Equal(staleOptions ? TrackDetailsSaveDisposition.Stale : TrackDetailsSaveDisposition.Saved, result.PlaybackOptions.Disposition);
                Assert.Equal(opened.CatalogTags.CatalogRevision, Assert.Single(fixture.Native.Requests).ExpectedCatalogRevision);
                await VerifyReadbackAsync(expectDraft: true);
                await model.ReloadCommand.ExecuteAsync(null);
                await VerifyReadbackAsync(expectDraft: true);

                model.CloseCommand.Execute(null);
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                await VerifyReadbackAsync(expectDraft: true);
                model.CloseCommand.Execute(null);
                switchAgreement = true;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                await VerifyReadbackAsync(expectDraft: false);
                model.CloseCommand.Execute(null);
                switchAgreement = false;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                await VerifyReadbackAsync(expectDraft: true);
                Assert.Single(fixture.Native.Requests);

                async Task VerifyReadbackAsync(bool expectDraft)
                {
                    var current = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    Assert.Equal(opened.File.Identity, current.File.Identity);
                    Assert.Equal(opened.CatalogTags.CatalogRevision + 1, current.CatalogTags.CatalogRevision);
                    Assert.Equal(staleOptions ? proposedGenre : externalGenre, current.CatalogTags.Tags["genre"]);
                    Assert.Equal(opened.Options.Revision + 1, current.Options.Revision);
                    Assert.Equal((staleOptions ? externalOffset : proposedOffset).Ticks, current.Options.CrossfadeOffsetTicks);
                    var stored = await store.ReadTrackAsync(current.File.Identity.LibraryId, fixture.Track, token);
                    Assert.Equal(current.Options, Assert.IsType<Outcome<NativeTrackPlaybackOptions>.Success>(stored).Value);
                    Assert.Equal(paused, fixture.Playback.State);
                    var retained = model.FindRejectedDraft(current.File.Identity);
                    if (!expectDraft)
                    {
                        Assert.Null(retained);
                        return;
                    }
                    Assert.NotNull(retained);
                    if (staleOptions)
                    {
                        Assert.Null(retained.Tags);
                        Assert.Equal(proposedOffset.Ticks, retained.Options?.CrossfadeOffsetTicks);
                        Assert.Equal(opened.Options.Revision, retained.Options?.Revision);
                    }
                    else
                    {
                        Assert.Null(retained.Options);
                        Assert.Equal(proposedGenre, retained.Tags?["genre"]);
                        Assert.Equal(opened.CatalogTags.CatalogRevision, retained.TagRevision);
                    }
                }
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }
}
