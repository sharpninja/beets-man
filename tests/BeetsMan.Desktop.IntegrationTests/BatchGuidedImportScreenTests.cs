using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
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

/// <summary>Verifies the explicit album selection and resume route for an already approved batch.</summary>
/// <remarks>2026-11-26: Cover FR-BEETS-001#ac-import and FR-LIBRARY-002#ac-batch-commit at the batch review controls.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class BatchGuidedImportScreenTests
{
    private static readonly Guid LibraryId = Guid.Parse("bd020000-0000-0000-0000-000000000001");
    private static readonly LibraryBatchVersion Version = new(Guid.Parse("bd020000-0000-0000-0000-000000000002"), 9);
    private static readonly Guid Approval = Guid.Parse("bd020000-0000-0000-0000-000000000003");
    private static readonly Guid Entry = Guid.Parse("bd020000-0000-0000-0000-000000000004");
    private static readonly Guid Item = Guid.Parse("bd020000-0000-0000-0000-000000000005");
    private static readonly Guid Match = Guid.Parse("bd020000-0000-0000-0000-000000000006");
    private static readonly Guid Unusable = Guid.Parse("bd020000-0000-0000-0000-000000000007");

    /// <summary>Matches the original approved entry and blocks resumption until its visible choices are resolved.</summary>
    /// <remarks>2026-11-26: Validate the mock assertions against a wrong choice and an early resume affordance.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("early resume", "require a recorded import choice")]
    [InlineData("wrong choice", "send the selected match for the displayed entry")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task GuidedDecisionResumesTheOriginalBatch(string fixture, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new ImportPort();
            var router = new RequestDispatcher.Builder()
                .RegisterQuery<GetLibraryBatchMode, LibraryBatchMode>(port)
                .RegisterQuery<GetLibraryBatchReview, LibraryBatchReview>(port)
                .RegisterQuery<GetLibraryBatchImportReviews, LibraryBatchImportReviews>(port)
                .RegisterCommand<ChooseLibraryBatchImportAction, LibraryBatchImportChoiceReceipt>(port)
                .RegisterCommand<ResumeLibraryBatchCommit, LibraryBatchCommitReceipt>(port).Build();
            var services = new PresentationServices(router, new AvaloniaUiScheduler());
            using var model = new LibraryBatchViewModel(services, Guid.NewGuid(), LibraryId);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var driver = fixture == "production" ? BindProduction(model, library, draft) : BindMock(model, fixture);
            await model.LoadCommand.ExecuteAsync(null);
            var window = new Window { Content = driver.Root, Width = 1080, Height = 650 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Check() => ObserveAsync(driver, model, port, client, headers, deadline, token);
                if (rejected is null)
                    await Check();
                else
                {
                    var error = await Assert.ThrowsAnyAsync<XunitException>(Check);
                    Assert.Contains(rejected, error.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Reads accepted import choices and action availability from the production Library review controls.</summary>
    /// <remarks>2026-11-26: Bind the FR-BEETS-001#ac-import mock-gated assertions to the actual batch dialog.</remarks>
    private static Driver BindProduction(LibraryBatchViewModel model, LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft, batch: model);
        T Find<T>(string id) where T : Control
        {
            view.UpdateLayout();
            return Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);
        }
        return new(view, () => Find<Border>("Library.Batch.Dialog").IsEffectivelyVisible,
            () => Find<Button>("Library.Batch.Resume").IsEffectivelyEnabled,
            () => Find<Button>($"Library.Batch.Import.1.Match.{Unusable:N}").IsEffectivelyEnabled,
            () => string.Join(" | ", Find<StackPanel>("Library.Batch.Imports").GetVisualDescendants().OfType<TextBlock>()
                .Where(control => control.IsEffectivelyVisible).Select(control => control.Text)));
    }

    /// <summary>Checks the independent request and receipt from the same user actions in either binding.</summary>
    private static async Task ObserveAsync(Driver driver, LibraryBatchViewModel model, ImportPort port,
        RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var node = Assert.Single(tree.Nodes.Where(node => node.IsVisible && node.IsEnabled).Select(node => (node.AutomationId, node.Id)),
                entry => entry.AutomationId == id);
            var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(reply.Succeeded, reply.Message);
        }
        await Click("Library.Batch.Review");
        await Assert.IsAssignableFrom<Task>(model.OpenReviewCommand.ExecutionTask).WaitAsync(token);
        await Click("Library.Batch.ImportChoices");
        await Assert.IsAssignableFrom<Task>(model.OpenImportReviewsCommand.ExecutionTask).WaitAsync(token);
        Assert.Contains("New Album.flac", driver.Displayed(), StringComparison.Ordinal);
        Assert.Contains("Daylight release", driver.Displayed(), StringComparison.Ordinal);
        Assert.Contains("Original song", driver.Displayed(), StringComparison.Ordinal);
        Assert.Contains("Daylight song", driver.Displayed(), StringComparison.Ordinal);
        Assert.False(driver.UnusableMatchEnabled());
        Assert.True(!driver.ResumeEnabled(), "Resuming must require a recorded import choice.");
        Assert.Equal(0, port.Resumptions);
        Assert.Null(port.Choice);

        await Click($"Library.Batch.Import.1.Match.{Match:N}");
        await Assert.IsAssignableFrom<Task>(model.UseMatchCommand.ExecutionTask ?? model.KeepTagsCommand.ExecutionTask).WaitAsync(token);
        Assert.True(port.Choice == new ChooseLibraryBatchImportAction(Version, 1, Entry, Item, 4, new ImportAction.UseMatch(Match)),
            "The dialog must send the selected match for the displayed entry and revision.");
        Assert.IsType<ImportAction.UseMatch>(model.ImportReviews!.Entries.Single().Action);
        Assert.Contains("Selected match", driver.Displayed(), StringComparison.Ordinal);
        Assert.True(driver.ResumeEnabled());
        await Click("Library.Batch.Resume");
        await Assert.IsAssignableFrom<Task>(model.ResumeCommitCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal(1, port.Resumptions);
        Assert.Equal(Approval, model.LastCommit?.OperationId);
        Assert.False(driver.DialogOpened());
    }

    /// <summary>Models the expected guided import interactions without instantiating production controls.</summary>
    private static Driver BindMock(LibraryBatchViewModel model, string fixture)
    {
        Button Action(string id, Func<Task> action)
        {
            var button = new Button { Content = id };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) => await action();
            return button;
        }
        var opened = false;
        var review = Action("Library.Batch.Review", () => { opened = true; return model.OpenReviewCommand.ExecuteAsync(null); });
        var imports = Action("Library.Batch.ImportChoices", () => model.OpenImportReviewsCommand.ExecuteAsync(null));
        var confirm = Action($"Library.Batch.Import.1.Match.{Match:N}", () => fixture == "wrong choice"
            ? model.KeepTagsCommand.ExecuteAsync(1) : model.UseMatchCommand.ExecuteAsync(new(1, Match)));
        var resume = Action("Library.Batch.Resume", () => model.ResumeCommitCommand.ExecuteAsync(null));
        return new(new StackPanel { Children = { review, imports, confirm, resume } }, () => opened && model.Mode?.ChangeCount > 0,
            () => fixture == "early resume" || model.ImportReviews?.Entries[0].Action is not null, () => false,
            () => "New Album.flac | Daylight release | Original song | Daylight song" +
                (model.ImportReviews?.Entries[0].Action is ImportAction.UseMatch ? " | Selected match" : string.Empty));
    }

    /// <summary>Answers observable dialog queries in the mock and production driver.</summary>
    private sealed record Driver(Control Root, Func<bool> DialogOpened, Func<bool> ResumeEnabled, Func<bool> UnusableMatchEnabled, Func<string> Displayed);

    /// <summary>Returns independent approval, import choice and resume receipts for the original batch.</summary>
    private sealed class ImportPort : IQueryHandler<GetLibraryBatchMode, LibraryBatchMode>, IQueryHandler<GetLibraryBatchReview, LibraryBatchReview>,
        IQueryHandler<GetLibraryBatchImportReviews, LibraryBatchImportReviews>, ICommandHandler<ChooseLibraryBatchImportAction, LibraryBatchImportChoiceReceipt>,
        ICommandHandler<ResumeLibraryBatchCommit, LibraryBatchCommitReceipt>
    {
        private static readonly LibraryBatchImportFile File = new(Guid.Parse("bd020000-0000-0000-0000-000000000008"), "New Album.flac", 200, new string('B', 64));
        private static readonly ImportReviewItem Album = new(Item,
            [new(Match, "Daylight release", "Night Sky", new("2020", "US", 1, true, [new(0, "Original song", "Daylight song")])),
             new(Unusable, "Incomplete release", "Night Sky", new("1995", "GB", 4, false, []))], [File.Name]);
        internal ChooseLibraryBatchImportAction? Choice { get; private set; }
        internal int Resumptions { get; private set; }

        public Task<Outcome<LibraryBatchMode>> HandleAsync(GetLibraryBatchMode query, RequestContext context, CancellationToken token) =>
            Success(Resumptions == 0 ? new LibraryBatchMode(LibraryId, Version.BatchId, Version.Revision, 1, true) :
                new LibraryBatchMode(LibraryId, null, Version.Revision + 1, 0, false));

        public Task<Outcome<LibraryBatchReview>> HandleAsync(GetLibraryBatchReview query, RequestContext context, CancellationToken token) =>
            Success(new LibraryBatchReview(Version, Guid.Parse("bd020000-0000-0000-0000-000000000009"), [new(Entry, 1, new LibraryBatchChange.Import([File]))]));

        public Task<Outcome<LibraryBatchImportReviews>> HandleAsync(GetLibraryBatchImportReviews query, RequestContext context, CancellationToken token) =>
            Success(new LibraryBatchImportReviews(Version, Approval, [new(1, Entry, 4, Album, null)]));

        public Task<Outcome<LibraryBatchImportChoiceReceipt>> HandleAsync(ChooseLibraryBatchImportAction command, CommandContext context, CancellationToken token)
        {
            Choice = command;
            return Success(new LibraryBatchImportChoiceReceipt(Version, Approval, 1, Entry, context.OperationId, 5, command.Action));
        }

        public Task<Outcome<LibraryBatchCommitReceipt>> HandleAsync(ResumeLibraryBatchCommit command, CommandContext context, CancellationToken token)
        {
            Resumptions++;
            return Success(new LibraryBatchCommitReceipt(LibraryId, Version, Approval, 77));
        }

        private static Task<Outcome<T>> Success<T>(T result) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(result));
    }
}
