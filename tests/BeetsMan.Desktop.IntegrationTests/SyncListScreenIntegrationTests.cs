using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises playlist drops against the selected Sync profile without pointer input.</summary>
/// <remarks>2026-11-26: Verify the STB10 staged list for FR-FILESYNC-001#ac-playlist-drop and TEST-FILESYNC-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SyncListScreenIntegrationTests
{
    private static readonly DataFormat<string> PlaylistDrag = DataFormat.CreateInProcessFormat<string>("beets-man/saved-playlist-id");
    private static readonly Guid PlaylistId = Guid.Parse("8b040000-0000-0000-0000-000000000001");
    private static readonly Guid DeviceId = Guid.Parse("8b050000-0000-0000-0000-000000000001");
    private static readonly Guid PlanId = Guid.Parse("8b060000-0000-0000-0000-000000000001");
    private const string Profile = "musicolet";
    private const long ProfileRevision = 4;
    private const string PlaylistPath = "playlists/Harbor Set.m3u8";
    private const string ExistingPath = "Lena Vale/Northern Lines/01 Harbor Lights.flac";
    private const string MissingPath = "Lena Vale/Northern Lines/02 Night Crossing.flac";

    /// <summary>Proves the drop and list assertions distinguish the right plan from extra audio or a different saved playlist.</summary>
    /// <remarks>2026-11-26: Establish the green BDPv4 mock gate for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    [Theory]
    [InlineData("one missing", true, null)]
    [InlineData("all present", false, null)]
    [InlineData("another playlist", true, "selected playlist and device profile")]
    [InlineData("existing audio", true, "only the playlist and missing audio")]
    [InlineData("production", true, null)]
    [InlineData("production", false, null)]
    [Trait("Category", "Integration")]
    public async Task SavedPlaylistDropMatchesContract(string fixture, bool missing, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var target = new DeviceExportTarget(DeviceId, Profile, ProfileRevision);
            var ports = new ScriptedExport(missing);
            var router = new RequestDispatcher.Builder().RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(ports)
                .RegisterCommand<StagePlaylistForDevice, DeviceExportPlan>(ports).Build();
            using var model = new SyncListViewModel(new(router, new AvaloniaUiScheduler()), Guid.NewGuid(), target);
            Assert.True(await model.LoadPlanAsync(null, token));
            var view = fixture == "production" ? CreateProductionView(model) : CreateMockView(model, fixture);
            var window = new Window { Content = view.DropTarget, Width = 450, Height = 400 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (_, _, _) =>
            {
                Task Verify() => VerifyDropAsync(model, ports, view, missing, token);
                if (rejection is null)
                    await Verify();
                else
                {
                    var rejected = await Assert.ThrowsAnyAsync<XunitException>(Verify);
                    Assert.Contains(rejection, rejected.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Uses a routed Avalonia drop and observes the request and actual file rows.</summary>
    /// <remarks>2026-11-26: Share the drop assertions with the real Sync control while keeping input events off the OS.</remarks>
    private static async Task VerifyDropAsync(SyncListViewModel model, ScriptedExport ports, SyncDropFixture view,
        bool missing, CancellationToken token)
    {
        DragDropEffects Drop(DataTransfer data)
        {
            var drop = new DragEventArgs(DragDrop.DropEvent, data, view.DropTarget, new Point(4, 4), KeyModifiers.None);
            view.DropTarget.RaiseEvent(drop);
            return drop.DragEffects;
        }

        var external = new DataTransfer();
        external.Add(DataTransferItem.CreateText(PlaylistId.ToString("D")));
        Assert.Equal(DragDropEffects.None, Drop(external));
        Assert.Null(ports.Request);
        Assert.Equal(DragDropEffects.Copy, Drop(view.MakePlaylistDrag(PlaylistId)));
        await model.DropSavedPlaylistCommand.ExecutionTask!.WaitAsync(token);
        Assert.True(ports.Request == new StagePlaylistForDevice(PlaylistId, DeviceId, Profile, ProfileRevision, PlanId, 2),
            "The drop must send the selected playlist and device profile with the displayed plan revision.");
        var expected = missing ? new[] { PlaylistPath, MissingPath } : [PlaylistPath];
        Assert.True(view.GetPaths().SequenceEqual(expected), "The staged list must show only the playlist and missing audio.");
        var playlist = Assert.IsType<ExportEntry.Playlist>(model.Plan?.Entries[0]);
        Assert.Equal("m3u8", playlist.Format);
        Assert.Equal([ExistingPath, MissingPath, ExistingPath], playlist.Tracks.Select(track => track.Destination));
        Assert.Equal([ExportAudioStatus.Present, missing ? ExportAudioStatus.Staged : ExportAudioStatus.Present, ExportAudioStatus.Present],
            playlist.Tracks.Select(track => track.Status));
    }

    /// <summary>Binds STB10 to the production drag format, target, and displayed file rows.</summary>
    /// <remarks>2026-11-26: Exercise FR-FILESYNC-001#ac-playlist-drop using the same inputs as the mock gate.</remarks>
    private static SyncDropFixture CreateProductionView(SyncListViewModel model)
    {
        var view = new SyncListView(model);
        return new(view, () =>
        {
            var files = Assert.Single(view.GetVisualDescendants().OfType<ListBox>(),
                control => AutomationProperties.GetAutomationId(control) == "Sync.Staged.Files");
            var rows = files.ItemsSource!.Cast<SyncListView.StagedFileLine>().ToArray();
            Assert.Contains("M3U8", rows[0].ToString(), StringComparison.Ordinal);
            return rows.Select(row => row.Destination);
        }, BeetsMan.Desktop.Views.PlaylistDrag.Create);
    }

    /// <summary>Builds a minimal independent routed drop fixture with selectable defects.</summary>
    private static SyncDropFixture CreateMockView(SyncListViewModel model, string fixture)
    {
        var target = new Border { Child = new TextBlock { Text = "Sync list" } };
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DropEvent, (_, args) =>
        {
            args.DragEffects = DragDropEffects.None;
            if (Guid.TryParse(args.DataTransfer.TryGetValue(PlaylistDrag), out var id) && model.DropSavedPlaylistCommand.CanExecute(id))
            {
                model.DropSavedPlaylistCommand.Execute(fixture == "another playlist" ? Guid.NewGuid() : id);
                args.DragEffects = DragDropEffects.Copy;
            }
        });
        return new(target, () =>
        {
            var paths = model.Plan?.Entries.Select(entry => entry.Destination) ?? [];
            return fixture == "existing audio" ? paths.Append(ExistingPath) : paths;
        }, id =>
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(PlaylistDrag, id.ToString("D")));
            return data;
        });
    }

    /// <summary>Exposes the drop target and displayed copy destinations to the common assertions.</summary>
    private sealed record SyncDropFixture(Control DropTarget, Func<IEnumerable<string>> GetPaths, Func<Guid, DataTransfer> MakePlaylistDrag);

    /// <summary>Returns a fixed plan containing ordered playlist references and only the requested missing audio.</summary>
    private sealed class ScriptedExport(bool missing) : IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>,
        ICommandHandler<StagePlaylistForDevice, DeviceExportPlan>
    {
        public StagePlaylistForDevice? Request { get; private set; }

        public Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan query, RequestContext context, CancellationToken token) =>
            Success(new(PlanId, 2, DeviceId, Profile, ProfileRevision, []));

        public Task<Outcome<DeviceExportPlan>> HandleAsync(StagePlaylistForDevice command, CommandContext context, CancellationToken token)
        {
            Request = command;
            var existing = new ExportTrackReference(Guid.NewGuid(), ExistingPath, ExportAudioStatus.Present);
            var second = new ExportTrackReference(Guid.NewGuid(), MissingPath, missing ? ExportAudioStatus.Staged : ExportAudioStatus.Present);
            var entry = new ExportEntry.Playlist(Guid.NewGuid(), PlaylistPath, PlaylistId, "m3u8", [existing, second, existing]);
            ImmutableArray<ExportEntry> entries = missing
                ? [entry, new ExportEntry.Audio(Guid.NewGuid(), MissingPath, second.TrackId, ExportAudioStatus.Staged)]
                : [entry];
            return Success(new(PlanId, 3, DeviceId, Profile, ProfileRevision, entries));
        }

        private static Task<Outcome<DeviceExportPlan>> Success(DeviceExportPlan plan) =>
            Task.FromResult<Outcome<DeviceExportPlan>>(new Outcome<DeviceExportPlan>.Success(plan));
    }
}
