using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks native grid header gestures and plays a specific queue occurrence.</summary>
/// <remarks>2026-11-26: Verify the desktop interaction corrections under FR-LIBRARY-001#ac-browse and FR-PLAYER-001#ac-transport.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class QueueGridInputTests
{
    private static readonly Guid Zulu = Guid.Parse("fad90000-0000-0000-0000-000000000001");
    private static readonly Guid Alpha = Guid.Parse("fad90000-0000-0000-0000-000000000002");
    private static readonly ImmutableArray<QueueEntry> Order = [new(Guid.NewGuid(), Zulu), new(Guid.NewGuid(), Alpha), new(Guid.NewGuid(), Zulu)];

    /// <summary>Sorts and resizes the visible queue while leaving its playback order intact.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("production expanded", null)]
    [InlineData("production compact", null)]
    [InlineData("unsortable", "sort the visible queue")]
    [InlineData("fixed width", "resize the Track column")]
    [InlineData("first duplicate", "play the double-clicked occurrence")]
    [Trait("Category", "Integration")]
    public async Task UsesGridGesturesAndPlaysTheClickedOccurrence(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var played = new List<Guid>();
            var production = fixture.StartsWith("production", StringComparison.Ordinal);
            var id = Guid.NewGuid();
            var initial = new PlaybackState(id, 0, new(0, Order, false), PlaybackCapabilities.Transport, TransportStatus.Stopped);
            var transport = new QueueTransport();
            var dispatcher = new PlaybackSessionHandlers(initial, DeckId.A, transport).Register(new()).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(id);
            playback.Apply(initial);
            using var queue = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = production
                ? (Control)new QueueView(queue, draft, Metadata, fixture == "production compact", static () => { })
                : MockGrid(fixture, played);
            var grid = root as DataGrid;
            var window = new Window { Content = root, Width = 850, Height = 620 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Check()
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    Assert.Contains(tree.Nodes, node => node.AutomationId == "Queue.Order" && node.IsVisible);
                    window.UpdateLayout();
                    grid ??= Assert.Single(root.GetVisualDescendants().OfType<DataGrid>());
                    Assert.Same(Order[0], VisibleRows()[0].Line.Entry);

                    var title = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(),
                        header => header.Content as string == "Track");
                    Tap(title.TranslatePoint(new Point(title.Bounds.Width / 2, title.Bounds.Height / 2), window)!.Value);
                    await LayoutAsync();
                    Assert.True(VisibleRows()[0].Line.Entry == Order[1], "The Track header must sort the visible queue by title.");

                    var column = Assert.Single(grid.Columns, item => item.Header as string == "Track");
                    var width = column.ActualWidth;
                    var edge = title.TranslatePoint(new Point(title.Bounds.Width - 1, title.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(edge, MouseButton.Left);
                    var moved = new Point(edge.X + 40, edge.Y);
                    window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(moved, MouseButton.Left);
                    await LayoutAsync();
                    Assert.True(column.ActualWidth > width + 10, "Dragging the header divider must resize the Track column.");
                    Assert.Empty(played);
                    Assert.Empty(transport.Starts);

                    var clicked = Assert.Single(VisibleRows(), row => row.Line.Entry == Order[2]).Row;
                    var point = clicked.TranslatePoint(new Point(72, clicked.Bounds.Height / 2), window)!.Value;
                    Tap(point);
                    Tap(point);
                    await LayoutAsync();
                    if (production)
                    {
                        await Assert.IsAssignableFrom<Task>(queue.PlayEntryCommand.ExecutionTask).WaitAsync(token);
                        if (playback.State?.ActiveQueueEntryId is { } occurrence)
                            played.Add(occurrence);
                        Assert.Equal((DeckId.A, Zulu, TimeSpan.Zero, TransportStatus.Playing), Assert.Single(transport.Starts));
                        Assert.Equal(Order, playback.State!.Queue.Entries);
                    }
                    Assert.True(played.SequenceEqual([Order[2].EntryId]), "The queue must play the double-clicked occurrence.");
                    Assert.Equal(Order, grid.ItemsSource!.Cast<QueueView.QueueRow>().OrderBy(row => row.Index).Select(row => row.Entry));
                }

                (DataGridRow Row, QueueView.QueueRow Line)[] VisibleRows() => grid!.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(row => row.IsEffectivelyVisible && row.DataContext is QueueView.QueueRow)
                    .Select(row => (Row: row, Line: (QueueView.QueueRow)row.DataContext!))
                    .OrderBy(row => row.Row.TranslatePoint(default, window)!.Value.Y).ToArray();

                void Tap(Point point)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }

                async Task LayoutAsync()
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Records what the real playback handler starts on the primary deck.</summary>
    private sealed class QueueTransport : IPlaybackTransportTarget
    {
        internal List<(DeckId, Guid, TimeSpan, TransportStatus)> Starts { get; } = [];

        public Task<Outcome<DeckState>> ChangeAsync(DeckId deck, Guid trackId, TimeSpan? startPosition, TransportStatus status, CancellationToken cancellationToken)
        {
            var position = Assert.IsType<TimeSpan>(startPosition);
            Starts.Add((deck, trackId, position, status));
            return Task.FromResult<Outcome<DeckState>>(new Outcome<DeckState>.Success(
                new(deck, trackId, position, TimeSpan.FromMinutes(1), status, true, 1)));
        }

        public Task<Outcome<DeckState>> ReadAsync(DeckId deck, Guid trackId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The queue view should not read the audio clock.");

        public Task<Outcome<DeckState>> SeekAsync(DeckId deck, Guid trackId, TimeSpan position, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Starting a queue occurrence should use transport.");
    }

    /// <summary>Supplies an independent grid with controlled failures at one interaction boundary at a time.</summary>
    private static DataGrid MockGrid(string fixture, List<Guid> played)
    {
        var grid = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserSortColumns = true, CanUserResizeColumns = true };
        AutomationProperties.SetAutomationId(grid, "Queue.Order");
        grid.Columns.Add(new DataGridTextColumn { Header = "Move", Binding = new Binding(nameof(QueueView.QueueRow.Index)), Width = new(50) });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Track", Binding = new Binding(nameof(QueueView.QueueRow.Title)), Width = new(260),
            CanUserSort = fixture != "unsortable", CanUserResize = fixture != "fixed width"
        });
        grid.Columns.Add(new DataGridTextColumn { Header = "Artist", Binding = new Binding(nameof(QueueView.QueueRow.Artist)), Width = new(160) });
        grid.ItemsSource = Order.Select((entry, index) => new QueueView.QueueRow(entry, index + 1, Metadata(entry.TrackId))).ToArray();
        grid.DoubleTapped += (_, args) =>
        {
            if ((args.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext is QueueView.QueueRow row)
                played.Add(fixture == "first duplicate" ? Order.First(entry => entry.TrackId == row.Entry.TrackId).EntryId : row.Entry.EntryId);
        };
        return grid;
    }

    private static CatalogRow Metadata(Guid track) => new(track, track == Alpha ? "Alpha" : "Zulu", [track], Artist: "Test Artist");
}
