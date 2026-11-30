using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows Action Error over the playlist that produced the typed save failure.</summary>
/// <remarks>2026-11-27: Bind SCR04 and STB02 to the owning save and focus state for FR-DISPATCH-001#ac-routing and ac-update.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class PlaylistSaveError
{
    private readonly PlaylistDraftViewModel draft;
    private readonly ShellViewModel shell;
    private readonly ActionErrorViewModel error;
    private readonly TextBox name;
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock result = new();
    private readonly TextBlock correlation = new();
    private readonly Button dismiss;
    private readonly Button close;
    private readonly Button retry;
    private Guid? displayedOverlay;
    private Cursor? wait;

    /// <summary>Creates the shared modal frame and binds its controls to the existing Action Error commands.</summary>
    internal PlaylistSaveError(PlaylistDraftViewModel draft, ShellViewModel shell, ActionErrorViewModel error, TextBox name)
    {
        this.draft = draft;
        this.shell = shell;
        this.error = error;
        this.name = name;
        close = LibraryView.IconButton("Close Action Error", "SCR04.Close", CliPlaybackPanel.CloseGlyph, error.DismissCommand);
        dismiss = LibraryView.IconButton("Dismiss", "SCR04.C01", CliPlaybackPanel.CloseGlyph, error.DismissCommand);
        retry = LibraryView.IconButton("Retry", "SCR04.C02", SyncDirectoryView.RefreshGlyph, null);
        retry.Click += async (_, _) => await RetryAsync();
        AutomationProperties.SetAutomationId(message, "SCR04.Message");
        AutomationProperties.SetAutomationId(correlation, "SCR04.Correlation");

        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        heading.Children.Add(new TextBlock { Text = "Action Error", FontSize = 24, FontWeight = FontWeight.SemiBold });
        Grid.SetColumn(close, 1);
        heading.Children.Add(close);
        var details = new Grid { ColumnDefinitions = new ColumnDefinitions("125,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") }.WithSpacing(columnGap: 12, rowGap: 12);
        AddDetail(0, "Operation", new TextBlock { Text = "Save playlist" });
        AddDetail(1, "Result", result);
        AddDetail(2, "Correlation ID", correlation);
        var feedback = new StackPanel
        {
            Children = { new TextBlock { Text = "Playlist could not be saved", FontWeight = FontWeight.SemiBold }, message }
        }.WithSpacing(gap: 5);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { dismiss, retry } }.WithSpacing(gap: 8);
        Dialog = WorkspaceDialog.Frame(new StackPanel { Children = { heading, feedback, details, actions } }.WithSpacing(gap: 20), 530, centered: true);
        Dialog.IsVisible = false;
        AutomationProperties.SetAutomationId(Dialog, "SCR04");
        AutomationProperties.SetName(Dialog, "Action Error");
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            shell.PropertyChanged += SourceChanged;
            draft.PropertyChanged += SourceChanged;
            error.RetryCommand.PropertyChanged += RetryChanged;
            Project();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            shell.PropertyChanged -= SourceChanged;
            draft.PropertyChanged -= SourceChanged;
            error.RetryCommand.PropertyChanged -= RetryChanged;
            Dialog.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && dismiss.IsEffectivelyEnabled)
            {
                error.DismissCommand.Execute(null);
                args.Handled = true;
            }
        };

        void AddDetail(int row, string label, TextBlock value)
        {
            var title = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold };
            Grid.SetRow(title, row);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            details.Children.Add(title);
            details.Children.Add(value);
        }
    }

    /// <summary>Gets the modal hosted by the owning Library workspace.</summary>
    internal Border Dialog { get; }

    /// <summary>Shows only failures from the clicked Save and pins them to the current draft and window.</summary>
    /// <remarks>2026-11-27: Ignore a stale save feedback attempt after the draft or route has changed under FR-DISPATCH-001#ac-update.</remarks>
    internal void BindSave(Button save)
    {
        var command = draft.SaveCommand;
        save.IsEnabled = command.CanExecute(null);
        save.AttachedToVisualTree += (_, _) =>
        {
            command.CanExecuteChanged += AvailabilityChanged;
            AvailabilityChanged(null, EventArgs.Empty);
        };
        save.DetachedFromVisualTree += (_, _) => command.CanExecuteChanged -= AvailabilityChanged;
        save.Click += async (_, _) =>
        {
            if (!command.CanExecute(null) || draft.Draft is not { } current)
                return;
            var route = shell.State?.Route;
            var submittedName = draft.Name;
            var scope = draft.Scope;
            var previous = draft.Failure;
            await command.ExecuteAsync(null);
            if (draft.Failure is { } failure && failure.Stamp != previous?.Stamp && failure.Stamp.Scope == scope &&
                draft.Draft == current && draft.Name == submittedName && save.IsEffectivelyVisible && TopLevel.GetTopLevel(save) is not null &&
                shell.State is { Overlays.IsEmpty: true } state && state.Route == route)
                await shell.OpenOverlayAsync(scope.OwnerId, new OverlayIntent.PlaylistSaveError(), CancellationToken.None);
        };

        void AvailabilityChanged(object? sender, EventArgs args) => save.IsEnabled = command.CanExecute(null);
    }

    /// <summary>Formats the validation result for both the overlay and the corrected inline draft.</summary>
    /// <remarks>2026-11-27: Show the approved STB02 message for FR-DISPATCH-001#ac-update.</remarks>
    internal static string Message(PresentationFailure failure) => failure.Issues.Count > 0
        ? string.Join(Environment.NewLine, failure.Issues.Select(issue => issue.Code == "required-playlist-name"
            ? "A playlist name is required." : issue.Code))
        : failure.Code ?? "The playlist could not be saved.";

    private OverlayState? ActiveOverlay() => shell.State?.Overlays.LastOrDefault() is { Intent: OverlayIntent.PlaylistSaveError } overlay &&
        overlay.OwnerId == draft.Scope.OwnerId ? overlay : null;

    private async Task RetryAsync()
    {
        if (ActiveOverlay() is not { } overlay || !error.RetryCommand.CanExecute(null))
            return;
        await error.RetryCommand.ExecuteAsync(null);
        if (draft.Failure is null && ActiveOverlay()?.OverlayId == overlay.OverlayId)
            await shell.CloseAsync(overlay.OverlayId, OverlayCloseReason.Close, CancellationToken.None);
    }

    private void SourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ShellViewModel.State) or nameof(PresentationViewModel.Failure))
            Project();
        else if (ReferenceEquals(sender, shell) && args.PropertyName == nameof(PresentationViewModel.IsWriting))
            error.DismissCommand.NotifyCanExecuteChanged();
    }

    private void RetryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            ProjectControls();
    }

    /// <summary>Refreshes feedback on retry while retaining the same overlay and restores the editable name after dismissal.</summary>
    private void Project()
    {
        if (ActiveOverlay() is { } overlay)
        {
            if (draft.Failure is { } failure)
            {
                error.Show(overlay.OverlayId, failure);
                message.Text = Message(failure);
                result.Text = failure.Kind switch
                {
                    PresentationFailureKind.Invalid => "Validation failed",
                    PresentationFailureKind.Conflict => "Playlist changed",
                    _ => "Save failed"
                };
                correlation.Text = failure.Stamp.CorrelationId.ToString();
            }
            if (displayedOverlay != overlay.OverlayId)
            {
                displayedOverlay = overlay.OverlayId;
                Dialog.IsVisible = true;
                dismiss.Focus();
            }
            ProjectControls();
        }
        else if (displayedOverlay is { } id)
        {
            displayedOverlay = null;
            error.Clear(id);
            Dialog.Cursor = null;
            Dialog.IsVisible = false;
            if (shell.State is { Overlays.IsEmpty: true } && name.IsEffectivelyEnabled && name.IsEffectivelyVisible)
                name.Focus();
        }
    }

    private void ProjectControls()
    {
        var blocked = error.RetryCommand.IsRunning;
        close.IsEnabled = dismiss.IsEnabled = !blocked;
        retry.IsEnabled = !blocked && error.RetryCommand.CanExecute(null);
        Dialog.Cursor = Dialog.IsVisible && blocked ? wait ??= new(StandardCursorType.Wait) : null;
    }
}
