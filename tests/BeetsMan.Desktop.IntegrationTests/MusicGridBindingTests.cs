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
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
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
    public Task MusicGridSelectsAndDragsCompleteGroup(bool drag) => Bind(source => VerifyCompleteGroup(source, drag), fromHeader: true);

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
    public Task HeaderDragCapturesAndRejectsTheSupersededResult() => Bind(source =>
    {
        source.Open("SavedPlaylist", "Match", descending: false, groupByArtist: true);
        source.SupersedeDuringHeaderDrag("North");
        Assert.Empty(source.PendingDrag);
        Assert.Empty(source.DraftAdditions);
        Assert.Empty(source.ReadViewport().Selection);
        Assert.Empty(source.GroupActions);
    });

    private static async Task Bind(Action<GridBinding> verify, bool fromHeader = false)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(() =>
        {
            using var binding = new GridBinding(token, fromHeader);
            verify(binding);
            return true;
        }, token);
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
        private readonly Dictionary<(Guid Result, string Name), MusicGridGroup> groups = [];
        private readonly List<GroupAction> groupActions = [];
        private readonly List<ResolveMusicGridSelection> groupRequests = [];
        private DataTransfer? dragTransfer;
        private string surfaceName = "";

        internal GridBinding(CancellationToken token, bool fromHeader)
        {
            this.token = token;
            this.fromHeader = fromHeader;
            var router = ContinuousTestCatalog.Register(new(), catalog, request =>
                {
                    if (!request.GroupIds.IsDefaultOrEmpty)
                        groupRequests.Add(request);
                })
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(catalog)
                .RegisterCommand<EditPlaylistDraft, PlaylistDraft>(catalog).Build();
            var services = new PresentationServices(router, new InlineScheduler());
            var session = new PlaybackPresentation(Guid.NewGuid());
            library = new(services, Guid.NewGuid(), session);
            draft = new(services, Guid.NewGuid(), session);
            view = new(library, draft, transferCatalogDrag: (_, data, effects) =>
            {
                Assert.Equal(DragDropEffects.Copy, effects);
                dragTransfer = Assert.IsType<DataTransfer>(data);
                return Task.FromResult(effects);
            });
            window = new() { Width = 1200, Height = 780, Content = view };
            window.Show();
            window.UpdateLayout();
            grid = Find<MusicGridControl<LibraryView.LibraryDetail>>("Library.Details");
            Finish(draft.NewCommand.ExecuteAsync(null));
        }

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

        public int[] ReadDraftCatalogIds() => [.. Assert.IsType<PlaylistDraft>(draft.Draft).Entries.Select(entry => Value(entry.TrackId))];
        public RowKey[] ReadStoredOrder() => [.. catalog.Stored.Select(row => Key(new MusicGridRowKey(row.Id, row.PlaylistEntryId)))];

        public void Dispose()
        {
            (dragTransfer as IDisposable)?.Dispose();
            window.Close();
            draft.Dispose();
            library.Dispose();
        }

        private T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);

        private void Finish(Task task) => task.WaitAsync(TimeSpan.FromSeconds(3), token).GetAwaiter().GetResult();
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
