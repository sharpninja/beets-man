using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the active native configuration and reviews an app-owned import default before applying it.</summary>
/// <remarks>2026-12-12: TEST-SETTINGS-002#ac-fluent-settings-desktop focuses the current review's Cancel action after its scroll content is realized.</remarks>
internal sealed class NativeImportSettingsPanel
{
    private readonly SettingsViewModel model;
    private readonly TextBlock configuration = Line("Configuration");
    private readonly TextBlock catalog = Line("Catalog");
    private readonly TextBlock music = Line("Root");
    private readonly TextBlock includes = Line("Includes");
    private readonly TextBlock imports = Line("ImportMode");
    private readonly TextBlock rules = Line("PathRules");
    private readonly TextBlock provider = Line("Provider");
    private readonly TextBlock applied = Line("Applied");
    private readonly TextBlock reviewedCatalog = Line("Review.Catalog");
    private readonly TextBlock inherited = Line("Review.Inherited");
    private readonly TextBlock proposed = Line("Review.Proposed");
    private readonly TextBlock failure = Line("Review.Failure");
    private readonly Button review;
    private readonly Button cancel;
    private Cursor? wait;
    private bool active;

    /// <summary>Creates the native import settings and their review with right-aligned actions.</summary>
    /// <remarks>2026-12-29: Align the import review and its footer for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal NativeImportSettingsPanel(SettingsViewModel model)
    {
        this.model = model;
        review = Action("Review an override", "Review", model.ReviewNativeImportDefaultCommand);
        cancel = Action("Cancel", "Cancel", model.CancelNativeImportDefaultCommand);
        var apply = Action("Apply reviewed default", "Apply", model.ApplyNativeImportDefaultCommand);
        var actions = new WrapPanel { ItemsAlignment = WrapPanelItemsAlignment.End, Children = { cancel, apply } }
            .WithSpacing(itemGap: 8, lineGap: 6);
        var details = new StackPanel { Children = { configuration, catalog, music, includes, imports, rules, provider, applied } }
            .WithSpacing(gap: 6);
        Card = WorkspaceChrome.SettingsPageCard("Effective beets configuration", "Settings.Library.Native", review, details);
        Review = Named(WorkspaceDialog.Frame(new ScrollViewer { Content = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Review import defaults", FontSize = 22, FontWeight = FontWeight.SemiBold },
                reviewedCatalog, inherited, proposed,
                new TextBlock { Text = "Artwork settings unchanged.", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Applies to new imports in this profile.", TextWrapping = TextWrapping.Wrap },
                failure, actions
            }
        }.WithSpacing(gap: 9) }, maxWidth: 690, centered: true), "Review.Dialog");
        Card.AttachedToVisualTree += (_, _) => { model.PropertyChanged += ModelChanged; Project(); };
        Card.DetachedFromVisualTree += (_, _) => { model.PropertyChanged -= ModelChanged; SetWait(false); };
        Project();
    }

    internal Border Card { get; }
    internal Border Review { get; }

    internal void SetActive(bool value)
    {
        if (active == value)
            return;
        active = value;
        if (value && model.LoadNativeLibrarySettingsCommand.CanExecute(null))
            model.LoadNativeLibrarySettingsCommand.Execute(null);
        if (!value && model.NativeImportReview is not null)
            model.CancelNativeImportDefaultCommand.Execute(null);
        Project();
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Project();

    private void Project()
    {
        var settings = model.NativeLibrarySettings;
        Card.IsVisible = active && settings?.Binding is not null;
        var draft = model.NativeImportReview;
        var show = Card.IsVisible && draft is not null;
        var wasShowing = Review.IsVisible;
        Review.IsVisible = show;
        if (settings?.Binding is { } binding)
        {
            configuration.Text = $"Configuration · {binding.ConfigPath}";
            catalog.Text = $"Active catalog · {binding.CatalogPath}";
            music.Text = $"Music root · {settings.MusicRoot}";
            includes.Text = $"Includes · {string.Join(", ", settings.ConfigurationSources.Skip(1))}";
            includes.IsVisible = settings.ConfigurationSources.Length > 1;
            rules.Text = $"Path rules · {string.Join(", ", settings.PathRules.Select(rule => $"{rule.Name} = {rule.Expression}"))}";
            rules.IsVisible = settings.PathRules.Length > 0;
            provider.Text = $"Metadata provider · {settings.MetadataProvider}";
            var defaults = settings.ProfileImportDefaults;
            imports.Text = $"Import default · {(defaults is null ? settings.ImportMode : Display(defaults.Effective))}";
            applied.Text = defaults?.Override is not null ? "The reviewed profile override is active." : null;
            review.IsVisible = defaults is not null;
            review.CommandParameter = defaults?.Effective == NativeImportFileOperation.Copy ? NativeImportFileOperation.InPlace : NativeImportFileOperation.Copy;
        }
        if (show && draft?.Before.Binding is { } reviewed)
        {
            reviewedCatalog.Text = $"Active catalog · {reviewed.CatalogPath}";
            inherited.Text = $"Inherited file operation · {Display(draft.Before.ProfileImportDefaults!.Inherited)}";
            proposed.Text = $"Proposed file operation · {Display(draft.Proposed)}";
            failure.Text = model.Failure?.Code;
            cancel.IsEnabled = !model.IsInteractionBlocked;
            if (!wasShowing)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(model.NativeImportReview, draft) && Review.IsEffectivelyVisible && cancel.IsEffectivelyEnabled)
                        cancel.Focus();
                }, DispatcherPriority.Loaded);
            }
        }
        SetWait(show && model.IsInteractionBlocked);
    }

    private void SetWait(bool activeWait)
    {
        if (activeWait)
            Review.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } cursor)
        {
            Review.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private static string Display(NativeImportFileOperation mode) => mode == NativeImportFileOperation.Copy ? "Copy into library" : "In place";

    private static TextBlock Line(string id) => Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, id);

    private static Button Action(string title, string id, System.Windows.Input.ICommand command) =>
        Named(new Button { Content = title, Command = command }, id);

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, $"Settings.Library.Native.{id}");
        return control;
    }
}
