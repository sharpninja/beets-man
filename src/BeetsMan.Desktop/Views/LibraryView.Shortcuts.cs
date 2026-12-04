using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

internal sealed partial class LibraryView
{
    /// <summary>Dispatches a resolved in-app gesture to the same command as the corresponding visible action.</summary>
    /// <remarks>2026-11-26: Execute accepted contextual assignments for FR-SETTINGS-001#ac-shortcuts while respecting native text input.</remarks>
    private void BindContextualShortcuts(ShellViewModel navigation, PlaybackViewModel playback, ShortcutsViewModel shortcuts)
    {
        AddHandler(KeyDownEvent, async (_, args) =>
        {
            if (shortcuts.IsKeyboardCaptured || navigation.State is not { } initial || TopLevel.GetTopLevel(this) is not { } window ||
                IsTextEntry(window, args) || ShortcutKeys.FromEvent(args) is not { } gesture)
                return;
            var scopes = ScopeFor(initial);
            var binding = await shortcuts.ResolveAsync(scopes, gesture, CancellationToken.None);
            if (binding is not { } match || match.Gesture != gesture || !scopes.Contains(match.Scope) ||
                TopLevel.GetTopLevel(this) != window || navigation.State?.Revision != initial.Revision ||
                shortcuts.IsKeyboardCaptured || IsTextEntry(window, args))
                return;
            args.Handled = true;
            await (match.ActionId switch
            {
                ShortcutCatalog.PlayPause => ExecuteAsync(playback.PlayPauseCommand),
                ShortcutCatalog.SkipNext => ExecuteAsync(playback.NextCommand),
                ShortcutCatalog.SkipPrevious => ExecuteAsync(playback.PreviousCommand),
                ShortcutCatalog.Stop => ExecuteAsync(playback.StopCommand),
                ShortcutCatalog.ToggleAutoFade => ExecuteAsync(playback.ToggleAutoFadeCommand, playback.State?.Output?.AutoFadeEnabled != true),
                ShortcutCatalog.SearchLibrary => OpenLibraryFromShortcutAsync(navigation, focusSearch: true),
                ShortcutCatalog.OpenLibrary => OpenLibraryFromShortcutAsync(navigation, focusSearch: false),
                ShortcutCatalog.CloseDialog when !initial.Overlays.IsDefaultOrEmpty =>
                    ExecuteAsync(navigation.CancelDialogCommand, initial.Overlays[^1].OverlayId),
                _ => Task.CompletedTask
            });
        }, RoutingStrategies.Bubble);

        static bool IsTextEntry(TopLevel window, KeyEventArgs args) =>
            window.FocusManager?.GetFocusedElement() is TextBox && args.Key != Key.Escape &&
            (args.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;

        static ImmutableArray<string> ScopeFor(ShellState shell)
        {
            var scopes = ImmutableArray.CreateBuilder<string>(3);
            if (!shell.Overlays.IsDefaultOrEmpty)
                scopes.Add(ShortcutScopes.Dialog);
            if (shell.Route.Workspace == Workspace.Library && shell.Mode == PresentationMode.Normal)
                scopes.Add(ShortcutScopes.Library);
            scopes.Add(ShortcutScopes.Player);
            return scopes.ToImmutable();
        }
    }

    /// <summary>Reveals and focuses the Library search field for a resolved Search library gesture.</summary>
    /// <remarks>2026-11-26: Use the same Library route as visible navigation for FR-SETTINGS-001#ac-shortcuts.</remarks>
    private async Task OpenLibraryFromShortcutAsync(ShellViewModel navigation, bool focusSearch)
    {
        if (navigation.State?.Mode != PresentationMode.Normal)
            await ExecuteAsync(navigation.ChangePresentationCommand, new ModeSelection(PresentationMode.Normal));
        if (navigation.State?.Route.Workspace != Workspace.Library)
            await ExecuteAsync(navigation.NavigateCommand, new WorkspaceRoute(Workspace.Library));
        if (navigation.State is { Mode: PresentationMode.Normal, Route.Workspace: Workspace.Library })
        {
            showLibrary?.Invoke();
            if (focusSearch)
                search.Focus();
        }
    }

    private static Task ExecuteAsync(IAsyncRelayCommand command, object? parameter = null) =>
        command.CanExecute(parameter) ? command.ExecuteAsync(parameter) : Task.CompletedTask;
}
