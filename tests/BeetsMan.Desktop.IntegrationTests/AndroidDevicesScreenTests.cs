using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the Android Devices tab and the acknowledged handoff from a staged Sync list.</summary>
/// <remarks>2026-11-26: Verify SCR50 and the STB10 progress destination for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class AndroidDevicesScreenTests
{
    private static readonly Guid Device = new("50000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = new("50000000-0000-0000-0000-000000000002");
    private static readonly Guid Share = new("50000000-0000-0000-0000-000000000003");
    private static readonly Guid OtherShare = new("50000000-0000-0000-0000-000000000004");
    private static readonly Guid Plan = new("50000000-0000-0000-0000-000000000005");
    private static readonly Guid Transfer = new("50000000-0000-0000-0000-000000000006");
    private static readonly Guid Publication = new("50000000-0000-0000-0000-000000000007");
    private static readonly Guid Track = new("50000000-0000-0000-0000-000000000008");
    private const string DeviceRoot = "/storage/emulated/0/Music/Beets";
    private const string ProfileRoot = "/storage/emulated/0/Music";
    private const string SyncthingPrefix = "P56IOI7";
    private static readonly DeviceProfile Active = new("musicolet", 2, "Musicolet", "{artist}/{album}/{file}", "relative-utf8-m3u8", ProfileRoot);
    private static readonly DeviceProfile OtherProfile = new("poweramp", 3, "Poweramp", "{album}/{file}", "relative-utf8-m3u", ProfileRoot);

    /// <summary>Checks independently specified controls, typed requests, and acknowledged transfer stages.</summary>
    [Theory]
    [InlineData("tab preview", false, null)]
    [InlineData("publish from list", true, null)]
    [InlineData("stale plan", false, "exact staged plan")]
    [InlineData("early publication route", true, "wait for publication acknowledgment")]
    [InlineData("early completion", true, "before the receiver verifies")]
    [InlineData("foreign progress", false, "other device must never show")]
    [InlineData("wrong bytes", false, "show the observed byte totals")]
    [InlineData("lost checkpoint", false, "return to its verified checkpoint")]
    [InlineData("wrong identity", false, "show the configured native ID prefix")]
    [InlineData("invented identity", false, "omit the ID when the host has no prefix")]
    [InlineData("production Android Devices", false, null)]
    [InlineData("production compact list", true, null)]
    [Trait("Category", "Integration")]
    public Task DisplaysOnlyTheSelectedDeviceAndAcknowledgedProgress(string fixture, bool fromList, string? rejection) =>
        VerifySelectedDeviceAndAcknowledgedProgressAsync(fixture, fromList, rejection);

    internal static async Task VerifySelectedDeviceAndAcknowledgedProgressAsync(string fixture, bool fromList, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new TransferScript(fixture);
            await using var production = fixture.StartsWith("production", StringComparison.Ordinal)
                ? await ProductionAsync(port, fromList, token) : null;
            var screen = production?.Driver ?? Mock(port, fromList);
            var window = new Window { Width = 1120, Height = 690, Content = screen.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(screen.Root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(15), token);
                    var button = Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsEnabled && node.IsVisible);
                    var reply = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, DateTime.UtcNow.AddSeconds(15), token);
                    Assert.True(reply.Succeeded, reply.Message);
                }

                async Task Check()
                {
                    // 2026-11-26: A closed SCR50 may have no visual tree in the compact FR-FILESYNC-001#ac-mirror route.
                    bool PageVisible() => screen.Root.GetVisualDescendants().OfType<Control>().Any(control =>
                        AutomationProperties.GetAutomationId(control) == "Sync.AndroidDevices.Page" && control.IsEffectivelyVisible);
                    if (!fromList)
                    {
                        await Click("Sync.AndroidDevices");
                        await Click(PeerButton(Device));
                        await screen.Settle();
                        Assert.True(PageVisible());
                        Assert.Contains(Active.Name, Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
                        Assert.Contains("{artist}/{album}/{file}", Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
                        Assert.Contains("M3U8", Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
                        await Click("SCR50.C01");
                        await screen.Settle();
                        Assert.True(Find<Control>("Sync.LayoutReview").IsEffectivelyVisible);
                        await Click("SCR52.C02");
                        await screen.Settle();
                    }
                    else
                        Assert.False(PageVisible());

                    await Click("SCR50.C02");
                    await screen.Settle();
                    Assert.True(Assert.Single(port.Previews) == new PrepareDeviceExportPreview(Device, Active.ProfileId, Active.Revision, Plan, 11),
                        "Preview must use the exact staged plan.");
                    Assert.True(Find<Control>("Sync.ExportReview").IsEffectivelyVisible);
                    Assert.Empty(port.Publications);
                    await Click("SCR53.C01");
                    await port.PublishStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(new PublishDeviceExport(Plan, 12), Assert.Single(port.Publications));
                    Assert.True(Find<Control>("Sync.ExportReview").IsEffectivelyVisible && PageVisible() == !fromList,
                        "Keep the review in its original workspace and wait for publication acknowledgment.");
                    port.ReleasePublish.TrySetResult();
                    await screen.Settle();
                    Assert.True(PageVisible(), "The acknowledged publication must open Android Devices.");
                    var progress = Find<TextBlock>("Sync.Android.Transfer.Progress");
                    Assert.False(Find<Control>("Sync.ExportReview").IsEffectivelyVisible);
                    var nativeId = Find<TextBlock>(PeerButton(Device) + ".SyncthingId");
                    Assert.True(nativeId.IsEffectivelyVisible && nativeId.Text == $"Syncthing ID · {SyncthingPrefix}…",
                        "The selected row must show the configured native ID prefix.");
                    Assert.True(!Find<TextBlock>(PeerButton(Other) + ".SyncthingId").IsEffectivelyVisible,
                        "The row must omit the ID when the host has no prefix.");
                    await screen.Observe(false);
                    Assert.Contains(Active.Name, Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
                    Assert.Equal(DeviceRoot, Find<TextBlock>("Sync.Android.ReceivingFolder").Text);
                    Assert.True(progress.Text?.Contains("38 of 60 files", StringComparison.Ordinal) == true &&
                        !progress.Text.Contains("complete", StringComparison.OrdinalIgnoreCase),
                        "Do not show completion before the receiver verifies all files.");
                    Assert.True(progress.Text?.Contains($"{1.4:0.##} GB of {2.2:0.##} GB", StringComparison.Ordinal) == true,
                        "The selected device must show the observed byte totals.");
                    await screen.Observe(true);
                    Assert.Contains("60 of 60 files", progress.Text, StringComparison.Ordinal);
                    await Click(PeerButton(Other));
                    await screen.Settle();
                    Assert.Contains(OtherProfile.Name, Find<TextBlock>("Sync.Android.AssignedProfile").Text, StringComparison.Ordinal);
                    Assert.True(progress.Text?.Contains("60 of 60 files", StringComparison.Ordinal) != true,
                        "The other device must never show this share's counts.");
                    await Click(PeerButton(Device));
                    await screen.Settle();
                    Assert.True(progress.Text?.Contains("60 of 60 files", StringComparison.Ordinal) == true,
                        "Reselecting the original device must return to its verified checkpoint.");
                }

                try
                {
                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally
                {
                    port.ReleasePublish.TrySetResult();
                    await screen.Settle();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Uses the normal desktop composition, Library, and Android page for the same storyboard assertions.</summary>
    /// <remarks>2026-11-26: Bind the actual publication receipt tracking and scoped dispatch for FR-FILESYNC-001#ac-safety.</remarks>
    private static async Task<ProductionBinding> ProductionAsync(TransferScript script, bool fromList, CancellationToken token)
    {
        var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Sync, fromList ? Device : null),
            PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
        var bus = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
            .RegisterQuery<GetLibraryBatchMode, LibraryBatchMode>(script)
            .RegisterQuery<GetMediaSyncState, MediaSyncState>(script)
            .RegisterQuery<GetDeviceLayouts, DeviceLayoutsSnapshot>(script)
            .RegisterQuery<GetDeviceExportPlan, DeviceExportPlan>(script)
            .RegisterQuery<GetMediaTransfer, MediaTransferState>(script)
            .RegisterCommand<PrepareDeviceExportPreview, DeviceExportPreview>(script)
            .RegisterCommand<PublishDeviceExport, DeviceExportSubmission>(script).Build();
        var origin = Guid.NewGuid();
        var models = await DesktopPresentation.StartAsync(new(bus, new AvaloniaUiScheduler(), origin), initial, null, null,
            script.LibraryId, origin, token, hasMediaHost: true);
        try
        {
            if (fromList)
                await models.Sync.LoadCommand.ExecuteAsync(Device);
            else
                await models.Sync.OpenMirrorsCommand.ExecuteAsync(null);
            var export = models.DeviceExport;
            var view = new LibraryView(models.Library, models.PlaylistDraft,
                new SyncWorkspaceView(models.Sync, models.SyncList, export), models.Shell);
            return new(models, new(view, Settle, Observe));

            async Task Settle()
            {
                await Task.WhenAll(models.Sync.SelectDirectoryAndroidCommand.ExecutionTask ?? Task.CompletedTask,
                    export.OpenLayoutEditorCommand.ExecutionTask ?? Task.CompletedTask,
                    export.PreviewCommand.ExecutionTask ?? Task.CompletedTask, export.PublishCommand.ExecutionTask ?? Task.CompletedTask);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await (models.Shell.NavigateCommand.ExecutionTask ?? Task.CompletedTask);
            }

            Task Observe(bool complete)
            {
                script.Completed = complete;
                return models.Sync.RefreshTransferAsync(token);
            }
        }
        catch
        {
            await models.StopAsync();
            throw;
        }
    }

    /// <summary>Exercises the same controls with independent state and deliberate routing mistakes.</summary>
    /// <remarks>2026-11-26: Validate each SCR50 assertion before binding the production route.</remarks>
    private static ScreenDriver Mock(TransferScript port, bool fromList)
    {
        var page = Named(new StackPanel(), "Sync.AndroidDevices.Page");
        var assignment = Named(new TextBlock { Text = Assignment(Active) }, "Sync.Android.AssignedProfile");
        var receiving = Named(new TextBlock(), "Sync.Android.ReceivingFolder");
        var progress = Named(new TextBlock(), "Sync.Android.Transfer.Progress");
        var nativeId = Named(new TextBlock
        {
            Text = port.Fixture == "wrong identity" ? "Syncthing ID · MFZWI3D…" : $"Syncthing ID · {SyncthingPrefix}…"
        }, PeerButton(Device) + ".SyncthingId");
        var legacyId = Named(new TextBlock
        {
            IsVisible = port.Fixture == "invented identity", Text = "Syncthing ID · MFZWI3D…"
        }, PeerButton(Other) + ".SyncthingId");
        page.Children.Add(assignment);
        page.Children.Add(receiving);
        page.Children.Add(progress);
        page.Children.Add(nativeId);
        page.Children.Add(legacyId);
        var layout = Named(new StackPanel { IsVisible = false }, "Sync.LayoutReview");
        var review = Named(new StackPanel { IsVisible = false }, "Sync.ExportReview");
        var list = new StackPanel { IsVisible = fromList };
        var panel = new StackPanel { Children = { list, page, layout, review } };
        page.IsVisible = false;
        AddButton(panel, "Sync.AndroidDevices", "Android Devices", () => page.IsVisible = true);
        AddButton(page, PeerButton(Device), "Pixel 6", () =>
        {
            assignment.Text = Assignment(Active);
            if (port.Completed && port.Fixture != "lost checkpoint")
                progress.Text = "Transfer complete · 60 of 60 files";
        });
        AddButton(page, PeerButton(Other), "Other Android", () =>
        {
            assignment.Text = Assignment(OtherProfile);
            if (port.Fixture != "foreign progress")
                progress.Text = null;
        });
        AddButton(page, "SCR50.C01", "Layout", () => layout.IsVisible = true);
        AddButton(layout, "SCR52.C02", "Cancel", () => layout.IsVisible = false);
        AddButton(fromList ? list : page, "SCR50.C02", "Preview", Preview);
        var pending = Task.CompletedTask;
        AddButton(review, "SCR53.C01", "Publish", () => pending = PublishAsync());
        return new(panel, () => pending, complete =>
        {
            receiving.Text = DeviceRoot;
            port.Completed = complete;
            progress.Text = complete || port.Fixture == "early completion" ? "Transfer complete · 60 of 60 files" :
                port.Fixture == "wrong bytes" ? $"Transferring · 38 of 60 files · {1.1:0.##} GB of {2.2:0.##} GB" :
                $"Transferring · 38 of 60 files · {1.4:0.##} GB of {2.2:0.##} GB";
            return Task.CompletedTask;
        });

        void Preview()
        {
            port.Previews.Add(new(Device, Active.ProfileId, Active.Revision, Plan, port.Fixture == "stale plan" ? 10 : 11));
            review.IsVisible = true;
        }

        async Task PublishAsync()
        {
            if (port.Fixture == "early publication route")
                page.IsVisible = true;
            await port.PublishAsync(new(Plan, 12), TestContext.Current.CancellationToken);
            review.IsVisible = false;
            var selectsBeforeActivation = port.Fixture == "activation resets Android selection";
            if (selectsBeforeActivation)
                page.IsVisible = true;
            if (fromList)
            {
                list.IsVisible = false;
                page.IsVisible = false;
            }
            if (!selectsBeforeActivation)
                page.IsVisible = true;
        }

        static string Assignment(DeviceProfile profile) =>
            $"{profile.Name} · {profile.RelativePathTemplate} · {(profile == Active ? "M3U8" : "M3U")}";
    }

    private static string PeerButton(Guid device) => $"Sync.Android.Device.{device:N}";

    private static void AddButton(Panel parent, string id, string label, Action click)
    {
        var button = Named(new Button { Content = label }, id);
        button.Click += (_, _) => click();
        parent.Children.Add(button);
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record ScreenDriver(Control Root, Func<Task> Settle, Func<bool, Task> Observe);
    private sealed record ProductionBinding(DesktopPresentation Models, ScreenDriver Driver) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Models.StopAsync();
    }

    /// <summary>Holds publication until the assertions have observed the original review in flight.</summary>
    private sealed class TransferScript(string fixture) : IQueryHandler<GetLibraryBatchMode, LibraryBatchMode>,
        IQueryHandler<GetMediaSyncState, MediaSyncState>, IQueryHandler<GetDeviceLayouts, DeviceLayoutsSnapshot>,
        IQueryHandler<GetDeviceExportPlan, DeviceExportPlan>, IQueryHandler<GetMediaTransfer, MediaTransferState>,
        ICommandHandler<PrepareDeviceExportPreview, DeviceExportPreview>, ICommandHandler<PublishDeviceExport, DeviceExportSubmission>
    {
        public string Fixture { get; } = fixture;
        public Guid LibraryId { get; } = Guid.NewGuid();
        public bool Completed { get; set; }
        public List<PrepareDeviceExportPreview> Previews { get; } = [];
        public List<PublishDeviceExport> Publications { get; } = [];
        public TaskCompletionSource PublishStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePublish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PublishAsync(PublishDeviceExport command, CancellationToken token)
        {
            Publications.Add(command);
            PublishStarted.TrySetResult();
            await ReleasePublish.Task.WaitAsync(token);
        }

        public Task<Outcome<LibraryBatchMode>> HandleAsync(GetLibraryBatchMode query, RequestContext context, CancellationToken token) =>
            Accepted(new LibraryBatchMode(LibraryId, null, 0, 0, false));

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Accepted(new MediaSyncState(1, [new MediaPeer(Device, "Pixel 6", MediaPeerKind.Android, true, 1) { SyncthingDeviceIdPrefix = SyncthingPrefix },
                new(Other, "Other Android", MediaPeerKind.Android, true, 1)], [new(Share, Device, false, 1), new(OtherShare, Other, false, 1)]));

        public Task<Outcome<DeviceLayoutsSnapshot>> HandleAsync(GetDeviceLayouts query, RequestContext context, CancellationToken token)
        {
            var profile = query.DeviceId == Device ? Active : OtherProfile;
            return Accepted(new DeviceLayoutsSnapshot(query.DeviceId, [profile]) { ActiveProfile = new(profile.ProfileId, profile.Revision) });
        }

        public Task<Outcome<DeviceExportPlan>> HandleAsync(GetDeviceExportPlan query, RequestContext context, CancellationToken token) =>
            Accepted(query.DeviceId == Device ? Staged(11) : new DeviceExportPlan(null, null, Other, OtherProfile.ProfileId, OtherProfile.Revision, []));

        public Task<Outcome<MediaTransferState>> HandleAsync(GetMediaTransfer query, RequestContext context, CancellationToken token)
        {
            Assert.Equal(Transfer, query.TransferId);
            return Accepted(new MediaTransferState(Transfer, Share, Completed ? 2 : 1, Completed ? TransferPhase.Complete : TransferPhase.Running,
                Completed ? 2_200_000_000 : 1_400_000_000, 2_200_000_000) { ReceivingFolder = DeviceRoot, FilesVerified = Completed ? 60 : 38, TotalFiles = 60 });
        }

        public Task<Outcome<DeviceExportPreview>> HandleAsync(PrepareDeviceExportPreview command, CommandContext context, CancellationToken token)
        {
            Previews.Add(command);
            return Accepted(new DeviceExportPreview(Staged(12), [], []));
        }

        public async Task<Outcome<DeviceExportSubmission>> HandleAsync(PublishDeviceExport command, CommandContext context, CancellationToken token)
        {
            await PublishAsync(command, token);
            return new Outcome<DeviceExportSubmission>.Success(new DeviceExportSubmission.Published(new(Publication, Plan, 12, Transfer)));
        }

        private static DeviceExportPlan Staged(long revision) => new(Plan, revision, Device, Active.ProfileId, Active.Revision,
            [new ExportEntry.Audio(Track, "Artist/Album/Song.flac", Track, ExportAudioStatus.Staged)]);

        private static Task<Outcome<T>> Accepted<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
