using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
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

/// <summary>Checks the STB18 selection, review, cancel, confirmation, and publication states.</summary>
/// <remarks>2026-11-27: Exercise SCR40 and SCR41 using RemoteControl for FR-BEETS-001#ac-edit and ac-recover.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibraryMaintenanceScreenMockTests
{
    private static readonly Guid Library = Guid.Parse("a20e0000-0000-0000-0000-000000000001");
    private static readonly Guid Plan = Guid.Parse("a20e0000-0000-0000-0000-000000000002");
    private static readonly Guid Job = Guid.Parse("a20e0000-0000-0000-0000-000000000003");
    private static readonly Guid First = Guid.Parse("a20e0000-0000-0000-0000-000000000004");
    private static readonly Guid Second = Guid.Parse("a20e0000-0000-0000-0000-000000000005");
    private static readonly Guid Other = Guid.Parse("a20e0000-0000-0000-0000-000000000006");
    private static readonly ImmutableArray<Guid> Tracks = [First, Second];
    private static readonly ImmutableArray<string> Sources = ["Inbox/Harbor Lights.flac", "Inbox/Night Crossing.flac"];
    private static readonly ImmutableArray<string> Destinations = ["Lena Vale/Northern Lines/01 Harbor Lights.flac", "Lena Vale/Northern Lines/02 Night Crossing.flac"];
    private static readonly CatalogFilter Filter = new(ArtistId: Guid.Parse("a20e0000-0000-0000-0000-000000000007"));
    private static readonly CatalogSort Sort = new(CatalogSortKey.Title, Descending: true);
    private const long InitialRevision = 184;
    private const long PublishedRevision = 185;

    /// <summary>Applies the same observable screen assertions to independent fixtures and the real Library.</summary>
    [Theory]
    [InlineData("cancel", "mock", null)]
    [InlineData("organize", "mock", null)]
    [InlineData("catalog", "mock", null)]
    [InlineData("audio", "mock", null)]
    [InlineData("cancel-removal", "mock", null)]
    [InlineData("stale", "mock", null)]
    [InlineData("shares", "mock", null)]
    [InlineData("partial-shares", "mock", null)]
    [InlineData("no-shares", "mock", null)]
    [InlineData("legacy-shares", "mock", null)]
    [InlineData("organize", "wrong selection", "ordered selection and revision")]
    [InlineData("cancel", "wrong path", "exact source and destination paths")]
    [InlineData("catalog", "early publication", "publication waits for the catalog")]
    [InlineData("audio", "missing approval", "separate audio approval")]
    [InlineData("stale", "accept stale", "a stale preview cannot be confirmed")]
    [InlineData("shares", "unrelated share", "only matching shares")]
    [InlineData("partial-shares", "claim complete", "unverified shares must be visible")]
    [Trait("Category", "Integration")]
    public Task ReviewsPinnedMaintenanceAndWaitsForPublication(string route, string binding, string? rejected) => VerifyAsync(route, binding, rejected);

    /// <summary>Drives the identical RemoteControl assertions against a fixture or the production view.</summary>
    /// <remarks>2026-11-27: Wait for the review to finish loading before verifying SCR40 paths and SCR41 effects for FR-BEETS-001#ac-edit.</remarks>
    internal static async Task VerifyAsync(string route, string binding, string? rejected)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new MaintenancePort(route);
            var windowId = Guid.NewGuid();
            var initial = new ShellState(windowId, 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var routes = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder()
                .RegisterQuery<BrowseCatalog, CatalogPage>(port)
                .RegisterQuery<GetHostLibraryState, HostLibraryState>(port)
                .RegisterQuery<ListLibraryJobs, LibraryJobsPage>(port)
                .RegisterQuery<GetOrganizePlan, OrganizePlan>(port)
                .RegisterQuery<GetRemovalPlan, RemovalPlan>(port)
                .RegisterCommand<OrganizeTracks, LibraryJobReceipt>(port)
                .RegisterCommand<RemoveTracks, LibraryJobReceipt>(port)
                .RegisterQuery<GetLibraryJob, LibraryJobStatus>(port));
            var services = new PresentationServices(routes.Build(), new AvaloniaUiScheduler());
            using var host = new HostLibraryViewModel(services, Guid.NewGuid(), Library);
            using var shell = new ShellViewModel(services, windowId, initial);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var production = binding == "production";
            var root = production ? new LibraryView(library, draft, shell: shell, hasHost: true, importHost: host) : Fixture(port, binding, token);
            var window = new Window { Content = root, Width = 1200, Height = 780 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                }

                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Settle(Func<bool> predicate)
                {
                    for (var attempt = 0; attempt < 200 && !predicate(); attempt++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(predicate(), "The maintenance screen did not reach the expected state.");
                }

                async Task Check()
                {
                    if (production)
                    {
                        await library.BrowseCommand.ExecuteAsync(new(CatalogCategory.Tracks, Filter, Sort));
                        window.UpdateLayout();
                        var details = Find<DataGrid>("Library.Details");
                        var rows = details.ItemsSource!.Cast<object>().ToArray();
                        details.SelectedItems.Add(rows[0]);
                        details.SelectedItems.Add(rows[1]);
                        if (route == "organize")
                            RemoteControlIntegrationTests.CaptureEvidence(window, "maintenance-tracks-selected.png");
                    }
                    var organize = route is "organize" or "cancel" or "stale";
                    var review = Find<Border>("Library.Maintenance.Dialog");
                    await Click(organize ? "Library.OrganizeTracks" : "Library.RemoveTracks");
                    window.UpdateLayout();
                    var feedback = Find<TextBlock>("Library.Maintenance.Feedback");
                    var lines = Find<StackPanel>("Library.Maintenance.Paths");
                    var status = Find<TextBlock>("Library.Maintenance.Status");
                    var confirm = organize ? "SCR40.C01" : "SCR41.C01";
                    var confirmButton = Find<Button>(confirm);
                    await Settle(() => port.Previews.Count == 1 && (confirmButton.IsEffectivelyEnabled ||
                        feedback.Text is { Length: > 0 } message && message != "Waiting for the library host…"));
                    Assert.True(review.IsVisible);
                    Assert.True(port.Previews.All(request => request.TrackIds.SequenceEqual(Tracks) && request.Revision == InitialRevision),
                        "The ordered selection and revision must be pinned.");
                    Assert.Empty(port.Confirmations);
                    if (route == "stale")
                    {
                        Assert.True(!Find<Button>(confirm).IsEnabled && !string.IsNullOrWhiteSpace(feedback.Text),
                            "A stale preview cannot be confirmed and must show feedback.");
                        return;
                    }
                    if (organize)
                        Assert.True(Texts(lines).SequenceEqual(Sources.Zip(Destinations).SelectMany(pair => new[] { pair.First, pair.Second })),
                            "The exact source and destination paths must be visible in order.");
                    else
                    {
                        Assert.Contains("Catalog records only", Find<RadioButton>("Library.Maintenance.CatalogOnly").Content?.ToString(), StringComparison.Ordinal);
                        Assert.Contains("Harbor Lights", Find<TextBlock>("Library.Maintenance.Selection").Text, StringComparison.Ordinal);
                        Assert.Contains("keeps the audio files", Find<TextBlock>("Library.Maintenance.Effect").Text, StringComparison.Ordinal);
                        Assert.All(port.Previews, request => Assert.Equal(RemovalMode.CatalogOnly, request.Mode));
                    }
                    if (production)
                        RemoteControlIntegrationTests.CaptureEvidence(window, $"maintenance-{route}-preview.png");
                    if (route is "shares" or "partial-shares" or "no-shares" or "legacy-shares")
                    {
                        var shares = Find<TextBlock>("Library.Maintenance.Shares").Text;
                        if (route is "shares" or "partial-shares")
                        {
                            Assert.Contains("Studio PC mirror", shares, StringComparison.Ordinal);
                            Assert.Contains("Pixel 6 export", shares, StringComparison.Ordinal);
                            Assert.Contains("1 of 2 selected tracks", shares, StringComparison.Ordinal);
                            Assert.True(shares?.Contains("Unrelated share", StringComparison.Ordinal) == false, "Only matching shares may be shown.");
                            if (route == "partial-shares")
                                Assert.True(shares?.Contains("Some shares couldn't be checked", StringComparison.Ordinal) == true,
                                    "Unverified shares must be visible as incomplete coverage.");
                        }
                        else
                            Assert.Equal(route == "no-shares" ? "No matching shares" : "Share membership unavailable", shares);
                        await Click("SCR41.C02");
                        Assert.Empty(port.Confirmations);
                        return;
                    }
                    if (route is "cancel" or "cancel-removal")
                    {
                        await Click(organize ? "SCR40.C02" : "SCR41.C02");
                        await Settle(() => !review.IsVisible);
                        Assert.Empty(port.Confirmations);
                        Assert.Equal(Workspace.Library, shell.State!.Route.Workspace);
                        if (production)
                        {
                            Assert.Equal(Tracks, library.SelectedIds);
                            Assert.Equal(Sources, library.Page!.Rows.Take(2).Select(row => row.RelativePath));
                            RemoteControlIntegrationTests.CaptureEvidence(window, $"maintenance-{route}-closed.png");
                        }
                        return;
                    }
                    if (route == "audio")
                    {
                        Find<RadioButton>("Library.Maintenance.CatalogAndAudio").IsChecked = true;
                        await Settle(() => port.Previews.Count == 2 && Texts(lines).SequenceEqual(Sources));
                        Assert.Equal(RemovalMode.CatalogAndAudio, port.Previews[1].Mode);
                        Assert.True(!Find<Button>(confirm).IsEnabled, "A separate audio approval must precede confirmation.");
                        if (production)
                            RemoteControlIntegrationTests.CaptureEvidence(window, "maintenance-audio-approval-required.png");
                        Find<CheckBox>("Library.Maintenance.ApproveAudio").IsChecked = true;
                        await Settle(() => Find<Button>(confirm).IsEnabled);
                    }
                    await Click(confirm);
                    await Settle(() => !review.IsVisible && status.Text?.Contains("accepted", StringComparison.OrdinalIgnoreCase) == true);
                    var write = Assert.Single(port.Confirmations);
                    Assert.NotEqual(Guid.Empty, write.Operation);
                    Assert.Equal(Plan, write.PlanId);
                    Assert.Equal(InitialRevision, write.Revision);
                    Assert.Equal(Tracks, write.Tracks);
                    Assert.Equal(organize ? null : route == "catalog" ? RemovalMode.CatalogOnly : RemovalMode.CatalogAndAudio, write.Mode);
                    Assert.Equal(organize || route == "audio" ? Sources : [], write.Audio);
                    port.HostPublished = true;
                    await Settle(() => port.JobReads > 0 && status.Text != null);
                    await Settle(() => status.Text?.Contains("catalog", StringComparison.OrdinalIgnoreCase) == true);
                    Assert.True(status.Text?.Contains("published", StringComparison.OrdinalIgnoreCase) == false, "The publication waits for the catalog.");
                    port.CatalogReady = true;
                    await Settle(() => status.Text?.Contains("published", StringComparison.OrdinalIgnoreCase) == true);
                    Assert.Contains("185", status.Text, StringComparison.Ordinal);
                    if (production)
                    {
                        Assert.Equal(PublishedRevision, library.Page?.Revision);
                        Assert.Equal(Filter, library.Page?.Filter);
                        Assert.Equal(Sort, library.Page?.Sort);
                        Assert.Equal(organize ? Tracks : [], library.SelectedIds);
                        Assert.Equal(organize ? Destinations : ["Other/Unselected.flac"], library.Page!.Rows.Where(row => organize ? Tracks.Contains(row.Id) : true).Select(row => row.RelativePath));
                        RemoteControlIntegrationTests.CaptureEvidence(window, $"maintenance-{route}-published.png");
                    }
                }

                if (rejected is null)
                    await Check();
                else
                    Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.OrdinalIgnoreCase);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Reads the ordered text displayed in the active maintenance preview.</summary>
    private static IEnumerable<string?> Texts(StackPanel paths) => paths.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text);

    /// <summary>Provides a storyboard fixture with deliberately independent controls and faulty variants.</summary>
    private static Control Fixture(MaintenancePort port, string binding, CancellationToken token)
    {
        var organize = Name(new Button { Content = "Organize" }, "Library.OrganizeTracks");
        var remove = Name(new Button { Content = "Remove" }, "Library.RemoveTracks");
        var applyMoves = Name(new Button { Content = "Confirm moves" }, "SCR40.C01");
        var applyRemoval = Name(new Button { Content = "Confirm removal" }, "SCR41.C01");
        var cancelMoves = Name(new Button { Content = "Cancel" }, "SCR40.C02");
        var cancelRemoval = Name(new Button { Content = "Cancel" }, "SCR41.C02");
        var keep = Name(new RadioButton { Content = "Catalog records only", GroupName = "fixture", IsChecked = true }, "Library.Maintenance.CatalogOnly");
        var delete = Name(new RadioButton { Content = "Delete audio and catalog records", GroupName = "fixture" }, "Library.Maintenance.CatalogAndAudio");
        var approve = Name(new CheckBox { Content = "Approve deletion" }, "Library.Maintenance.ApproveAudio");
        var selection = Name(new TextBlock { Text = "Harbor Lights, Night Crossing" }, "Library.Maintenance.Selection");
        var effect = Name(new TextBlock { Text = "This keeps the audio files and shared copies." }, "Library.Maintenance.Effect");
        var shares = Name(new TextBlock(), "Library.Maintenance.Shares");
        var feedback = Name(new TextBlock(), "Library.Maintenance.Feedback");
        var status = Name(new TextBlock(), "Library.Maintenance.Status");
        var paths = Name(new StackPanel(), "Library.Maintenance.Paths");
        var review = Name(new Border { IsVisible = false, Child = new StackPanel
        {
            Children = { selection, paths, keep, delete, approve, effect, shares, feedback, applyMoves, cancelMoves, applyRemoval, cancelRemoval }
        } }, "Library.Maintenance.Dialog");
        var context = new RequestContext(Guid.NewGuid(), null);
        var ids = binding == "wrong selection" ? Tracks.Reverse().ToImmutableArray() : Tracks;
        OrganizePlan? organized = null;
        RemovalPlan? removed = null;
        organize.Click += async (_, _) =>
        {
            review.IsVisible = true;
            var outcome = await port.HandleAsync(new GetOrganizePlan(Library, ids, InitialRevision), context, token);
            organized = (outcome as Outcome<OrganizePlan>.Success)?.Value;
            applyMoves.IsEnabled = organized is not null || binding == "accept stale";
            if (organized is null)
                feedback.Text = "Catalog revision changed.";
            else
                paths.Children.AddRange(organized.Moves.SelectMany(move => new[] { new TextBlock { Text = move.Source },
                    new TextBlock { Text = binding == "wrong path" ? move.Source : move.Destination } }));
        };
        async Task PreviewRemoval(RemovalMode mode)
        {
            review.IsVisible = true;
            var result = await port.HandleAsync(new GetRemovalPlan(Library, ids, mode, InitialRevision), context, token);
            removed = Assert.IsType<Outcome<RemovalPlan>.Success>(result).Value;
            shares.Text = port.Route switch
            {
                "shares" or "partial-shares" => "Studio PC mirror · 1 of 2 selected tracks\nPixel 6 export · 1 of 2 selected tracks" +
                    (binding == "unrelated share" ? "\nUnrelated share" : string.Empty) +
                    (port.Route == "partial-shares" && binding != "claim complete" ? "\nSome shares couldn't be checked." : string.Empty),
                "no-shares" => "No matching shares",
                _ => "Share membership unavailable"
            };
            paths.Children.Clear();
            paths.Children.AddRange(removed.AudioPaths.Select(path => new TextBlock { Text = path }));
            applyRemoval.IsEnabled = mode == RemovalMode.CatalogOnly || binding == "missing approval";
        }
        remove.Click += async (_, _) => await PreviewRemoval(RemovalMode.CatalogOnly);
        delete.IsCheckedChanged += async (_, _) =>
        {
            if (delete.IsChecked == true)
                await PreviewRemoval(RemovalMode.CatalogAndAudio);
        };
        approve.IsCheckedChanged += (_, _) => applyRemoval.IsEnabled = approve.IsChecked == true;
        cancelMoves.Click += (_, _) => review.IsVisible = false;
        cancelRemoval.Click += (_, _) => review.IsVisible = false;
        async Task FollowJob()
        {
            review.IsVisible = false;
            status.Text = "Maintenance accepted.";
            while (TopLevel.GetTopLevel(review) is Window { IsVisible: true } && !token.IsCancellationRequested)
            {
                var result = await port.HandleAsync(new GetLibraryJob(Job), context, token);
                if (result is Outcome<LibraryJobStatus>.Success { Value.CatalogRevision: PublishedRevision })
                {
                    var snapshot = await port.HandleAsync(new BrowseCatalog(CatalogCategory.Tracks, Filter, Sort, null), context, token);
                    var visible = Assert.IsType<Outcome<CatalogPage>.Success>(snapshot).Value.Revision;
                    status.Text = visible == PublishedRevision || binding == "early publication" ? "Catalog published at revision 185." : "Waiting for the catalog.";
                    if (visible == PublishedRevision)
                        return;
                }
                await Task.Delay(25, token);
            }
        }
        applyMoves.Click += async (_, _) =>
        {
            await port.HandleAsync(new OrganizeTracks(Plan, InitialRevision, organized), new(context, Guid.NewGuid()), token);
            await FollowJob();
        };
        applyRemoval.Click += async (_, _) =>
        {
            await port.HandleAsync(new RemoveTracks(Plan, InitialRevision, new(Plan, removed!.Mode), removed), new(context, Guid.NewGuid()), token);
            await FollowJob();
        };
        return new StackPanel { Children = { organize, remove, review, status } };
    }

    /// <summary>Names an Avalonia control for the shared test driver.</summary>
    private static T Name<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Supplies pinned plans and independently controlled host and catalog publication.</summary>
    private sealed class MaintenancePort(string route) : IQueryHandler<BrowseCatalog, CatalogPage>, IQueryHandler<GetHostLibraryState, HostLibraryState>,
        IQueryHandler<ListLibraryJobs, LibraryJobsPage>, IQueryHandler<GetOrganizePlan, OrganizePlan>, IQueryHandler<GetRemovalPlan, RemovalPlan>,
        ICommandHandler<OrganizeTracks, LibraryJobReceipt>, ICommandHandler<RemoveTracks, LibraryJobReceipt>, IQueryHandler<GetLibraryJob, LibraryJobStatus>
    {
        internal List<(ImmutableArray<Guid> TrackIds, long Revision, RemovalMode? Mode)> Previews { get; } = [];
        internal List<(Guid PlanId, long Revision, RemovalMode? Mode, ImmutableArray<Guid> Tracks, ImmutableArray<string> Audio, Guid Operation)> Confirmations { get; } = [];
        internal bool HostPublished { get; set; }
        internal bool CatalogReady { get; set; }
        internal int JobReads { get; private set; }
        internal string Route => route;

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            ImmutableArray<CatalogRow> rows = [new(First, "Harbor Lights", [First], RelativePath: CatalogReady ? Destinations[0] : Sources[0]),
                new(Second, "Night Crossing", [Second], RelativePath: CatalogReady ? Destinations[1] : Sources[1]),
                new(Other, "Unselected", [Other], RelativePath: "Other/Unselected.flac")];
            if (CatalogReady && route is "catalog" or "audio")
                rows = [rows[2]];
            return Success(new CatalogPage(query.Category, query.Filter, query.Sort, CatalogReady ? PublishedRevision : InitialRevision, rows));
        }

        public Task<Outcome<HostLibraryState>> HandleAsync(GetHostLibraryState query, RequestContext context, CancellationToken token) =>
            Success(new HostLibraryState(Library, 1, true, true, true));

        public Task<Outcome<LibraryJobsPage>> HandleAsync(ListLibraryJobs query, RequestContext context, CancellationToken token) =>
            Success(new LibraryJobsPage(Library, []));

        public Task<Outcome<OrganizePlan>> HandleAsync(GetOrganizePlan query, RequestContext context, CancellationToken token)
        {
            Previews.Add((query.TrackIds, query.CatalogRevision, null));
            return route == "stale" ? Task.FromResult<Outcome<OrganizePlan>>(new Outcome<OrganizePlan>.Conflict("catalog-revision-changed", PublishedRevision)) :
                Success(new OrganizePlan(Plan, Library, InitialRevision, [new(Sources[0], Destinations[0], First), new(Sources[1], Destinations[1], Second)], Tracks));
        }

        public Task<Outcome<RemovalPlan>> HandleAsync(GetRemovalPlan query, RequestContext context, CancellationToken token)
        {
            Previews.Add((query.TrackIds, query.CatalogRevision, query.Mode));
            return Success(new RemovalPlan(Plan, Library, InitialRevision, query.Mode, Tracks, query.Mode == RemovalMode.CatalogOnly ? [] : Sources)
            {
                ShareMembership = route switch
                {
                    "shares" or "partial-shares" => new(route == "shares",
                        [new(First, "Studio PC mirror", [First]), new(Second, "Pixel 6 export", [Second])]),
                    "no-shares" => new(true, []),
                    _ => null
                }
            });
        }

        public Task<Outcome<LibraryJobReceipt>> HandleAsync(OrganizeTracks command, CommandContext context, CancellationToken token)
        {
            Confirmations.Add((command.PlanId, command.ExpectedCatalogRevision, null, command.ReviewedPlan!.TrackIds,
                command.ReviewedPlan.Moves.Select(move => move.Source).ToImmutableArray(), context.OperationId));
            return Success(new LibraryJobReceipt(Job, Library, 1));
        }

        public Task<Outcome<LibraryJobReceipt>> HandleAsync(RemoveTracks command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(command.PlanId, command.Approval.PlanId);
            Confirmations.Add((command.PlanId, command.ExpectedCatalogRevision, command.Approval.Mode, command.ReviewedPlan!.TrackIds,
                command.ReviewedPlan.AudioPaths, context.OperationId));
            return Success(new LibraryJobReceipt(Job, Library, 1));
        }

        public Task<Outcome<LibraryJobStatus>> HandleAsync(GetLibraryJob query, RequestContext context, CancellationToken token)
        {
            Assert.Equal(Job, query.JobId);
            JobReads++;
            return Success(HostPublished ? new LibraryJobStatus(Job, Library, 2, LibraryJobPhase.Published, CatalogRevision: PublishedRevision) :
                new LibraryJobStatus(Job, Library, 1, LibraryJobPhase.Accepted));
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}

/// <summary>Runs the discriminating STB18 cases against the Library workspace.</summary>
/// <remarks>2026-11-27: Bind SCR40 and SCR41 to their approved paths for FR-BEETS-001#ac-edit and ac-recover.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibraryMaintenanceScreenTests
{
    /// <summary>Verifies the production screen using the same checked outputs as the independent fixtures.</summary>
    [Theory]
    [InlineData("cancel")]
    [InlineData("organize")]
    [InlineData("catalog")]
    [InlineData("audio")]
    [InlineData("cancel-removal")]
    [InlineData("stale")]
    [InlineData("shares")]
    [InlineData("partial-shares")]
    [InlineData("no-shares")]
    [InlineData("legacy-shares")]
    [Trait("Category", "Integration")]
    public Task ReviewsPinnedMaintenanceAndWaitsForPublication(string route) => LibraryMaintenanceScreenMockTests.VerifyAsync(route, "production", null);
}
