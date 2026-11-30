using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the receiving-folder issue and acknowledged resume in STB10 and STB20.</summary>
/// <remarks>2026-11-26: Verify SCR55 and SCR50 for FR-FILESYNC-001#ac-safety and FR-DISPATCH-001#ac-wait-pointer.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class TransferRecoveryScreenTests
{
    private static readonly Guid Device = new("55000000-0000-0000-0000-000000000001");
    private static readonly Guid Share = new("55000000-0000-0000-0000-000000000002");
    private static readonly Guid Transfer = new("55000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Observation = new(2026, 11, 26, 16, 52, 0, TimeSpan.Zero);
    private const string Folder = "/storage/emulated/0/Music/Beets";

    /// <summary>Verifies exact retry scope, stable progress, and Close without a new transfer.</summary>
    [Theory]
    [InlineData("retry", true, null)]
    [InlineData("close", false, null)]
    [InlineData("wrong transfer", true, "exact failed transfer revision")]
    [InlineData("lost progress", true, "resume from the verified file count")]
    [InlineData("premature close", true, "wait for the retry acknowledgment")]
    [InlineData("production overview", true, null)]
    [InlineData("production device", false, null)]
    [Trait("Category", "Integration")]
    public async Task RetriesOnlyTheDisplayedTransfer(string fixture, bool retry, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            using var wait = new Cursor(StandardCursorType.Wait);
            var host = new TransferPort(fixture);
            var overview = fixture == "production overview";
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Sync, overview ? null : Device),
                PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var bus = new ShellHandlers(initial, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetMediaSyncState, MediaSyncState>(host)
                .RegisterQuery<GetMediaTransfer, MediaTransferState>(host)
                .RegisterCommand<ResumeMediaTransfer, MediaTransferState>(host).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var list = new SyncListViewModel(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
            using var export = new DeviceExportViewModel(services, Guid.NewGuid(), list);
            using var media = new MediaSyncViewModel(services, Guid.NewGuid(), shell);
            var production = fixture.StartsWith("production", StringComparison.Ordinal);
            if (production)
            {
                await media.LoadCommand.ExecuteAsync(Device);
                await media.InspectTransferCommand.ExecuteAsync(Transfer);
            }
            var panel = production ? BindProduction(shell, library, draft, media, list, export, host) : MockRecovery(host, wait);
            var controls = overview ? "Sync.Overview.Transfer" : "Sync.Transfer";
            var window = new Window { Width = 1120, Height = 690, Content = panel.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(panel.Root.GetVisualDescendants().OfType<T>(),
                    view => AutomationProperties.GetAutomationId(view) == id);

                async Task Click(string id)
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var button = Assert.Single(snapshot.Nodes, view => view.AutomationId == id && view.IsVisible && view.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }

                async Task Check()
                {
                    await Click(controls + ".Details");
                    await panel.Settle();
                    var dialog = Find<Control>("Sync.Transfer.Error");
                    Assert.True(dialog.IsEffectivelyVisible);
                    Assert.Equal(Folder, Find<TextBlock>("Sync.Transfer.ReceivingFolder").Text);
                    var last = Find<TextBlock>("Sync.Transfer.LastVerified").Text;
                    Assert.Contains(Observation.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), last, StringComparison.Ordinal);
                    Assert.Contains("38 files", last, StringComparison.Ordinal);
                    if (!retry)
                    {
                        await Click("SCR55.C02");
                        await panel.Settle();
                        Assert.False(dialog.IsEffectivelyVisible);
                        Assert.Empty(host.Retries);
                        return;
                    }

                    await Click("SCR55.C01");
                    await host.RetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(Assert.Single(host.Retries) == new ResumeMediaTransfer(Transfer, 9), "Retry must use the exact failed transfer revision.");
                    Assert.True(dialog.IsEffectivelyVisible, "The dialog must wait for the retry acknowledgment.");
                    Assert.Equal(wait.ToString(), dialog.Cursor?.ToString());
                    Assert.False(Find<Button>("SCR55.C02").IsEffectivelyEnabled);
                    host.ReleaseRetry.TrySetResult();
                    await panel.Settle();
                    Assert.False(dialog.IsEffectivelyVisible);
                    Assert.True((Find<TextBlock>(controls + ".Progress").Text ?? "").Contains("38 of 60 files", StringComparison.Ordinal),
                        "Retry must resume from the verified file count.");
                    await panel.ObserveComplete();
                    Assert.Contains("60 of 60 files", Find<TextBlock>(controls + ".Progress").Text, StringComparison.Ordinal);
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
                    host.ReleaseRetry.TrySetResult();
                    await panel.Settle();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Uses the usual Library window and registered CQRS handlers for the same SCR55 assertions.</summary>
    /// <remarks>2026-11-26: Exercise the production controls for FR-FILESYNC-001#ac-safety and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    private static PanelDriver BindProduction(ShellViewModel shell, LibraryViewModel library, PlaylistDraftViewModel draft,
        MediaSyncViewModel media, SyncListViewModel list, DeviceExportViewModel export, TransferPort host) =>
        new(new LibraryView(library, draft, new SyncWorkspaceView(media, list, export), shell),
            () => media.RetryTransferCommand.ExecutionTask ?? Task.CompletedTask,
            () =>
            {
                host.Completed = true;
                return media.RefreshTransferAsync(TestContext.Current.CancellationToken);
            });

    /// <summary>Provides an independent recovery flow with deliberately wrong acknowledgments.</summary>
    /// <remarks>2026-11-26: Prove the SCR55 assertions before binding production.</remarks>
    private static PanelDriver MockRecovery(TransferPort host, Cursor wait)
    {
        var details = Named(new Button { Content = "!" }, "Sync.Transfer.Details");
        var progress = Named(new TextBlock(), "Sync.Transfer.Progress");
        var folder = Named(new TextBlock { Text = Folder }, "Sync.Transfer.ReceivingFolder");
        var last = Named(new TextBlock { Text = Observation.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + " · 38 files" }, "Sync.Transfer.LastVerified");
        var retry = Named(new Button { Content = "↻" }, "SCR55.C01");
        var close = Named(new Button { Content = "×" }, "SCR55.C02");
        var dialog = Named(new StackPanel { IsVisible = false, Children = { folder, last, retry, close } }, "Sync.Transfer.Error");
        var root = new StackPanel { Children = { details, progress, dialog } };
        var pending = Task.CompletedTask;
        details.Click += (_, _) => dialog.IsVisible = true;
        close.Click += (_, _) => dialog.IsVisible = false;
        retry.Click += (_, _) => pending = ResumeAsync();
        return new(root, () => pending, () => { progress.Text = "60 of 60 files"; return Task.CompletedTask; });

        async Task ResumeAsync()
        {
            dialog.Cursor = wait;
            dialog.IsEnabled = false;
            if (host.Fixture == "premature close")
                dialog.IsVisible = false;
            await host.RetryAsync(new(host.Fixture == "wrong transfer" ? Device : Transfer, 9), TestContext.Current.CancellationToken);
            progress.Text = host.Fixture == "lost progress" ? "0 of 60 files" : "38 of 60 files";
            dialog.IsVisible = false;
            dialog.IsEnabled = true;
            dialog.Cursor = null;
        }
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed record PanelDriver(Control Root, Func<Task> Settle, Func<Task> ObserveComplete);

    /// <summary>Records the request and holds the acknowledgment until the checks have observed the waiting UI.</summary>
    private sealed class TransferPort(string fixture) : IQueryHandler<GetMediaTransfer, MediaTransferState>,
        IQueryHandler<GetMediaSyncState, MediaSyncState>, ICommandHandler<ResumeMediaTransfer, MediaTransferState>
    {
        private static readonly MediaTransferState Interrupted = new(Transfer, Share, 9, TransferPhase.Running,
            1_400_000_000, 2_200_000_000, "export-receiver-folder-unavailable", true)
        {
            ReceivingFolder = Folder,
            LastVerifiedAt = Observation,
            FilesVerified = 38,
            TotalFiles = 60
        };

        public string Fixture { get; } = fixture;
        public bool Completed { get; set; }
        public List<ResumeMediaTransfer> Retries { get; } = [];
        public TaskCompletionSource RetryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRetry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RetryAsync(ResumeMediaTransfer command, CancellationToken token)
        {
            Retries.Add(command);
            RetryStarted.TrySetResult();
            await ReleaseRetry.Task.WaitAsync(token);
        }

        public Task<Outcome<MediaSyncState>> HandleAsync(GetMediaSyncState query, RequestContext context, CancellationToken token) =>
            Accepted(new MediaSyncState(1, [new(Device, "Pixel 6", MediaPeerKind.Android, true, 1)], [new(Share, Device, false, 1)]));

        public Task<Outcome<MediaTransferState>> HandleAsync(GetMediaTransfer query, RequestContext context, CancellationToken token) =>
            query.TransferId != Transfer ? Task.FromResult<Outcome<MediaTransferState>>(new Outcome<MediaTransferState>.Conflict("wrong-transfer", null)) :
            Accepted(Completed ? Interrupted with
            {
                Phase = TransferPhase.Complete, Revision = 11, BytesTransferred = 2_200_000_000,
                FailureCode = null, Retryable = false, FilesVerified = 60
            } : Interrupted);

        public async Task<Outcome<MediaTransferState>> HandleAsync(ResumeMediaTransfer command, CommandContext context, CancellationToken token)
        {
            await RetryAsync(command, token);
            return new Outcome<MediaTransferState>.Success(Interrupted with { Revision = 10, FailureCode = null, Retryable = false });
        }

        private static Task<Outcome<T>> Accepted<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
