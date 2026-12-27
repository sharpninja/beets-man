using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the shared Track Details modal and the real app write path against independently rejected native edits.</summary>
/// <remarks>2026-12-27: Bind scoped owner and partial-save assertions for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class NativeTrackDetailsBindingTests
{
    /// <summary>Opens one exact file, keeps playback paused, and saves only the accepted app options.</summary>
    [Fact]
    public async Task SharedDialogPreservesPausedPlaybackAndTheRejectedNativeDraft()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-bound-");
            try
            {
                var selected = await OpenAsync(folder, token);
                using var db = selected.Database;
                using var model = selected.Model;
                var dialog = selected.Dialog;
                var library = OpenButton("Test.Library.TrackDetails", () => dialog.OpenAsync(selected.Track));
                var player = OpenButton("Test.NowPlaying.TrackDetails", () => dialog.OpenAsync(selected.Track));
                var frame = WorkspaceDialog.Attach(new Grid { Children = { new StackPanel { Children = { library, player } } } }, dialog.Dialog);
                var window = new Window { Width = 900, Height = 700, Content = frame };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await ClickAsync("Test.Library.TrackDetails");
                    await Assert.IsAssignableFrom<Task>(model.OpenCommand.ExecutionTask).WaitAsync(token);
                    var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    Assert.Equal(selected.Track, opened.File.Identity.StableEntityId);
                    Assert.Equal("Night Drive", opened.File.Title);
                    Assert.Contains("48 kHz", opened.Embedded?.Format);
                    await ClickAsync("TrackDetails.Close");
                    await ClickAsync("Test.NowPlaying.TrackDetails");
                    await Assert.IsAssignableFrom<Task>(model.OpenCommand.ExecutionTask).WaitAsync(token);
                    Assert.Equal(opened.File.Identity, model.Snapshot!.File.Identity);

                    await SetAsync("TrackDetails.Tags.genre", "Text", "Alternative Rock");
                    await SetAsync("TrackDetails.Playback", "IsSelected", "true");
                    await SetAsync("TrackDetails.Playback.FadeSeconds", "Text", "1");
                    await ClickAsync("TrackDetails.Save");
                    await Assert.IsAssignableFrom<Task>(model.SaveCommand.ExecutionTask).WaitAsync(token);
                    var saved = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                    Assert.Equal(TrackDetailsSaveDisposition.Failed, saved.NativeTags.Disposition);
                    Assert.Equal(TrackDetailsSaveDisposition.Saved, saved.PlaybackOptions.Disposition);
                    Assert.Equal("Rock", model.Snapshot!.CatalogTags.Tags["genre"]);
                    Assert.Equal(TimeSpan.FromSeconds(1).Ticks, model.Snapshot.Options.CrossfadeOffsetTicks);
                    Assert.Equal(TransportStatus.Paused, selected.Playback.State!.Status);
                    Assert.Equal(selected.Occurrence, selected.Playback.State.ActiveQueueEntryId);
                    Assert.Single(selected.Native.Requests);

                    async Task ClickAsync(string id)
                    {
                        var node = await FindAsync(id);
                        Assert.True((await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token)).Succeeded);
                    }

                    async Task SetAsync(string id, string property, string value)
                    {
                        var node = await FindAsync(id);
                        var edit = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                            headers, deadline, token);
                        Assert.True(edit.Succeeded, edit.Message);
                    }

                    async Task<TreeNode> FindAsync(string id)
                    {
                        var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        return Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    }
                }, token, ["Text", "IsSelected"]);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Prevents a delayed native tag response from appearing in a newly opened modal for the same track.</summary>
    /// <remarks>2026-12-27: Bind modal lifetime isolation to the retained draft contract for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    [Fact]
    public async Task ReopeningTheSameTrackDiscardsAnOlderSaveResponse()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-lifetime-");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var fixture = await OpenAsync(folder, token);
                using var database = fixture.Database;
                using var model = fixture.Model;
                fixture.Native.DelayResponse = release.Task;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                Assert.NotNull(model.Snapshot);
                var tags = ImmutableDictionary<string, string?>.Empty.Add("genre", "Alternative Rock");
                var previous = model.SaveCommand.ExecuteAsync(new TrackDetailsDraft(tags, false, null, null));
                await fixture.Native.WriteStarted.Task.WaitAsync(token);

                model.CloseCommand.Execute(null);
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                Assert.NotNull(model.Snapshot);
                Assert.Null(model.SaveResult);
                release.SetResult();

                await previous.WaitAsync(token);
                Assert.Equal(fixture.Track, model.OpenedTrack);
                Assert.Null(model.SaveResult);
                Assert.Null(model.Failure);
                Assert.Equal("Rock", model.Snapshot!.CatalogTags.Tags["genre"]);
                Assert.Single(fixture.Native.Requests);
            }
            finally
            {
                release.TrySetResult();
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Requires a proven native owner before opening or saving a same-ID Track Details draft.</summary>
    /// <remarks>2026-12-27: Prevent private edits from an unadmitted selection for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    [Fact]
    public async Task CatalogSelectionMustStillAdmitTheExactNativeOwner()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-owner-");
            try
            {
                var admitted = false;
                var fixture = await OpenAsync(folder, token, catalog => admitted ? catalog : null);
                using var database = fixture.Database;
                using var model = fixture.Model;

                await model.OpenCommand.ExecuteAsync(fixture.Track);
                Assert.Null(model.OpenedTrack);
                Assert.Null(model.Snapshot);

                admitted = true;
                await model.OpenCommand.ExecuteAsync(fixture.Track);
                Assert.NotNull(model.Snapshot);

                admitted = false;
                var tags = ImmutableDictionary<string, string?>.Empty.Add("genre", "Alternative Rock");
                await model.SaveCommand.ExecuteAsync(new TrackDetailsDraft(tags, false, null, null));
                Assert.Empty(fixture.Native.Requests);
                Assert.Null(model.SaveResult);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Creates scoped native identity, a real file and an independent rejected native tag owner.</summary>
    private static async Task<Fixture> OpenAsync(DirectoryInfo folder, CancellationToken token, Func<Guid, Guid?>? observeCatalog = null)
    {
        var database = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), allowCreate: true);
        var library = Guid.NewGuid();
        var catalog = Guid.NewGuid();
        var track = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        var digest = new string('A', 64);
        var mapping = new NativeEntityKey(library, NativeEntityKind.Item, track, catalog, 1, 1, digest);
        try
        {
            var nativeBindings = (INativeLibraryBindingStore)database;
            var proposed = new NativeLibraryBinding(database.StoreId, library, catalog, Path.Combine(folder.FullName, "beets.yaml"),
                Path.Combine(folder.FullName, "beets.db"), folder.FullName, digest, null, 0);
            var binding = Assert.IsType<Outcome<NativeLibraryBinding>.Success>(await nativeBindings.SaveNativeLibraryBindingAsync(proposed, 0, token)).Value;
            Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Success>(await nativeBindings.SaveNativeEntityKeysAsync(
                binding.ProfileId, binding.Revision, [new(mapping, null)], token));

            var media = Path.Combine(folder.FullName, "night-drive.wav");
            SoundFlowSeekIntegrationTests.WriteWave(media, frequency: 1000);
            var native = new RejectedNativeTags(track);
            var routes = new RequestDispatcher.Builder().RegisterQuery<GetTrackTags, TrackTagSnapshot>(native)
                .RegisterCommand<EditTrackTags, LibraryJobReceipt>(native);
            new PlaybackPreferenceHandlers(library, database).Register(routes);
            IRequestDispatcher dispatcher = null!;
            var input = new NativeTrackDetailsFile(mapping, "Night Drive", media);
            new NativeTrackDetailsHandlers(new Source(input), new NativeTrackDetailsMediaReader(NullLogger.Instance),
                database, database, new NoMetadataLookup(), () => dispatcher).Register(routes);
            dispatcher = routes.Build();
            var playback = new PlaybackPresentation(Guid.NewGuid());
            playback.Apply(new(playback.SessionId, 1, new(1, [new(occurrence, track)], false),
                PlaybackCapabilities.Transport, TransportStatus.Paused, track, TimeSpan.FromSeconds(1), ActiveQueueEntryId: occurrence));
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var model = new NativeTrackDetailsViewModel(services, Guid.NewGuid(), () => observeCatalog is null ? catalog : observeCatalog(catalog), playback);
            return new(database, new(model, () => []), model, native, playback, track, occurrence);
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    /// <summary>Opens the shared view with the single native track passed by the entry point.</summary>
    private static Button OpenButton(string id, Func<Task> action)
    {
        var result = new Button { Content = "Track Details" };
        Avalonia.Automation.AutomationProperties.SetAutomationId(result, id);
        result.Click += async (_, _) => await action();
        return result;
    }

    /// <summary>Retains the single exact recording used by the test.</summary>
    private sealed class Source(NativeTrackDetailsFile file) : INativeTrackDetailsSource
    {
        /// <inheritdoc />
        public Task<Outcome<NativeTrackDetailsFile>> ReadDetailsFileAsync(Guid trackId, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<NativeTrackDetailsFile>>(trackId == file.Identity.StableEntityId
                ? new Outcome<NativeTrackDetailsFile>.Success(file)
                : new Outcome<NativeTrackDetailsFile>.Invalid([new("wrong-track")]));
    }

    /// <summary>Provides the owner's original tag view and rejects its independent write.</summary>
    private sealed class RejectedNativeTags(Guid track) : IQueryHandler<GetTrackTags, TrackTagSnapshot>, ICommandHandler<EditTrackTags, LibraryJobReceipt>
    {
        internal List<EditTrackTags> Requests { get; } = [];
        internal Task? DelayResponse { get; set; }
        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public Task<Outcome<TrackTagSnapshot>> HandleAsync(GetTrackTags query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<TrackTagSnapshot>>(new Outcome<TrackTagSnapshot>.Success(
                new(track, 12, ImmutableDictionary<string, string>.Empty.Add("genre", "Rock"))));

        /// <inheritdoc />
        public async Task<Outcome<LibraryJobReceipt>> HandleAsync(EditTrackTags command, CommandContext context, CancellationToken token)
        {
            Requests.Add(command);
            WriteStarted.TrySetResult();
            if (DelayResponse is { } delay)
                await delay;
            return new Outcome<LibraryJobReceipt>.Invalid([new("native-write-denied")]);
        }
    }

    /// <summary>Fails if opening the modal initiates a provider lookup.</summary>
    private sealed class NoMetadataLookup : IMetadataLookup
    {
        /// <inheritdoc />
        public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
            throw new InvalidOperationException("Track Details open should not issue metadata lookups.");
    }

    /// <summary>Holds the real app database and modal owners.</summary>
    private sealed record Fixture(LiteDbDesktopPlaylistStore Database, NativeTrackDetailsDialog Dialog, NativeTrackDetailsViewModel Model,
        RejectedNativeTags Native, PlaybackPresentation Playback, Guid Track, Guid Occurrence);
}
