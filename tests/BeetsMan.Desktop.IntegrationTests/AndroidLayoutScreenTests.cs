using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the layout review, collision correction, and owned-removal confirmation for one Android share.</summary>
/// <remarks>2026-11-26: Cover STB20 steps 1 through 6 and 9 for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class AndroidLayoutScreenTests
{
    private static readonly Guid Device = new("52000000-0000-0000-0000-000000000001");
    private static readonly Guid Track = new("52000000-0000-0000-0000-000000000002");
    private static readonly Guid PlanId = new("52000000-0000-0000-0000-000000000003");
    private static readonly Guid Entry = new("52000000-0000-0000-0000-000000000004");
    private static readonly Guid ProposalId = new("52000000-0000-0000-0000-000000000005");
    private static readonly Guid PublicationId = new("52000000-0000-0000-0000-000000000006");
    private const string Root = "/storage/emulated/0/Music/Beets";
    private const string OldPath = "Albums/Night Crossing.flac";
    private const string Collision = "Northern Lines/Night Crossing.flac";
    private const string Corrected = "Northern Lines/02 Night Crossing.flac";
    private const string Removal = "M3U/Night Drive.m3u";
    private static readonly DeviceProfile Active = new("musicolet", 2, "Musicolet", "{album}/{file}", "relative-utf8-m3u8", Root);
    private static readonly DeviceProfile Proposed = new("poweramp", 3, "Poweramp", "{albumartist}/{album}/{file}", "relative-utf8-m3u8", Root);

    /// <summary>Verifies the displayed proposal and exact CQRS inputs for both cancel and publish branches.</summary>
    [Theory]
    [InlineData("cancel", false, null)]
    [InlineData("publish", true, null)]
    [InlineData("assigned early", false, "assignment must stay active")]
    [InlineData("unblocked collision", true, "collision must block publication")]
    [InlineData("wrong removal revision", true, "exact removal proposal and revision")]
    [InlineData("wrong move path", true, "reviewed current and proposed paths")]
    [InlineData("production cancel", false, null)]
    [InlineData("production publish", true, null)]
    [Trait("Category", "Integration")]
    public async Task ReviewsAndPublishesOnlyTheApprovedLayout(string fixture, bool publish, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var host = new LayoutBackend(fixture);
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Sync, Device), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var bus = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(host)
                .RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(host)
                .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(host)
                .RegisterCommand<PrepareDeviceExportPreview, DeviceExportPreview>(host)
                .RegisterCommand<PublishDeviceExport, DeviceExportSubmission>(host).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell, export);
            var production = fixture.StartsWith("production", StringComparison.Ordinal);
            if (production)
                await media.LoadCommand.ExecuteAsync(Device);
            var driver = production ? BindProduction(shell, library, draft, media, list, export) : MakeMock(host);
            var window = new Window { Width = 1120, Height = 690, Content = driver.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(driver.Root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var selection = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = selection.Id }, headers, deadline, token);
                    Assert.True(reply.Succeeded, reply.Message);
                    await driver.Settle();
                }

                async Task Check()
                {
                    await Click("SCR50.C01");
                    Assert.True(Find<Control>("Sync.LayoutReview").IsEffectivelyVisible);
                    Find<ComboBox>("Sync.LayoutReview.Profile").SelectedItem = Proposed;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Root, Find<TextBlock>("Sync.LayoutReview.Root").Text);
                    Assert.Equal("M3U8 · Relative paths", Find<TextBlock>("Sync.LayoutReview.Format").Text);
                    Assert.True(driver.Active() == Active.ProfileId, "The current assignment must stay active while reviewing a new profile.");
                    await Click("SCR52.C01");
                    Assert.False(Find<Control>("Sync.LayoutReview").IsEffectivelyVisible);
                    Assert.True(Find<Control>("Sync.ExportReview").IsEffectivelyVisible);
                    Assert.Equal(new PrepareDeviceExportPreview(Device, Proposed.ProfileId, Proposed.Revision, PlanId, 5), Assert.Single(host.Previews));
                    Assert.True(!Find<Button>("SCR53.C01").IsEffectivelyEnabled, "A collision must block publication.");
                    Assert.Contains(Collision, Find<TextBlock>("Sync.ExportReview.Collisions").Text, StringComparison.Ordinal);
                    Find<ComboBox>("Sync.ExportReview.CollisionTrack").SelectedIndex = 0;
                    Find<TextBox>("Sync.ExportReview.NewPath").Text = Corrected;
                    await Click("Sync.ExportReview.RecheckPaths");
                    var correction = host.Previews.Last();
                    Assert.Equal(6, correction.ExpectedPlanRevision);
                    Assert.Equal(Corrected, Assert.Single(correction.LayoutEdits!.RelativePathsByTrack).Value);
                    Assert.Equal(Track, Assert.Single(correction.LayoutEdits.RelativePathsByTrack).Key);
                    Assert.Empty(host.Publications);
                    Assert.True(driver.FileChanges().SequenceEqual(new[]
                    {
                        ("Move", (string?)OldPath, (string?)Corrected, "Device-owned"),
                        ("Remove", (string?)Removal, (string?)null, "Approval needed")
                    }), "Display the reviewed current and proposed paths with their statuses.");

                    await Click("SCR53.C01");
                    Assert.Equal(new PublishDeviceExport(PlanId, 7), Assert.Single(host.Publications));
                    Assert.True(Find<Control>("Sync.ExportReview.Removal").IsEffectivelyVisible);
                    Assert.Equal(Removal, Find<TextBlock>("Sync.ExportReview.RemovalPaths").Text);
                    Assert.False(Find<Button>("SCR54.C01").IsEffectivelyEnabled);
                    Assert.True(driver.Active() == Active.ProfileId, "The current assignment must stay active during removal review.");
                    if (!publish)
                    {
                        await Click("SCR54.C02");
                        Assert.False(Find<Control>("Sync.ExportReview").IsEffectivelyVisible);
                        Assert.Equal(Active.ProfileId, driver.Active());
                        Assert.Single(host.Publications);
                        return;
                    }

                    Find<CheckBox>("Sync.ExportReview.AcknowledgeRemoval").IsChecked = true;
                    await Click("SCR54.C01");
                    Assert.True(host.Publications.Last() == new PublishDeviceExport(PlanId, 7, new(ProposalId, PlanId, 7)),
                        "Confirmation must carry the exact removal proposal and revision.");
                    Assert.False(Find<Control>("Sync.ExportReview").IsEffectivelyVisible);
                    Assert.Equal(Proposed.ProfileId, driver.Active());
                }

                if (rejection is null)
                    await Check();
                else
                    Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Binds the same assertions to the normal workspace and its production dialogs.</summary>
    /// <remarks>2026-11-26: Exercise the actual SCR50, SCR52, SCR53 and SCR54 controls for FR-FILESYNC-001.</remarks>
    private static Driver BindProduction(ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft,
        MediaSyncViewModel media, SyncListViewModel list, DeviceExportViewModel export)
    {
        var root = new LibraryView(library, draft, new SyncWorkspaceView(media, list, export), shell);
        async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.WhenAll(export.OpenLayoutEditorCommand.ExecutionTask ?? Task.CompletedTask,
                export.PreviewLayoutCommand.ExecutionTask ?? Task.CompletedTask, export.ResolveLayoutCollisionCommand.ExecutionTask ?? Task.CompletedTask,
                export.PublishCommand.ExecutionTask ?? Task.CompletedTask, export.ConfirmOwnedRemovalCommand.ExecutionTask ?? Task.CompletedTask);
        }
        return new(root, Settle, () => export.Layouts?.ActiveProfile?.ProfileId, FileChanges);

        IEnumerable<(string Kind, string? CurrentPath, string? ProposedPath, string Status)> FileChanges()
        {
            var grid = Assert.Single(root.GetVisualDescendants().OfType<DataGrid>(), item => item.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(item) == "Sync.ExportReview.Changes");
            return grid.ItemsSource!.Cast<SyncExportReview.FileChangeLine>()
                .Select(row => (row.Kind, row.CurrentPath, row.ProposedPath, row.Status));
        }
    }

    /// <summary>Provides independent projections and deliberate violations of the reviewed scope.</summary>
    /// <remarks>2026-11-26: Prove STB20 review assertions before binding the production dialog.</remarks>
    private static Driver MakeMock(LayoutBackend host)
    {
        var select = Named(new Button { Content = "⚙" }, "SCR50.C01");
        var profile = Named(new ComboBox { ItemsSource = new[] { Active, Proposed } }, "Sync.LayoutReview.Profile");
        var suggestedRoot = Named(new TextBlock(), "Sync.LayoutReview.Root");
        var format = Named(new TextBlock(), "Sync.LayoutReview.Format");
        var previewAction = Named(new Button { Content = "↻" }, "SCR52.C01");
        var layout = Named(new StackPanel { IsVisible = false, Children = { profile, suggestedRoot, format, previewAction } }, "Sync.LayoutReview");
        var track = Named(new ComboBox { ItemsSource = new[] { OldPath } }, "Sync.ExportReview.CollisionTrack");
        var newPath = Named(new TextBox(), "Sync.ExportReview.NewPath");
        var collision = Named(new TextBlock(), "Sync.ExportReview.Collisions");
        var recheck = Named(new Button { Content = "↻" }, "Sync.ExportReview.RecheckPaths");
        var publish = Named(new Button { Content = "⇧" }, "SCR53.C01");
        var removePath = Named(new TextBlock(), "Sync.ExportReview.RemovalPaths");
        var acknowledge = Named(new CheckBox { Content = "Acknowledge" }, "Sync.ExportReview.AcknowledgeRemoval");
        var confirm = Named(new Button { Content = "✓", IsEnabled = false }, "SCR54.C01");
        var cancel = Named(new Button { Content = "×" }, "SCR54.C02");
        var removal = Named(new StackPanel { IsVisible = false, Children = { removePath, acknowledge, confirm, cancel } }, "Sync.ExportReview.Removal");
        var fileChanges = Named(new DataGrid { Height = 130 }, "Sync.ExportReview.Changes");
        var preview = Named(new StackPanel { IsVisible = false, Children = { fileChanges, collision, track, newPath, recheck, publish, removal } }, "Sync.ExportReview");
        var root = new StackPanel { Children = { select, layout, preview } };
        var activeId = Active.ProfileId;
        select.Click += (_, _) => { layout.IsVisible = true; profile.SelectedItem = Active; };
        profile.SelectionChanged += (_, _) =>
        {
            if (profile.SelectedItem is DeviceProfile choice)
            {
                suggestedRoot.Text = choice.SuggestedRoot;
                format.Text = "M3U8 · Relative paths";
                if (host.Fixture == "assigned early")
                    activeId = choice.ProfileId;
            }
        };
        previewAction.Click += (_, _) => Project(host.Prepare(new(Device, Proposed.ProfileId, Proposed.Revision, PlanId, 5)));
        recheck.Click += (_, _) => Project(host.Prepare(new(Device, Proposed.ProfileId, Proposed.Revision, PlanId, 6,
            new(ImmutableDictionary<Guid, string>.Empty.Add(Track, newPath.Text!)))));
        publish.Click += (_, _) =>
        {
            var required = (DeviceExportSubmission.ConfirmationRequired)host.Publish(new(PlanId, 7));
            removePath.Text = Assert.Single(required.Proposal.Paths);
            removal.IsVisible = true;
        };
        acknowledge.IsCheckedChanged += (_, _) => confirm.IsEnabled = acknowledge.IsChecked == true;
        cancel.Click += (_, _) => preview.IsVisible = false;
        confirm.Click += (_, _) =>
        {
            var revision = host.Fixture == "wrong removal revision" ? 6 : 7;
            _ = host.Publish(new(PlanId, 7, new(ProposalId, PlanId, revision)));
            activeId = Proposed.ProfileId;
            preview.IsVisible = false;
        };
        return new(root, () => Task.CompletedTask, () => activeId,
            () => ((FileRow[]?)fileChanges.ItemsSource ?? []).Select(row => (row.Kind, row.CurrentPath, row.ProposedPath, row.Status)));

        void Project(DeviceExportPreview result)
        {
            layout.IsVisible = false;
            preview.IsVisible = true;
            collision.Text = result.BlockingIssues.FirstOrDefault()?.Field;
            publish.IsEnabled = result.BlockingIssues.IsEmpty || host.Fixture == "unblocked collision";
            fileChanges.ItemsSource = result.Changes.Select(change => change.Kind == ExportFileChangeKind.Move
                ? new FileRow("Move", change.Before, host.Fixture == "wrong move path" ? OldPath : change.After, "Device-owned")
                : new FileRow("Remove", change.Before, change.After, "Approval needed")).ToArray();
        }
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record Driver(Control Root, Func<Task> Settle, Func<string?> Active,
        Func<IEnumerable<(string Kind, string? CurrentPath, string? ProposedPath, string Status)>> FileChanges);

    private sealed record FileRow(string Kind, string? CurrentPath, string? ProposedPath, string Status);

    /// <summary>Accepts the staged revision sequence and records the exact requests.</summary>
    private sealed class LayoutBackend(string fixture) : IQueryHandler<GetDeviceLayouts, DeviceLayoutsSnapshot>,
        IQueryHandler<GetMediaSyncState, MediaSyncState>, IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>,
        ICommandHandler<PrepareDeviceExportPreview, DeviceExportPreview>, ICommandHandler<PublishDeviceExport, DeviceExportSubmission>
    {
        public string Fixture { get; } = fixture;
        public List<PrepareDeviceExportPreview> Previews { get; } = [];
        public List<PublishDeviceExport> Publications { get; } = [];

        public Task<Outcome<DeviceLayoutsSnapshot>> HandleAsync(GetDeviceLayouts query, RequestContext context, CancellationToken token) =>
            Accepted(new DeviceLayoutsSnapshot(Device, [Active, Proposed]) { ActiveProfile = new(Active.ProfileId, Active.Revision) });

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Accepted(new MediaSyncState(3, [new(Device, "Pixel 6", MediaPeerKind.Android, true, 1)], []));

        public Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan query, RequestContext context, CancellationToken token) =>
            Accepted(new DeviceExportPlan(PlanId, 5, Device, Active.ProfileId, Active.Revision,
                [new ExportEntry.Audio(Entry, OldPath, Track, ExportAudioStatus.Staged)]));

        public Task<Outcome<DeviceExportPreview>> HandleAsync(PrepareDeviceExportPreview command, CommandContext context, CancellationToken token) =>
            Accepted(Prepare(command));

        public Task<Outcome<DeviceExportSubmission>> HandleAsync(PublishDeviceExport command, CommandContext context, CancellationToken token) =>
            Accepted(Publish(command));

        private static Task<Outcome<T>> Accepted<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));

        public DeviceExportPreview Prepare(PrepareDeviceExportPreview request)
        {
            Previews.Add(request);
            var repaired = request.LayoutEdits?.RelativePathsByTrack.GetValueOrDefault(Track) == Corrected;
            var plan = new DeviceExportPlan(PlanId, repaired ? 7 : 6, Device, Proposed.ProfileId, Proposed.Revision,
                [new ExportEntry.Audio(Entry, repaired ? Corrected : OldPath, Track, ExportAudioStatus.Staged)]);
            return new(plan, repaired ? [] : [new ValidationIssue("export-destination-collision", Collision)], repaired ? [Removal] : [])
            {
                Changes = repaired ? [new(ExportFileChangeKind.Move, OldPath, Corrected), new(ExportFileChangeKind.Remove, Removal, null)] : []
            };
        }

        public DeviceExportSubmission Publish(PublishDeviceExport request)
        {
            Publications.Add(request);
            return request.RemovalApproval is null ? new DeviceExportSubmission.ConfirmationRequired(new(ProposalId, PlanId, 7, [Removal]))
                : new DeviceExportSubmission.Published(new(PublicationId, PlanId, 7, null));
        }
    }
}
