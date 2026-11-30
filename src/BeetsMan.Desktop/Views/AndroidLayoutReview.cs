using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Reviews a proposed Android layout without changing the committed profile or the current Sync list.</summary>
/// <remarks>2026-11-26: Bind SCR52 to the host's eligible profiles and scoped preview for FR-FILESYNC-001#ac-layouts.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class AndroidLayoutReview
{
    internal const string PreviewGlyph = "F0 M 0,7 Q 7,-1 14,7 Q 7,15 0,7 Z M 2,7 Q 7,2 12,7 Q 7,12 2,7 Z M 5,7 A 2,2 0 1 0 9,7 A 2,2 0 1 0 5,7 Z";
    internal const string LayoutGlyph =
        "F0 M 1,2 H 13 V 12 H 1 Z M 2.2,3.2 H 4.6 V 10.8 H 2.2 Z M 5.8,3.2 H 8.2 V 10.8 H 5.8 Z M 9.4,3.2 H 11.8 V 10.8 H 9.4 Z";
    private readonly DeviceExportViewModel export;
    private readonly SyncListViewModel list;
    private readonly Func<Guid, string?> deviceName;
    private readonly ComboBox profiles = Named(new ComboBox
        { DisplayMemberBinding = new Binding(nameof(DeviceProfile.Name)) }, "Sync.LayoutReview.Profile");
    private readonly TextBlock context = Wrapping();
    private readonly TextBlock root = Named(Wrapping(), "Sync.LayoutReview.Root");
    private readonly TextBlock format = Named(Wrapping(), "Sync.LayoutReview.Format");
    private readonly TextBlock template = Wrapping();
    private readonly TextBlock status = Wrapping();
    private readonly Button preview;
    private readonly Button cancel;
    private Cursor? wait;

    /// <summary>Binds the chooser to the same device scope and staged plan as the Sync workspace.</summary>
    /// <remarks>2026-11-26: Keep the FR-FILESYNC-001#ac-layouts choice tentative until publication.</remarks>
    internal AndroidLayoutReview(DeviceExportViewModel export, SyncListViewModel list, Func<Guid, string?> deviceName)
    {
        this.export = export;
        this.list = list;
        this.deviceName = deviceName;
        AutomationProperties.SetName(profiles, "Player profile");
        preview = LibraryView.IconButton("Preview layout", "SCR52.C01", PreviewGlyph, export.PreviewLayoutCommand);
        cancel = LibraryView.IconButton("Cancel layout", "SCR52.C02", CliPlaybackPanel.CloseGlyph, export.CancelLayoutEditorCommand);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, preview } }.WithSpacing(gap: 8);
        Dialog = Named(WorkspaceDialog.Frame(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Android Layout", FontSize = 24, FontWeight = FontWeight.SemiBold }, context,
                Label("Player profile"), profiles, Label("Suggested root"), root, Label("Playlist format"), format,
                Label("Audio path template"), template, status, actions
            }
        }.WithSpacing(gap: 8), maxWidth: 550, centered: true), "Sync.LayoutReview");
        Dialog.IsVisible = false;
        profiles.SelectionChanged += (_, _) => ProjectChoice();
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            export.PropertyChanged += ModelChanged;
            list.PropertyChanged += ModelChanged;
            export.OpenLayoutEditorCommand.PropertyChanged += CommandChanged;
            Project();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            export.PropertyChanged -= ModelChanged;
            list.PropertyChanged -= ModelChanged;
            export.OpenLayoutEditorCommand.PropertyChanged -= CommandChanged;
            Dialog.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && cancel.IsEffectivelyEnabled)
            {
                export.CancelLayoutEditorCommand.Execute(null);
                args.Handled = true;
            }
        };
    }

    /// <summary>Gets the overlay attached to the shared Library workspace.</summary>
    internal Border Dialog { get; }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void CommandChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            Project();
    }

    /// <summary>Projects the current player's confirmed fields while retaining the operator's tentative choice.</summary>
    /// <remarks>2026-11-26: Keep SCR52 editable after a read and show the pointer only for a blocked write.</remarks>
    private void Project()
    {
        var opening = export.IsLayoutEditorOpen && !Dialog.IsVisible;
        Dialog.IsVisible = export.IsLayoutEditorOpen;
        if (!Dialog.IsVisible)
        {
            Dialog.Cursor = null;
            return;
        }

        var available = export.Layouts is { } layouts && layouts.DeviceId == list.Target.DeviceId ? layouts.Profiles.ToArray() : [];
        var selection = !opening ? profiles.SelectedItem as DeviceProfile : null;
        if (profiles.ItemsSource is not IEnumerable<DeviceProfile> before || !before.SequenceEqual(available))
            profiles.ItemsSource = available;
        profiles.SelectedItem = selection is not null && available.Contains(selection) ? selection :
            available.FirstOrDefault(profile => export.Layouts?.ActiveProfile == new DeviceLayoutAssignment(profile.ProfileId, profile.Revision)) ??
            available.FirstOrDefault(profile => profile.ProfileId == list.Target.ProfileId && profile.Revision == list.Target.ProfileRevision) ??
            available.FirstOrDefault();
        context.Text = deviceName(list.Target.DeviceId);
        Dialog.Cursor = export.IsInteractionBlocked ? wait ??= new Cursor(StandardCursorType.Wait) : null;
        profiles.IsEnabled = !export.IsInteractionBlocked && available.Length > 0;
        cancel.IsEnabled = !export.IsInteractionBlocked;
        ProjectChoice();
        if (opening)
            Dispatcher.UIThread.Post(() => { if (Dialog.IsVisible) profiles.Focus(); }, DispatcherPriority.Input);
    }

    private void ProjectChoice()
    {
        var profile = profiles.SelectedItem as DeviceProfile;
        root.Text = profile?.SuggestedRoot;
        format.Text = DescribeFormat(profile?.PlaylistFormat);
        template.Text = profile?.RelativePathTemplate;
        var hasPlan = list.Plan is { PlanId: not null, PlanRevision: > 0, Entries.IsDefaultOrEmpty: false };
        preview.CommandParameter = profile;
        preview.IsEnabled = profile is not null && hasPlan && !export.IsWriting && !export.OpenLayoutEditorCommand.IsRunning;
        status.Text = export.Failure is { } error ? error.Code ?? string.Join(Environment.NewLine, error.Issues.Select(issue => issue.Code)) :
            !hasPlan && profile is not null ? "Stage files in the Sync list before previewing this layout." : null;
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
    }

    /// <summary>Describes the selected player's file format in SCR50 and SCR52.</summary>
    /// <remarks>2026-11-26: Reuse the format labels for FR-FILESYNC-001#ac-layouts.</remarks>
    internal static string? DescribeFormat(string? format) => format switch
    {
        "relative-utf8-m3u8" => "M3U8 · Relative paths",
        "relative-utf8-m3u" => "M3U · Relative paths",
        _ => format
    };

    private static TextBlock Wrapping() => new() { TextWrapping = TextWrapping.Wrap };

    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
