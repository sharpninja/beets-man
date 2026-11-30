using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the Library batch UI, its complete change list, and the approval boundary.</summary>
/// <remarks>2026-11-26: Cover FR-LIBRARY-002#ac-batch-local, ac-batch-review, ac-batch-commit, ac-batch-revert and ac-batch-toggle-off.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibraryBatchScreenTests
{
    private static readonly Guid Library = Guid.Parse("bd010000-0000-0000-0000-000000000001");
    private static readonly Guid Batch = Guid.Parse("bd010000-0000-0000-0000-000000000002");
    private static readonly Guid Track = Guid.Parse("bd010000-0000-0000-0000-000000000003");
    private static readonly Guid ReviewId = Guid.Parse("bd010000-0000-0000-0000-000000000004");

    /// <summary>Proves that batch changes stay pending until explicit commit or revert.</summary>
    /// <remarks>2026-11-26: Discriminate missing changes, unintended approval, and wrong toggle-off intent in the batch UI mock gate.</remarks>
    /// <remarks>2026-11-27: Synchronize the deliberate auto-approval fixture with its recorded commit for FR-LIBRARY-002#ac-batch-commit.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("missing row", "show every pending change")]
    [InlineData("auto approve", "only explicit Commit can approve")]
    [InlineData("keep mode", "resolve the review and turn batch mode off")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task ReviewListsEveryChangeAndRequiresExplicitResolution(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new BatchPort();
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<GetLibraryBatchMode, LibraryBatchMode>(port)
                .RegisterQuery<GetLibraryBatchReview, LibraryBatchReview>(port)
                .RegisterCommand<SetLibraryBatchMode, LibraryBatchMode>(port)
                .RegisterCommand<CommitLibraryBatch, LibraryBatchCommitReceipt>(port)
                .RegisterCommand<RevertLibraryBatch, LibraryBatchMode>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var model = new LibraryBatchViewModel(services, Guid.NewGuid(), Library);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture == "production" ? BindProduction(model, library, draft) : BindMock(model, fixture);
            await model.LoadCommand.ExecuteAsync(null);
            var window = new Window { Width = 1070, Height = 660, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var injectedApproval = fixture == "auto approve" ? port.CommitStarted.Task : null;
                Task Verify() => ObserveAsync(driver, model, port, client, headers, deadline, injectedApproval, token);
                try
                {
                    if (rejection is null)
                        await Verify();
                    else
                    {
                        var failed = await Assert.ThrowsAnyAsync<XunitException>(Verify);
                        Assert.Contains(rejection, failed.Message, StringComparison.Ordinal);
                    }
                }
                finally
                {
                    port.Release.TrySetResult();
                    if (model.CommitCommand.ExecutionTask is { } commit)
                        await commit.WaitAsync(token);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Checks the same command requests and visible state for mock and production views.</summary>
    private static async Task ObserveAsync(Driver driver, LibraryBatchViewModel model, BatchPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, Task? injectedApproval, CancellationToken token)
    {
        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var node = Assert.Single(tree.Nodes.Where(node => node.IsEnabled && node.IsVisible).Select(node => (node.AutomationId, node.Id)),
                entry => entry.AutomationId == id);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        Assert.False(driver.IsOn());
        await Click("Library.Batch.Toggle");
        await Assert.IsAssignableFrom<Task>(model.SetModeCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new SetLibraryBatchMode(true, 0), Assert.Single(port.Toggles));
        Assert.True(driver.IsOn());
        port.Stage(model);
        await Click("Library.Batch.Review");
        await Assert.IsAssignableFrom<Task>(model.OpenReviewCommand.ExecutionTask).WaitAsync(token);
        if (injectedApproval is not null)
            await injectedApproval.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(port.Commits.Count == 0, "Opening the dialog must leave changes pending so only explicit Commit can approve them.");
        Assert.True(driver.DialogOpen());
        var displayed = driver.Changes().ToArray();
        Assert.True(displayed.Length == 5, "The dialog must show every pending change.");
        Assert.Contains("Jazz", displayed[0], StringComparison.Ordinal);
        Assert.Contains("Rock", displayed[0], StringComparison.Ordinal);
        Assert.Contains("new-album.flac", displayed[1], StringComparison.Ordinal);
        Assert.Contains("Old/Harbor.flac", displayed[2], StringComparison.Ordinal);
        Assert.Contains("New/Harbor.flac", displayed[2], StringComparison.Ordinal);
        Assert.Contains("Delete audio", displayed[3], StringComparison.Ordinal);
        Assert.Contains("Old/Expired.flac", displayed[3], StringComparison.Ordinal);
        Assert.Contains("Evening Set", displayed[4], StringComparison.Ordinal);
        Assert.Contains("2 tracks", displayed[4], StringComparison.Ordinal);
        await Click("Library.Batch.Cancel");
        Assert.False(driver.DialogOpen());
        Assert.True(driver.IsOn());
        Assert.Equal(5, model.Mode?.ChangeCount);
        Assert.Empty(port.Commits);
        Assert.Empty(port.Reverts);

        await Click("Library.Batch.Toggle");
        await Assert.IsAssignableFrom<Task>(model.OpenReviewCommand.ExecutionTask).WaitAsync(token);
        Assert.True(driver.DialogOpen());
        Assert.True(driver.IsOn());
        Assert.Single(port.Toggles);
        var reviewed = model.Review!;
        await Click("Library.Batch.Commit");
        await port.CommitStarted.Task.WaitAsync(token);
        Assert.True(Assert.Single(port.Commits) == new CommitLibraryBatch(new(reviewed.Version, ReviewId), false),
            "Commit must resolve the review and turn batch mode off.");
        Assert.True(driver.Waiting());
        Assert.True(driver.DialogOpen());
        port.Release.TrySetResult();
        await model.CommitCommand.ExecutionTask!.WaitAsync(token);
        Assert.False(driver.Waiting());
        Assert.False(driver.DialogOpen());
        Assert.False(driver.IsOn());

        await Click("Library.Batch.Toggle");
        await model.SetModeCommand.ExecutionTask!.WaitAsync(token);
        port.Stage(model);
        await Click("Library.Batch.Toggle");
        await model.OpenReviewCommand.ExecutionTask!.WaitAsync(token);
        var reverted = model.Review!.Version;
        await Click("Library.Batch.Revert");
        await Assert.IsAssignableFrom<Task>(model.RevertCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(new RevertLibraryBatch(reverted, false), Assert.Single(port.Reverts));
        Assert.Single(port.Commits);
        Assert.False(driver.IsOn());
        Assert.False(driver.DialogOpen());
        Assert.Equal(0, model.Mode?.ChangeCount);
    }

    /// <summary>Binds the same assertions to the production Library toggle and dialog.</summary>
    /// <remarks>2026-11-26: Verify visible review, dismissal and blocking without OS keyboard or mouse input.</remarks>
    private static Driver BindProduction(LibraryBatchViewModel model, LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft, batch: model);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);
        }
        Border Dialog() => Find<Border>("Library.Batch.Dialog");
        return new Driver(view, () => Find<ToggleSwitch>("Library.Batch.Toggle").IsChecked == true, () => Dialog().IsEffectivelyVisible,
            () => Dialog().Cursor?.ToString() == nameof(StandardCursorType.Wait),
            () => Find<StackPanel>("Library.Batch.Changes").Children.Cast<Border>().Select(row => Assert.IsType<TextBlock>(row.Child).Text!));
    }

    /// <summary>Supplies a standalone mock driver with deliberately varied presentation and interactions.</summary>
    private static Driver BindMock(LibraryBatchViewModel model, string fixture)
    {
        bool showing = false;
        bool keep = true;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LibraryBatchViewModel.Mode) && model.Mode is { ChangeCount: 0 })
                showing = false;
        };
        Button Action(string id, Func<Task> action)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await action();
            return button;
        }
        async Task Review(bool keepEnabled)
        {
            keep = keepEnabled;
            showing = true;
            await model.OpenReviewCommand.ExecuteAsync(null);
            if (fixture == "auto approve" && keepEnabled)
                await model.CommitCommand.ExecuteAsync(true);
        }
        var root = new StackPanel
        {
            Children =
            {
                Action("Library.Batch.Toggle", () => model.Mode is { IsEnabled: true, ChangeCount: > 0 } ? Review(false) :
                    model.SetModeCommand.ExecuteAsync(model.Mode?.IsEnabled != true)),
                Action("Library.Batch.Review", () => Review(true)),
                Action("Library.Batch.Cancel", () => { showing = false; return Task.CompletedTask; }),
                Action("Library.Batch.Commit", () => model.CommitCommand.ExecuteAsync(fixture == "keep mode" || keep)),
                Action("Library.Batch.Revert", () => model.RevertCommand.ExecuteAsync(keep))
            }
        };
        return new(root, () => model.Mode?.IsEnabled == true, () => showing, () => model.IsInteractionBlocked,
            () => fixture == "missing row" ? ExpectedChanges[..4] : ExpectedChanges);
    }

    private static readonly string[] ExpectedChanges =
        ["genre from Jazz to Rock", "new-album.flac", "Old/Harbor.flac to New/Harbor.flac", "Delete audio Old/Expired.flac", "Evening Set (2 tracks)"];

    /// <summary>Probes the same values and state in either independently driven presentation.</summary>
    private sealed record Driver(Control Root, Func<bool> IsOn, Func<bool> DialogOpen, Func<bool> Waiting, Func<IEnumerable<string>> Changes);

    /// <summary>Returns a known ordered batch and enforces the real boundary of the operator's choice.</summary>
    private sealed class BatchPort : IQueryHandler<GetLibraryBatchMode, LibraryBatchMode>, IQueryHandler<GetLibraryBatchReview, LibraryBatchReview>,
        ICommandHandler<SetLibraryBatchMode, LibraryBatchMode>, ICommandHandler<CommitLibraryBatch, LibraryBatchCommitReceipt>,
        ICommandHandler<RevertLibraryBatch, LibraryBatchMode>
    {
        private LibraryBatchMode mode = new(Library, null, 0, 0, false);
        private LibraryBatchReview? review;
        internal List<SetLibraryBatchMode> Toggles { get; } = [];
        internal List<CommitLibraryBatch> Commits { get; } = [];
        internal List<RevertLibraryBatch> Reverts { get; } = [];
        internal TaskCompletionSource CommitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Stage(LibraryBatchViewModel model)
        {
            var removal = new RemovalPlan(Guid.NewGuid(), Library, 11, RemovalMode.CatalogAndAudio, [Track], ["Old/Expired.flac"]);
            var originals = ImmutableSortedDictionary<string, string>.Empty.Add("genre", "Jazz");
            LibraryBatchChange[] changes =
            [
                new LibraryBatchChange.TrackTags(Track, 11, originals, ImmutableSortedDictionary<string, string?>.Empty.Add("genre", "Rock")),
                new LibraryBatchChange.Import([new(Guid.NewGuid(), "new-album.flac", 2048, new string('A', 64))]),
                new LibraryBatchChange.Organize(new(Guid.NewGuid(), Library, 11, [new("Old/Harbor.flac", "New/Harbor.flac", Track)], [Track])),
                new LibraryBatchChange.Remove(removal, new(removal.PlanId, removal.Mode)),
                new LibraryBatchChange.Playlist(Guid.NewGuid(), 3, null, "Evening Set", [new(Guid.NewGuid(), Track), new(Guid.NewGuid(), Track)])
            ];
            var entries = changes.Select((change, index) => new LibraryBatchEntry(Guid.NewGuid(), index + 1, change)).ToImmutableArray();
            foreach (var entry in entries)
            {
                mode = mode with { Revision = mode.Revision + 1, ChangeCount = entry.Position };
                model.ReceiveStage(new LibraryBatchStageReceipt(entry.OperationId, new(mode.BatchId!.Value, mode.Revision), entry.Position));
            }
            review = new(new(mode.BatchId!.Value, mode.Revision), ReviewId, entries);
        }

        public Task<Outcome<LibraryBatchMode>> HandleAsync(GetLibraryBatchMode query, RequestContext context, CancellationToken token) => Success(mode);
        public Task<Outcome<LibraryBatchReview>> HandleAsync(GetLibraryBatchReview query, RequestContext context, CancellationToken token) => Success(review!);

        public Task<Outcome<LibraryBatchMode>> HandleAsync(SetLibraryBatchMode command, CommandContext context, CancellationToken token)
        {
            Toggles.Add(command);
            mode = new(Library, command.Enabled ? Batch : null, mode.Revision + 1, 0, false);
            return Success(mode);
        }

        public async Task<Outcome<LibraryBatchCommitReceipt>> HandleAsync(CommitLibraryBatch command, CommandContext context, CancellationToken token)
        {
            Commits.Add(command);
            CommitStarted.TrySetResult();
            await Release.Task.WaitAsync(token);
            mode = new(Library, command.KeepModeEnabled ? Guid.NewGuid() : null, command.Approval.Version.Revision + 1, 0, false);
            return new Outcome<LibraryBatchCommitReceipt>.Success(new(Library, command.Approval.Version, context.OperationId, 101));
        }

        public Task<Outcome<LibraryBatchMode>> HandleAsync(RevertLibraryBatch command, CommandContext context, CancellationToken token)
        {
            Reverts.Add(command);
            mode = new(Library, command.KeepModeEnabled ? Guid.NewGuid() : null, command.Version.Revision + 1, 0, false);
            return Success(mode);
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
