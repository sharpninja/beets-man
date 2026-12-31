using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Grpc.Net.Client;
using Xunit;

namespace BeetsMan.Desktop.NativeFixture;

/// <summary>Identifies the local owner and native viewport for the Library Settings review.</summary>
public sealed record NativeImportOverrideScenario(Guid ProfileId, Guid LibraryId, Guid CatalogId, string CatalogPath,
    bool Connected, bool Dark, int Width, int Height, NativeImportOverrideState? Expected);

/// <summary>Records the accepted default and physical padding observed in the mounted native workspace.</summary>
public sealed record NativeImportOverrideState(NativeImportDefaultsStamp Stamp, double Padding);

public static partial class Program
{
    private const string NativeSettings = "Settings.Library.Native";

    private static async Task VerifyNativeImportOverrideAsync(Window window, string directory, Uri address, string token)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var cancellation = limit.Token;
        try
        {
            var input = await File.ReadAllTextAsync(Path.Combine(directory, "native-import-override.json"), cancellation).ConfigureAwait(false);
            var scenario = JsonSerializer.Deserialize<NativeImportOverrideScenario>(input)
                ?? throw new InvalidDataException("The native import override fixture has no input.");
            using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { MaxReceiveMessageSize = 16 * 1024 * 1024 });
            var client = new RemoteControl.RemoteControlClient(channel);
            var headers = new Metadata { { "authorization", $"Bearer {token}" } };
            var observed = await Dispatcher.UIThread.InvokeAsync(() =>
                ObserveNativeImportOverrideAsync(window, scenario, client, headers, cancellation));
            await File.WriteAllTextAsync(Path.Combine(directory, "native-import-override-result.json"),
                JsonSerializer.Serialize(observed), cancellation).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "native-import-override-error.txt"), error.ToString()).ConfigureAwait(false);
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "native-import-override-verified"), "").ConfigureAwait(false);
    }

    /// <summary>Exercises the mounted Library import review against the selected native owner.</summary>
    /// <remarks>2026-12-12: Observe the open modal before resolving its controls for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-12-12: Report the mounted controls and active review when initial Cancel focus does not settle.</remarks>
    /// <remarks>2026-12-29: Share the workflow with the headless layout matrix for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    public static async Task<NativeImportOverrideState> ObserveNativeImportOverrideAsync(Window window, NativeImportOverrideScenario scenario,
        RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token)
    {
        var workspace = Assert.IsType<Bootstrap.DesktopStartupState>(Assert.IsType<DesktopWindow>(window).Startup.ActiveWorkspace);
        var models = Assert.IsType<Bootstrap.DesktopPresentation>(workspace.Presentation);
        var model = models.Settings;
        Assert.Equal(scenario.Connected, models.HasMediaHost);
        var expectedTheme = scenario.Dark ? ThemeVariant.Dark : ThemeVariant.Light;

        await Resize(1280, 800);
        if (scenario.Expected is null && window.ActualThemeVariant != expectedTheme)
        {
            await SetSelection("Settings.Appearance.Theme", scenario.Dark ? 1 : 0);
            await Click("SCR28.C01");
            await Settle(() => window.ActualThemeVariant == expectedTheme);
        }

        await Click("Settings.Library");
        // 2026-12-27: Await actual native settings I/O before checking its view projection for TEST-SETTINGS-002#ac-fluent-settings-desktop.
        await Settle(() => model.LoadNativeLibrarySettingsCommand.ExecutionTask is not null ||
            model.NativeLibrarySettings?.ProfileImportDefaults is not null);
        if (model.LoadNativeLibrarySettingsCommand.ExecutionTask is { } load)
            await load.WaitAsync(token);
        await Settle(() => model.NativeLibrarySettings?.ProfileImportDefaults is not null);
        var card = Find<Border>(NativeSettings);
        var initialPadding = card.Padding.Left;
        var original = await Read();
        AssertOwner(original.Stamp);
        if (scenario.Expected is { } expected)
        {
            await Resize(scenario.Width, scenario.Height);
            Assert.Equal(expectedTheme, window.ActualThemeVariant);
            Assert.Equal(expected.Stamp, original.Stamp);
            Assert.Equal(NativeImportFileOperation.InPlace, original.Override);
            Assert.Equal(expected.Padding, card.Padding.Left);
            Assert.Equal(AppearancePreferences.Spacious, (Assert.IsType<PreferenceValue.Text>(model.EffectiveWhitespace?.Value)).Value);
            await Reveal(Find<TextBlock>(NativeSettings + ".ImportMode"));
            Assert.Equal("Import default · In place", Find<TextBlock>(NativeSettings + ".ImportMode").Text);
            return new(original.Stamp, card.Padding.Left);
        }

        Assert.Null(original.Override);
        Assert.Equal(NativeImportFileOperation.Copy, original.Inherited);
        await Click("Settings.Appearance");
        await SetSelection("Settings.Appearance.Whitespace", 2);
        await Click("Settings.Appearance.ApplyWhitespace");
        await Settle(() => model.EffectiveWhitespace?.Value is PreferenceValue.Text { Value: AppearancePreferences.Spacious });
        await Click("Settings.Library");
        var padding = card.Padding.Left;
        Assert.True(padding > initialPadding);
        await Settle(() => model.NativeLibrarySettings?.ProfileImportDefaults?.Stamp == original.Stamp);

        var canceledReview = await ReviewAtTarget();
        await Click(NativeSettings + ".Cancel");
        await Settle(() => model.NativeImportReview is null && !canceledReview.Dialog.IsEffectivelyVisible);
        Assert.Equal(original, await Read());

        await Resize(1280, 800);
        var (dialog, cancel, apply) = await ReviewAtTarget();
        var busyObserved = false;
        var blockedActions = false;
        var waitPointer = false;
        model.PropertyChanged += ObserveBusy;
        try
        {
            await Click(NativeSettings + ".Apply");
            // 2026-12-27: Observe the accepted write before requiring the form to settle under TEST-SETTINGS-002#ac-fluent-settings-desktop.
            var execution = Assert.IsAssignableFrom<Task>(model.ApplyNativeImportDefaultCommand.ExecutionTask);
            await execution.WaitAsync(token);
            await Settle(() => model.NativeImportReview is null && !model.IsInteractionBlocked);
        }
        finally { model.PropertyChanged -= ObserveBusy; }
        Assert.True(busyObserved);
        Assert.True(blockedActions);
        Assert.True(waitPointer);
        Assert.Null(dialog.Cursor);
        Assert.False(dialog.IsEffectivelyVisible);
        var accepted = await Read();
        Assert.Equal(original.Stamp with { OverrideRevision = original.Stamp.OverrideRevision + 1 }, accepted.Stamp);
        Assert.Equal(original.Inherited, accepted.Inherited);
        Assert.Equal(NativeImportFileOperation.InPlace, accepted.Override);
        Assert.Equal(padding, card.Padding.Left);

        await Resize(1280, 800);
        await Click("Settings.Appearance");
        await Click("Settings.Appearance.ReviewReset");
        await Settle(() => model.ResetPlan is not null);
        var reset = Find<Button>("Settings.Appearance.CancelReset");
        await Settle(() => reset.IsFocused);
        await Reveal(reset);
        await Click("Settings.Appearance.CancelReset");
        await Settle(() => model.ResetPlan is null);
        Assert.Equal(AppearancePreferences.Spacious, (Assert.IsType<PreferenceValue.Text>(model.EffectiveWhitespace?.Value)).Value);
        await Click("Settings.Library");
        await Resize(scenario.Width, scenario.Height);
        Assert.Equal(padding, card.Padding.Left);
        Assert.Equal(accepted, await Read());
        return new(accepted.Stamp, padding);

        void ObserveBusy(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(model.IsInteractionBlocked) || !model.IsInteractionBlocked)
                return;
            busyObserved = true;
            blockedActions = !apply.IsEffectivelyEnabled && !cancel.IsEffectivelyEnabled;
            waitPointer = dialog.Cursor?.ToString() == nameof(StandardCursorType.Wait);
        }

        async Task<(Border Dialog, Button Cancel, Button Apply)> ReviewAtTarget()
        {
            await Click(NativeSettings + ".Review");
            await Settle(() => model.NativeImportReview is not null);
            var openedReview = model.NativeImportReview;
            var dialog = Find<Border>(NativeSettings + ".Review.Dialog");
            var cancel = Find<Button>(NativeSettings + ".Cancel");
            var apply = Find<Button>(NativeSettings + ".Apply");
            try { await Settle(() => dialog.IsEffectivelyVisible && cancel.IsFocused); }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                var focused = window.FocusManager?.GetFocusedElement();
                var focusedId = focused is Control element ? AutomationProperties.GetAutomationId(element) : null;
                var currentReview = model.NativeImportReview;
                var stamp = currentReview?.Before.ProfileImportDefaults?.Stamp;
                throw new InvalidOperationException(
                    $"The import review did not focus Cancel. DialogVisible={dialog.IsVisible}; DialogEffectiveVisible={dialog.IsEffectivelyVisible}; " +
                    $"CancelAttached={cancel.IsAttachedToVisualTree()}; CancelLoaded={cancel.IsLoaded}; CancelVisible={cancel.IsEffectivelyVisible}; " +
                    $"CancelEnabled={cancel.IsEffectivelyEnabled}; CancelFocused={cancel.IsFocused}; FocusedId={focusedId}; FocusedType={focused?.GetType().Name}; " +
                    $"WindowActive={window.IsActive}; ReviewPresent={currentReview is not null}; SameReview={ReferenceEquals(openedReview, currentReview)}; " +
                    $"ReviewCatalog={stamp?.LocalCatalogId}; ReviewRevision={stamp?.OverrideRevision}; Proposed={currentReview?.Proposed}.", error);
            }
            var focusedAction = window.FocusManager?.GetFocusedElement() is Control focusedControl
                ? AutomationProperties.GetAutomationId(focusedControl) : null;
            FluentSettingsLayoutAssertions.VerifyImportReviewInitialFocus(dialog.IsEffectivelyVisible, cancel.IsEffectivelyEnabled, focusedAction);
            await Resize(scenario.Width, scenario.Height);
            Assert.Equal(expectedTheme, window.ActualThemeVariant);
            Assert.Equal(padding, card.Padding.Left);
            Assert.Equal(scenario.Width < 1008, Find<Button>("Settings.Categories").IsEffectivelyVisible);
            var draft = Assert.IsType<BeetsMan.Desktop.Presentation.NativeImportDefaultReview>(model.NativeImportReview);
            Assert.Equal(original, draft.Before.ProfileImportDefaults);
            Assert.Equal(NativeImportFileOperation.InPlace, draft.Proposed);
            Assert.Equal($"Active catalog · {scenario.CatalogPath}", Find<TextBlock>(NativeSettings + ".Review.Catalog").Text);
            Assert.Equal("Inherited file operation · Copy into library", Find<TextBlock>(NativeSettings + ".Review.Inherited").Text);
            Assert.Equal("Proposed file operation · In place", Find<TextBlock>(NativeSettings + ".Review.Proposed").Text);
            await Reveal(Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), item => item.Text == "Artwork settings unchanged."));
            cancel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            await Reveal(apply);
            Assert.True(apply.IsFocused && apply.IsEffectivelyEnabled);
            apply.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab, KeyModifiers = KeyModifiers.Shift });
            await Reveal(cancel);
            Assert.True(cancel.IsFocused && cancel.IsEffectivelyEnabled);
            Assert.Equal(original, await Read());
            return (dialog, cancel, apply);
        }

        async Task<NativeProfileImportDefaults> Read()
        {
            var routes = Assert.IsAssignableFrom<IRequestDispatcher>(workspace.Workspace);
            var result = await routes.QueryAsync(new GetNativeLibraryEffectiveSettings(), models.Services.NewRequest(), token);
            var effective = Assert.IsType<Outcome<NativeLibraryEffectiveSettings>.Success>(result).Value;
            Assert.Equal(scenario.CatalogPath, effective.Binding?.CatalogPath);
            return Assert.IsType<NativeProfileImportDefaults>(effective.ProfileImportDefaults);
        }

        void AssertOwner(NativeImportDefaultsStamp stamp)
        {
            Assert.Equal(scenario.ProfileId, stamp.ProfileId);
            Assert.Equal(scenario.LibraryId, stamp.LibraryId);
            Assert.Equal(scenario.CatalogId, stamp.LocalCatalogId);
        }

        T Find<T>(string id) where T : Control =>
            Assert.Single(window.GetVisualDescendants().OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

        // 2026-12-27: Identify the unfulfilled UI condition under TEST-SETTINGS-002#ac-fluent-settings-desktop.
        async Task Settle(Func<bool>? predicate = null,
            [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? condition = null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                do
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    if (predicate is null || predicate())
                        return;
                    await Task.Delay(25, deadline.Token);
                } while (true);
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The native Settings condition {condition} did not settle. Route {models.Shell.State?.Route.Workspace}, " +
                    $"category {model.Category?.CategoryId}, client size {window.ClientSize}, theme {window.ActualThemeVariant}.", error);
            }
        }

        async Task Resize(int width, int height)
        {
            window.Width = width;
            window.Height = height;
            await Settle(() => Math.Abs(window.ClientSize.Width - width) < 0.5 && Math.Abs(window.ClientSize.Height - height) < 0.5);
        }

        async Task Reveal(Control control)
        {
            control.BringIntoView();
            await Settle();
            var visible = FluentSettingsInteractionDriver.SizeInsideClips(control, window);
            Assert.True(control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0 &&
                visible.Width >= control.Bounds.Width - 0.5 && visible.Height >= control.Bounds.Height - 0.5,
                $"{AutomationProperties.GetAutomationId(control)} is clipped in the {window.ClientSize} viewport.");
        }

        async Task<TreeNode> Action(string id)
        {
            var control = Find<Control>(id);
            control.BringIntoView();
            try { await Settle(() => control.IsEffectivelyVisible && control.IsEffectivelyEnabled); }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The {id} action is unavailable in {model.Category?.CategoryId}. " +
                    $"Visible={control.IsEffectivelyVisible}; Enabled={control.IsEffectivelyEnabled}; Failure={model.Failure?.Code}.", error);
            }
            var snapshot = await FluentSettingsInteractionDriver.ReadSnapshotAsync(client, headers, token);
            return Assert.Single(snapshot.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
        }

        async Task Click(string id)
        {
            var node = await Action(id);
            var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(response.Succeeded, response.Message);
        }

        async Task SetSelection(string id, int index)
        {
            var node = await Action(id);
            var response = await client.SetPropertyAsync(new SetPropertyRequest
            {
                NodeId = node.Id, PropertyName = "SelectedIndex", Value = index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }, headers, DateTime.UtcNow.AddSeconds(10), token);
            Assert.True(response.Succeeded, response.Message);
        }
    }
}
