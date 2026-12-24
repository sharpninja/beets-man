using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Composes the Android device, selected player, staged list, and export review.</summary>
/// <remarks>2026-11-26: Bind STB10 device selection, staged export and transfer to FR-FILESYNC-001#ac-layouts, ac-playlist-drop and ac-safety.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class SyncWorkspaceView : UserControl
{
    private readonly MediaSyncViewModel media;
    private readonly SyncListViewModel list;
    private readonly DeviceExportViewModel export;
    private readonly ComboBox devices = new() { PlaceholderText = "Select a device", DisplayMemberBinding = new Binding(nameof(MediaPeer.Name)) };
    private readonly ComboBox players = new() { PlaceholderText = "Select a player", DisplayMemberBinding = new Binding(nameof(DeviceProfile.Name)) };
    private readonly SyncTransferStatus transfer;
    private readonly Button preview;
    private readonly Button selectLayout;
    private readonly SyncListView staged;
    private bool projecting;
    private bool selecting;
    private Cursor? wait;

    /// <summary>Builds the shared Sync list from the window's live media and export owners.</summary>
    internal SyncWorkspaceView(MediaSyncViewModel media, SyncListViewModel list, DeviceExportViewModel export, bool hasMediaHost = true)
    {
        this.media = media;
        this.list = list;
        this.export = export;
        HasMediaHost = hasMediaHost;
        staged = new SyncListView(list);
        Review = new SyncExportReview(export, DeviceName);
        LayoutReview = new AndroidLayoutReview(export, list, DeviceName).Dialog;
        TransferReview = new TransferErrorReview(media).Dialog;
        transfer = new SyncTransferStatus(media, "Sync.Transfer");
        selectLayout = LibraryView.IconButton("Select layout", "SCR50.C01", AndroidLayoutReview.LayoutGlyph, export.OpenLayoutEditorCommand);
        preview = LibraryView.IconButton("Review files to sync", "SCR50.C02", AndroidLayoutReview.PreviewGlyph, export.PreviewCommand);
        AutomationProperties.SetName(devices, "Device");
        AutomationProperties.SetName(players, "Player");
        AutomationProperties.SetAutomationId(devices, "Sync.Device");
        AutomationProperties.SetAutomationId(players, "Sync.Player");
        devices.SelectionChanged += ChoosePeer;
        players.SelectionChanged += ChooseProfile;

        var header = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Sync list", FontSize = 20, FontWeight = FontWeight.SemiBold },
                devices,
                players,
                selectLayout
            }
        }.WithSpacing(gap: 6);
        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Children = { header, staged, transfer, preview }
        }.WithSpacing(rowGap: 10);
        Grid.SetRow(staged, 1);
        Grid.SetRow(transfer, 2);
        Grid.SetRow(preview, 3);
        Content = layout;
        AttachedToVisualTree += (_, _) =>
        {
            media.PropertyChanged += ModelChanged;
            list.PropertyChanged += ModelChanged;
            export.PropertyChanged += ModelChanged;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            media.PropertyChanged -= ModelChanged;
            list.PropertyChanged -= ModelChanged;
            export.PropertyChanged -= ModelChanged;
            Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        Refresh();

        string? DeviceName(Guid id) => media.State?.Peers.FirstOrDefault(peer => peer.PeerId == id)?.Name;
    }

    /// <summary>Exposes the dialog for the owning window to present above the Library.</summary>
    internal SyncExportReview Review { get; }

    /// <summary>Gets the tentative layout chooser attached beside the export review.</summary>
    /// <remarks>2026-11-26: Keep SCR52 on the existing modal host for FR-FILESYNC-001#ac-layouts.</remarks>
    internal Border LayoutReview { get; }

    /// <summary>Gets the transfer recovery dialog for the owning window.</summary>
    /// <remarks>2026-11-26: Attach SCR55 for FR-FILESYNC-001#ac-safety.</remarks>
    internal Border TransferReview { get; }

    /// <summary>Gets whether the owning desktop is configured for host-backed Sync.</summary>
    /// <remarks>2026-11-26: Keep standalone Library usable for FR-DISPATCH-001#ac-responsive.</remarks>
    internal bool HasMediaHost { get; }

    /// <summary>Creates a directory sharing the same host-backed media state without changing device selection.</summary>
    /// <remarks>2026-11-26: Keep the FR-FILESYNC-001#ac-mirror workspace and the Android export pane independent.</remarks>
    /// <remarks>2026-11-27: Expose the Instances tab only for a configured registry for FR-RECORDS-001#ac-register.</remarks>
    /// <remarks>2026-11-27: Carry both Records reviews through the existing Sync workspace for FR-RECORDS-001#ac-offline.</remarks>
    internal SyncDirectoryView? CreateDirectory(ShellViewModel shell, RegisteredInstancesPanel? instances = null, ReplicaRecordsPanel? records = null,
        DirectPeerSyncView? direct = null) =>
        HasMediaHost || instances is not null ? new(media, shell, list, export, instances, records, direct, HasMediaHost) { IsVisible = false } : null;

    /// <summary>Loads the known devices when the operator opens Sync.</summary>
    internal Task OpenAsync() => HasMediaHost && media.State is null && media.LoadCommand.CanExecute(null)
        ? media.LoadCommand.ExecuteAsync(null) : Task.CompletedTask;

    private async void ChoosePeer(object? sender, SelectionChangedEventArgs args)
    {
        if (!projecting && !selecting && devices.SelectedItem is MediaPeer peer && media.SelectedPeerId != peer.PeerId &&
            media.LoadCommand.CanExecute(peer.PeerId))
            await SelectAsync(() => media.LoadCommand.ExecuteAsync(peer.PeerId));
    }

    private async void ChooseProfile(object? sender, SelectionChangedEventArgs args)
    {
        if (!projecting && !selecting && players.SelectedItem is DeviceProfile profile &&
            (list.Target.ProfileId != profile.ProfileId || list.Target.ProfileRevision != profile.Revision) &&
            export.SelectStagingProfileCommand.CanExecute(profile))
            await SelectAsync(() => export.SelectStagingProfileCommand.ExecuteAsync(profile));
    }

    /// <summary>Suppresses edits against the previous plan while the current selection is loading.</summary>
    /// <remarks>2026-11-26: Isolate the Sync pane's wait pointer and stage gate for FR-DISPATCH-001#ac-wait-pointer and FR-FILESYNC-001#ac-playlist-drop.</remarks>
    private async Task SelectAsync(Func<Task> load)
    {
        selecting = true;
        Refresh();
        try { await load(); }
        finally
        {
            selecting = false;
            Refresh();
        }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Refresh();

    /// <summary>Projects the device and player snapshot without resubmitting choices on refresh.</summary>
    private void Refresh()
    {
        var peers = media.State?.Peers.Where(peer => peer.Kind == MediaPeerKind.Android).ToArray() ?? [];
        var profiles = export.Layouts?.DeviceId == media.SelectedPeerId ? export.Layouts?.Profiles.ToArray() ?? [] : [];
        var current = profiles.FirstOrDefault(profile => profile.ProfileId == list.Target.ProfileId && profile.Revision == list.Target.ProfileRevision);
        projecting = true;
        try
        {
            // While a request is pending, retain the exact choice displayed by the operator.
            if (!selecting)
            {
                if (devices.ItemsSource is not IEnumerable<MediaPeer> beforePeers || !beforePeers.SequenceEqual(peers))
                    devices.ItemsSource = peers;
                devices.SelectedItem = peers.FirstOrDefault(peer => peer.PeerId == media.SelectedPeerId);
                if (players.ItemsSource is not IEnumerable<DeviceProfile> beforePlayers || !beforePlayers.SequenceEqual(profiles))
                    players.ItemsSource = profiles;
                players.SelectedItem = current;
            }
        }
        finally { projecting = false; }
        var blocked = selecting || export.IsInteractionBlocked;
        Cursor = blocked ? wait ??= new Cursor(StandardCursorType.Wait) : null;
        devices.IsEnabled = !blocked && peers.Length > 0;
        players.IsEnabled = !blocked && profiles.Length > 0;
        selectLayout.IsEnabled = HasMediaHost && !blocked && !export.IsWriting && media.SelectedPeerId is not null;
        staged.IsEnabled = !blocked;
        preview.CommandParameter = current is not null ? new LayoutPreviewInput(current) : null;
        preview.IsEnabled = !blocked && current is not null && list.Plan is { Entries.IsDefaultOrEmpty: false };
        transfer.Project(HasMediaHost ? media.TransferForDevice(media.SelectedPeerId) : null, media.Failure is not null ? "The device list could not be loaded." :
            export.Failure is not null && export.PreviewResult is null ? "The export preview could not be loaded." : null);
    }
}
