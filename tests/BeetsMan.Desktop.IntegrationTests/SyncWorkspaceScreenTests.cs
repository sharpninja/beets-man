using System.Collections.Immutable;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the connected Sync list and export review before publication.</summary>
/// <remarks>2026-11-26: Exercise STB10 frames 21–23 and FR-FILESYNC-001#ac-layouts, ac-playlist-drop, and ac-safety.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class SyncWorkspaceScreenTests
{
    private static readonly Guid Device = Guid.Parse("4da00000-0000-0000-0000-000000000001");
    private static readonly Guid Playlist = Guid.Parse("4da00000-0000-0000-0000-000000000002");
    private static readonly Guid Plan = Guid.Parse("4da00000-0000-0000-0000-000000000003");
    private static readonly MediaPeer Phone = new(Device, "Pixel 6", MediaPeerKind.Android, true, 1);
    private static readonly DeviceProfile Initial = new("vlc", 2, "VLC", "{album}/{file}", "m3u");
    private static readonly DeviceProfile Chosen = new("musicolet", 4, "Musicolet", "{album}/{file}", "relative-utf8-m3u8");
    private const string PresentPath = "Northern Lines/01 Harbor Lights.flac";
    private const string MissingPath = "Northern Lines/02 Night Crossing.flac";
    private const string PlaylistPath = "playlists/Harbor Set.m3u8";
    private static readonly string[] ExpectedRows =
    [
        "../Northern Lines/01 Harbor Lights.flac | Already present",
        "../Northern Lines/02 Night Crossing.flac | Will transfer",
        "../Northern Lines/01 Harbor Lights.flac | Already present"
    ];

    /// <summary>Exercises live selection, drop, ordered review and safe cancellation without OS input.</summary>
    /// <remarks>2026-11-26: The mock cases prove that stale profile selection and omitted repeated tracks fail before binding the production view.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong profile", "selected player profile")]
    [InlineData("lost repeated track", "all playlist occurrences")]
    [InlineData("production", null)]
    [InlineData("older host", null)]
    [InlineData("connected library", null)]
    [Trait("Category", "Integration")]
    public async Task SelectStageAndPreviewMatchesContract(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            if (fixture == "connected library" && Environment.GetEnvironmentVariable(NativeAndroidPublication.ConfigVariable) is { Length: > 0 } config)
            {
                await VerifyConnectedPublicationAsync(config, token);
                return true;
            }
            var ports = new ScriptedSync(fixture != "older host");
            var dispatch = new RequestDispatcher.Builder()
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(ports)
                .RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(ports)
                .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(ports)
                .RegisterCommand<StagePlaylistForDevice, DeviceExportPlan>(ports)
                .RegisterQuery<BrowseCatalog, CatalogPage>(ports)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(ports)
                .RegisterCommand<PrepareDeviceExportPreview, DeviceExportPreview>(ports).Build();
            var services = new PresentationServices(dispatch, new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, "", 0));
            using var review = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var sync = new MediaSyncViewModel(services, Guid.NewGuid(), shell, review);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var view = fixture switch
            {
                "connected library" => BindProduction(sync, list, review, library, draft, shell),
                "production" or "older host" => BindProduction(sync, list, review),
                _ => BuildMock(fixture, sync, list, review)
            };
            var window = new Window { Content = view.Root, Width = 1000, Height = 680 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Check() => VerifyAsync(view, ports, sync, list, review, client, headers, deadline, token);
                if (rejection is null)
                    await Check();
                else
                {
                    var rejected = await Assert.ThrowsAnyAsync<XunitException>(Check);
                    Assert.Contains(rejection, rejected.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Drives the Library's saved-playlist drop, approval, and completion views against an actual Android recipient.</summary>
    /// <remarks>2026-11-27: Verify the live STB10 drop and publish route under FR-FILESYNC-001#ac-playlist-drop and ac-safety.</remarks>
    private static async Task VerifyConnectedPublicationAsync(string config, CancellationToken token)
    {
        var origin = Guid.NewGuid();
        var peer = Guid.NewGuid();
        var publication = new NativeAndroidPublication(config);
        await using var host = await NativeAndroidScreenHost.StartAsync(config, origin, peer, token, publication);
        var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
        var gateway = host.Adapter;
        var queries = new DeviceExportQueryHandlers(gateway);
        var routes = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
            .RegisterQuery<BrowseCatalog, CatalogPage>(publication)
            .RegisterQuery<GetLibraryBatchMode, LibraryBatchMode>(publication)
            .RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(queries)
            .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(queries)
            .RegisterCommand<StagePlaylistForDevice, DeviceExportPlan>(new StagePlaylistForDeviceHandler(gateway));
        new MediaMirrorHandlers(gateway).Register(routes);
        new DeviceExportCommandHandlers(gateway).Register(routes);
        new DeviceExportTransferHandlers(gateway).Register(routes);
        var models = await DesktopPresentation.StartAsync(new(routes.Build(), new AvaloniaUiScheduler(), origin), initial, null,
            null, publication.LibraryId, origin, token, hasMediaHost: true);
        try
        {
            var view = BindProduction(models.Sync, models.SyncList, models.DeviceExport, models.Library, models.PlaylistDraft, models.Shell);
            var window = new Window { Content = view.Root, Width = 1120, Height = 690 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var existing = Path.Combine(publication.Share, publication.ExistingPath);
                var missing = Path.Combine(publication.Share, publication.MissingPath);
                var playlist = Path.Combine(publication.Share, publication.PlaylistPath);
                var originalAudio = await File.ReadAllBytesAsync(existing, token);
                var originalStamp = File.GetLastWriteTimeUtc(existing);
                var desiredAudio = await File.ReadAllBytesAsync(publication.MissingSource, token);
                var desiredPlaylist = NativeAndroidPublication.PlaylistBytes(publication.ExpectedPlaylist);
                Assert.False(File.Exists(missing));
                Assert.False(File.Exists(playlist));

                await view.Open();
                await Click("Library.List.Sync");
                await Assert.IsAssignableFrom<Task>(models.Sync.LoadCommand.ExecutionTask).WaitAsync(token);
                var registered = Assert.Single(models.Sync.State!.Peers, item => item.PeerId == peer);
                Assert.True(registered.Connected);
                await view.SelectPeer(registered);
                Assert.Equal("musicolet", models.SyncList.Target.ProfileId);
                await view.DropPlaylist(publication.Playlist.PlaylistId);
                Assert.Null(models.SyncList.Failure);
                Assert.Equal([publication.MissingPath, publication.PlaylistPath],
                    models.SyncList.Plan!.Entries.Select(item => item.Destination).Order(StringComparer.Ordinal));
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-publish-staged.png");

                await Click("SCR50.C02");
                await Assert.IsAssignableFrom<Task>(models.DeviceExport.PreviewCommand.ExecutionTask).WaitAsync(token);
                var preview = Assert.IsType<DeviceExportPreview>(models.DeviceExport.PreviewResult);
                Assert.Empty(preview.BlockingIssues);
                Assert.Empty(preview.ProposedRemovals);
                Assert.Equal([$"../{publication.ExistingPath} | Already present", $"../{publication.MissingPath} | Will transfer",
                    $"../{publication.ExistingPath} | Already present"], view.Rows());
                Assert.False(File.Exists(missing));
                Assert.False(File.Exists(playlist));
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-publish-preview.png");

                await host.SetPausedAsync(true, token);
                await Click("SCR53.C01");
                await Assert.IsAssignableFrom<Task>(models.DeviceExport.PublishCommand.ExecutionTask).WaitAsync(token);
                Assert.Null(models.DeviceExport.Failure);
                var accepted = Assert.IsType<ExportPublicationReceipt>(models.DeviceExport.Publication);
                var transfer = Assert.IsType<Guid>(accepted.TransferId);
                await WaitForProgressAsync(state => state.TransferId == transfer && state.Phase != TransferPhase.Complete);
                Assert.Equal(0, models.Sync.Transfer!.FilesVerified.GetValueOrDefault());
                Assert.Contains("Transfer", Progress().Text, StringComparison.Ordinal);
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-publish-awaiting-receiver.png");

                await host.SetPausedAsync(false, token);
                await WaitForProgressAsync(state => state.TransferId == transfer && state.Phase == TransferPhase.Complete &&
                    models.Sync.State?.Peers.Any(item => item.PeerId == peer && item.Connected) == true);
                var complete = models.Sync.Transfer!;
                Assert.Equal((2, 2), (complete.FilesVerified, complete.TotalFiles));
                Assert.Equal(desiredPlaylist.LongLength + desiredAudio.LongLength, complete.BytesTransferred);
                Assert.Equal(complete.TotalBytes, complete.BytesTransferred);
                Assert.Contains("2 of 2 files", Progress().Text, StringComparison.Ordinal);
                Assert.Equal(desiredAudio, await File.ReadAllBytesAsync(missing, token));
                Assert.Equal(desiredPlaylist, await File.ReadAllBytesAsync(playlist, token));
                Assert.Equal(originalAudio, await File.ReadAllBytesAsync(existing, token));
                Assert.Equal(originalStamp, File.GetLastWriteTimeUtc(existing));
                RemoteControlIntegrationTests.CaptureEvidence(window, "live-publish-complete.png");

                var files = new[] {
                    new { Path = publication.ExistingPath, Sha256 = NativeAndroidPublication.Hash(originalAudio), Bytes = originalAudio.Length },
                    new { Path = publication.MissingPath, Sha256 = NativeAndroidPublication.Hash(desiredAudio), Bytes = desiredAudio.Length },
                    new { Path = publication.PlaylistPath, Sha256 = NativeAndroidPublication.Hash(desiredPlaylist), Bytes = desiredPlaylist.Length }
                };
                await File.WriteAllTextAsync(publication.Receipt, JsonSerializer.Serialize(new
                    { accepted.PublicationId, TransferId = transfer, complete.FilesVerified, complete.TotalFiles, complete.BytesTransferred, Files = files }), token);
                if (publication.ReplaceLayout)
                    await VerifyConnectedLayoutAsync(publication, models, window, Click, WaitForProgressAsync, token);

                async Task Click(string id)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var matches = snapshot.Nodes.Where(node => node.AutomationId == id && node.IsEnabled && node.IsVisible &&
                        node.Properties.Any(property => property.Name == "IsEffectivelyVisible" && property.Value == "True"))
                        .Select(node => node.Id).ToArray();
                    Assert.True(matches.Length == 1, $"Expected one visible control for {id}, found {matches.Length}.");
                    var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = matches[0] }, headers, deadline, token);
                    Assert.True(response.Succeeded, response.Message);
                }

                TextBlock Progress() => Assert.Single(view.Root.GetVisualDescendants().OfType<TextBlock>(), block =>
                    AutomationProperties.GetAutomationId(block) == "Sync.Android.Transfer.Progress" && block.IsEffectivelyVisible);

                async Task WaitForProgressAsync(Func<MediaTransferState, bool> accepts)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(55));
                    while (!timeout.IsCancellationRequested)
                    {
                        await Task.WhenAll(models.Sync.RefreshTransferAsync(timeout.Token), models.Sync.RefreshDirectoryAsync(timeout.Token));
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        if (models.Sync.Transfer is { } observed && accepts(observed))
                            return;
                        await Task.Delay(200, timeout.Token);
                    }
                    throw new InvalidOperationException($"Transfer did not reach the expected state: {models.Sync.Transfer}");
                }
            }, token);
        }
        finally { await models.StopAsync(); }
    }

    private static async Task VerifyAsync(WorkflowFixture view, ScriptedSync ports, MediaSyncViewModel sync, SyncListViewModel list,
        DeviceExportViewModel review, RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var control = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
            var invoked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
            Assert.True(invoked.Succeeded, invoked.Message);
        }
        await view.Open();
        if (view.HasLibrary)
        {
            await Click("SCR10.C01");
            await Click("Library.List.Sync");
            await Assert.IsAssignableFrom<Task>(sync.LoadCommand.ExecutionTask).WaitAsync(token);
        }
        Assert.Equal([Phone], sync.State?.Peers);
        await view.SelectPeer(Phone);
        Assert.Equal(Initial.ProfileId, list.Target.ProfileId);
        await view.SelectProfile(Chosen);
        Assert.True(ports.ReadPlan is { DeviceId: var device, ProfileId: "musicolet", ProfileRevision: 4 } && device == Device,
            "The selected player profile must own a freshly loaded device plan.");
        await view.DropPlaylist(Playlist);
        Assert.Equal(new StagePlaylistForDevice(Playlist, Device, Chosen.ProfileId, Chosen.Revision, Plan, 5), ports.Dropped);
        await Click("SCR50.C02");
        await review.PreviewCommand.ExecutionTask!.WaitAsync(token);
        Assert.Equal(new PrepareDeviceExportPreview(Device, Chosen.ProfileId, Chosen.Revision, Plan, 6), ports.Previewed);
        var expected = ports.HasPreviewReferences ? ExpectedRows : ExpectedRows.Select(row => row[3..]);
        Assert.True(view.Rows().SequenceEqual(expected), "The review must show all playlist occurrences in order with transfer status.");
        await Click("SCR53.C02");
        Assert.Null(review.PreviewResult);
        Assert.Equal(7, list.Plan?.PlanRevision);
        Assert.Equal([PlaylistPath, MissingPath], list.Plan?.Entries.Select(entry => entry.Destination));
        if (view.HasLibrary)
        {
            await Click("Library.List.Playlist");
            var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            Assert.Contains(snapshot.Nodes, node => node.AutomationId == "Library.Playlist.Name" && node.IsVisible);
            Assert.Contains(snapshot.Nodes, node => node.AutomationId == "Library.Details" && node.IsVisible);
        }
    }

    /// <summary>Runs the common workflow through the production selectors, routed drop and preview controls.</summary>
    /// <remarks>2026-11-26: Exercise both current and older host results for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    private static WorkflowFixture BindProduction(MediaSyncViewModel sync, SyncListViewModel list, DeviceExportViewModel review,
        LibraryViewModel? library = null, PlaylistDraftViewModel? draft = null, ShellViewModel? shell = null)
    {
        var view = new SyncWorkspaceView(sync, list, review);
        var workspace = library is null ? null : new LibraryView(library, draft!, view, shell);
        Control root = workspace is null ? new Grid { Children = { view, view.Review } } : workspace;
        T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);
        async Task Select(string id, object selected, Func<Task?> execution)
        {
            var choice = Find<ComboBox>(id);
            Assert.True(choice.IsEnabled);
            choice.SelectedItem = selected;
            await Assert.IsAssignableFrom<Task>(execution());
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        return new(root, workspace is null ? view.OpenAsync : workspace.OpenAsync,
            peer => Select("Sync.Device", peer, () => sync.LoadCommand.ExecutionTask),
            profile => Select("Sync.Player", profile, () => review.SelectStagingProfileCommand.ExecutionTask),
            async id =>
            {
                var zone = Find<SyncListView>("Sync.Staged.Drop");
                var payload = workspace is null ? PlaylistDrag.Create(id) : Find<SavedPlaylistButton>($"Library.SavedPlaylist.{id:N}").CreatePayload();
                var drop = new DragEventArgs(DragDrop.DropEvent, payload, zone, new Point(4, 4), KeyModifiers.None);
                zone.RaiseEvent(drop);
                Assert.Equal(DragDropEffects.Copy, drop.DragEffects);
                await Assert.IsAssignableFrom<Task>(list.DropSavedPlaylistCommand.ExecutionTask);
            },
            () => Find<DataGrid>("Sync.ExportReview.Tracks").ItemsSource!.Cast<SyncExportReview.TrackLine>()
                .Select(row => $"{row.Path} | {row.Status}"), workspace is not null);
    }

    private static WorkflowFixture BuildMock(string fixture, MediaSyncViewModel sync, SyncListViewModel list, DeviceExportViewModel review)
    {
        var preview = new Button { Content = "Preview", Command = review.PreviewCommand, CommandParameter = new LayoutPreviewInput(Chosen) };
        AutomationProperties.SetAutomationId(preview, "SCR50.C02");
        var cancel = new Button { Content = "Cancel", Command = review.CancelPreviewCommand };
        AutomationProperties.SetAutomationId(cancel, "SCR53.C02");
        return new(new StackPanel { Children = { preview, cancel } },
            () => sync.LoadCommand.ExecuteAsync(null),
            peer => sync.LoadCommand.ExecuteAsync(peer.PeerId),
            profile => review.SelectStagingProfileCommand.ExecuteAsync(fixture == "wrong profile" ? Initial : profile),
            id => list.DropSavedPlaylistCommand.ExecuteAsync(id),
            () => review.PreviewResult is null ? [] : fixture == "lost repeated track" ? ExpectedRows[..2] : ExpectedRows);
    }

    private sealed record WorkflowFixture(Control Root, Func<Task> Open, Func<MediaPeer, Task> SelectPeer,
        Func<DeviceProfile, Task> SelectProfile, Func<Guid, Task> DropPlaylist, Func<IEnumerable<string>> Rows, bool HasLibrary = false);

    private sealed class ScriptedSync(bool hasPreviewReferences) : IQueryHandler<GetMediaSyncState, MediaSyncState>,
        IQueryHandler<GetDeviceLayouts, DeviceLayoutsSnapshot>, IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>,
        ICommandHandler<StagePlaylistForDevice, DeviceExportPlan>, ICommandHandler<PrepareDeviceExportPreview, DeviceExportPreview>,
        IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<CreatePlaylistDraft, PlaylistDraft>
    {
        public GetDeviceExportPlan? ReadPlan { get; private set; }
        public StagePlaylistForDevice? Dropped { get; private set; }
        public PrepareDeviceExportPreview? Previewed { get; private set; }
        public bool HasPreviewReferences { get; } = hasPreviewReferences;

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
            Success(new CatalogPage(query.Category, query.Filter, query.Sort, 9, query.Category == CatalogCategory.Playlists
                ? [new CatalogRow(Playlist, "Harbor Set", []) { SavedPlaylist = new(Playlist, 3) }] : []));

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Success(new PlaylistDraft(Guid.NewGuid(), 1, "Current draft", [], null));

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Success(new MediaSyncState(3, [Phone], []));

        public Task<Outcome<DeviceLayoutsSnapshot>> HandleAsync(GetDeviceLayouts query, RequestContext context, CancellationToken token) =>
            Success(new DeviceLayoutsSnapshot(query.DeviceId, [Initial, Chosen]) { ActiveProfile = new(Initial.ProfileId, Initial.Revision) });

        public Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan query, RequestContext context, CancellationToken token)
        {
            ReadPlan = query;
            return Success(new DeviceExportPlan(Plan, 5, query.DeviceId, query.ProfileId!, query.ProfileRevision!.Value, []));
        }

        public Task<Outcome<DeviceExportPlan>> HandleAsync(StagePlaylistForDevice command, CommandContext context, CancellationToken token)
        {
            Dropped = command;
            return Success(PlanWithFiles(6));
        }

        public Task<Outcome<DeviceExportPreview>> HandleAsync(PrepareDeviceExportPreview command, CommandContext context, CancellationToken token)
        {
            Previewed = command;
            return Success(new DeviceExportPreview(PlanWithFiles(7, HasPreviewReferences), [], [])
            {
                Changes = [new(ExportFileChangeKind.Add, null, PlaylistPath), new(ExportFileChangeKind.Add, null, MissingPath)]
            });
        }

        private static DeviceExportPlan PlanWithFiles(long revision, bool includeReferences = false)
        {
            var first = new ExportTrackReference(Guid.NewGuid(), PresentPath, ExportAudioStatus.Present)
                { PlaylistRelativePath = includeReferences ? "../" + PresentPath : null };
            var second = new ExportTrackReference(Guid.NewGuid(), MissingPath, ExportAudioStatus.Staged)
                { PlaylistRelativePath = includeReferences ? "../" + MissingPath : null };
            ImmutableArray<ExportEntry> rows =
            [
                new ExportEntry.Playlist(Guid.NewGuid(), PlaylistPath, Playlist, "m3u8", [first, second, first]),
                new ExportEntry.Audio(Guid.NewGuid(), MissingPath, second.TrackId, second.Status)
            ];
            return new(Plan, revision, Device, Chosen.ProfileId, Chosen.Revision, rows);
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
