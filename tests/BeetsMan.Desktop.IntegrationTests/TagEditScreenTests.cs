using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the approved STB08 tag draft and its exact publication or local stage.</summary>
/// <remarks>2026-11-26: Prove SCR39 under FR-BEETS-001#ac-edit, ac-recover and FR-LIBRARY-002#ac-batch-local.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class TagEditScreenTests
{
    private static readonly Guid Library = Guid.Parse("88390000-0000-0000-0000-000000000001");
    private static readonly Guid Track = Guid.Parse("88390000-0000-0000-0000-000000000002");
    private static readonly Guid Other = Guid.Parse("88390000-0000-0000-0000-000000000003");
    private static readonly Guid Job = Guid.Parse("88390000-0000-0000-0000-000000000004");
    private static readonly Guid Batch = Guid.Parse("88390000-0000-0000-0000-000000000005");
    private const long OriginalRevision = 184;
    private const long PublishedRevision = 185;
    private static readonly ImmutableDictionary<string, string> Tags = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["title"] = "Harbor Lights", ["artist"] = "Lena Vale", ["albumartist"] = "Lena Vale",
        ["album"] = "Northern Lines", ["year"] = "2023", ["disc"] = "1", ["track"] = "1", ["genre"] = "Ambient"
    }.ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>Verifies that acknowledged tag edits respect the editor lifetime during overlay close.</summary>
    /// <remarks>2026-12-28: Fence obsolete close continuations for FR-BEETS-001#ac-edit and FR-LIBRARY-002#ac-batch-local.</remarks>
    [Theory]
    [InlineData("batch", false, "correct", null)]
    [InlineData("batch", true, "correct", null)]
    [InlineData("publish", true, "correct", null)]
    [InlineData("publish", false, "correct", null)]
    [InlineData("batch", true, "stale reset", "the retired draft must remain untouched")]
    [InlineData("publish", true, "stale follow", "job follow-up must belong to a live editor")]
    [InlineData("batch", false, "missing reset", "the live draft must be cleared")]
    [InlineData("batch", false, "production", null)]
    [InlineData("batch", true, "production", null)]
    [InlineData("publish", true, "production", null)]
    [InlineData("publish", false, "production", null)]
    [Trait("Category", "Integration")]
    public async Task AcceptedSaveHonorsEditorLifetime(string branch, bool retireOnClose, string binding, string? rejected)
    {
        var observation = binding == "production"
            ? await ProductionSaveCloseAsync(branch, retireOnClose)
            : await MockSaveCloseAsync(branch, retireOnClose, binding);
        void Check()
        {
            Assert.True(observation.Closed, "The acknowledged save must close its dialog.");
            Assert.True(observation.DraftCleared != retireOnClose, retireOnClose
                ? "After close the retired draft must remain untouched."
                : "After close the live draft must be cleared.");
            Assert.True(observation.FollowUps == (branch == "publish" && !retireOnClose ? 1 : 0),
                "Host job follow-up must belong to a live editor and an acknowledged host job.");
        }

        if (rejected is null)
            Check();
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(Check).Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Models an acknowledged save that can lose its owner while the close operation completes.</summary>
    /// <remarks>2026-12-28: Supply correct outcomes and stale-continuation controls for FR-BEETS-001#ac-edit.</remarks>
    private static async Task<SaveCloseObservation> MockSaveCloseAsync(string branch, bool retireOnClose, string binding)
    {
        var open = true;
        var active = true;
        var draft = Tags;
        var jobs = new List<Guid>();

        async Task CloseAsync()
        {
            await Task.Yield();
            open = false;
            active = !retireOnClose;
        }

        await CloseAsync();
        if (binding == "stale reset" || (active && binding != "missing reset"))
            draft = draft.Clear();
        if (branch == "publish" && (active || binding == "stale follow"))
            jobs.Add(Job);
        return new(!open, draft.IsEmpty, jobs.Count);
    }

    /// <summary>Retires the actual editor during close acknowledgment and observes the save task through completion.</summary>
    /// <remarks>2026-12-28: Bind the lifetime assertions to the production panel for FR-BEETS-001#ac-edit and FR-LIBRARY-002#ac-batch-local.</remarks>
    private static Task<SaveCloseObservation> ProductionSaveCloseAsync(string branch, bool retireOnClose)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        return session.Dispatch<SaveCloseObservation>(async () =>
        {
            var port = new TagsPort(branch);
            var windowId = Guid.NewGuid();
            var ownerId = Guid.NewGuid();
            var overlay = new OverlayState(Guid.NewGuid(), ownerId, new OverlayIntent.EditTags(Track));
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal,
                Guid.NewGuid(), [overlay]);
            var routes = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder()
                .RegisterQuery<GetTrackTags, TrackTagSnapshot>(port)
                .RegisterCommand<EditTrackTags, LibraryJobReceipt>(port));
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, windowId, initial);
            using var tags = new TagEditViewModel(services, ownerId, Library);
            var jobs = new List<Guid>();
            var editor = new TagEditPanel(tags, shell, (receipt, _, _) =>
            {
                jobs.Add(receipt.JobId);
                return Task.CompletedTask;
            });
            var window = new Window { Content = editor.Dialog };
            window.Show();
            try
            {
                shell.PropertyChanged += (_, args) =>
                {
                    if (retireOnClose && args.PropertyName == nameof(ShellViewModel.State) && shell.State is { Overlays.IsEmpty: true })
                        tags.Dispose();
                };
                await tags.OpenCommand.ExecuteAsync(Track);
                tags.Changes = tags.Changes.Add("genre", "Downtempo");
                port.Accept.TrySetResult(true);
                await editor.SaveAsync();
                Assert.Single(port.Writes);
                return new SaveCloseObservation(shell.State is { Overlays.IsEmpty: true }, tags.Track is null && tags.Changes.IsEmpty, jobs.Count);
            }
            finally
            {
                window.Close();
            }
        }, token);
    }

    /// <summary>Describes what the tag editor did after the host or local batch acknowledged a save.</summary>
    /// <remarks>2026-12-28: Share verification of close, draft and job outcomes for FR-BEETS-001#ac-edit.</remarks>
    private sealed record SaveCloseObservation(bool Closed, bool DraftCleared, int FollowUps);

    /// <summary>Proves the eight fields, exact revision and patch, cancellation, local staging and host publication.</summary>
    [Theory]
    [InlineData("publish", "correct", null)]
    [InlineData("cancel", "correct", null)]
    [InlineData("conflict", "correct", null)]
    [InlineData("batch", "correct", null)]
    [InlineData("retry", "correct", null)]
    [InlineData("publish", "wrong track", "selected track must be loaded")]
    [InlineData("publish", "wrong revision", "only the change at the displayed revision")]
    [InlineData("publish", "early publication", "accepted job must await publication")]
    [InlineData("batch", "stage as host job", "a local stage must stay in Library")]
    [InlineData("retry", "new retry identity", "retry must use the original operation")]
    [InlineData("publish", "production", null)]
    [InlineData("cancel", "production", null)]
    [InlineData("conflict", "production", null)]
    [InlineData("batch", "production", null)]
    [InlineData("retry", "production", null)]
    [Trait("Category", "Integration")]
    public async Task EditTagsRetainsThePinnedTrackAndShowsAcknowledgedOutcome(string branch, string binding, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new TagsPort(branch);
            var windowId = Guid.NewGuid();
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new ShellHandlers(initial, null).Register(ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port)
                .RegisterQuery<GetHostLibraryState, HostLibraryState>(port)
                .RegisterQuery<ListLibraryJobs, LibraryJobsPage>(port)
                .RegisterQuery<GetTrackTags, TrackTagSnapshot>(port)
                .RegisterCommand<EditTrackTags, LibraryJobReceipt>(port)
                .RegisterQuery<GetLibraryJob, LibraryJobStatus>(port));
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            using var host = new HostLibraryViewModel(services, Guid.NewGuid(), Library);
            using var tags = new TagEditViewModel(services, Guid.NewGuid(), Library);
            using var shell = new ShellViewModel(services, windowId, initial);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            var production = binding == "production";
            var root = production ? new LibraryView(library, draft, shell: shell, player: player, hasHost: true, importHost: host, tagEditor: tags) :
                MockEditor(port, binding, token);
            var window = new Window { Content = root, Width = 1140, Height = 720 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(tree.Nodes.Where(item => item.AutomationId == id)
                        .Select(item => new { item.Id, item.IsVisible, item.IsEnabled }));
                    Assert.True(node.IsVisible && node.IsEnabled, $"{id} must be visible and enabled.");
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                }

                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Settle(Func<bool> state)
                {
                    for (var attempt = 0; attempt < 130 && !state(); attempt++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(state(), "The tag screen did not reach the expected state.");
                }

                async Task Check()
                {
                    if (production)
                    {
                        await library.BrowseCommand.ExecuteAsync(new(CatalogCategory.Tracks, new(), new(CatalogSortKey.TrackNumber)));
                        window.UpdateLayout();
                        Assert.False(Find<Button>("Library.EditTags").IsEnabled);
                        Find<DataGrid>("Library.Details").SelectedIndex = 0;
                    }
                    await Click("Library.EditTags");
                    var genre = Find<TextBox>("TagEdit.genre");
                    var editor = Find<Border>("TagEdit.Dialog");
                    var summary = Find<TextBlock>("TagEdit.Revision");
                    var feedback = Find<TextBlock>("TagEdit.Feedback");
                    var phase = Find<TextBlock>("Library.Jobs.Phase");
                    var detail = Find<TextBlock>("Library.Jobs.Details");
                    var save = Find<Button>("SCR39.C01");
                    await Settle(() => genre.Text == "Ambient");
                    Assert.True(port.Reads.SequenceEqual([Track]), "The selected track must be loaded before editing.");
                    foreach (var (key, value) in Tags)
                        Assert.Equal(value, Find<TextBox>("TagEdit." + key).Text);
                    Assert.Contains("184", summary.Text, StringComparison.Ordinal);
                    Assert.False(save.IsEnabled);
                    Assert.Empty(port.Writes);
                    if (production && branch == "publish")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "tag-edit-baseline.png");
                    genre.Text = "Downtempo";
                    await Settle(() => save.IsEnabled);
                    Assert.Contains("184", summary.Text, StringComparison.Ordinal);
                    Assert.Empty(port.Writes);
                    if (production && branch == "publish")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "tag-edit-draft.png");
                    if (branch == "cancel")
                    {
                        await Click("SCR39.C02");
                        await Settle(() => !editor.IsVisible);
                        Assert.Empty(port.Writes);
                        await Click("Library.EditTags");
                        await Settle(() => genre.Text == "Ambient");
                        Assert.False(save.IsEnabled);
                        return;
                    }

                    await Click("SCR39.C01");
                    await Settle(() => port.Writes.Count == 1);
                    var first = port.Writes[0];
                    Assert.True(first.Request.TrackId == Track && first.Request.ExpectedCatalogRevision == OriginalRevision &&
                        first.Request.TagChanges.Count == 1 && first.Request.TagChanges.GetValueOrDefault("genre") == "Downtempo",
                        "Save must send only the change at the displayed revision.");
                    Assert.Equal(StandardCursorType.Wait.ToString(), editor.Cursor?.ToString());
                    Assert.False(save.IsEnabled);
                    port.Accept.TrySetResult(true);
                    if (branch is "conflict" or "retry")
                    {
                        await Settle(() => feedback.Text?.Contains(branch == "retry" ? "host-timeout" : "track-revision-mismatch", StringComparison.Ordinal) == true);
                        Assert.True(editor.IsVisible);
                        Assert.Equal("Downtempo", genre.Text);
                        Assert.Contains("184", summary.Text, StringComparison.Ordinal);
                        if (branch == "conflict")
                        {
                            Assert.Empty(port.JobReads);
                            return;
                        }
                        await Settle(() => save.IsEffectivelyEnabled);
                        await Click("SCR39.C01");
                        await Settle(() => port.Writes.Count == 2);
                        Assert.True(first.OperationId == port.Writes[1].OperationId, "A retry must use the original operation identity.");
                    }

                    await Settle(() => !editor.IsVisible);
                    if (branch == "batch")
                    {
                        Assert.True(!phase.IsEffectivelyVisible && port.JobReads.Count == 0, "A local stage must stay in Library without polling a host job.");
                        return;
                    }

                    await Settle(() => phase.IsEffectivelyVisible && port.JobReads.Count > 0);
                    Assert.True(port.JobReads.All(id => id == Job) && phase.Text == "Accepted", "An accepted job must await publication of the matching job.");
                    port.Publish = true;
                    await Settle(() => phase.Text == "Published" && detail.Text?.Contains("185", StringComparison.Ordinal) == true &&
                        detail.Text.Contains("Downtempo", StringComparison.Ordinal));
                    Assert.True(detail.Text?.Contains("Track tags", StringComparison.Ordinal) == true);
                    Assert.Equal(Track, port.Reads.Last());
                    if (production && branch == "publish")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "tag-edit-published.png");
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.OrdinalIgnoreCase);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Mounts independent controls with a single deliberate defect per negative fixture.</summary>
    private static Control MockEditor(TagsPort port, string binding, CancellationToken token)
    {
        var fields = Tags.Keys.ToDictionary(key => key, key => Name(new TextBox(), "TagEdit." + key), StringComparer.Ordinal);
        var revision = Name(new TextBlock(), "TagEdit.Revision");
        var feedback = Name(new TextBlock(), "TagEdit.Feedback");
        var phase = Name(new TextBlock { IsVisible = false }, "Library.Jobs.Phase");
        var detail = Name(new TextBlock(), "Library.Jobs.Details");
        var save = Name(new Button { Content = "Save" }, "SCR39.C01");
        var cancel = Name(new Button { Content = "Cancel" }, "SCR39.C02");
        var open = Name(new Button { Content = "Edit tags" }, "Library.EditTags");
        var content = new StackPanel { Children = { revision, feedback } };
        foreach (var field in fields.Values)
            content.Children.Add(field);
        content.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { save, cancel } });
        var editor = Name(new Border { Child = content, IsVisible = false }, "TagEdit.Dialog");
        fields["genre"].TextChanged += (_, _) => save.IsEnabled = fields["genre"].Text != "Ambient";
        open.Click += async (_, _) =>
        {
            var read = await port.HandleAsync(new GetTrackTags(binding == "wrong track" ? Other : Track), new(Guid.NewGuid(), null), token);
            var tags = Assert.IsType<Outcome<TrackTagSnapshot>.Success>(read).Value;
            revision.Text = $"Editing revision {tags.CatalogRevision}";
            feedback.Text = string.Empty;
            foreach (var (key, field) in fields)
                field.Text = tags.Tags[key];
            save.IsEnabled = false;
            editor.IsVisible = true;
        };
        cancel.Click += (_, _) => editor.IsVisible = false;
        var operation = Guid.NewGuid();
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            using var wait = new Cursor(StandardCursorType.Wait);
            editor.Cursor = wait;
            var context = new CommandContext(new(Guid.NewGuid(), null), binding == "new retry identity" ? Guid.NewGuid() : operation);
            var result = await port.HandleAsync(new EditTrackTags(Track, ImmutableDictionary<string, string?>.Empty.Add("genre", fields["genre"].Text),
                binding == "wrong revision" ? PublishedRevision : OriginalRevision), context, token);
            editor.ClearValue(Avalonia.Input.InputElement.CursorProperty);
            if (result is Outcome<LibraryJobReceipt>.Conflict conflict)
                feedback.Text = conflict.Code;
            else if (result is Outcome<LibraryJobReceipt>.DependencyFailure failure)
                feedback.Text = failure.Code;
            else if (result is Outcome<LibraryJobReceipt>.Success success)
            {
                editor.IsVisible = false;
                if (success.Value.LocalBatch is not null && binding != "stage as host job")
                    return;
                phase.IsVisible = true;
                while (!token.IsCancellationRequested && TopLevel.GetTopLevel(editor) is Window { IsVisible: true })
                {
                    var job = Assert.IsType<Outcome<LibraryJobStatus>.Success>(await port.HandleAsync(new GetLibraryJob(Job), new(Guid.NewGuid(), null), token)).Value;
                    phase.Text = binding == "early publication" ? "Published" : job.Phase.ToString();
                    if (job.Phase == LibraryJobPhase.Published)
                    {
                        var snapshot = Assert.IsType<Outcome<TrackTagSnapshot>.Success>(await port.HandleAsync(new GetTrackTags(Track),
                            new(Guid.NewGuid(), null), token)).Value;
                        detail.Text = $"Track tags · Catalog revision {job.CatalogRevision} · Genre: {snapshot.Tags["genre"]}";
                        break;
                    }
                    await Task.Delay(50, token);
                }
            }
            save.IsEnabled = true;
        };
        return new StackPanel { Children = { open, editor, phase, detail } };
    }

    /// <summary>Names both mock and production test targets through Avalonia automation.</summary>
    private static T Name<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Supplies controlled tag baselines, conflicts, lost acknowledgments, batch stages and jobs.</summary>
    private sealed class TagsPort(string branch) : IQueryHandler<GetTrackTags, TrackTagSnapshot>, ICommandHandler<EditTrackTags, LibraryJobReceipt>,
        IQueryHandler<GetLibraryJob, LibraryJobStatus>, IQueryHandler<BrowseCatalog, CatalogPage>, IQueryHandler<GetHostLibraryState, HostLibraryState>,
        IQueryHandler<ListLibraryJobs, LibraryJobsPage>
    {
        internal List<Guid> Reads { get; } = [];
        internal List<(EditTrackTags Request, Guid OperationId)> Writes { get; } = [];
        internal List<Guid> JobReads { get; } = [];
        internal TaskCompletionSource<bool> Accept { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Publish { get; set; }

        public Task<Outcome<HostLibraryState>> HandleAsync(GetHostLibraryState request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<HostLibraryState>>(new Outcome<HostLibraryState>.Success(new(request.LibraryId, 1, true, true, true)));

        public Task<Outcome<LibraryJobsPage>> HandleAsync(ListLibraryJobs request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<LibraryJobsPage>>(new Outcome<LibraryJobsPage>.Success(new(request.LibraryId, [])));

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog request, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(request.Category, request.Filter, request.Sort, OriginalRevision,
                [new(Track, "Harbor Lights", [Track], Artist: "Lena Vale", Album: "Northern Lines", Genre: "Ambient", TrackNumber: 1),
                    new(Other, "Night Crossing", [Other], Artist: "Lena Vale", Album: "Northern Lines", Genre: "Ambient", TrackNumber: 2)])));

        public Task<Outcome<TrackTagSnapshot>> HandleAsync(GetTrackTags request, RequestContext context, CancellationToken token)
        {
            Reads.Add(request.TrackId);
            return Task.FromResult<Outcome<TrackTagSnapshot>>(new Outcome<TrackTagSnapshot>.Success(new(request.TrackId,
                Publish ? PublishedRevision : OriginalRevision, Publish ? Tags.SetItem("genre", "Downtempo") : Tags)));
        }

        public async Task<Outcome<LibraryJobReceipt>> HandleAsync(EditTrackTags request, CommandContext context, CancellationToken token)
        {
            Writes.Add((request, context.OperationId));
            await Accept.Task.WaitAsync(token);
            if (branch == "conflict")
                return new Outcome<LibraryJobReceipt>.Conflict("track-revision-mismatch", PublishedRevision);
            if (branch == "retry" && Writes.Count == 1)
                return new Outcome<LibraryJobReceipt>.DependencyFailure("host-timeout", true);
            return new Outcome<LibraryJobReceipt>.Success(branch == "batch"
                ? new(Guid.Empty, Library, 0, new(context.OperationId, new(Batch, 2), 0)) : new(Job, Library, 1));
        }

        public Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob request, RequestContext context, CancellationToken token)
        {
            JobReads.Add(request.JobId);
            return Task.FromResult<Outcome<LibraryJobStatus>>(new Outcome<LibraryJobStatus>.Success(Publish
                ? new(Job, Library, 2, LibraryJobPhase.Published, CatalogRevision: PublishedRevision) : new(Job, Library, 1, LibraryJobPhase.Accepted)));
        }
    }
}
