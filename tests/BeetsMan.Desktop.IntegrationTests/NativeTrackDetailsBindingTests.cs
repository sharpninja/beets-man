using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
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
public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Opens one exact file, keeps playback paused, and saves only the accepted app options.</summary>
    /// <remarks>2026-12-27: Bind both extended tag owner projections to the shared dialog for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    /// <remarks>2026-12-27: Reopen the rejected native draft on the same recording for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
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
                var selected = await OpenAsync(folder, token, extendedTags: true);
                using var db = selected.Database;
                using var model = selected.Model;
                using var shell = new ShellViewModel(selected.Services, selected.Shell.WindowId, selected.Shell);
                using var library = new LibraryViewModel(selected.Services, Guid.NewGuid(), selected.Playback);
                using var draft = new PlaylistDraftViewModel(selected.Services, Guid.NewGuid(), selected.Playback);
                using var player = new PlaybackViewModel(selected.Services, selected.Playback);
                using var queue = new QueueViewModel(selected.Services, selected.Playback);
                var view = new LibraryView(library, draft, shell: shell, player: player, queue: queue, trackDetailsModel: model);
                var window = new Window { Width = 1140, Height = 710, Content = view };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await ClickAsync("Library.Tracks");
                    await Assert.IsAssignableFrom<Task>(library.NavigateLibraryTracksCommand.ExecutionTask).WaitAsync(token);
                    window.UpdateLayout();
                    var grid = Assert.Single(view.GetVisualDescendants().OfType<DataGrid>(),
                        item => AutomationProperties.GetAutomationId(item) == "Library.Details");
                    grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>(),
                        item => item.Catalog.Id == selected.Track);
                    await ClickAsync("Library.TrackDetails");
                    await Assert.IsAssignableFrom<Task>(model.OpenCommand.ExecutionTask).WaitAsync(token);
                    var opened = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    Assert.Equal(selected.Track, opened.File.Identity.StableEntityId);
                    Assert.Equal("Night Drive", opened.File.Title);
                    Assert.Contains("48 kHz", opened.Embedded?.Format);
                    AssertExtendedTags();
                    await ClickAsync("TrackDetails.Close");
                    await ClickAsync("Workspace.NowPlaying");
                    await Assert.IsAssignableFrom<Task>(shell.NavigateCommand.ExecutionTask).WaitAsync(token);
                    await ClickAsync("Player.NowPlaying.TrackDetails");
                    await Assert.IsAssignableFrom<Task>(model.OpenCommand.ExecutionTask).WaitAsync(token);
                    Assert.Equal(opened.File.Identity, model.Snapshot!.File.Identity);
                    AssertExtendedTags();

                    await SetAsync("TrackDetails.Tags.genre", "Text", "Alternative Rock");
                    await SetAsync("TrackDetails.Playback", "IsSelected", "true");
                    await SetAsync("TrackDetails.Playback.FadeSeconds", "Text", "1");
                    await ClickAsync("TrackDetails.EqProfile.New");
                    await SetAsync("TrackDetails.EqProfile.Name", "Text", "Late listening");
                    await SetAsync("TrackDetails.EqProfile.Band.5", "Value", "2.5");
                    await ClickAsync("TrackDetails.EqProfile.Save");
                    await Assert.IsAssignableFrom<Task>(model.SaveReusableProfileCommand.ExecutionTask).WaitAsync(token);
                    var savedProfile = Assert.Single(model.Snapshot!.Profiles, profile => profile.Name == "Late listening");
                    Assert.Equal(2.5, savedProfile.Gains[5].GainDb);
                    Assert.Null(model.Snapshot.Options.EqProfileId);
                    Assert.Null(model.Snapshot.AlbumOptions?.EqProfileId);
                    await SetAsync("TrackDetails.Playback.AlbumProfile", "SelectedIndex", "1");
                    await ClickAsync("TrackDetails.Playback.SaveAlbumProfile");
                    await Assert.IsAssignableFrom<Task>(model.SaveAlbumProfileCommand.ExecutionTask).WaitAsync(token);
                    Assert.Equal(opened.Profiles[0].ProfileId, model.Snapshot!.AlbumOptions?.EqProfileId);
                    Assert.Null(model.Snapshot.Options.EqProfileId);
                    await ClickAsync("TrackDetails.Save");
                    await Assert.IsAssignableFrom<Task>(model.SaveCommand.ExecutionTask).WaitAsync(token);
                    var saved = Assert.IsType<NativeTrackDetailsSaveResult>(model.SaveResult);
                    Assert.Equal(TrackDetailsSaveDisposition.Failed, saved.NativeTags.Disposition);
                    Assert.Equal(TrackDetailsSaveDisposition.Saved, saved.PlaybackOptions.Disposition);
                    Assert.Equal("Rock", model.Snapshot!.CatalogTags.Tags["genre"]);
                    Assert.Equal(TimeSpan.FromSeconds(1).Ticks, model.Snapshot.Options.CrossfadeOffsetTicks);
                    Assert.Equal(TransportStatus.Paused, selected.Playback.State!.Status);
                    Assert.Equal(selected.Occurrence, selected.Playback.State.ActiveQueueEntryId);
                    var request = Assert.Single(selected.Native.Requests);
                    Assert.Equal("genre", Assert.Single(request.TagChanges).Key);

                    await ClickAsync("TrackDetails.Close");
                    await ClickAsync("Player.NowPlaying.TrackDetails");
                    await Assert.IsAssignableFrom<Task>(model.OpenCommand.ExecutionTask).WaitAsync(token);
                    Assert.Equal(opened.File.Identity, model.Snapshot!.File.Identity);
                    Assert.Equal("Rock", model.Snapshot.CatalogTags.Tags["genre"]);
                    var reopenedGenre = Assert.Single(view.GetVisualDescendants().OfType<TextBox>(),
                        editor => AutomationProperties.GetAutomationId(editor) == "TrackDetails.Tags.genre");
                    Assert.Equal("Alternative Rock", reopenedGenre.Text);
                    Assert.Single(selected.Native.Requests);
                    Assert.Equal(TransportStatus.Paused, selected.Playback.State!.Status);
                    Assert.Equal(selected.Occurrence, selected.Playback.State.ActiveQueueEntryId);

                    void AssertExtendedTags()
                    {
                        window.UpdateLayout();
                        var editors = view.GetVisualDescendants().OfType<TextBox>().ToArray();
                        var embedded = view.GetVisualDescendants().OfType<TextBlock>().ToArray();
                        AssertTag("title", "Catalog title", "Embedded title", editable: true);
                        AssertTag("composer", "Catalog composer", "Embedded composer", editable: false);
                        AssertTag("comments", "Catalog comment", null, editable: false);
                        AssertTag("tracktotal", null, "12", editable: false);

                        void AssertTag(string key, string? catalogText, string? embeddedText, bool editable)
                        {
                            var editor = Assert.Single(editors, item => AutomationProperties.GetAutomationId(item) == $"TrackDetails.Tags.{key}");
                            Assert.Equal(catalogText, editor.Text);
                            Assert.Equal(!editable, editor.IsReadOnly);
                            var tag = Assert.Single(embedded, item => AutomationProperties.GetAutomationId(item) == $"TrackDetails.Tags.Embedded.{key}");
                            Assert.Equal($"Embedded: {embeddedText ?? "empty"}", tag.Text);
                        }
                    }

                    async Task ClickAsync(string id)
                    {
                        window.UpdateLayout();
                    var node = await FindAsync(id);
                        Assert.True((await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token)).Succeeded);
                    }

                    async Task SetAsync(string id, string property, string value)
                    {
                        window.UpdateLayout();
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
                }, token, ["Text", "IsSelected", "SelectedIndex", "Value"]);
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
    /// <remarks>2026-12-27: Retain deliberately different catalog and embedded fixtures for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    /// <remarks>2026-12-27: Supply a same-title alternate and optional Direct catalog to verify the audible recording.</remarks>
    private static async Task<Fixture> OpenAsync(DirectoryInfo folder, CancellationToken token,
        Func<Guid, Guid?>? observeCatalog = null, MetadataFixture? metadata = null, bool extendedTags = false,
        bool withAlternate = false, bool direct = false)
    {
        var database = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), allowCreate: true);
        var library = Guid.NewGuid();
        var catalog = Guid.NewGuid();
        var track = Guid.NewGuid();
        var occurrence = Guid.NewGuid();
        var digest = new string('A', 64);
        var mapping = new NativeEntityKey(library, NativeEntityKind.Item, track, catalog, 1, 1, digest);
        var album = new NativeEntityKey(library, NativeEntityKind.Album, Guid.NewGuid(), catalog, 2, 1, digest);
        var alternate = withAlternate ? new NativeEntityKey(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, 3, 1, digest) : null;
        DirectPeerCatalogTarget? target = direct ? new(Guid.NewGuid(), catalog) : null;
        try
        {
            var nativeBindings = (INativeLibraryBindingStore)database;
            var proposed = new NativeLibraryBinding(database.StoreId, library, catalog, Path.Combine(folder.FullName, "beets.yaml"),
                Path.Combine(folder.FullName, "beets.db"), folder.FullName, digest, null, 0);
            var binding = Assert.IsType<Outcome<NativeLibraryBinding>.Success>(await nativeBindings.SaveNativeLibraryBindingAsync(proposed, 0, token)).Value;
            ImmutableArray<NativeEntityKeyUpdate> keys = alternate is null
                ? [new(mapping, null), new(album, null)]
                : [new(mapping, null), new(album, null), new(alternate, null)];
            Assert.IsType<Outcome<ImmutableArray<NativeEntityKey>>.Success>(await nativeBindings.SaveNativeEntityKeysAsync(
                binding.ProfileId, binding.Revision, keys, token));

            var media = Path.Combine(folder.FullName, "night-drive.wav");
            SoundFlowSeekIntegrationTests.WriteWave(media, frequency: 1000);
            if (extendedTags)
            {
                using var tagged = TagLib.File.Create(media);
                tagged.Tag.Title = "Embedded title";
                tagged.Tag.Composers = ["Embedded composer"];
                tagged.Tag.TrackCount = 12;
                tagged.Save();
            }
            var native = new RejectedNativeTags(track, extendedTags, alternate?.StableEntityId);
            var shell = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal,
                PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), new DetailsCatalog(track))
                .RegisterQuery<GetTrackTags, TrackTagSnapshot>(native).RegisterCommand<EditTrackTags, LibraryJobReceipt>(native);
            new ShellHandlers(shell, null).Register(routes);
            var preferences = new PlaybackPreferenceHandlers(library, database,
                canSelectMetadataProvider: metadata is null ? null : metadata.Catalog.CanSelect);
            preferences.Register(routes);
            IRequestDispatcher dispatcher = null!;
            var extendedCatalog = extendedTags
                ? ImmutableDictionary<string, string>.Empty.Add("composer", "Catalog composer").Add("comments", "Catalog comment")
                : null;
            var input = new NativeTrackDetailsFile(mapping, "Night Drive", media, new(album, "Open Water"), extendedCatalog);
            NativeTrackDetailsFile? alternateFile = null;
            if (alternate is not null)
            {
                var alternateMedia = Path.Combine(folder.FullName, "night-drive-live.wav");
                SoundFlowSeekIntegrationTests.WriteWave(alternateMedia, frequency: 500);
                alternateFile = new(alternate, input.Title, alternateMedia, input.Album);
            }
            IMetadataLookup lookup = metadata is null ? new NoMetadataLookup() :
                new MetadataProviderHandlers(metadata.Listener, preferences, metadata.Catalog, metadata.Embedded);
            new NativeTrackDetailsHandlers(new Source(input, alternateFile), new NativeTrackDetailsMediaReader(NullLogger.Instance),
                database, database, lookup, () => dispatcher, metadataListener: metadata?.Listener).Register(routes);
            dispatcher = routes.Build();
            var playback = new PlaybackPresentation(shell.PlaybackSessionId);
            playback.Apply(new(playback.SessionId, 1, new QueueSnapshot(1, [new(occurrence, track)], false) { DirectCatalog = target },
                PlaybackCapabilities.Transport, TransportStatus.Paused, track, TimeSpan.FromSeconds(1), ActiveQueueEntryId: occurrence));
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler(), metadata?.CatalogActor);
            var model = new NativeTrackDetailsViewModel(services, Guid.NewGuid(), () => observeCatalog is null ? catalog : observeCatalog(catalog), playback,
                () => target);
            return new(database, services, shell, model, native, playback, track, occurrence, alternate?.StableEntityId);
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    /// <summary>Provides one exact native track row to the stock Library grid.</summary>
    /// <remarks>2026-12-27: Mount the real Library and Now Playing entry points for FR-PLAYBACKPROFILE-001#ac-track-details.</remarks>
    private sealed class DetailsCatalog(Guid track) : IQueryHandler<BrowseCatalog, CatalogPage>
    {
        /// <inheritdoc />
        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            ImmutableArray<CatalogRow> rows = query.Category == CatalogCategory.Tracks
                ? [new(track, "Night Drive", [track], Availability: TrackAvailability.Downloaded) { NativeEntityRevision = 1 }]
                : [];
            return Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(
                new(query.Category, query.Filter, query.Sort, 1, rows)));
        }
    }

    /// <summary>Retains the exact native recording and optional same-title alternate used by the test.</summary>
    private sealed class Source(NativeTrackDetailsFile file, NativeTrackDetailsFile? alternate) : INativeTrackDetailsSource
    {
        /// <inheritdoc />
        public Task<Outcome<NativeTrackDetailsFile>> ReadDetailsFileAsync(Guid trackId, RequestContext context, CancellationToken token)
        {
            var selected = trackId == file.Identity.StableEntityId ? file : alternate;
            return Task.FromResult<Outcome<NativeTrackDetailsFile>>(selected is { Identity.StableEntityId: var id } && id == trackId
                ? new Outcome<NativeTrackDetailsFile>.Success(selected)
                : new Outcome<NativeTrackDetailsFile>.Invalid([new("wrong-track")]));
        }
    }

    /// <summary>Provides the owner's original tag view and rejects its independent write.</summary>
    private sealed class RejectedNativeTags(Guid track, bool extendedTags, Guid? alternate) : IQueryHandler<GetTrackTags, TrackTagSnapshot>, ICommandHandler<EditTrackTags, LibraryJobReceipt>
    {
        private readonly ImmutableDictionary<string, string> tags = extendedTags
            ? ImmutableDictionary<string, string>.Empty.Add("genre", "Rock").Add("title", "Catalog title")
            : ImmutableDictionary<string, string>.Empty.Add("genre", "Rock");
        internal List<EditTrackTags> Requests { get; } = [];
        internal Task? DelayResponse { get; set; }
        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public Task<Outcome<TrackTagSnapshot>> HandleAsync(GetTrackTags query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<TrackTagSnapshot>>(query.TrackId == track || query.TrackId == alternate
                ? new Outcome<TrackTagSnapshot>.Success(new(query.TrackId, 12, tags))
                : new Outcome<TrackTagSnapshot>.Invalid([new("wrong-track")]));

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
    private sealed record Fixture(LiteDbDesktopPlaylistStore Database, PresentationServices Services, ShellState Shell, NativeTrackDetailsViewModel Model,
        RejectedNativeTags Native, PlaybackPresentation Playback, Guid Track, Guid Occurrence, Guid? Alternate);
}
