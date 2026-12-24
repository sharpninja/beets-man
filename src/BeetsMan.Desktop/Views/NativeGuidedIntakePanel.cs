using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays the native source selection, exact review, and retained guided import results.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag binds the approved guided import and archive recovery to scoped Toolkit commands.</remarks>
internal sealed partial class NativeGuidedIntakePanel
{
    private readonly NativeIntakeViewModel model;
    private readonly ILogger logger;
    private readonly Func<Task<ImmutableArray<NativeImportRetagTarget>>>? selectedTracks;
    private readonly StackPanel body = new StackPanel().WithSpacing(gap: 12);
    private readonly StackPanel details = new StackPanel().WithSpacing(gap: 10);
    private readonly WrapPanel footer = new() { HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock heading = Text(string.Empty, 25);
    private readonly TextBlock feedback = Named(Text(string.Empty), "NativeImport.Feedback");
    private readonly TextBlock working = Named(Text("Working on the current import"), "NativeImport.Working");
    private readonly ScrollViewer scroll;
    private bool available;
    private bool actionRunning;
    private Page current;
    private Guid? activeSource;
    private NativeImportSourceSelection? selection;
    private NativeImportInput? openedInput;
    private NativeImportReceipt? earlierOutcome;
    private Guid? failedSource;
    private Cursor? wait;
    private string? actionIssue;

    /// <summary>Creates a shared workspace dialog whose commands are owned by the native intake ViewModel.</summary>
    internal NativeGuidedIntakePanel(NativeIntakeViewModel model, ILogger? logger = null,
        Func<Task<ImmutableArray<NativeImportRetagTarget>>>? selectedTracks = null)
    {
        this.model = model;
        this.logger = logger ?? NullLogger.Instance;
        this.selectedTracks = selectedTracks;
        OpenSourcesButton = Action("Import audio", "NativeImport.Open", OpenAsync);
        OpenSourcesButton.IsEnabled = false;
        AutomationProperties.SetAutomationId(heading, "NativeImport.Heading");
        heading.Focusable = true;
        heading.IsTabStop = false;
        working.IsVisible = false;
        feedback.IsVisible = false;
        scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Children = { heading, scroll, footer } }
            .WithSpacing(rowGap: 12);
        var status = new StackPanel { Children = { working, feedback } }.WithSpacing(gap: 4);
        content.Children.Add(status);
        Grid.SetRow(scroll, 1);
        Grid.SetRow(status, 2);
        Grid.SetRow(footer, 3);
        KeyboardNavigation.SetTabNavigation(content, KeyboardNavigationMode.Cycle);

        Dialog = Named(WorkspaceDialog.Frame(content, maxWidth: 1000, centered: true), "NativeImport.Dialog");
        Dialog.IsVisible = false;
        Dialog.AttachedToVisualTree += (_, _) => model.PropertyChanged += ModelChanged;
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            Dialog.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || Blocked) return;
            args.Handled = true;
            _ = RunAsync(CancelAsync);
        };
    }

    /// <summary>Gets the overlay mounted above the selected Library workspace.</summary>
    internal Border Dialog { get; }

    /// <summary>Gets the toolbar action for guided native intake.</summary>
    internal Button OpenSourcesButton { get; }

    /// <summary>Updates whether the selected catalog has the native intake owner.</summary>
    internal void SetAvailable(bool available)
    {
        this.available = available;
        if (!available) Dialog.IsVisible = false;
        UpdateStatus();
    }

    /// <summary>Shows the source stage and waits for an explicit picker or drop.</summary>
    internal Task OpenAsync()
    {
        if (!available || model.IsInteractionBlocked || !model.IsActive || Dialog.IsVisible)
            return Task.CompletedTask;
        selection = null;
        openedInput = null;
        activeSource = null;
        earlierOutcome = null;
        failedSource = null;
        Show(Page.Sources);
        return Task.CompletedTask;
    }

    /// <summary>Uses the workspace's explicit file or folder drop as a native source selection.</summary>
    internal async Task DropAsync(ImmutableArray<string> paths)
    {
        if (paths.IsDefaultOrEmpty || !available || model.IsInteractionBlocked ||
            (Dialog.IsVisible && current != Page.Sources))
            return;
        await OpenAsync().ConfigureAwait(true);
        if (!Dialog.IsVisible) return;
        await RunAsync(() => SelectAsync(() => model.DropSourcesCommand.ExecuteAsync(paths))).ConfigureAwait(true);
    }

    /// <summary>Opens a regular import review for the selected published job revision and members.</summary>
    internal Task OpenPublishedAsync(NativeImportInput.PublishedMedia source) => OpenInputAsync(source);

    /// <summary>Opens a catalog-only retag review for the exact selected stable tracks.</summary>
    internal Task OpenExistingTracksAsync(ImmutableArray<NativeImportRetagTarget> tracks) => tracks.IsDefaultOrEmpty
        ? Task.CompletedTask : OpenInputAsync(new NativeImportInput.ExistingTracks(tracks));

    private bool Blocked => actionRunning || model.IsInteractionBlocked || model.IsWriting;
    private bool CanAct => available && model.IsActive;

    private async Task OpenInputAsync(NativeImportInput input)
    {
        if (!CanAct || Blocked || Dialog.IsVisible) return;
        await OpenAsync().ConfigureAwait(true);
        await RunAsync(() => BeginAsync(input)).ConfigureAwait(true);
    }

    private async Task SelectAsync(Func<Task> command)
    {
        var before = model.Selection?.Token;
        await command().ConfigureAwait(true);
        if (current == Page.Sources && Dialog.IsVisible && model.Selection is { } selected && selected.Token != before)
        {
            selection = selected;
            Show(Page.Sources, focus: false);
        }
    }

    private async Task BeginAsync(NativeImportInput input)
    {
        var before = model.Review?.Id;
        await model.BeginReviewCommand.ExecuteAsync(input).ConfigureAwait(true);
        if (!CanAct || !Dialog.IsVisible || model.Review is not { } review || review.Id == before) return;
        openedInput = input;
        activeSource = null;
        Show(Page.Choices);
    }

    private async Task ReviseAsync(NativeImportSourceReview source, NativeImportDecision decision,
        MetadataRecoveryAction? provider = null)
    {
        if (model.Review is not { } currentReview || !currentReview.Sources.Any(candidate => candidate.Source.Id == source.Source.Id))
            return;
        var recovery = provider is { } choice ? new NativeImportProviderRecovery(source.Source.Id, choice) : null;
        await model.ReviseReviewCommand.ExecuteAsync(new ReviseNativeImport(currentReview.Id, currentReview.Revision, [decision], recovery))
            .ConfigureAwait(true);
    }

    private async Task ApplyAsync()
    {
        if (!model.ApplyReviewCommand.CanExecute(null)) return;
        await model.ApplyReviewCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (Dialog.IsVisible && model.Receipt is not null) Show(Page.Results);
    }

    private async Task RetryAsync()
    {
        var receipt = CurrentOutcome();
        if (receipt is null || failedSource is not { } source ||
            !receipt.Sources.Any(result => result.Source.Id == source && result.Disposition == NativeImportDisposition.Failed))
            return;
        if (model.Receipt?.OperationId != receipt.OperationId)
            await model.LoadReviewCommand.ExecuteAsync(receipt.Approval.ReviewId).ConfigureAwait(true);
        if (model.Receipt?.OperationId != receipt.OperationId) return;

        await model.ReviewFailuresCommand.ExecuteAsync(ImmutableArray.Create(source)).ConfigureAwait(true);
        if (!Dialog.IsVisible || model.Receipt is not null || model.Review?.Sources.Any(item => item.Source.Id == source) != true)
            return;
        earlierOutcome = receipt;
        activeSource = source;
        Show(Page.Choices);
    }

    private Task CancelAsync()
    {
        if (current == Page.Preview) Show(Page.Choices);
        else if (earlierOutcome is not null && current == Page.Choices) Show(Page.Results);
        else Dialog.IsVisible = false;
        return Task.CompletedTask;
    }

    private NativeImportReceipt? CurrentOutcome() => model.Receipt ?? earlierOutcome;

    private void Show(Page page, bool focus = true)
    {
        if (!CanAct) return;
        current = page;
        Dialog.IsVisible = true;
        ProjectPage();
        if (focus)
        {
            scroll.Offset = default;
            Dispatcher.UIThread.Post(() =>
            {
                if (Dialog.IsVisible && current == page && !Blocked) heading.Focus();
            }, DispatcherPriority.Loaded);
        }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(NativeIntakeViewModel.Scope))
        {
            selection = null;
            openedInput = null;
            earlierOutcome = null;
            Dialog.IsVisible = false;
        }
        else if (Dialog.IsVisible && current == Page.Choices && args.PropertyName == nameof(NativeIntakeViewModel.Review))
            ProjectPage();
        UpdateStatus();
    }

    private void ProjectPage()
    {
        body.Children.Clear();
        footer.Children.Clear();
        switch (current)
        {
            case Page.Sources: ShowSources(); break;
            case Page.Choices: ShowChoices(); break;
            case Page.Preview: ShowPreview(); break;
            case Page.Results: ShowResults(); break;
        }
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        OpenSourcesButton.IsEnabled = CanAct && !Blocked;
        body.IsEnabled = !Blocked;
        footer.IsEnabled = !Blocked;
        if (!Dialog.IsVisible) return;
        Dialog.Cursor = model.IsInteractionBlocked ? wait ??= new Cursor(StandardCursorType.Wait) : null;
        working.IsVisible = model.IsInteractionBlocked;
        var issue = model.Failure?.Code ?? model.Failure?.Issues.FirstOrDefault()?.Code;
        feedback.Text = actionIssue ?? (issue is null ? string.Empty : Diagnostic(issue));
        feedback.IsVisible = actionIssue is not null || issue is not null;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (!CanAct || Blocked) return;
        actionIssue = null;
        actionRunning = true;
        UpdateStatus();
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception error)
        {
            logger.LogError(error, "A guided native import action could not complete.");
            actionIssue = "The action could not be completed. Review the selection and try again.";
        }
        finally
        {
            actionRunning = false;
            UpdateStatus();
        }
    }

    private void BindDrop(Control target)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            args.DragEffects = current == Page.Sources && CanAct && !Blocked && args.DataTransfer.Formats.Contains(DataFormat.File)
                ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        });
        target.AddHandler(DragDrop.DropEvent, async (_, args) =>
        {
            var paths = args.DataTransfer.TryGetFiles()?.Select(file => file.TryGetLocalPath()).OfType<string>().ToImmutableArray() ?? [];
            args.DragEffects = !paths.IsEmpty && current == Page.Sources && CanAct && !Blocked ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
            if (args.DragEffects == DragDropEffects.Copy)
                await DropAsync(paths).ConfigureAwait(true);
        });
    }

    private Button Action(string label, string id, Func<Task> run, bool primary = false)
    {
        var button = Named(new Button { Content = label }.WithSpacing(margin: new Thickness(0, 2, 8, 2)), id);
        AutomationProperties.SetName(button, label);
        if (primary) button.Classes.Add("accent");
        button.Click += async (_, _) => await RunAsync(run).ConfigureAwait(true);
        return WorkspaceChrome.WithDarkPressedContrast(button);
    }

    private static StackPanel Panel(params Control[] controls)
    {
        var panel = new StackPanel().WithSpacing(gap: 8);
        panel.Children.AddRange(controls);
        return panel;
    }

    private static WrapPanel Actions(params Control[] controls)
    {
        var panel = new WrapPanel();
        panel.Children.AddRange(controls);
        return panel;
    }

    private static Border Card(Control content) => WorkspaceChrome.Card(content).WithSpacing(padding: new Thickness(12));

    private static TextBlock Text(string text, double size = 14) => new()
    {
        Text = text, FontSize = size, FontWeight = size > 14 ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap
    };

    private static T Named<T>(T control, string automationId) where T : Control
    {
        AutomationProperties.SetAutomationId(control, automationId);
        return control;
    }

    private enum Page { Sources, Choices, Preview, Results }
}
