using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the peer directory and the host-confirmed state of each PC mirror.</summary>
/// <remarks>2026-11-26: Bind SCR48 and SCR49 in STB10 for FR-FILESYNC-001#ac-mirror and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-26: Project SCR55 for the inspected Android share for FR-FILESYNC-001#ac-safety.</remarks>
/// <remarks>2026-11-26: Open SCR50 after an acknowledged publication for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class SyncDirectoryView : UserControl
{
    internal const string RefreshGlyph = "M 1,6 A 6,6 0 0 1 11,2 L 11,0 L 13,0 L 13,5 H 8 V 3 H 10 A 4,4 0 0 0 3,7 Z M 13,8 A 6,6 0 0 1 3,12 L 3,14 L 1,14 L 1,9 H 6 V 11 H 4 A 4,4 0 0 0 11,7 Z";
    private readonly MediaSyncViewModel media;
    private readonly ShellViewModel shell;
    private readonly DeviceExportViewModel export;
    private readonly bool hasMediaHost;
    private readonly DirectPeerSyncView? directPane;
    private readonly Button directTab = new() { Content = "Direct Sync" };
    private readonly ScrollViewer directoryScroll;
    private readonly Control defaultPage;
    private ExportReviewScope? exportReview;
    private Func<bool>? selectPublishedAndroid;
    private long selectionVersion;
    private readonly StackPanel peers = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 10);
    private readonly Dictionary<Guid, Button> peerRows = [];
    private readonly StackPanel overviewActions;
    private readonly Button pairPeer;
    private readonly Button rescan;
    private readonly Button editList;
    private readonly TextBlock shareStatus = new();
    private readonly SyncTransferStatus transfer;
    private readonly TextBlock receivingFolder = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock lastVerified = new();
    private readonly WrapPanel mirrors = new();
    private readonly Dictionary<Guid, MirrorCard> cards = [];
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock emptyMirrors = new() { Text = "No PC mirrors are configured." };
    private readonly Button overviewTab = new() { Content = "Overview" };
    private readonly Button mirrorsTab = new() { Content = "PC Mirrors" };
    private readonly Button androidTab = new() { Content = "Android Devices" };
    private readonly Button instancesTab = new() { Content = "Instances" };
    private readonly RegisteredInstancesPanel? instancesPane;
    private readonly Button recordsTab = new() { Content = "Records" };
    private readonly ReplicaRecordsPanel? recordsPane;
    private readonly StackPanel overviewPane;
    private readonly StackPanel mirrorsPane;
    private readonly AndroidDevicesView androidPane;
    private Cursor? wait;
    private Guid? inspectedPeer;

    /// <summary>Creates the Sync tabs without changing the selected Android peer.</summary>
    /// <remarks>2026-11-26: Preserve the separate export owner for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    /// <remarks>2026-11-27: Add the approved Instances tab beside media shares for FR-RECORDS-001#ac-register.</remarks>
    /// <remarks>2026-11-27: Add the approved Records tab for FR-RECORDS-001#ac-notify, ac-replicate and ac-offline.</remarks>
    internal SyncDirectoryView(MediaSyncViewModel media, ShellViewModel shell, SyncListViewModel list, DeviceExportViewModel export,
        RegisteredInstancesPanel? instances = null, ReplicaRecordsPanel? records = null, DirectPeerSyncView? direct = null, bool hasMediaHost = true)
    {
        this.media = media;
        this.shell = shell;
        this.export = export;
        this.hasMediaHost = hasMediaHost;
        directPane = direct;
        instancesPane = instances;
        recordsPane = records;
        AutomationProperties.SetAutomationId(this, "Sync.Directory");
        AutomationProperties.SetAutomationId(overviewTab, "Sync.Overview");
        AutomationProperties.SetAutomationId(mirrorsTab, "Sync.PcMirrors");
        AutomationProperties.SetAutomationId(androidTab, "Sync.AndroidDevices");
        AutomationProperties.SetAutomationId(mirrors, "Sync.Mirrors");
        AutomationProperties.SetAutomationId(feedback, "Sync.Directory.Status");
        AutomationProperties.SetAutomationId(shareStatus, "Sync.Overview.ShareStatus");
        AutomationProperties.SetAutomationId(receivingFolder, "Sync.Overview.Transfer.ReceivingFolder");
        AutomationProperties.SetAutomationId(lastVerified, "Sync.Overview.Transfer.LastVerified");
        transfer = new(media, "Sync.Overview.Transfer");
        PairingDialog = new PairMediaPeerDialog(media, shell).Dialog;
        pairPeer = LibraryView.IconButton("Pair peer", "SCR48.C01",
            "M 5.3,7.7 L 7.7,5.3 L 8.7,6.3 L 6.3,8.7 Z " +
            "M 4.5,6.2 L 2.75,7.95 A 2.4,2.4 0 0 0 6.15,11.35 L 8.3,9.2 A 2.4,2.4 0 0 0 8.3,5.8 L 7.3,6.8 A 1,1 0 0 1 7.3,8.2 L 5.15,10.35 A 1,1 0 0 1 3.75,8.95 L 5.5,7.2 Z " +
            "M 9.5,7.8 L 11.25,6.05 A 2.4,2.4 0 0 0 7.85,2.65 L 5.7,4.8 A 2.4,2.4 0 0 0 5.7,8.2 L 6.7,7.2 A 1,1 0 0 1 6.7,5.8 L 8.85,3.65 A 1,1 0 0 1 10.25,5.05 L 8.5,6.8 Z",
            media.BeginPairingCommand);
        rescan = LibraryView.IconButton("Rescan", "SCR48.C02", RefreshGlyph, media.RescanCommand);
        editList = LibraryView.IconButton("Edit sync list", "SCR48.C03",
            "F0 M 2,12 L 3,9 L 10,2 L 12,4 L 5,11 Z M 8,4 L 7,5 L 9,7 L 10,6 Z", media.OpenDirectoryDeviceCommand);
        overviewActions = new StackPanel { Orientation = Orientation.Horizontal, Children = { pairPeer, rescan, editList } }.WithSpacing(gap: 8);
        AutomationProperties.SetAutomationId(overviewActions, "Sync.Overview.Actions");
        overviewPane = new StackPanel() { Children = { Heading("Sync", 28), Heading("Devices", 18), peers, shareStatus, transfer, receivingFolder, lastVerified, overviewActions } }.WithSpacing(gap: 12);
        mirrorsPane = new StackPanel() { Children = { Heading("PC mirrors", 28), emptyMirrors, mirrors } }.WithSpacing(gap: 12);
        androidPane = new(media, list, export);
        var tabs = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 6);
        if (hasMediaHost)
            tabs.Children.AddRange([overviewTab, mirrorsTab, androidTab]);
        var content = new StackPanel { Children = { feedback, overviewPane, mirrorsPane, androidPane } }.WithSpacing(gap: 12);
        if (instances is not null)
        {
            AutomationProperties.SetAutomationId(instancesTab, "Sync.Instances");
            tabs.Children.Add(instancesTab);
            content.Children.Add(instances);
            instancesTab.Click += (_, _) => ShowPage(instances);
        }
        if (records is not null)
        {
            AutomationProperties.SetAutomationId(recordsTab, "Sync.Records");
            tabs.Children.Add(recordsTab);
            content.Children.Add(records);
            recordsTab.Click += (_, _) => ShowPage(records);
        }
        directoryScroll = new ScrollViewer { Content = content };
        Grid.SetRow(directoryScroll, 1);
        var layout = new Grid { RowDefinitions = new("Auto,*"), Children = { tabs, directoryScroll } }
            .WithSpacing(margin: new Thickness(20), rowGap: 15);
        if (direct is not null)
        {
            AutomationProperties.SetAutomationId(directTab, "Sync.Direct");
            tabs.Children.Add(directTab);
            directTab.Click += (_, _) => ShowPage(direct);
            if (instances is not null)
                direct.BindRegisteredEnrollment(() => ShowPage(instances));
            Grid.SetRow(direct, 1);
            layout.Children.Add(direct);
        }
        defaultPage = hasMediaHost ? overviewPane : (Control?)direct ?? (Control?)instances ?? overviewPane;
        Content = layout;
        overviewTab.Click += (_, _) => ShowPage(overviewPane);
        mirrorsTab.Click += (_, _) => ShowPage(mirrorsPane);
        androidTab.Click += (_, _) => ShowPage(androidPane);
        AttachedToVisualTree += (_, _) =>
        {
            media.PropertyChanged += ModelChanged;
            media.OpenDirectoryDeviceCommand.PropertyChanged += OpenDeviceChanged;
            media.SelectDirectoryAndroidCommand.PropertyChanged += OpenDeviceChanged;
            export.PropertyChanged += ExportChanged;
            ProjectState();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            media.PropertyChanged -= ModelChanged;
            media.OpenDirectoryDeviceCommand.PropertyChanged -= OpenDeviceChanged;
            media.SelectDirectoryAndroidCommand.PropertyChanged -= OpenDeviceChanged;
            export.PropertyChanged -= ExportChanged;
            exportReview = null;
            selectPublishedAndroid = null;
            media.SetDirectoryVisible(false);
            mirrors.Cursor = null;
            overviewActions.Cursor = null;
            Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        IsVisible = false;
        ShowPage(defaultPage);
    }

    /// <summary>Gets the owned SCR51 dialog that sits above the entire workspace.</summary>
    /// <remarks>2026-11-26: Keep the FR-FILESYNC-001#ac-mirror approval on the shell's shared overlay host.</remarks>
    internal Border PairingDialog { get; }

    /// <summary>Loads the visible overview when the shell selects the unscoped Sync workspace.</summary>
    /// <remarks>2026-11-26: Keep scoped Android arrivals on the existing destination for FR-FILESYNC-001#ac-arrival.</remarks>
    internal void SetActive(bool active)
    {
        if (IsVisible == active)
            return;
        IsVisible = active;
        media.SetDirectoryVisible(active && hasMediaHost);
        if (active)
        {
            var selectExport = selectPublishedAndroid;
            selectPublishedAndroid = null;
            ShowPage(selectExport?.Invoke() == true ? androidPane : defaultPage);
            if (hasMediaHost && media.OpenMirrorsCommand.CanExecute(null))
                media.OpenMirrorsCommand.Execute(null);
        }
        else
        {
            media.OpenMirrorsCommand.Cancel();
            media.OpenDirectoryDeviceCommand.Cancel();
            media.SelectDirectoryAndroidCommand.Cancel();
            ShowPage(defaultPage);
        }
    }

    /// <summary>Reveals the directory page and keeps the current tab visible after its actions.</summary>
    /// <remarks>2026-11-27: Load the roster when SCR42 is selected for FR-RECORDS-001#ac-register.</remarks>
    private void ShowPage(Control page)
    {
        selectionVersion++;
        var direct = page == directPane;
        directoryScroll.IsVisible = !direct;
        directPane?.SetActive(IsVisible && direct);
        overviewPane.IsVisible = hasMediaHost && page == overviewPane;
        mirrorsPane.IsVisible = page == mirrorsPane;
        androidPane.IsVisible = page == androidPane;
        instancesPane?.SetActive(page == instancesPane);
        recordsPane?.SetActive(page == recordsPane);
        overviewTab.FontWeight = overviewPane.IsVisible ? FontWeight.SemiBold : FontWeight.Normal;
        mirrorsTab.FontWeight = mirrorsPane.IsVisible ? FontWeight.SemiBold : FontWeight.Normal;
        androidTab.FontWeight = androidPane.IsVisible ? FontWeight.SemiBold : FontWeight.Normal;
        instancesTab.FontWeight = instancesPane?.IsVisible == true ? FontWeight.SemiBold : FontWeight.Normal;
        recordsTab.FontWeight = recordsPane?.IsVisible == true ? FontWeight.SemiBold : FontWeight.Normal;
        directTab.FontWeight = direct ? FontWeight.SemiBold : FontWeight.Normal;
        ProjectFeedback();
    }

    /// <summary>Routes the acknowledged transfer to Android Devices after the publication review settles.</summary>
    /// <remarks>2026-11-26: Keep STB10 and STB20 on the same receiver and revision for FR-FILESYNC-001#ac-safety.</remarks>
    private void ExportChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DeviceExportViewModel.PreviewResult))
        {
            exportReview = export.PreviewResult?.Plan is { PlanId: { } plan, PlanRevision: { } revision } reviewed &&
                media.SelectedPeerId == reviewed.DeviceId &&
                shell.State is { Route.Workspace: Workspace.Library or Workspace.Sync } origin
                ? new(plan, revision, reviewed.DeviceId, origin, selectionVersion) : null;
        }
        else if (args.PropertyName == nameof(DeviceExportViewModel.Publication) &&
            export.Publication is { TransferId: not null } publication && exportReview is { } current &&
            publication.PlanId == current.Plan && publication.PlanRevision >= current.Revision)
        {
            Dispatcher.UIThread.Post(() => RoutePublishedTransfer(current, publication), DispatcherPriority.Default);
        }
    }

    private void RoutePublishedTransfer(ExportReviewScope review, ExportPublicationReceipt publication)
    {
        if (shell.State != review.Origin || !IsCurrentExport(review, publication))
            return;
        if (IsVisible)
            ShowPage(androidPane);
        else if (shell.NavigateCommand.CanExecute(new WorkspaceRoute(Workspace.Sync)))
            _ = ActivatePublishedTransferAsync(review, publication);
    }

    private async Task ActivatePublishedTransferAsync(ExportReviewScope review, ExportPublicationReceipt publication)
    {
        var destination = new WorkspaceRoute(Workspace.Sync);
        bool SelectAfterActivation() => IsCurrentExport(review, publication) &&
            shell.State is { } state && state.Route == destination && state.Revision == review.Origin.Revision + 1;

        // The route activates this directory and selects its tab in the same shell projection.
        Func<bool> selection = SelectAfterActivation;
        selectPublishedAndroid = selection;
        try
        {
            await shell.NavigateCommand.ExecuteAsync(destination).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(selectPublishedAndroid, selection))
                selectPublishedAndroid = null;
        }
    }

    private bool IsCurrentExport(ExportReviewScope review, ExportPublicationReceipt publication) =>
        TopLevel.GetTopLevel(this) is not null && export.Publication == publication &&
        media.SelectedPeerId == review.Device && selectionVersion == review.SelectionVersion;

    private sealed record ExportReviewScope(Guid Plan, long Revision, Guid Device, ShellState Origin, long SelectionVersion);

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MediaSyncViewModel.SelectedPeerId))
            selectionVersion++;
        if (args.PropertyName == nameof(MediaSyncViewModel.State))
            ProjectState();
        else if (args.PropertyName == nameof(MediaSyncViewModel.PairingReceipt) && media.PairingReceipt is { } receipt)
        {
            inspectedPeer = receipt.PeerId;
            ProjectFeedback();
        }
        else if (args.PropertyName is nameof(MediaSyncViewModel.Failure) or nameof(MediaSyncViewModel.IsWriting) or
            nameof(MediaSyncViewModel.IsInteractionBlocked) or nameof(MediaSyncViewModel.DirectoryDeviceUnavailable) or
            nameof(MediaSyncViewModel.Transfer) or nameof(MediaSyncViewModel.SelectedPeerId))
            ProjectFeedback();
    }

    private void OpenDeviceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            ProjectFeedback();
    }

    /// <summary>Updates existing cards by share identity as the host observes progress.</summary>
    /// <remarks>2026-11-26: Preserve the same card and count across STB10 pause/resume for FR-FILESYNC-001#ac-mirror.</remarks>
    private void ProjectState()
    {
        if (media.State is { } state)
        {
            var directory = state.Peers.ToDictionary(peer => peer.PeerId);
            ProjectPeers(state);
            var present = new HashSet<Guid>();
            foreach (var share in state.Shares)
            {
                if (directory.GetValueOrDefault(share.PeerId) is not { Kind: MediaPeerKind.PcMirror } peer)
                    continue;
                present.Add(share.ShareId);
                if (!cards.TryGetValue(share.ShareId, out var card))
                {
                    cards.Add(share.ShareId, card = new(media, share.ShareId));
                    mirrors.Children.Add(card);
                }
                card.Project(peer, share);
            }
            foreach (var retired in cards.Keys.Where(id => !present.Contains(id)).ToArray())
            {
                mirrors.Children.Remove(cards[retired]);
                cards.Remove(retired);
            }
        }
        emptyMirrors.IsVisible = media.State is not null && cards.Count == 0;
        ProjectFeedback();
    }

    /// <summary>Keeps selected peer rows and their actions stable across directory observations.</summary>
    /// <remarks>2026-11-26: Route SCR48.C02 and SCR48.C03 from the acknowledged directory for FR-FILESYNC-001#ac-mirror and ac-playlist-drop.</remarks>
    private void ProjectPeers(MediaSyncState state)
    {
        foreach (var retired in peerRows.Keys.Where(id => !state.Peers.Any(peer => peer.PeerId == id)).ToArray())
        {
            peers.Children.Remove(peerRows[retired]);
            peerRows.Remove(retired);
        }
        foreach (var peer in state.Peers)
        {
            if (!peerRows.TryGetValue(peer.PeerId, out var row))
            {
                row = new Button { HorizontalAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetAutomationId(row, $"Sync.Overview.Peer.{peer.PeerId:N}");
                row.Click += (_, _) => { inspectedPeer = peer.PeerId; ProjectFeedback(); };
                peerRows.Add(peer.PeerId, row);
                peers.Children.Add(row);
            }
            var kind = peer.Kind == MediaPeerKind.PcMirror ? "PC mirror" : "Android export";
            var connection = !peer.ConnectionKnown ? "Connection unknown" : peer.Connected ? "Connected" : "Disconnected";
            row.Content = $"{peer.Name} · {kind} · {connection}";
        }
    }

    private void ProjectFeedback()
    {
        feedback.Text = media.Failure is { } failure
            ? failure.Code ?? string.Join(Environment.NewLine, failure.Issues.Select(issue => issue.Code))
            : media.DirectoryDeviceUnavailable ? androidPane.IsVisible
                ? "Could not load this Android device." : "Could not load this device’s Sync list." : null;
        feedback.IsVisible = instancesPane?.IsVisible != true && recordsPane?.IsVisible != true && !string.IsNullOrEmpty(feedback.Text);
        mirrors.Cursor = media.IsInteractionBlocked ? wait ??= new(StandardCursorType.Wait) : null;
        foreach (var card in cards.Values)
            card.SetBusy(media.IsWriting);
        var opening = media.OpenDirectoryDeviceCommand.IsRunning;
        var selectingAndroid = media.SelectDirectoryAndroidCommand.IsRunning;
        pairPeer.IsEnabled = !media.IsWriting && !opening;
        overviewActions.Cursor = media.IsInteractionBlocked || opening ? wait ??= new(StandardCursorType.Wait) : null;
        Cursor = opening ? wait : null;
        peers.IsEnabled = !opening;
        overviewTab.IsEnabled = mirrorsTab.IsEnabled = androidTab.IsEnabled = instancesTab.IsEnabled = recordsTab.IsEnabled = !opening && !selectingAndroid;
        var selectedPeer = inspectedPeer ?? media.SelectedPeerId;
        foreach (var (id, row) in peerRows)
            row.FontWeight = id == selectedPeer ? FontWeight.SemiBold : FontWeight.Normal;
        var selected = media.State?.Peers.FirstOrDefault(peer => peer.PeerId == selectedPeer);
        var shares = media.State?.Shares.Where(share => share.PeerId == selectedPeer).Take(2).ToArray();
        var selectedShare = shares is [{ } sole] ? sole : null;
        shareStatus.Text = selectedShare?.Progress?.Phase switch
        {
            null or MediaSharePhase.Unknown => null,
            MediaSharePhase.Complete => "Up to date",
            MediaSharePhase.AwaitingAcceptance => "Share invitation pending",
            var phase => phase.ToString()
        };
        shareStatus.IsVisible = shareStatus.Text is not null;
        var checkpoint = selected is { Kind: MediaPeerKind.Android } ? media.TransferForDevice(selected.PeerId) : null;
        transfer.Project(checkpoint);
        receivingFolder.Text = checkpoint?.ReceivingFolder is { } folder ? $"Destination: {folder}" : null;
        receivingFolder.IsVisible = receivingFolder.Text is not null;
        lastVerified.Text = checkpoint?.LastVerifiedAt is { } verified
            ? $"Last verified progress: {verified.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
            : null;
        lastVerified.IsVisible = lastVerified.Text is not null;
        rescan.CommandParameter = selectedShare?.ShareId;
        rescan.IsEnabled = !media.IsWriting && !opening && selected is { Kind: MediaPeerKind.PcMirror } && selectedShare is not null;
        editList.CommandParameter = selected?.PeerId;
        editList.IsEnabled = !media.IsWriting && !opening && selected is { Kind: MediaPeerKind.Android };
    }

    private static TextBlock Heading(string text, int size) => new() { Text = text, FontSize = size, FontWeight = FontWeight.SemiBold };

    /// <summary>Projects one existing PC share and binds its exact command parameter.</summary>
    /// <remarks>2026-11-26: Consume only observed counts and phase for FR-FILESYNC-001#ac-mirror.</remarks>
    private sealed class MirrorCard : Border
    {
        private readonly TextBlock name = Heading(string.Empty, 21);
        private readonly TextBlock phase = Heading(string.Empty, 14);
        private readonly TextBlock files = new();
        private readonly ProgressBar progress = new() { Height = 5 };
        private readonly Button pause;
        private readonly Button resume;

        internal MirrorCard(MediaSyncViewModel media, Guid shareId)
        {
            var suffix = shareId.ToString("N");
            AutomationProperties.SetAutomationId(phase, $"Sync.Mirror.{suffix}.Phase");
            AutomationProperties.SetAutomationId(files, $"Sync.Mirror.{suffix}.Files");
            pause = LibraryView.IconButton("Pause mirror", $"SCR49.C01.{suffix}", "M 2,1 H 5 V 13 H 2 Z M 8,1 H 11 V 13 H 8 Z", media.PauseMirrorCommand);
            resume = LibraryView.IconButton("Resume mirror", $"SCR49.C02.{suffix}", "M 2,1 L 12,7 L 2,13 Z", media.ResumeMirrorCommand);
            BorderBrush = Brushes.LightGray;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(5);
            Width = 300;
            this.WithSpacing(margin: new Thickness(0, 0, 12, 12), padding: new Thickness(15));
            Child = new StackPanel { Children = { name, phase, progress, files, pause, resume } }.WithSpacing(gap: 12);
        }

        internal void Project(MediaPeer peer, MediaShare share)
        {
            name.Text = peer.Name;
            var condition = share.Progress?.Phase ?? (share.Paused ? MediaSharePhase.Paused : MediaSharePhase.Unknown);
            phase.Text = condition switch
            {
                MediaSharePhase.AwaitingAcceptance => "Share invitation pending",
                MediaSharePhase.Unknown => "Share status unknown",
                _ => condition.ToString()
            };
            files.IsVisible = progress.IsVisible = share.Progress is { FilesReceived: not null, TotalFiles: not null };
            if (share.Progress is { FilesReceived: { } current, TotalFiles: { } maximum })
            {
                files.Text = string.Format(CultureInfo.CurrentCulture, "{0:N0} of {1:N0} files", current, maximum)
                    + (condition == MediaSharePhase.Paused ? " · Paused" : string.Empty);
                progress.Maximum = Math.Max(1, maximum);
                progress.Value = current;
            }
            pause.CommandParameter = resume.CommandParameter = share;
            var actionable = condition is not (MediaSharePhase.AwaitingAcceptance or MediaSharePhase.Unknown);
            pause.IsVisible = actionable && !share.Paused;
            resume.IsVisible = actionable && share.Paused;
        }

        internal void SetBusy(bool busy) => pause.IsEnabled = resume.IsEnabled = !busy;
    }
}
