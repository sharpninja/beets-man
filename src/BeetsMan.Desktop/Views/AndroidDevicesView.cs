using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the selected Android registration, committed layout, and observed export.</summary>
/// <remarks>2026-11-26: Bind SCR50 and the STB10 publication destination for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
/// <remarks>2026-11-26: Show the registered Android Syncthing ID prefix in SCR50 for FR-FILESYNC-001#ac-layouts.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class AndroidDevicesView : StackPanel
{
    private readonly MediaSyncViewModel media;
    private readonly SyncListViewModel list;
    private readonly DeviceExportViewModel export;
    private readonly Dictionary<Guid, (Button Button, TextBlock Summary, TextBlock SyncthingId)> rows = [];
    private readonly StackPanel devices = new StackPanel().WithSpacing(gap: 8);
    private readonly TextBlock heading = Label("Select an Android device", 20);
    private readonly TextBlock assignment = Label(null);
    private readonly TextBlock folderCaption = Label("Storage root");
    private readonly TextBlock folder = Label(null);
    private readonly SyncTransferStatus transfer;
    private readonly Button layout;
    private readonly Button preview;
    private Cursor? wait;

    /// <summary>Uses the same layout and publish commands as the staged list.</summary>
    internal AndroidDevicesView(MediaSyncViewModel media, SyncListViewModel list, DeviceExportViewModel export)
    {
        this.media = media;
        this.list = list;
        this.export = export;
        this.WithSpacing(gap: 16);
        AutomationProperties.SetAutomationId(this, "Sync.AndroidDevices.Page");
        AutomationProperties.SetAutomationId(assignment, "Sync.Android.AssignedProfile");
        AutomationProperties.SetAutomationId(folder, "Sync.Android.ReceivingFolder");
        transfer = new(media, "Sync.Android.Transfer");
        layout = LibraryView.IconButton("Select layout", "SCR50.C01", AndroidLayoutReview.LayoutGlyph, export.OpenLayoutEditorCommand);
        preview = LibraryView.IconButton("Review files to sync", "SCR50.C02", AndroidLayoutReview.PreviewGlyph, export.PreviewCommand);
        preview.HorizontalAlignment = HorizontalAlignment.Right;
        var profile = new Grid { ColumnDefinitions = new("*,Auto"), Children = { assignment, layout } }.WithSpacing(columnGap: 10);
        Grid.SetColumn(layout, 1);
        var details = new StackPanel { Children =
        {
            heading, Label("Assigned player profile"), profile, folderCaption, folder, Label("Transfer progress"), transfer, preview
        } }.WithSpacing(gap: 12);
        var panel = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Child = details }.WithSpacing(padding: new Thickness(16));
        var columns = new Grid { ColumnDefinitions = new("260,*"), Children = { devices, panel } }.WithSpacing(columnGap: 18);
        Grid.SetColumn(panel, 1);
        Children.Add(Label("Android devices", 28));
        Children.Add(columns);
        AttachedToVisualTree += (_, _) =>
        {
            media.PropertyChanged += ProjectChange;
            export.PropertyChanged += ProjectChange;
            list.PropertyChanged += ProjectChange;
            media.SelectDirectoryAndroidCommand.PropertyChanged += SelectionChanged;
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            media.PropertyChanged -= ProjectChange;
            export.PropertyChanged -= ProjectChange;
            list.PropertyChanged -= ProjectChange;
            media.SelectDirectoryAndroidCommand.PropertyChanged -= SelectionChanged;
            Cursor = null;
            wait?.Dispose();
            wait = null;
        };
    }

    private void ProjectChange(object? sender, PropertyChangedEventArgs args) => Project();

    private void SelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            Project();
    }

    /// <summary>Reuses the confirmed profile and gates every action on the selected device and staged plan.</summary>
    /// <remarks>2026-11-26: Keep transfer observations scoped to the approved receiving share for FR-FILESYNC-001#ac-safety.</remarks>
    private void Project()
    {
        var android = media.State?.Peers.Where(peer => peer.Kind == MediaPeerKind.Android).ToArray() ?? [];
        var selected = android.FirstOrDefault(peer => peer.PeerId == media.SelectedPeerId);
        var selecting = media.SelectDirectoryAndroidCommand.IsRunning;
        var blocked = selecting || export.IsInteractionBlocked;
        Cursor = blocked ? wait ??= new(StandardCursorType.Wait) : null;
        ProjectRows(android, selected?.PeerId, blocked || media.IsWriting);
        var layouts = selected is not null && export.Layouts?.DeviceId == selected.PeerId ? export.Layouts : null;
        var chosen = layouts?.ActiveProfile is { } active
            ? layouts.Profiles.FirstOrDefault(profile => profile.ProfileId == active.ProfileId && profile.Revision == active.Revision) : null;
        var checkpoint = media.TransferForDevice(selected?.PeerId);
        heading.Text = selected is null ? "Select an Android device" : $"Export for {selected.Name}";
        assignment.Text = chosen is null ? "No player profile assigned" :
            string.Join(" · ", new[] { chosen.Name, chosen.RelativePathTemplate, AndroidLayoutReview.DescribeFormat(chosen.PlaylistFormat) }
                .Where(value => !string.IsNullOrEmpty(value)));
        folderCaption.Text = checkpoint?.ReceivingFolder is null && chosen?.SuggestedRoot is not null ? "Suggested storage root" : "Storage root";
        folder.Text = checkpoint?.ReceivingFolder ?? chosen?.SuggestedRoot ?? "Unavailable";
        transfer.Project(checkpoint, selected is null ? null : "No transfer observed");
        layout.IsEnabled = !blocked && !export.IsWriting && layouts is not null;
        var stagedProfile = layouts?.Profiles.FirstOrDefault(profile =>
            profile.ProfileId == list.Target.ProfileId && profile.Revision == list.Target.ProfileRevision);
        preview.CommandParameter = stagedProfile is null ? null : new LayoutPreviewInput(stagedProfile);
        preview.IsEnabled = !blocked && !export.IsWriting && stagedProfile is not null &&
            list.Plan is { PlanId: not null, PlanRevision: > 0, Entries.IsDefaultOrEmpty: false } plan && plan.DeviceId == layouts!.DeviceId;
    }

    /// <summary>Updates device rows without replacing a control while the host observes its connection.</summary>
    private void ProjectRows(MediaPeer[] android, Guid? selected, bool blocked)
    {
        foreach (var retired in rows.Keys.Where(id => !android.Any(peer => peer.PeerId == id)).ToArray())
        {
            devices.Children.Remove(rows[retired].Button);
            rows.Remove(retired);
        }
        foreach (var peer in android)
        {
            if (!rows.TryGetValue(peer.PeerId, out var row))
            {
                var summary = Label(null);
                var nativeId = Label(null, 12);
                var button = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Command = media.SelectDirectoryAndroidCommand,
                    CommandParameter = peer.PeerId, Content = new StackPanel { Children = { summary, nativeId } }.WithSpacing(gap: 2) };
                var controlId = $"Sync.Android.Device.{peer.PeerId:N}";
                AutomationProperties.SetAutomationId(button, controlId);
                AutomationProperties.SetAutomationId(nativeId, controlId + ".SyncthingId");
                row = (button, summary, nativeId);
                rows.Add(peer.PeerId, row);
                devices.Children.Add(button);
            }
            var connection = peer.ConnectionKnown ? peer.Connected ? "Connected" : "Disconnected" : "Connection unknown";
            row.Summary.Text = $"{peer.Name} · {connection}";
            row.SyncthingId.Text = peer.SyncthingDeviceIdPrefix is { } prefix ? $"Syncthing ID · {prefix}…" : null;
            row.SyncthingId.IsVisible = row.SyncthingId.Text is not null;
            row.Button.FontWeight = peer.PeerId == selected ? FontWeight.SemiBold : FontWeight.Normal;
            row.Button.IsEnabled = !blocked;
        }
    }

    private static TextBlock Label(string? text, int size = 14) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
}
