using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the approved STB08 source, review and job outcomes in the desktop.</summary>
/// <remarks>2026-11-26: Cover the three approved SCR37 choices and exact job revisions for FR-BEETS-001#ac-import and ac-recover.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class GuidedImportScreenTests
{
    private static readonly Guid Library = Guid.Parse("88360000-0000-0000-0000-000000000001");
    private static readonly Guid Selection = Guid.Parse("88360000-0000-0000-0000-000000000002");
    private static readonly Guid Job = Guid.Parse("88360000-0000-0000-0000-000000000003");
    private static readonly Guid Item = Guid.Parse("88360000-0000-0000-0000-000000000004");
    private static readonly Guid Match = Guid.Parse("88360000-0000-0000-0000-000000000005");
    private static readonly Guid Unavailable = Guid.Parse("88360000-0000-0000-0000-000000000006");
    private static readonly Guid SearchTrack = Guid.Parse("88360000-0000-0000-0000-000000000007");
    private static readonly ImmutableArray<string> Names = ["01 Harbor Lights.flac", "02 Night Crossing.flac", "03 Ridge Line.flac"];
    private static readonly ImmutableArray<ImportTrackTitleComparison> Comparisons =
    [
        new(0, "01 Harbor Lights", "Harbor Lights"), new(1, "02 Night Crossing", "Night Crossing"), new(2, "03 Ridge Line", "Ridge Line")
    ];

    /// <summary>Verifies distinct rendered outcomes for the authorized import choices and older hosts.</summary>
    /// <remarks>2026-11-27: Prove STB08-6, STB08-10 and STB08-11 for FR-BEETS-001#ac-import with independent outcome controls.</remarks>
    [Theory]
    [InlineData("match", null)]
    [InlineData("keep", null)]
    [InlineData("skip", null)]
    [InlineData("legacy", null)]
    [InlineData("match", "wrong choice")]
    [InlineData("keep", "wrong album")]
    [InlineData("keep", "wrong count")]
    [InlineData("skip", "claims publication")]
    [InlineData("legacy", "fabricated detail")]
    public void RecognizesTheCommittedImportOutcome(string branch, string? defect)
    {
        const string matched = "Northern Lines\nImport complete using the selected match.\n3 tracks published · Catalog revision 19";
        const string kept = "Northern Lines (Original)\nImported with existing tags.\n3 tracks published · Catalog revision 19";
        const string skipped = "No catalog records were added.";
        const string revision = "Catalog revision 19";
        var message = (branch, defect) switch
        {
            ("match", "wrong choice") => kept,
            ("keep", "wrong album") => "Other Album\nImported with existing tags.\n3 tracks published · Catalog revision 19",
            ("keep", "wrong count") => "Northern Lines (Original)\nImported with existing tags.\n2 tracks published · Catalog revision 19",
            ("skip", "claims publication") or ("legacy", "fabricated detail") => matched,
            ("match", _) => matched,
            ("keep", _) => kept,
            ("skip", _) => skipped,
            _ => revision
        };
        var detail = $"Job {Job:D}\n{message}";
        if (defect is null)
            AssertOutcome(branch, detail);
        else
            Assert.ThrowsAny<XunitException>(() => AssertOutcome(branch, detail));
    }

    /// <summary>Checks the complete visible detail for the selected job and its authoritative publication.</summary>
    /// <remarks>2026-11-27: Share the approved SCR38 assertions across mock and production controls for FR-BEETS-001#ac-import.</remarks>
    private static void AssertOutcome(string branch, string? detail)
    {
        var expected = branch switch
        {
            "keep" => "Northern Lines (Original)\nImported with existing tags.\n3 tracks published · Catalog revision 19",
            "skip" => "No catalog records were added.",
            "legacy" => "Catalog revision 19",
            _ => "Northern Lines\nImport complete using the selected match.\n3 tracks published · Catalog revision 19"
        };
        Assert.Equal($"Job {Job:D}\n{expected}", detail);
    }

    /// <summary>Checks selection, partial copy receipts, all three review choices, and the resulting job phase.</summary>
    /// <remarks>2026-11-27: Verify STB02 navigation and real search during an open upload for FR-DISPATCH-001#ac-responsive and TEST-DISPATCH-002.</remarks>
    /// <remarks>2026-11-27: Verify actual SCR38 captions for all approved FR-BEETS-001#ac-import outcomes and older hosts.</remarks>
    /// <remarks>2026-12-16: Give each RemoteControl request its own timeout throughout the FR-BEETS-001#ac-import workflow.</remarks>
    [Theory]
    [InlineData("match", "correct", null)]
    [InlineData("keep", "correct", null)]
    [InlineData("skip", "correct", null)]
    [InlineData("cancel", "correct", null)]
    [InlineData("background", "correct", null)]
    [InlineData("search during upload", "correct", null)]
    [InlineData("search during upload", "hide search results", "Search results must appear while the upload is pending")]
    [InlineData("match", "progress from wrong upload", "copy progress must belong")]
    [InlineData("match", "omit comparison", "must compare source titles")]
    [InlineData("match", "wrong review revision", "must submit the reviewed job")]
    [InlineData("skip", "wrong outcome", "must show the accepted job outcome")]
    [InlineData("match", "production", null)]
    [InlineData("keep", "production", null)]
    [InlineData("skip", "production", null)]
    [InlineData("legacy", "production", null)]
    [InlineData("cancel", "production", null)]
    [InlineData("background", "production", null)]
    [InlineData("search during upload", "production", null)]
    [Trait("Category", "Integration")]
    public async Task GuidesAnExplicitImportAndProjectsTheAcceptedJob(string branch, string binding, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new ImportPort(includePublication: branch != "legacy");
            var windowId = Guid.NewGuid();
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new ShellHandlers(initial, null).Register(ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port)
                .RegisterQuery<GetHostLibraryState, HostLibraryState>(port)
                .RegisterQuery<ListLibraryJobs, LibraryJobsPage>(port)
                .RegisterCommand<SelectImportSources, ImportSourceSelection>(port)
                .RegisterCommand<UploadImportSources, LibraryJobReceipt>(port)
                .RegisterQuery<GetLibraryJob, LibraryJobStatus>(port)
                .RegisterCommand<ChooseImportAction, LibraryJobReceipt>(port));
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            using var host = new HostLibraryViewModel(services, Guid.NewGuid(), Library);
            using var shell = new ShellViewModel(services, windowId, initial);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var player = new PlaybackViewModel(services, playback);
            var root = binding == "production"
                ? new LibraryView(library, draft, shell: shell, player: player, hasHost: true, importHost: host, hostName: "studio-host")
                : BindMock(host, library, port, binding);
            if (binding == "production")
                port.Copied = (operation, count) => host.ReceiveImportProgressAsync(new(Library, operation, count, Names.Length));
            var window = new Window { Content = root, Width = 1100, Height = 700 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    item => AutomationProperties.GetAutomationId(item) == id);
                IEnumerable<string?> Rows(string id) => (Find<Control>(id) switch
                {
                    DataGrid grid => grid.ItemsSource!,
                    ItemsControl items => items.ItemsSource!,
                    _ => throw new InvalidOperationException("Expected rows in an import table.")
                }).Cast<object>().Select(row => row.ToString());
                bool Active(string id) => root.GetVisualDescendants().OfType<Button>().Any(item =>
                    AutomationProperties.GetAutomationId(item) == id && item.IsEffectivelyVisible && item.IsEffectivelyEnabled);
                static DateTime RpcDeadline() => DateTime.UtcNow.AddSeconds(15);
                async Task Click(string id)
                {
                    window.UpdateLayout();
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, RpcDeadline(), token);
                    var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, RpcDeadline(), token);
                    Assert.True(result.Succeeded, result.Message);
                }
                async Task Settle(Func<bool> ready)
                {
                    for (var count = 0; count < 160 && !ready(); count++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(ready(), "The import view did not reach the requested state.");
                }
                async Task Check()
                {
                    await Click("Library.Import");
                    await Settle(() => Active("Import.BrowseFiles"));
                    await Click("Import.BrowseFiles");
                    await Settle(() => Active("SCR36.C01"));
                    Assert.Equal(new SelectImportSources(host.Scope.OwnerId), Assert.Single(port.Picks));
                    Assert.Equal(Names, Rows("Import.Sources"));
                    if (binding == "production" && branch == "match")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "guided-import-sources.png");
                    Assert.Empty(port.Uploads);
                    if (branch == "cancel")
                    {
                        await Click("SCR36.C02");
                        await Settle(() => !Active("Import.BrowseFiles"));
                        Assert.Null(host.SourceSelection);
                        Assert.Empty(port.Uploads);
                        return;
                    }

                    await Click("SCR36.C01");
                    await port.Uploading.Task.WaitAsync(token);
                    Assert.Equal(new UploadImportSources(Library, Selection), Assert.Single(port.Uploads));
                    await port.ReportAsync(Guid.NewGuid(), 1);
                    Assert.True(Find<TextBlock>("Import.Progress").Text == "0 of 3 copies received",
                        "Displayed copy progress must belong to the active upload.");
                    await port.ReportAsync(port.UploadOperation, 2);
                    Assert.Equal("2 of 3 copies received", Find<TextBlock>("Import.Progress").Text);
                    if (binding == "production" && branch == "match")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "guided-import-upload.png");
                    Assert.False(Active("SCR36.C01"));
                    if (branch is "background" or "search during upload")
                    {
                        await Click("Import.Source.Close");
                        await Settle(() => Active("Library.SubmitSearch"));
                        Assert.False(port.Release.Task.IsCompleted);
                        await Click("Library.OpenJobs");
                        await Settle(() => Find<TextBlock>("Library.Jobs.Feedback").IsEffectivelyVisible);
                        Assert.Equal("2 of 3 copies received", Find<TextBlock>("Library.Jobs.Feedback").Text);
                        if (branch == "search during upload")
                        {
                            if (binding == "production")
                                RemoteControlIntegrationTests.CaptureEvidence(window, "dispatch-import-running.png");
                            await Click("Library.Search");
                            await Settle(() => Active("Library.SubmitSearch") &&
                                !Find<TextBlock>("Library.Jobs.Feedback").IsEffectivelyVisible);
                            Find<TextBox>("Library.SearchText").Text = "harbor";
                            await Click("Library.SubmitSearch");
                            await Settle(() => library.Page is { Category: CatalogCategory.Search, Filter.Text: "harbor" });
                            Assert.Equal("harbor", Assert.Single(port.Searches, query => query.Filter.Text is not null).Filter.Text);
                            var details = Find<DataGrid>("Library.Details");
                            await Settle(() => details.ItemsSource is not null);
                            Assert.True(details.IsEffectivelyVisible &&
                                details.ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => row.Title).SequenceEqual(["Harbor Lights"]),
                                "Search results must appear while the upload is pending.");
                            Assert.False(port.Release.Task.IsCompleted);
                            Assert.Equal(new UploadImportSources(Library, Selection), Assert.Single(port.Uploads));
                            if (binding == "production")
                                RemoteControlIntegrationTests.CaptureEvidence(window, "dispatch-search-during-import.png");
                            await Click("Library.OpenJobs");
                            await Settle(() => Find<TextBlock>("Library.Jobs.Feedback").IsEffectivelyVisible);
                            Assert.Equal("2 of 3 copies received", Find<TextBlock>("Library.Jobs.Feedback").Text);
                        }
                        port.Release.TrySetResult();
                        await Settle(() => Active("SCR38.C02"));
                        await Click("SCR38.C02");
                    }
                    port.Release.TrySetResult();
                    await Settle(() => Active("SCR37.C01"));
                    Assert.True(Rows("Import.Comparison").SequenceEqual(Comparisons.Select(row => row.OriginalTitle + " → " + row.ProposedTitle)),
                        "The review must compare source titles and proposed titles in the accepted order.");
                    if (binding == "production" && branch == "match")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "guided-import-comparison.png");
                    if (binding == "production" && branch == "search during upload")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "dispatch-import-review-ready.png");
                    var candidates = Find<ListBox>("Import.Candidates");
                    candidates.SelectedIndex = 1;
                    await Settle(() => Active("SCR37.C02"));
                    Assert.False(Active("SCR37.C01"));
                    candidates.SelectedIndex = 0;
                    await Settle(() => Active("SCR37.C01"));
                    var (id, choice, phase) = branch switch
                    {
                        "match" or "legacy" or "background" or "search during upload" =>
                            ("SCR37.C01", (ImportAction)new ImportAction.UseMatch(Match), LibraryJobPhase.Published),
                        "keep" => ("SCR37.C02", new ImportAction.KeepTags(), LibraryJobPhase.Published),
                        _ => ("SCR37.C03", new ImportAction.Skip(), LibraryJobPhase.Skipped)
                    };
                    await Click(id);
                    await Settle(() => host.Job?.Phase == phase && Find<TextBlock>("Library.Jobs.Phase").IsEffectivelyVisible);
                    Assert.True(port.Choices.SequenceEqual([new ChooseImportAction(Job, Item, choice, 4)]),
                        "The decision must submit the reviewed job, item, candidate and revision.");
                    Assert.True(Find<TextBlock>("Library.Jobs.Phase").Text == phase.ToString(),
                        "The jobs view must show the accepted job outcome.");
                    Assert.Equal(phase == LibraryJobPhase.Published ? 19L : (long?)null, host.Job?.CatalogRevision);
                    if (binding == "production")
                    {
                        if (branch is "match" or "keep" or "skip" or "legacy")
                            AssertOutcome(branch, Find<TextBlock>("Library.Jobs.Details").Text);
                        RemoteControlIntegrationTests.CaptureEvidence(window, "guided-import-" + branch + "-outcome.png");
                    }
                }
                try
                {
                    if (rejected is null)
                        await Check();
                    else
                        Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally { port.Release.TrySetResult(); }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Resolves the actual paths selected by a folder drop without modifying media or following nested links.</summary>
    /// <remarks>2026-11-26: Exercise the native source adapter for FR-BEETS-001#ac-import.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task FolderDropFindsLocalAudioAndSkipsForeignAndDuplicatePaths()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "beets-import-drop-" + Guid.NewGuid().ToString("N"));
        var album = Directory.CreateDirectory(Path.Combine(root, "album")).FullName;
        try
        {
            var first = Path.Combine(album, "01.flac");
            var second = Path.Combine(album, "02.MP3");
            var note = Path.Combine(album, "cover.jpg");
            await File.WriteAllTextAsync(first, "first", token);
            await File.WriteAllTextAsync(second, "second", token);
            await File.WriteAllTextAsync(note, "cover", token);
            if (OperatingSystem.IsLinux())
            {
                var foreign = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
                await File.WriteAllTextAsync(Path.Combine(foreign, "foreign.flac"), "foreign", token);
                Directory.CreateSymbolicLink(Path.Combine(album, "linked"), foreign);
            }
            var picker = new AvaloniaImportSourcePicker(() => null);
            Assert.Equal([first, second], await picker.ResolveDropAsync([album, first, note, "relative.flac"], token));
            Assert.Equal("first", await File.ReadAllTextAsync(first, token));
            Assert.Equal("second", await File.ReadAllTextAsync(second, token));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>Supplies an independent set of controls and faults for the same screen assertions.</summary>
    /// <remarks>2026-11-27: Model the STB02 Jobs and Search states for FR-DISPATCH-001#ac-responsive.</remarks>
    private static Control BindMock(HostLibraryViewModel host, LibraryViewModel library, ImportPort port, string binding)
    {
        var sources = new StackPanel { IsVisible = false };
        var review = new StackPanel { IsVisible = false };
        var activity = new StackPanel { IsVisible = false };
        var backgroundFeedback = Identify(new TextBlock(), "Library.Jobs.Feedback");
        var selected = Identify(new ItemsControl(), "Import.Sources");
        var progress = Identify(new TextBlock(), "Import.Progress");
        var candidates = Identify(new ListBox { ItemsSource = new[] { "Northern Lines", "Northern Lines (Live)" } }, "Import.Candidates");
        var comparison = Identify(new ItemsControl(), "Import.Comparison");
        var phase = Identify(new TextBlock { IsVisible = false }, "Library.Jobs.Phase");
        var upload = Button("SCR36.C01");
        var match = Button("SCR37.C01");
        var catalog = new StackPanel { IsVisible = false };
        var search = Identify(new TextBox(), "Library.SearchText");
        var details = Identify(new DataGrid { AutoGenerateColumns = true }, "Library.Details");
        catalog.Children.AddRange([search, Action("Library.SubmitSearch", async () =>
        {
            await library.SearchCommand.ExecuteAsync(search.Text);
            details.ItemsSource = binding == "hide search results" ? Array.Empty<LibraryView.LibraryDetail>() :
                library.Page?.Rows.Select(row => new LibraryView.LibraryDetail(row)).ToArray();
        }), details]);
        sources.Children.AddRange([selected, progress, upload,
            Action("Import.BrowseFiles", async () =>
            {
                await host.PickSourcesCommand.ExecuteAsync(null);
                selected.ItemsSource = host.SourceSelection?.Names;
                upload.IsEnabled = host.UploadCopiesCommand.CanExecute(null);
            }),
            Action("SCR36.C02", () =>
            {
                host.SourceSelection = null;
                sources.IsVisible = false;
                return Task.CompletedTask;
            }),
            Action("Import.Source.Close", () =>
            {
                sources.IsVisible = false;
                catalog.IsVisible = true;
                return Task.CompletedTask;
            })]);
        upload.IsEnabled = false;
        upload.Click += async (_, _) =>
        {
            upload.IsEnabled = false;
            progress.Text = "0 of 3 copies received";
            await host.UploadCopiesCommand.ExecuteAsync(null);
            await host.InspectJobCommand.ExecuteAsync(Job);
            if (catalog.IsVisible || activity.IsVisible)
                return;
            sources.IsVisible = false;
            candidates.SelectedIndex = 0;
            review.IsVisible = true;
        };
        port.Copied = (operation, count) =>
        {
            if (operation == port.UploadOperation || binding == "progress from wrong upload")
                progress.Text = $"{count} of 3 copies received";
            backgroundFeedback.Text = progress.Text;
            return Task.CompletedTask;
        };
        candidates.SelectionChanged += (_, _) =>
        {
            match.IsEnabled = candidates.SelectedIndex == 0;
            comparison.ItemsSource = binding == "omit comparison" ? Array.Empty<string>() :
                Comparisons.Select(row => row.OriginalTitle + " → " + row.ProposedTitle).ToArray();
        };
        match.Click += async (_, _) => await ChooseAsync(host.ChooseImportMatchCommand.ExecuteAsync, Match);
        review.Children.AddRange([candidates, comparison, match,
            Action("SCR37.C02", () => ChooseAsync(host.KeepTagsCommand.ExecuteAsync, null)),
            Action("SCR37.C03", () => ChooseAsync(host.SkipImportItemCommand.ExecuteAsync, null))]);
        var inspect = Action("SCR38.C02", async () =>
        {
            if (host.UploadCopiesCommand.ExecutionTask is { } task)
                await task;
            await host.InspectJobCommand.ExecuteAsync(Job);
            candidates.SelectedIndex = 0;
            review.IsVisible = true;
        });
        activity.Children.AddRange([backgroundFeedback, inspect]);
        return new StackPanel
        {
            Children = { Action("Library.Import", async () => { await host.OpenLibraryCommand.ExecuteAsync(null); sources.IsVisible = true; }),
                Action("Library.Search", () => { activity.IsVisible = false; catalog.IsVisible = true; return Task.CompletedTask; }),
                Action("Library.OpenJobs", () => { catalog.IsVisible = false; activity.IsVisible = true; return Task.CompletedTask; }),
                sources, activity, catalog, review, phase }
        };

        async Task ChooseAsync(Func<object?, Task> command, object? value)
        {
            if (binding == "wrong review revision")
                host.Job = host.Job! with { Revision = 2 };
            await command(value);
            await host.InspectJobCommand.ExecuteAsync(Job);
            review.IsVisible = false;
            phase.Text = binding == "wrong outcome" ? "Published" : host.Job?.Phase.ToString();
            phase.IsVisible = true;
        }
    }

    private static Button Button(string id) => Identify(new Button { Content = id }, id);
    private static Button Action(string id, Func<Task> run)
    {
        var button = Button(id);
        button.Click += async (_, _) => await run();
        return button;
    }

    private static T Identify<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Returns independently pinned source, review, and outcome receipts.</summary>
    /// <remarks>2026-11-27: Keep search responses independent of upload completion for FR-DISPATCH-001#ac-responsive.</remarks>
    /// <remarks>2026-11-27: Supply separate observed titles and completion results for FR-BEETS-001#ac-import.</remarks>
    private sealed class ImportPort(bool includePublication = true) : IQueryHandler<GetHostLibraryState, HostLibraryState>,
        ICommandHandler<SelectImportSources, ImportSourceSelection>, ICommandHandler<UploadImportSources, LibraryJobReceipt>,
        IQueryHandler<GetLibraryJob, LibraryJobStatus>, IQueryHandler<ListLibraryJobs, LibraryJobsPage>,
        IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<ChooseImportAction, LibraryJobReceipt>
    {
        private LibraryJobStatus state = new(Job, Library, 4, LibraryJobPhase.ReviewRequired,
            new(Item, [new(Match, "Northern Lines", "Lena Vale", new("2023", "US", 3, true, Comparisons)),
                new(Unavailable, "Northern Lines (Live)", "Lena Vale", new("2023", "US", 2, false, Comparisons))], Names));
        internal TaskCompletionSource Uploading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<SelectImportSources> Picks { get; } = [];
        internal List<UploadImportSources> Uploads { get; } = [];
        internal List<ChooseImportAction> Choices { get; } = [];
        internal List<BrowseCatalog> Searches { get; } = [];
        internal Guid UploadOperation { get; private set; }
        internal Func<Guid, int, Task>? Copied { get; set; }

        internal Task ReportAsync(Guid operation, int count) => Copied?.Invoke(operation, count) ?? Task.CompletedTask;

        public Task<Outcome<HostLibraryState>> HandleAsync(GetHostLibraryState query, RequestContext context, CancellationToken token) =>
            Success(new HostLibraryState(Library, 1, true, true, true));

        public Task<Outcome<ImportSourceSelection>> HandleAsync(SelectImportSources command, CommandContext context, CancellationToken token)
        {
            Picks.Add(command);
            return Success(new ImportSourceSelection(Selection, Names));
        }

        public async Task<Outcome<LibraryJobReceipt>> HandleAsync(UploadImportSources command, CommandContext context, CancellationToken token)
        {
            Uploads.Add(command);
            UploadOperation = context.OperationId;
            Uploading.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new Outcome<LibraryJobReceipt>.Success(new(Job, Library, 1));
        }

        public Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob query, RequestContext context, CancellationToken token) =>
            Success(state);

        public Task<Outcome<LibraryJobsPage>> HandleAsync(ListLibraryJobs query, RequestContext context, CancellationToken token) =>
            Success(new LibraryJobsPage(Library, []));

        /// <summary>Returns the known catalog match for the fixture's literal query.</summary>
        /// <remarks>2026-11-27: Supply independent Search data for FR-DISPATCH-001#ac-responsive.</remarks>
        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            Searches.Add(query);
            return Success(new CatalogPage(query.Category, query.Filter, query.Sort, 1,
                query is { Category: CatalogCategory.Search, Filter.Text: "harbor" }
                    ? [new(SearchTrack, "Harbor Lights", [SearchTrack])]
                    : []));
        }

        public Task<Outcome<LibraryJobReceipt>> HandleAsync(ChooseImportAction command, CommandContext context, CancellationToken token)
        {
            Choices.Add(command);
            state = command.Choice is ImportAction.Skip
                ? new(Job, Library, 5, LibraryJobPhase.Skipped)
                : new(Job, Library, 6, LibraryJobPhase.Published, CatalogRevision: 19)
                {
                    Publication = !includePublication ? null : command.Choice is ImportAction.KeepTags
                        ? new("Northern Lines (Original)", 3, KeptTags: true) : new("Northern Lines", 3, KeptTags: false)
                };
            return Success(new LibraryJobReceipt(Job, Library, 5));
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
