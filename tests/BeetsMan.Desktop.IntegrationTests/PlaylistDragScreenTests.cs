using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Tests the playlist list's append and occurrence reorder against its typed CQRS boundary.</summary>
/// <remarks>2026-11-26: Exercise STB03 drag interactions under TEST-LIBRARY-002 and FR-LIBRARY-001#ac-browse.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PlaylistDragScreenTests
{
    private static readonly Guid FirstTrack = Guid.Parse("ab100000-0000-0000-0000-000000000001");
    private static readonly Guid SecondTrack = Guid.Parse("ab100000-0000-0000-0000-000000000002");
    private static readonly Guid DraftId = Guid.Parse("ab200000-0000-0000-0000-000000000001");
    private static readonly ImmutableArray<PlaylistEntry> Entries =
    [
        new(Guid.Parse("ab300000-0000-0000-0000-000000000001"), FirstTrack),
        new(Guid.Parse("ab300000-0000-0000-0000-000000000002"), SecondTrack),
        new(Guid.Parse("ab300000-0000-0000-0000-000000000003"), FirstTrack)
    ];

    /// <summary>Checks that the approved drag feedback is visible and lasts only while the target accepts the payload.</summary>
    /// <remarks>2026-11-27: Rehearse STB03-9 with independent positive and negative observations for TEST-LIBRARY-002 and FR-LIBRARY-001#ac-browse.</remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData("no visible outline", "visible drop outline")]
    [InlineData("selection lost", "selection must stay visible")]
    [InlineData("early draft edit", "hover must leave the draft")]
    [InlineData("outline survives leave", "leaving must clear")]
    [InlineData("outline survives drop", "dropping must clear")]
    [Trait("Category", "Integration")]
    public void RecognizesTheVisibleDropLifecycle(string? defect, string? rejected)
    {
        var observation = new HoverObservation(
            DragDropEffects.Copy, defect != "no visible outline",
            defect == "selection lost" ? 1 : 3, defect == "early draft edit" ? 1 : 0,
            defect == "outline survives leave", defect == "outline survives drop");

        if (rejected is null)
            AssertHover(observation);
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(() => AssertHover(observation)).Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Specifies the observed drop affordance, retained selection, and absence of an early draft mutation.</summary>
    /// <remarks>2026-11-27: Keep the STB03-9 assertions identical for independent fixtures and production controls.</remarks>
    private static void AssertHover(HoverObservation observation)
    {
        Assert.True(observation.Effect == DragDropEffects.Copy && observation.Outlined,
            "A valid hover must show a visible drop outline.");
        Assert.True(observation.Selected == 3, "The originating selection must stay visible.");
        Assert.True(observation.DraftWrites == 0, "A hover must leave the draft unedited.");
        Assert.False(observation.OutlinedAfterLeave, "Leaving must clear the outline.");
        Assert.False(observation.OutlinedAfterDrop, "Dropping must clear the outline.");
    }

    /// <summary>Records the visible and command state of one accepted drag before and after leaving or dropping.</summary>
    /// <remarks>2026-11-27: Carry observable drag feedback for STB03-9 and TEST-LIBRARY-002.</remarks>
    private sealed record HoverObservation(DragDropEffects Effect, bool Outlined, int Selected, int DraftWrites,
        bool OutlinedAfterLeave, bool OutlinedAfterDrop);

    /// <summary>Drags three selected catalog occurrences, moves the repeated occurrence, and rejects a stale or unrelated drop.</summary>
    /// <remarks>2026-11-26: Validate the STB03 assertions against independent receipts and wrong-order, wrong-occurrence, and stale-write controls.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("lost occurrence", "all selected occurrences")]
    [InlineData("wrong occurrence", "move the third occurrence")]
    [InlineData("stale reorder", "ignore a stale drag")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task PlaylistDropPreservesSelectionOrderAndOccurrenceIdentity(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var ports = new DraftPort();
            var router = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), ports)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(ports)
                .RegisterCommand<EditPlaylistDraft, PlaylistDraft>(ports).Build();
            var services = new PresentationServices(router, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture == "production" ? BindProduction(library, draft, ports) : BindMock(fixture, library, draft);
            var window = new Window { Content = driver.View, Width = 1060, Height = 650 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }
                await Click("Library.Tracks");
                await Assert.IsAssignableFrom<Task>(fixture == "production" ? library.NavigateLibraryTracksCommand.ExecutionTask :
                    library.BrowseCommand.ExecutionTask).WaitAsync(token);
                await Click("SCR10.C01");
                await draft.NewCommand.ExecutionTask!.WaitAsync(token);

                Task Check() => ObserveAsync(driver, ports, token);
                if (rejection is null)
                    await Check();
                else
                {
                    var failure = await Assert.ThrowsAnyAsync<XunitException>(Check);
                    Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Shares the exact visible state and CQRS assertions across the mock and control bindings.</summary>
    private static async Task ObserveAsync(Driver driver, DraftPort ports, CancellationToken token)
    {
        Assert.Equal(0, await driver.DropUnrelated().WaitAsync(token));
        Assert.Empty(ports.Edits);
        Assert.Equal(1, await driver.AppendSelection().WaitAsync(token));
        Assert.True(Assert.Single(ports.Edits) is { DraftId: var draft, ExpectedRevision: 1, Operation: PlaylistDraftEdit.Append append }
            && draft == DraftId && append.OrderedTrackIds.SequenceEqual([FirstTrack, SecondTrack, FirstTrack]),
            "Drop must include all selected occurrences in displayed order.");
        Assert.Equal(Entries.Select(entry => entry.EntryId), driver.VisibleEntries());

        var reorder = driver.CaptureThirdEntry();
        Assert.Equal(2, await reorder(0).WaitAsync(token));
        Assert.True(ports.Edits.Count == 2 && ports.Edits[1] is { DraftId: var editedDraft, ExpectedRevision: 2, Operation: PlaylistDraftEdit.Reorder edit }
            && editedDraft == DraftId && edit.OrderedEntryIds.SequenceEqual([Entries[2].EntryId, Entries[0].EntryId, Entries[1].EntryId]),
            "Drop must move the third occurrence before the first.");
        Assert.Equal([Entries[2].EntryId, Entries[0].EntryId, Entries[1].EntryId], driver.VisibleEntries());

        Assert.True(await reorder(2).WaitAsync(token) == 0 && ports.Edits.Count == 2,
            "The editor must ignore a stale drag after the draft revision changes.");
        Assert.Equal([Entries[2].EntryId, Entries[0].EntryId, Entries[1].EntryId], driver.VisibleEntries());
        if (driver.CheckSortedDrop is not null)
            await driver.CheckSortedDrop().WaitAsync(token);
    }

    /// <summary>Uses the production gesture payloads, routed drop handlers, and displayed occurrence IDs.</summary>
    /// <remarks>2026-11-26: Bind the STB03 mock-gated assertions to the actual Library Details and Playlist controls.</remarks>
    /// <remarks>2026-11-27: Verify the visible STB03-9 affordance and its lifecycle for TEST-LIBRARY-002.</remarks>
    private static Driver BindProduction(LibraryViewModel library, PlaylistDraftViewModel draft, DraftPort ports)
    {
        var view = new LibraryView(library, draft);
        T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);
        DataGrid Editor() => Find<DataGrid>("Library.Playlist.Order");
        IEnumerable<LibraryView.PlaylistLine> Rows() => Editor().ItemsSource!.Cast<LibraryView.PlaylistLine>();
        static DragDropEffects RouteDrag(Control target, DataTransfer data, RoutedEvent<DragEventArgs> action)
        {
            var args = new DragEventArgs(action, data, target, new Point(2, 1), KeyModifiers.None);
            target.RaiseEvent(args);
            return args.DragEffects;
        }

        return new Driver(view, async () =>
        {
            var grid = Find<DataGrid>("Library.Details");
            var rows = grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().ToArray();
            foreach (var row in rows.Reverse())
                grid.SelectedItems.Add(row);
            var create = Assert.IsAssignableFrom<Func<DataTransfer>>(view.CaptureCatalogDrag(rows[1]));
            var target = Editor();
            var window = Assert.IsType<Window>(TopLevel.GetTopLevel(view));
            var normalBrush = target.BorderBrush;
            bool HasOutline() => target.IsEffectivelyVisible && target.BorderThickness != default &&
                target.BorderBrush is ISolidColorBrush { Color.A: > 0, Opacity: > 0 } brush &&
                !Equals(brush, normalBrush);

            RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-07-playlist-ready.png");
            using var data = create();
            var hover = RouteDrag(target, data, DragDrop.DragOverEvent);
            var outlined = HasOutline();
            var selected = grid.IsEffectivelyVisible ? grid.SelectedItems.Count : 0;
            var writes = ports.Edits.Count;
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-09-playlist-target-highlighted.png");
            RouteDrag(target, data, DragDrop.DragLeaveEvent);
            var outlinedAfterLeave = HasOutline();
            RouteDrag(target, data, DragDrop.DragOverEvent);
            var result = RouteDrag(target, data, DragDrop.DropEvent);
            AssertHover(new(hover, outlined, selected, writes, outlinedAfterLeave, HasOutline()));
            await Assert.IsAssignableFrom<Task>(draft.DropTracksCommand.ExecutionTask);
            RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-08-playlist-tracks-dropped.png");
            return (int)result;
        }, () =>
        {
            var create = Assert.IsAssignableFrom<Func<DataTransfer>>(view.CaptureDraftEntryDrag(Rows().ElementAt(2)));
            return async index =>
            {
                view.UpdateLayout();
                var row = Rows().ElementAt(index);
                var target = Assert.Single(Editor().GetVisualDescendants().OfType<DataGridRow>(),
                    candidate => candidate.Index == index && candidate.IsEffectivelyVisible && ReferenceEquals(candidate.DataContext, row));
                using var data = create();
                var result = RouteDrag(target, data, DragDrop.DropEvent);
                if (result != DragDropEffects.None)
                    await Assert.IsAssignableFrom<Task>(draft.ReorderCommand.ExecutionTask);
                return (int)result;
            };
        }, () => Rows().Select(row => row.Entry.EntryId), () =>
        {
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("unrelated drag"));
            return Task.FromResult((int)RouteDrag(Editor(), data, DragDrop.DropEvent));
        }, async () =>
        {
            var grid = Editor();
            var window = Assert.IsType<Window>(TopLevel.GetTopLevel(view));
            var accepted = Assert.IsType<PlaylistDraft>(draft.Draft);
            var writeCount = ports.Edits.Count;
            var source = Rows().Last();
            var create = Assert.IsAssignableFrom<Func<DataTransfer>>(view.CaptureDraftEntryDrag(source));
            using var pending = create();
            window.UpdateLayout();
            var header = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), column => Equals(column.Content, "Title"));
            var center = Assert.IsType<Point>(header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), window));
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.Single(grid.CollectionView!.SortDescriptions);
            Assert.Null(view.CaptureDraftEntryDrag(Rows().Last()));
            var target = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), row =>
                row.IsEffectivelyVisible && row.DataContext is LibraryView.PlaylistLine item && item.Entry.EntryId == Entries[2].EntryId);
            Assert.Equal(DragDropEffects.None, RouteDrag(target, pending, DragDrop.DragOverEvent));
            Assert.Equal(DragDropEffects.None, RouteDrag(target, pending, DragDrop.DropEvent));
            Assert.Same(accepted, draft.Draft);
            Assert.Equal(writeCount, ports.Edits.Count);
        });
    }

    /// <summary>Models the expected drag contract without instantiating any production layout.</summary>
    private static Driver BindMock(string fixture, LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var browse = new Button { Content = "Tracks", Command = library.BrowseCommand,
            CommandParameter = new CatalogBrowseInput(CatalogCategory.Tracks, new(), new(CatalogSortKey.PlaylistOrder)) };
        var create = new Button { Content = "New playlist", Command = draft.NewCommand };
        AutomationProperties.SetAutomationId(browse, "Library.Tracks");
        AutomationProperties.SetAutomationId(create, "SCR10.C01");
        return new Driver(new StackPanel { Children = { browse, create } }, async () =>
        {
            ImmutableArray<Guid> tracks = [.. library.Page!.Rows.Select(row => row.Id)];
            await draft.DropTracksCommand.ExecuteAsync(fixture == "lost occurrence" ? tracks[..2] : tracks);
            return 1;
        }, () =>
        {
            var revision = draft.Draft!.Revision;
            var entry = Entries[fixture == "wrong occurrence" ? 1 : 2].EntryId;
            return async index =>
            {
                var current = draft.Draft!;
                if (current.Revision != revision && fixture != "stale reorder")
                    return 0;
                var order = current.Entries.Select(item => item.EntryId).ToList();
                var target = order[index];
                order.Remove(entry);
                order.Insert(order.IndexOf(target), entry);
                await draft.ReorderCommand.ExecuteAsync([.. order]);
                return 2;
            };
        }, () => draft.Draft!.Entries.Select(entry => entry.EntryId), () => Task.FromResult(0));
    }

    /// <summary>Provides the displayed entry IDs and gesture probes for the same observable scenario.</summary>
    private sealed record Driver(Control View, Func<Task<int>> AppendSelection, Func<Func<int, Task<int>>> CaptureThirdEntry,
        Func<IEnumerable<Guid>> VisibleEntries, Func<Task<int>> DropUnrelated, Func<Task>? CheckSortedDrop = null);

    /// <summary>Supplies independent catalog and draft revisions with a repeated audio track.</summary>
    private sealed class DraftPort : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<CreatePlaylistDraft, PlaylistDraft>,
        ICommandHandler<EditPlaylistDraft, PlaylistDraft>
    {
        internal List<EditPlaylistDraft> Edits { get; } = [];

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
            Success(new CatalogPage(query.Category, query.Filter, query.Sort, 1, [.. Entries.Select(entry =>
                new CatalogRow(entry.TrackId, entry.TrackId == FirstTrack ? "Harbor Lights" : "Night Crossing", [entry.TrackId])
                    { PlaylistEntryId = entry.EntryId })]));

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Success(new PlaylistDraft(DraftId, 1, "", [], null));

        public Task<Outcome<PlaylistDraft>> HandleAsync(EditPlaylistDraft command, CommandContext context, CancellationToken token)
        {
            Edits.Add(command);
            return command.Operation switch
            {
                PlaylistDraftEdit.Append append => Success(new PlaylistDraft(DraftId, 2, "", Entries[..append.OrderedTrackIds.Length], null)),
                PlaylistDraftEdit.Reorder reorder => Success(new PlaylistDraft(DraftId, command.ExpectedRevision + 1, "",
                    [.. reorder.OrderedEntryIds.Select(id => Entries.Single(entry => entry.EntryId == id))], null)),
                _ => throw new InvalidOperationException("Unexpected playlist edit.")
            };
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
