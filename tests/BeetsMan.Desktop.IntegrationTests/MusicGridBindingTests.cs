using System.Buffers.Binary;
using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Collections;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using static BeetsMan.Desktop.Tests.MusicGridContractMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the pinned size, range, group and playlist assertions to the production grid and Toolkit commands.</summary>
/// <remarks>2026-12-04: Drive the same TEST-MUSICGRID-001 observation interface with no system input.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class MusicGridBindingTests
{
    [Theory]
    [InlineData("Library")]
    [InlineData("Search")]
    [InlineData("SavedPlaylist")]
    public Task MusicGridContinuousScroll(string surface) => Bind(source => VerifyContinuousScroll(source, surface));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MusicGridSelectsAndDragsCompleteGroup(bool drag) =>
        Bind(source => VerifyCompleteGroup(source, drag), fromHeader: true, expectDraftChange: drag);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task MusicGridRequiresCurrentGroupIdentity(bool changeFilter, bool drag) =>
        Bind(source => VerifySupersededGroup(source, changeFilter, drag));

    [Fact]
    public Task OrdinaryDragUsesTheRegisteredCatalogRoute() => Bind(source =>
    {
        var open = source.Open("SavedPlaylist", "Match", descending: false, groupByArtist: false);
        RowKey[] keys = [new(1, 1), new(4, 4)];
        source.Select(open.Result, keys, keys[0]);
        source.DragFromOccurrence(4);
        Assert.Equal(keys, source.PendingDrag);
        source.DropIntoDraft();
        Assert.Equal(keys, Assert.Single(source.DraftAdditions));
    });

    [Fact]
    public Task RegisteredGroupDragDeliversOrderedOccurrencesToSync() => Bind(source =>
    {
        var opened = source.Open("SavedPlaylist", "Match", descending: false, groupByArtist: true);
        var expected = Enumerable.Range(1, 110).Select(index => new RowKey(index == 91 ? 3 : index, index)).ToArray();
        Assert.Equal(expected, source.SelectGroup(opened.Result, "North", drag: true));
        Assert.Equal(expected, source.PendingDrag);
        source.DropIntoSync(expected);
    }, fromHeader: true, mountSync: true);

    [Fact]
    public Task HeaderDragCapturesAndRejectsTheSupersededResult() => Bind(source =>
    {
        source.Open("SavedPlaylist", "Match", descending: false, groupByArtist: true);
        source.SupersedeDuringHeaderDrag("North");
        Assert.Empty(source.PendingDrag);
        Assert.Empty(source.DraftAdditions);
        Assert.Empty(source.ReadViewport().Selection);
        Assert.Empty(source.GroupActions);
    });

    private static async Task Bind(Action<GridBinding> verify, bool fromHeader = false, bool expectDraftChange = false, bool mountSync = false)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var binding = new GridBinding(token, fromHeader, mountSync);
            if (!fromHeader)
                verify(binding);
            else
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(binding.Window, async (client, headers, _) =>
                {
                    binding.Open("SavedPlaylist", "Match", descending: false, groupByArtist: true);
                    var before = VerifyGroupTree(await ReadTree(), hasSelection: false, hasDraftAddition: false, hasSyncAddition: false);
                    verify(binding);
                    var after = VerifyGroupTree(await ReadTree(), hasSelection: true, hasDraftAddition: expectDraftChange, hasSyncAddition: mountSync);
                    if (Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable) is { Length: > 0 } evidence)
                    {
                        Directory.CreateDirectory(evidence);
                        var scenario = mountSync ? "sync" : expectDraftChange ? "draft" : "selected";
                        await File.WriteAllTextAsync(Path.Combine(evidence, $"slice-002-group-{scenario}-before.remote.json"), before.ToString(), token);
                        await File.WriteAllTextAsync(Path.Combine(evidence, $"slice-002-group-{scenario}-after.remote.json"), after.ToString(), token);
                    }

                    async Task<TreeSnapshot> ReadTree()
                    {
                        binding.Window.UpdateLayout();
                        return await client.GetSnapshotAsync(new(), headers, DateTime.UtcNow.AddSeconds(12), token);
                    }
                }, token, maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
    }

    private static TreeSnapshot VerifyGroupTree(TreeSnapshot tree, bool hasSelection, bool hasDraftAddition, bool hasSyncAddition)
    {
        var visible = tree.Nodes.Where(node => node.IsVisible && node.Bounds.Width > 0 && node.Bounds.Height > 0).ToArray();
        var details = Assert.Single(visible, node => node.AutomationId == "Library.Details");
        var add = Assert.Single(visible, node => node.AutomationId == "Library.Playlist.AddSelected");
        Assert.Equal(hasSelection, Property(add, "IsEffectivelyEnabled") == bool.TrueString);
        var evidence = new TreeSnapshot();
        evidence.Nodes.Add(details);
        evidence.Nodes.Add(add);
        Assert.Equal(hasDraftAddition, RecordTextUnder("Library.Playlist.Order", "Match 001"));
        Assert.Equal(hasSyncAddition, RecordTextUnder("Sync.Staged.Files", "Audio/Match 001.flac"));
        return evidence;

        bool RecordTextUnder(string automationId, string text)
        {
            var parent = visible.SingleOrDefault(node => node.AutomationId == automationId);
            if (parent is null)
                return false;
            evidence.Nodes.Add(parent);
            var lookup = tree.Nodes.ToDictionary(node => node.Id);
            foreach (var node in visible.Where(node => Property(node, "Text") == text))
            {
                var path = new List<TreeNode> { node };
                while (lookup.TryGetValue(path[^1].ParentId, out var ancestor))
                {
                    if (ancestor.Id == parent.Id)
                    {
                        evidence.Nodes.AddRange(path);
                        return true;
                    }
                    path.Add(ancestor);
                }
            }
            return false;
        }

        static string? Property(TreeNode node, string name) => node.Properties.FirstOrDefault(property => property.Name == name)?.Value;
    }

    private sealed class GridBinding : IMusicGridObservation, IDisposable
    {
        private const int ViewportCount = 12;
        private readonly CancellationToken token;
        private readonly bool fromHeader;
        private readonly PinnedCatalog catalog = new();
        private readonly LibraryViewModel library;
        private readonly PlaylistDraftViewModel draft;
        private readonly LibraryView view;
        private readonly Window window;
        private readonly MusicGridControl<LibraryView.LibraryDetail> grid;
        private readonly SyncPort? syncPort;
        private readonly SyncListViewModel? sync;
        private readonly SyncListView? syncView;
        private readonly Dictionary<(Guid Result, string Name), MusicGridGroup> groups = [];
        private readonly List<GroupAction> groupActions = [];
        private readonly List<ResolveMusicGridSelection> groupRequests = [];
        private DataTransfer? dragTransfer;
        private string surfaceName = "";

        internal GridBinding(CancellationToken token, bool fromHeader, bool mountSync)
        {
            this.token = token;
            this.fromHeader = fromHeader;
            var router = ContinuousTestCatalog.Register(new(), catalog, request =>
                {
                    if (!request.GroupIds.IsDefaultOrEmpty)
                        groupRequests.Add(request);
                })
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(catalog)
                .RegisterCommand<EditPlaylistDraft, PlaylistDraft>(catalog);
            if (mountSync)
            {
                syncPort = new();
                router.RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(syncPort)
                    .RegisterCommand<StageTracksForDevice, DeviceExportPlan>(syncPort);
            }
            var services = new PresentationServices(router.Build(), new InlineScheduler());
            var session = new PlaybackPresentation(Guid.NewGuid());
            library = new(services, Guid.NewGuid(), session);
            draft = new(services, Guid.NewGuid(), session);
            view = new(library, draft, transferCatalogDrag: (_, data, effects) =>
            {
                Assert.Equal(DragDropEffects.Copy, effects);
                dragTransfer = Assert.IsType<DataTransfer>(data);
                return Task.FromResult(effects);
            });
            window = new() { Width = 1200, Height = 780 };
            if (syncPort is not null)
            {
                var plan = syncPort.Plan;
                sync = new(services, Guid.NewGuid(), new(plan.DeviceId, plan.ProfileId, plan.ProfileRevision));
                Finish(sync.LoadPlanAsync(plan.PlanId, token));
                syncView = new(sync);
                var layout = new Grid { ColumnDefinitions = new("*,260"), Children = { view, syncView } };
                Grid.SetColumn(syncView, 1);
                window.Content = layout;
                window.Width = 1460;
            }
            else
                window.Content = view;
            window.Show();
            window.UpdateLayout();
            grid = Find<MusicGridControl<LibraryView.LibraryDetail>>("Library.Details");
            Finish(draft.NewCommand.ExecuteAsync(null));
        }

        internal Window Window => window;

        public IReadOnlyList<GroupAction> GroupActions => groupActions;
        public IReadOnlyList<RowKey> PendingDrag => dragTransfer?.TryGetValue(CatalogTrackDrag.Format) is { } payload
            ? payload.SourceRows.Select(Key).ToArray() : [];
        public IReadOnlyList<RowKey[]> DraftAdditions => catalog.Appends.Select(append => append.SourceRows.Select(Key).ToArray()).ToArray();

        public OpenedGrid Open(string surface, string filter, bool descending, bool groupByArtist)
        {
            (dragTransfer as IDisposable)?.Dispose();
            dragTransfer = null;
            var category = surface switch
            {
                "Library" => CatalogCategory.Library,
                "Search" => CatalogCategory.Search,
                "SavedPlaylist" => CatalogCategory.Tracks,
                _ => throw new ArgumentException("No desktop grid binding for this surface.", nameof(surface))
            };
            var criteria = new CatalogFilter(Text: filter, PlaylistId: surface == "SavedPlaylist" ? PinnedCatalog.PlaylistId : null);
            var sort = new CatalogSort(CatalogSortKey.Title, descending)
            {
                Grouping = groupByArtist ? CatalogGrouping.Artist : CatalogGrouping.None
            };
            Finish(library.OpenMusicGridCommand.ExecuteAsync(new(category, criteria, sort)));
            window.UpdateLayout();
            var result = Assert.IsType<MusicGridResult>(library.MusicResult);
            surfaceName = surface;
            if (filter == "Match" && !descending)
                RemoteControlIntegrationTests.CaptureEvidence(window, $"slice-002-{surface}-{(groupByArtist ? "grouped" : "opened")}.png");
            foreach (var group in result.Groups)
                groups[(result.ResultId, group.Title)] = group;
            var hasPageActions = view.GetVisualDescendants().OfType<Button>().Any(button =>
                button.IsEffectivelyVisible && AutomationProperties.GetAutomationId(button) is "Library.NextPage" or "Library.PreviousPage");
            return new(result.ResultId, result.Count, [.. result.Initial.Rows.Take(ViewportCount).Select(item => Key(item.Key))],
                [.. result.Groups.Select(group => new GroupBoundary(group.Title, group.Start, group.Count))], hasPageActions);
        }

        public GridRange? Read(Guid result, int start, int count)
        {
            Finish(library.ShowMusicGridRangeCommand.ExecuteAsync(new(result, start, count)));
            if (library.MusicRange is not { } range || range.ResultId != result || range.Start != start)
                return null;
            grid.ScrollIntoView(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().ElementAt(start), grid.Columns[0]);
            window.UpdateLayout();
            if (start > 100)
                RemoteControlIntegrationTests.CaptureEvidence(window, $"slice-002-{surfaceName}-near-last-row.png");
            return new(result, start, [.. range.Rows.Select(row => Key(row.Key))]);
        }

        public void Select(Guid result, RowKey[] selection, RowKey focus)
        {
            Assert.Equal(result, grid.ResultId);
            var rows = grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Where(row => row.IsLoaded).ToArray();
            grid.SelectedItem = rows.Single(row => Key(row) == focus);
            foreach (var key in selection)
            {
                var row = rows.Single(row => Key(row) == key);
                if (!grid.SelectedItems.Contains(row))
                    grid.SelectedItems.Add(row);
            }
        }

        public Viewport ReadViewport() => new(Assert.IsType<Guid>(grid.ResultId), library.MusicRange!.Start,
            [.. grid.OrderedSelection().Select(Key)],
            grid.CollectionView?.CurrentItem is LibraryView.LibraryDetail { IsLoaded: true } row ? Key(row) : null);

        public RowKey[]? SelectGroup(Guid result, string group, bool drag)
        {
            var target = groups[(result, group)];
            var start = groupRequests.Count;
            if (fromHeader)
                GestureOnGroupHeader(group, drag);
            else if (drag)
                dragTransfer = view.CreateMusicGroupDragAsync(result, target, token).WaitAsync(TimeSpan.FromSeconds(3), token).GetAwaiter().GetResult();
            else
                Finish(view.SelectGroupAsync(result, target, token));
            foreach (var request in groupRequests.Skip(start))
            {
                var actualGroup = Assert.Single(request.GroupIds);
                groupActions.Add(new(request.ResultId, groups.Single(item =>
                    item.Key.Result == request.ResultId && item.Value.Id == actualGroup).Key.Name, drag));
            }
            if (library.MusicSelection is not { } selection || selection.ResultId != result)
                return null;
            if (!drag)
                RemoteControlIntegrationTests.CaptureEvidence(window, "slice-002-complete-group-selected.png");
            return [.. selection.Rows.Select(item => Key(item.Key))];
        }

        private void GestureOnGroupHeader(string name, bool drag)
        {
            Gesture(GroupHeaderPoint(name), drag);
        }

        private Point GroupHeaderPoint(string name)
        {
            window.UpdateLayout();
            var header = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRowGroupHeader>(), candidate =>
                candidate.IsEffectivelyVisible && candidate.DataContext is DataGridCollectionViewGroup group &&
                string.Equals(group.Key?.ToString(), name, StringComparison.Ordinal));
            return Assert.IsType<Point>(header.TranslatePoint(new Point(60, header.Bounds.Height / 2), window));
        }

        internal void DragFromOccurrence(int occurrence)
        {
            window.UpdateLayout();
            var row = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), candidate =>
                candidate.IsEffectivelyVisible && candidate.DataContext is LibraryView.LibraryDetail { IsLoaded: true } item &&
                Key(item).OccurrenceId == occurrence);
            var point = Assert.IsType<Point>(row.TranslatePoint(new Point(55, row.Bounds.Height / 2), window));
            Gesture(point, drag: true);
        }

        internal void SupersedeDuringHeaderDrag(string group)
        {
            var point = GroupHeaderPoint(group);
            window.MouseDown(point, MouseButton.Left);
            Open("SavedPlaylist", "Other", descending: true, groupByArtist: true);
            var newPoint = GroupHeaderPoint("South");
            window.MouseMove(newPoint + new Vector(12, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(newPoint, MouseButton.Left);
        }

        private void Gesture(Point point, bool drag)
        {
            window.MouseDown(point, MouseButton.Left);
            if (drag)
                window.MouseMove(point + new Vector(12, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(point, MouseButton.Left);
        }

        public void DropIntoDraft()
        {
            if (dragTransfer is not { } transfer)
                return;
            var editor = Find<DataGrid>("Library.Playlist.Order");
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, editor, new Point(2, 1), KeyModifiers.None);
            editor.RaiseEvent(drop);
            Assert.Equal(DragDropEffects.Copy, drop.DragEffects);
            Finish(Assert.IsAssignableFrom<Task>(draft.DropMusicSelectionCommand.ExecutionTask));
            RemoteControlIntegrationTests.CaptureEvidence(window, "slice-002-complete-group-in-draft.png");
            ((IDisposable)dragTransfer).Dispose();
            dragTransfer = null;
        }

        internal void DropIntoSync(RowKey[] expected)
        {
            var transfer = Assert.IsType<DataTransfer>(dragTransfer);
            var target = Assert.IsType<SyncListView>(syncView);
            var model = Assert.IsType<SyncListViewModel>(sync);
            var port = Assert.IsType<SyncPort>(syncPort);
            var plan = port.Plan;
            Assert.Empty(port.Writes);
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, target, new Point(2, 1), KeyModifiers.None);
            target.RaiseEvent(drop);
            Assert.Equal(DragDropEffects.Copy, drop.DragEffects);
            Finish(Assert.IsAssignableFrom<Task>(model.DropMusicSelectionCommand.ExecutionTask));
            var received = Assert.Single(port.Writes);
            Assert.Equal(expected, received.SourceRows.Select(Key));
            Assert.Equal(expected.Select(row => Id(row.CatalogId)), received.OrderedTrackIds);
            Assert.Equal(plan.DeviceId, received.DeviceId);
            Assert.Equal(plan.ProfileId, received.ProfileId);
            Assert.Equal(plan.ProfileRevision, received.ProfileRevision);
            Assert.Equal(plan.PlanId, received.PlanId);
            Assert.Equal(plan.PlanRevision, received.ExpectedPlanRevision);
            Assert.Empty(catalog.Appends);
            Assert.Single(Assert.IsType<DeviceExportPlan>(model.Plan).Entries);
        }

        public int[] ReadDraftCatalogIds() => [.. Assert.IsType<PlaylistDraft>(draft.Draft).Entries.Select(entry => Value(entry.TrackId))];
        public RowKey[] ReadStoredOrder() => [.. catalog.Stored.Select(row => Key(new MusicGridRowKey(row.Id, row.PlaylistEntryId)))];

        public void Dispose()
        {
            (dragTransfer as IDisposable)?.Dispose();
            window.Close();
            sync?.Dispose();
            draft.Dispose();
            library.Dispose();
        }

        private T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);

        private void Finish(Task task) => task.WaitAsync(TimeSpan.FromSeconds(3), token).GetAwaiter().GetResult();
    }

    private sealed class SyncPort : IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>, ICommandHandler<StageTracksForDevice, DeviceExportPlan>
    {
        internal DeviceExportPlan Plan { get; } = new(Guid.NewGuid(), 1, Guid.NewGuid(), "musicolet", 3, []);
        internal List<StageTracksForDevice> Writes { get; } = [];

        public Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan query, RequestContext context, CancellationToken cancellationToken) =>
            Success(Plan);

        public Task<Outcome<DeviceExportPlan>> HandleAsync(StageTracksForDevice command, CommandContext context, CancellationToken cancellationToken)
        {
            Writes.Add(command);
            return Success(Plan with
            {
                PlanRevision = 2,
                Entries = [new ExportEntry.Audio(Guid.NewGuid(), "Audio/Match 001.flac", command.OrderedTrackIds[0], ExportAudioStatus.Staged)]
            });
        }
    }

    private sealed class PinnedCatalog : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<CreatePlaylistDraft, PlaylistDraft>,
        ICommandHandler<EditPlaylistDraft, PlaylistDraft>
    {
        internal static readonly Guid PlaylistId = Id(146);
        internal CatalogRow[] Stored { get; } = Enumerable.Range(1, 145).Select(occurrence =>
        {
            var track = Id(occurrence == 91 ? 3 : occurrence);
            return new CatalogRow(track, occurrence <= 137 ? $"Match {occurrence:D3}" : $"Other {occurrence:D3}", [track],
                occurrence <= 110 ? "North" : occurrence == 137 ? null : "South", Availability: TrackAvailability.Downloaded)
            {
                PlaylistEntryId = Id(occurrence),
                TrackRevision = 1
            };
        }).ToArray();
        internal List<PlaylistDraftEdit.Append> Appends { get; } = [];
        private PlaylistDraft draft = new(Guid.NewGuid(), 1, "", [new(Guid.NewGuid(), Id(137))], null);

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken cancellationToken)
        {
            var matching = Stored.Where(row => row.Title.StartsWith(query.Filter.Text ?? "", StringComparison.Ordinal));
            var ordered = query.Sort.Descending ? matching.OrderByDescending(row => row.Title, StringComparer.Ordinal) :
                matching.OrderBy(row => row.Title, StringComparer.Ordinal);
            if (query.Sort.Grouping == CatalogGrouping.Artist)
                ordered = ordered.OrderBy(row => row.Artist ?? "Unknown", StringComparer.Ordinal);
            return Success(new CatalogPage(query.Category, query.Filter, query.Sort, 1, [.. ordered]));
        }

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken cancellationToken) =>
            Success(draft);

        public Task<Outcome<PlaylistDraft>> HandleAsync(EditPlaylistDraft command, CommandContext context, CancellationToken cancellationToken)
        {
            Assert.Equal(draft.DraftId, command.DraftId);
            Assert.Equal(draft.Revision, command.ExpectedRevision);
            var append = Assert.IsType<PlaylistDraftEdit.Append>(command.Operation);
            Appends.Add(append);
            draft = draft with { Revision = draft.Revision + 1, Entries = draft.Entries.AddRange(
                append.OrderedTrackIds.Select(track => new PlaylistEntry(Guid.NewGuid(), track))) };
            return Success(draft);
        }
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static int Value(Guid id) => BinaryPrimitives.ReadInt32LittleEndian(id.ToByteArray());
    private static RowKey Key(MusicGridRowKey key) => new(Value(key.CatalogId), Value(key.OccurrenceId!.Value));
    private static RowKey Key(LibraryView.LibraryDetail row) => Key(new MusicGridRowKey(row.Catalog.Id, row.Catalog.PlaylistEntryId));
    private static Task<Outcome<TResult>> Success<TResult>(TResult value) => Task.FromResult<Outcome<TResult>>(new Outcome<TResult>.Success(value));
}
