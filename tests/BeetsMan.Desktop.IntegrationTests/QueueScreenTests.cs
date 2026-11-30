using System.Collections.Immutable;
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
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the queued playlist, auto-save control, and queue-to-draft workflows.</summary>
/// <remarks>2026-11-26: Cover STB03, STB04 and FR-PLAYER-001#ac-queue-autosave with the saved version and ordered occurrence IDs.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class QueueScreenTests
{
    private static readonly Guid SessionId = Guid.Parse("ac100000-0000-0000-0000-000000000001");
    private static readonly PlaylistVersion Version = new(Guid.Parse("ac200000-0000-0000-0000-000000000001"), 7);
    private static readonly Guid TrackA = Guid.Parse("ac300000-0000-0000-0000-000000000001");
    private static readonly Guid TrackB = Guid.Parse("ac300000-0000-0000-0000-000000000002");
    private static readonly ImmutableArray<QueueEntry> Original =
    [
        new(Guid.Parse("ac400000-0000-0000-0000-000000000001"), TrackA),
        new(Guid.Parse("ac400000-0000-0000-0000-000000000002"), TrackB),
        new(Guid.Parse("ac400000-0000-0000-0000-000000000003"), TrackA)
    ];

    /// <summary>Runs the same visible actions against correct data and four deliberately wrong bindings.</summary>
    /// <remarks>2026-11-26: Reject a mismatched playlist revision, an optimistic switch, the wrong occurrence, and a stale draft snapshot.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong version", "displayed saved playlist revision")]
    [InlineData("optimistic switch", "stay off until the request is accepted")]
    [InlineData("wrong occurrence", "move the third queue occurrence")]
    [InlineData("stale copy", "copy the latest queue snapshot")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task SavedQueueEditingAndCopyMatchTheStoryboard(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new QueuePort();
            var router = new RequestDispatcher.Builder()
                .RegisterQuery<BrowseCatalog, CatalogPage>(port)
                .RegisterCommand<LoadPlaylistQueue, PlaybackState>(port)
                .RegisterCommand<SetQueueAutoSave, PlaybackState>(port)
                .RegisterCommand<EditQueue, PlaybackState>(port)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(port).Build();
            var services = new PresentationServices(router, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(SessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var queue = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture == "production" ? BindProduction(library, queue, draft) : BindMock(fixture, queue, draft);
            var window = new Window { Content = driver.Root, Width = 1060, Height = 670 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Check() => ObserveAsync(driver, port, queue, draft, client, headers, deadline, token);
                try
                {
                    if (rejection is null)
                        await Check();
                    else
                    {
                        var failure = await Assert.ThrowsAnyAsync<XunitException>(Check);
                        Assert.Contains(rejection, failure.Message, StringComparison.Ordinal);
                    }
                }
                finally
                {
                    port.AllowAutoSave.TrySetResult();
                    if (queue.SetAutoSaveCommand.ExecutionTask is { } pending)
                        await pending.WaitAsync(token);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Follows the Queue story and compares typed requests and visible state to independent expected values.</summary>
    private static async Task ObserveAsync(Driver driver, QueuePort port, QueueViewModel queue, PlaylistDraftViewModel draft,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsEnabled && node.IsVisible);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        Assert.False(driver.AutoSaveVisible());
        await driver.LoadSavedPlaylist(Click);
        await Assert.IsAssignableFrom<Task>(queue.LoadPlaylistCommand.ExecutionTask).WaitAsync(token);
        Assert.True(port.Load == new LoadPlaylistQueue(SessionId, Version.PlaylistId, Version.Revision),
            "Load must use the displayed saved playlist revision.");
        Assert.Contains("Evening Queue", driver.Caption(), StringComparison.Ordinal);
        Assert.True(driver.AutoSaveVisible());
        Assert.False(driver.AutoSaveChecked());
        Assert.Equal(Original.Select(entry => entry.EntryId), driver.EntryIds());

        await Click("SCR13.C03");
        await port.AutoSaveStarted.Task.WaitAsync(token);
        Assert.Equal(new SetQueueAutoSave(SessionId, true, 12), port.Toggle);
        Assert.True(!driver.AutoSaveChecked(), "The switch must stay off until the request is accepted.");
        Assert.True(driver.Waiting());
        port.AllowAutoSave.TrySetResult();
        await queue.SetAutoSaveCommand.ExecutionTask!.WaitAsync(token);
        Assert.True(driver.AutoSaveChecked());
        Assert.False(driver.Waiting());

        await driver.MoveThirdBeforeFirst().WaitAsync(token);
        Assert.True(Assert.Single(port.Edits) is { SessionId: var session, ExpectedQueueRevision: 12, ExpectedPlaylistRevision: 7,
                Edit: QueueEdit.Reorder reorder } && session == SessionId &&
            reorder.OrderedEntryIds.SequenceEqual([Original[2].EntryId, Original[0].EntryId, Original[1].EntryId]),
            "Reorder must move the third queue occurrence ahead of the first.");
        Assert.Equal([Original[2].EntryId, Original[0].EntryId, Original[1].EntryId], driver.EntryIds());
        Assert.Contains("Saved", driver.Status(), StringComparison.Ordinal);

        driver.SelectSecondOccurrence();
        await Click("SCR13.C02");
        await Assert.IsAssignableFrom<Task>(queue.RemoveCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(2, port.Edits.Count);
        Assert.True(port.Edits[1] is { ExpectedQueueRevision: 13, ExpectedPlaylistRevision: 8, Edit: QueueEdit.Remove remove } &&
            remove.EntryIds.SequenceEqual([Original[0].EntryId]));
        Assert.Equal([Original[2].EntryId, Original[1].EntryId], driver.EntryIds());

        await Click("Queue.SaveAsPlaylist");
        await Assert.IsAssignableFrom<Task>(draft.CreateFromQueueCommand.ExecutionTask ?? draft.NewCommand.ExecutionTask).WaitAsync(token);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.True(port.Copy?.Source is PlaylistDraftSource.QueueSnapshot { SessionId: var source, Revision: 14 } snapshot &&
            source == SessionId && snapshot.OrderedTrackIds.SequenceEqual([TrackA, TrackB]),
            "Save as playlist must copy the latest queue snapshot.");
        Assert.Equal([TrackA, TrackB], driver.DraftTrackIds());
    }

    /// <summary>Drives the actual Library and queue screens with no desktop keyboard or mouse input.</summary>
    /// <remarks>2026-11-26: Bind the mock-gated STB03 and STB04 observations to the production controls.</remarks>
    private static Driver BindProduction(LibraryViewModel library, QueueViewModel queue, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft, queue: queue);
        QueueView ActiveQueue()
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<QueueView>(), child => child.IsEffectivelyVisible);
        }
        T Find<T>(Control root, string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);
        ToggleSwitch Toggle() => Assert.Single(ActiveQueue().GetVisualDescendants().OfType<ToggleSwitch>(),
            control => AutomationProperties.GetName(control) == "Auto-save playlist");
        DataGrid Grid() => Find<DataGrid>(ActiveQueue(), "Queue.Order");
        IEnumerable<QueueView.QueueRow> Rows() => Grid().ItemsSource!.Cast<QueueView.QueueRow>();

        return new Driver(view, async click =>
        {
            await view.OpenAsync();
            await click($"Library.SavedPlaylist.{Version.PlaylistId:N}");
            await Assert.IsAssignableFrom<Task>(library.BrowseCommand.ExecutionTask);
            await click("Library.Queue.LoadSaved");
        }, () => Find<TextBlock>(ActiveQueue(), "Queue.Caption").Text!, () => Toggle().IsEffectivelyVisible,
            () => Toggle().IsChecked == true, () => ActiveQueue().Cursor?.ToString() == nameof(StandardCursorType.Wait),
            () => Rows().Select(row => row.Entry.EntryId), () => Find<TextBlock>(ActiveQueue(), "Queue.SaveStatus").Text!, async () =>
            {
                var create = Assert.IsAssignableFrom<Func<DataTransfer>>(ActiveQueue().CaptureEntry(Rows().ElementAt(2)));
                view.UpdateLayout();
                var target = Assert.Single(Grid().GetVisualDescendants().OfType<DataGridRow>(),
                    row => row.DataContext is QueueView.QueueRow line && line.Entry.EntryId == Original[0].EntryId);
                using var data = create();
                var drop = new DragEventArgs(DragDrop.DropEvent, data, target, new Point(2, 1), KeyModifiers.None);
                target.RaiseEvent(drop);
                Assert.Equal(DragDropEffects.Move, drop.DragEffects);
                await Assert.IsAssignableFrom<Task>(queue.ReorderCommand.ExecutionTask);
            }, () => Grid().SelectedItems.Add(Rows().ElementAt(1)), () =>
            {
                var order = Find<ListBox>(view, "Library.Playlist.Order");
                Assert.True(order.IsEffectivelyVisible);
                return order.ItemsSource!.Cast<LibraryView.PlaylistLine>().Select(row => row.Entry.TrackId);
            });
    }

    /// <summary>Models only the observable wireframe interactions with independently scripted commands.</summary>
    private static Driver BindMock(string fixture, QueueViewModel queue, PlaylistDraftViewModel draft)
    {
        Button ButtonFor(string id, IRelayCommand command, object? input = null)
        {
            var button = new Button { Content = id, Command = command, CommandParameter = input };
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }

        var load = ButtonFor("Library.Queue.LoadSaved", queue.LoadPlaylistCommand,
            fixture == "wrong version" ? Version with { Revision = 6 } : Version);
        var requested = false;
        var toggle = ButtonFor("SCR13.C03", queue.SetAutoSaveCommand, true);
        toggle.Click += (_, _) => requested = true;
        var remove = ButtonFor("SCR13.C02", queue.RemoveCommand);
        var copy = ButtonFor("Queue.SaveAsPlaylist", fixture == "stale copy"
            ? new AsyncRelayCommand(() => draft.NewCommand.ExecuteAsync(null)) : draft.CreateFromQueueCommand);
        queue.PropertyChanged += (_, _) => draft.CreateFromQueueCommand.NotifyCanExecuteChanged();
        return new(new StackPanel { Children = { load, toggle, remove, copy } }, click => click("Library.Queue.LoadSaved"),
            () => queue.Queue?.BackingPlaylistName ?? string.Empty, () => queue.Queue?.BackingPlaylist is not null,
            () => queue.Queue?.AutoSave == true || (fixture == "optimistic switch" && requested), () => queue.IsWriting,
            () => queue.Queue!.Entries.Select(entry => entry.EntryId), () => queue.Queue!.SaveStatus.ToString(),
            () => queue.ReorderCommand.ExecuteAsync(fixture == "wrong occurrence"
                ? [Original[1].EntryId, Original[0].EntryId, Original[2].EntryId]
                : [Original[2].EntryId, Original[0].EntryId, Original[1].EntryId]),
            () => remove.CommandParameter = ImmutableArray.Create(Original[0].EntryId),
            () => draft.Draft!.Entries.Select(entry => entry.TrackId));
    }

    /// <summary>Provides only the observations and gestures shared by the two screen fixtures.</summary>
    private sealed record Driver(Control Root, Func<Func<string, Task>, Task> LoadSavedPlaylist, Func<string> Caption,
        Func<bool> AutoSaveVisible, Func<bool> AutoSaveChecked, Func<bool> Waiting, Func<IEnumerable<Guid>> EntryIds,
        Func<string> Status, Func<Task> MoveThirdBeforeFirst, Action SelectSecondOccurrence, Func<IEnumerable<Guid>> DraftTrackIds);

    /// <summary>Supplies exact queue revisions and accepted results for independent UI binding tests.</summary>
    private sealed class QueuePort : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<LoadPlaylistQueue, PlaybackState>,
        ICommandHandler<SetQueueAutoSave, PlaybackState>, ICommandHandler<EditQueue, PlaybackState>, ICommandHandler<CreatePlaylistDraft, PlaylistDraft>
    {
        internal LoadPlaylistQueue? Load { get; private set; }
        internal SetQueueAutoSave? Toggle { get; private set; }
        internal List<EditQueue> Edits { get; } = [];
        internal CreatePlaylistDraft? Copy { get; private set; }
        internal TaskCompletionSource AutoSaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowAutoSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private QueueSnapshot queue = new(12, Original, false, Version) { BackingPlaylistName = "Evening Queue" };

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            ImmutableArray<CatalogRow> rows = query.Category == CatalogCategory.Playlists
                ? [new CatalogRow(Version.PlaylistId, "Evening Queue", [TrackA, TrackB, TrackA]) { SavedPlaylist = Version }]
                : [new(TrackA, "Harbor Lights", [TrackA]), new(TrackB, "Night Crossing", [TrackB])];
            return Success(new CatalogPage(query.Category, query.Filter, query.Sort, 33, rows));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(LoadPlaylistQueue command, CommandContext context, CancellationToken token)
        {
            Load = command;
            return Success(new PlaybackState(SessionId, 20, queue, PlaybackCapabilities.Transport, TransportStatus.Stopped));
        }

        public async Task<Outcome<PlaybackState>> HandleAsync(SetQueueAutoSave command, CommandContext context, CancellationToken token)
        {
            Toggle = command;
            AutoSaveStarted.TrySetResult();
            await AllowAutoSave.Task.WaitAsync(token);
            queue = queue with { AutoSave = command.Enabled };
            return await Success(new PlaybackState(SessionId, 21, queue, PlaybackCapabilities.Transport, TransportStatus.Stopped));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(EditQueue command, CommandContext context, CancellationToken token)
        {
            Edits.Add(command);
            var revision = Version.Revision + Edits.Count;
            ImmutableArray<QueueEntry> ordered = command.Edit switch
            {
                QueueEdit.Reorder order => [.. order.OrderedEntryIds.Select(id => Original.Single(entry => entry.EntryId == id))],
                QueueEdit.Remove remove => [.. queue.Entries.Where(entry => !remove.EntryIds.Contains(entry.EntryId))],
                _ => throw new InvalidOperationException("Unexpected queue edit.")
            };
            queue = queue with { QueueRevision = 12 + Edits.Count, Entries = ordered, BackingPlaylist = Version with { Revision = revision },
                SaveStatus = QueueSaveStatus.Saved, SaveReceipt = new PlaylistSavedReceipt(Guid.Empty, Version.PlaylistId, revision) };
            return Success(new PlaybackState(SessionId, 21 + Edits.Count, queue, PlaybackCapabilities.Transport, TransportStatus.Stopped));
        }

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token)
        {
            Copy = command;
            return Success(new PlaylistDraft(Guid.NewGuid(), 1, string.Empty,
                [.. queue.Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId))], null));
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
