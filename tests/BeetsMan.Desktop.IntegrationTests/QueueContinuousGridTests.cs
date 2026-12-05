using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Observes continuous native row realization and exact occurrence activation in both Queue layouts.</summary>
/// <remarks>2026-12-04: Bind long Queue results and repeated recording identity for FR-MUSICGRID-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class QueueContinuousGridTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueScrollsPastThePreviousLimitAndActivatesTheClickedOccurrence(bool compact)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var repeated = Guid.NewGuid();
            var entries = Enumerable.Range(0, 137).Select(index =>
                new QueueEntry(Guid.NewGuid(), index is 2 or 136 ? repeated : Guid.NewGuid())).ToImmutableArray();
            var playback = new PlaybackPresentation(Guid.NewGuid());
            var snapshot = new QueueSnapshot(17, entries, false);
            var initial = new PlaybackState(playback.SessionId, 1, snapshot, PlaybackCapabilities.Transport, TransportStatus.Paused);
            playback.Apply(initial);
            var port = new PlayProbe(initial);
            var dispatcher = new RequestDispatcher.Builder().RegisterCommand<PlayQueueEntry, PlaybackState>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var queue = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var metadata = entries.Select((entry, index) => new CatalogRow(entry.TrackId, $"Track {index + 1:D3}", [entry.TrackId]))
                .DistinctBy(row => row.Id).ToDictionary(row => row.Id);
            var view = new QueueView(queue, draft, metadata.GetValueOrDefault, compact, () => { });
            var window = new Window { Width = compact ? 430 : 1110, Height = 510, Content = view };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                var ids = await remote.GetSnapshotAsync(new(), headers, deadline, token);
                Assert.Single(ids.Nodes, node => node.IsVisible && node.AutomationId == "Queue.Order");
                Assert.DoesNotContain(ids.Nodes, node => node.IsVisible && node.AutomationId is "Queue.NextPage" or "Queue.PreviousPage");
                var grid = Assert.Single(view.GetVisualDescendants().OfType<MusicGridControl<QueueView.QueueRow>>());
                var all = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                Assert.Equal(entries, all.Select(row => row.Entry));
                var result = Assert.IsType<MusicGridResult>(grid.OwnedSnapshot);
                Assert.Equal(entries.Length, result.Count);
                var range = Assert.IsType<Outcome<MusicGridRange>.Success>(grid.ReadOwnedRange(new(result.SurfaceId, result.ResultId, 132, 12))).Value;
                Assert.Equal(entries[132..].Select(entry => entry.EntryId), range.Rows.Select(row => row.Key.OccurrenceId!.Value));
                Assert.Equal(Enumerable.Range(132, 5), range.Rows.Select(row => row.Offset));
                var duplicates = Assert.IsType<Outcome<MusicGridSelection>.Success>(grid.ResolveOwnedSelection(new(result.SurfaceId, result.ResultId,
                    [new(repeated, entries[^1].EntryId), new(repeated, entries[2].EntryId)], []))).Value;
                Assert.Equal(new Guid?[] { entries[2].EntryId, entries[^1].EntryId }, duplicates.Rows.Select(row => row.Key.OccurrenceId));
                grid.SelectedItem = all[2];
                window.UpdateLayout();
                Assert.DoesNotContain(RealizedRows(), row => ReferenceEquals(row.DataContext, all[^1]));

                grid.ScrollIntoView(all[^1], grid.Columns[1]);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var clicked = Assert.Single(RealizedRows(), row => ReferenceEquals(row.DataContext, all[^1]));
                Assert.Equal(entries[2].EntryId, Assert.Single(queue.SelectedEntryIds));
                Assert.Equal(entries[2].EntryId, Assert.IsType<QueueView.QueueRow>(grid.CollectionView!.CurrentItem).Entry.EntryId);
                Assert.Equal(result.ResultId, grid.ResultId);

                var point = Assert.IsType<Point>(clicked.TranslatePoint(new Point(28, clicked.Bounds.Height / 2), window));
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await port.Seen.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
                await Assert.IsAssignableFrom<Task>(queue.PlayEntryCommand.ExecutionTask).WaitAsync(token);
                Assert.Equal(entries[^1].EntryId, port.Seen.Task.Result.EntryId);
                Assert.Equal(entries[^1].EntryId, playback.State?.ActiveQueueEntryId);
                Assert.Equal(repeated, playback.State?.ActiveTrackId);
                Assert.Same(snapshot, playback.State?.Queue);

                IEnumerable<DataGridRow> RealizedRows() => grid.GetVisualDescendants().OfType<DataGridRow>().Where(row => row.IsEffectivelyVisible);
            }, token);
            return true;
        }, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueKeepsItsPinnedRangesSelectionAndFocusUntilTheOwnerChanges(bool compact)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var all = Enumerable.Range(1, 145).Select(number => new QueueEntry(Id(number), Id(number == 91 ? 3 : number))).ToImmutableArray();
            var match = all[..137];
            var other = all[137..];
            var playback = new PlaybackPresentation(Guid.NewGuid());
            var initial = new PlaybackState(playback.SessionId, 1, new QueueSnapshot(17, match, false),
                PlaybackCapabilities.Transport, TransportStatus.Paused);
            playback.Apply(initial);
            var port = new ReorderProbe(initial);
            var services = new PresentationServices(new RequestDispatcher.Builder().RegisterCommand<EditQueue, PlaybackState>(port).Build(),
                new AvaloniaUiScheduler());
            using var queue = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var view = new QueueView(queue, draft, _ => null, compact, () => { });
            var window = new Window { Width = compact ? 430 : 1110, Height = 510, Content = view };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                var snapshot = await remote.GetSnapshotAsync(new(), headers, deadline, token);
                Assert.Single(snapshot.Nodes, node => node.IsVisible && node.AutomationId == "Queue.Order");
                Assert.DoesNotContain(snapshot.Nodes, node => node.IsVisible && node.AutomationId is "Queue.NextPage" or "Queue.PreviousPage");
                var grid = Assert.Single(view.GetVisualDescendants().OfType<MusicGridControl<QueueView.QueueRow>>());
                var source = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                var result = Assert.IsType<MusicGridResult>(grid.OwnedSnapshot);
                Assert.Equal(137, result.Count);
                AssertRange(result, 0, match);
                var selected = new[] { match[2].EntryId, match[7].EntryId };
                grid.SelectedItem = source[2];
                grid.SelectedItems.Add(source[7]);
                Assert.True(grid.Focus());

                foreach (var offset in new[] { 12, 88, 98, 134, 0 })
                {
                    AssertRange(result, offset, match);
                    grid.ScrollIntoView(source[offset], grid.Columns[0]);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), row =>
                        row.IsEffectivelyVisible && ReferenceEquals(row.DataContext, source[offset]));
                    Assert.Equal(result.ResultId, grid.ResultId);
                    Assert.Equal(selected, grid.OrderedSelection().Select(row => row.Entry.EntryId));
                    Assert.Equal(selected, queue.SelectedEntryIds);
                    Assert.Same(source[2], grid.CollectionView!.CurrentItem);
                    Assert.True(grid.IsKeyboardFocusWithin);
                }
                var repeated = Assert.IsType<Outcome<MusicGridSelection>.Success>(grid.ResolveOwnedSelection(new(
                    result.SurfaceId, result.ResultId, [Key(match[90]), Key(match[2])], []))).Value;
                Assert.Equal(new[] { Key(match[2]), Key(match[90]) }, repeated.Rows.Select(row => row.Key));

                await SortByMoveDescending(window, grid);
                var sorted = Assert.IsType<MusicGridResult>(grid.OwnedSnapshot);
                Assert.NotEqual(result.ResultId, sorted.ResultId);
                Assert.Equal(137, sorted.Count);
                AssertRange(sorted, 0, match.Reverse().ToArray());
                AssertStale(result);
                Assert.Equal(match, queue.Queue!.Entries);

                playback.Apply(initial with { Revision = 2, Queue = new QueueSnapshot(18, other, false) });
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var replaced = Assert.IsType<MusicGridResult>(grid.OwnedSnapshot);
                Assert.NotEqual(sorted.ResultId, replaced.ResultId);
                Assert.Equal(8, replaced.Count);
                AssertRange(replaced, 0, other.Reverse().ToArray());
                AssertStale(sorted);
                Assert.Empty(grid.SelectedItems);
                Assert.Equal(other, queue.Queue.Entries);
                Assert.Empty(port.Commands);

                void AssertRange(MusicGridResult opened, int offset, IReadOnlyList<QueueEntry> expected)
                {
                    var range = Assert.IsType<Outcome<MusicGridRange>.Success>(grid.ReadOwnedRange(new(opened.SurfaceId, opened.ResultId, offset, 12))).Value;
                    var keys = expected.Skip(offset).Take(12).Select(Key).ToArray();
                    Assert.Equal(opened.ResultId, range.ResultId);
                    Assert.Equal(offset, range.Start);
                    Assert.Equal(Enumerable.Range(offset, keys.Length), range.Rows.Select(row => row.Offset));
                    Assert.Equal(keys, range.Rows.Select(row => row.Key));
                }

                void AssertStale(MusicGridResult old)
                {
                    Assert.IsType<Outcome<MusicGridRange>.Conflict>(grid.ReadOwnedRange(new(old.SurfaceId, old.ResultId, 0, 12)));
                    Assert.IsType<Outcome<MusicGridSelection>.Conflict>(grid.ResolveOwnedSelection(new(old.SurfaceId, old.ResultId, [Key(match[2])], [])));
                }
            }, token);
            return true;
        }, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueReordersTheExactOccurrenceOnlyInPlaybackOrder(bool compact)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var repeated = Guid.NewGuid();
            ImmutableArray<QueueEntry> entries = [new(Guid.NewGuid(), repeated), new(Guid.NewGuid(), Guid.NewGuid()),
                new(Guid.NewGuid(), repeated)];
            var playback = new PlaybackPresentation(Guid.NewGuid());
            var snapshot = new QueueSnapshot(17, entries, false);
            var initial = new PlaybackState(playback.SessionId, 1, snapshot, PlaybackCapabilities.Transport, TransportStatus.Paused);
            playback.Apply(initial);
            var port = new ReorderProbe(initial);
            var services = new PresentationServices(new RequestDispatcher.Builder().RegisterCommand<EditQueue, PlaybackState>(port).Build(),
                new AvaloniaUiScheduler());
            using var queue = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var view = new QueueView(queue, draft, _ => null, compact, () => { });
            var window = new Window { Width = compact ? 430 : 1110, Height = 510, Content = view };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                var ids = await remote.GetSnapshotAsync(new(), headers, deadline, token);
                Assert.Single(ids.Nodes, node => node.IsVisible && node.AutomationId == "Queue.Order");
                var grid = Assert.Single(view.GetVisualDescendants().OfType<MusicGridControl<QueueView.QueueRow>>());
                var originalResult = Assert.IsType<MusicGridResult>(grid.OwnedSnapshot);
                var rows = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                using var transfer = Assert.IsAssignableFrom<Func<DataTransfer>>(view.CaptureEntry(rows[2]))();
                Assert.Equal(DragDropEffects.Move, Drop(transfer, entries[0].EntryId));
                await Assert.IsAssignableFrom<Task>(queue.ReorderCommand.ExecutionTask).WaitAsync(token);
                var expected = new[] { entries[2], entries[0], entries[1] };
                Assert.Equal(expected, queue.Queue!.Entries);
                var command = Assert.Single(port.Commands);
                Assert.Equal(17, command.ExpectedQueueRevision);
                Assert.Equal(expected.Select(entry => entry.EntryId), Assert.IsType<QueueEdit.Reorder>(command.Edit).OrderedEntryIds);
                Assert.NotEqual(originalResult.ResultId, grid.ResultId);
                Assert.IsType<Outcome<MusicGridRange>.Conflict>(grid.ReadOwnedRange(new(originalResult.SurfaceId, originalResult.ResultId, 0, 12)));
                Assert.IsType<Outcome<MusicGridSelection>.Conflict>(grid.ResolveOwnedSelection(new(originalResult.SurfaceId, originalResult.ResultId,
                    [new(repeated, entries[2].EntryId)], [])));

                rows = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                using var groupPending = Assert.IsAssignableFrom<Func<DataTransfer>>(view.CaptureEntry(rows[2]))();
                queue.GroupQueueCommand.Execute(CatalogGrouping.Artist);
                var groupedResult = Assert.IsType<MusicGridResult>(grid.OwnedSnapshot);
                Assert.Equal(CatalogGrouping.Artist, groupedResult.Sort.Grouping);
                Assert.Single(groupedResult.Groups);
                Assert.Empty(grid.CollectionView!.SortDescriptions);
                var groupedRows = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                Assert.Equal(expected, groupedRows.Select(row => row.Entry));
                Assert.Null(view.CaptureEntry(groupedRows[2]));
                Assert.Equal(DragDropEffects.None, Drop(groupPending, entries[2].EntryId));
                Assert.Same(command, Assert.Single(port.Commands));
                Assert.Equal(expected, queue.Queue.Entries);

                queue.GroupQueueCommand.Execute(CatalogGrouping.None);
                rows = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                using var pending = Assert.IsAssignableFrom<Func<DataTransfer>>(view.CaptureEntry(rows[2]))();
                await SortByMoveDescending(window, grid);
                var sorted = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
                Assert.Equal(expected.Reverse(), sorted.Select(row => row.Entry));
                Assert.Null(view.CaptureEntry(sorted[2]));
                Assert.Equal(DragDropEffects.None, Drop(pending, entries[2].EntryId));
                Assert.Same(command, Assert.Single(port.Commands));
                Assert.Equal(expected, queue.Queue.Entries);

                DragDropEffects Drop(DataTransfer data, Guid occurrence)
                {
                    window.UpdateLayout();
                    var target = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), row =>
                        row.IsEffectivelyVisible && row.DataContext is QueueView.QueueRow line && line.Entry.EntryId == occurrence);
                    var drop = new DragEventArgs(DragDrop.DropEvent, data, target, new Point(2, 1), KeyModifiers.None);
                    target.RaiseEvent(drop);
                    return drop.DragEffects;
                }
            }, token);
            return true;
        }, token);
    }

    private static Guid Id(int number) => new(number, 53, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static MusicGridRowKey Key(QueueEntry entry) => new(entry.TrackId, entry.EntryId);

    private static async Task SortByMoveDescending(Window window, DataGrid grid)
    {
        for (var press = 0; press < 2; press++)
        {
            window.UpdateLayout();
            var header = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), control => Equals(control.Content, "Move"));
            var point = Assert.IsType<Point>(header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), window));
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        }
        window.UpdateLayout();
    }

    private sealed class ReorderProbe(PlaybackState initial) : ICommandHandler<EditQueue, PlaybackState>
    {
        internal List<EditQueue> Commands { get; } = [];

        public Task<Outcome<PlaybackState>> HandleAsync(EditQueue command, CommandContext context, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            var ordered = Assert.IsType<QueueEdit.Reorder>(command.Edit).OrderedEntryIds.Select(id =>
                initial.Queue.Entries.Single(entry => entry.EntryId == id)).ToImmutableArray();
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(initial with
            {
                Revision = initial.Revision + 1,
                Queue = initial.Queue with { QueueRevision = initial.Queue.QueueRevision + 1, Entries = ordered }
            }));
        }
    }

    private sealed class PlayProbe(PlaybackState initial) : ICommandHandler<PlayQueueEntry, PlaybackState>
    {
        internal TaskCompletionSource<PlayQueueEntry> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<PlaybackState>> HandleAsync(PlayQueueEntry command, CommandContext context, CancellationToken cancellationToken)
        {
            Seen.TrySetResult(command);
            var entry = initial.Queue.Entries.Single(candidate => candidate.EntryId == command.EntryId);
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(initial with
            {
                Revision = initial.Revision + 1,
                Status = TransportStatus.Playing,
                ActiveTrackId = entry.TrackId,
                ActiveQueueEntryId = entry.EntryId
            }));
        }
    }
}
