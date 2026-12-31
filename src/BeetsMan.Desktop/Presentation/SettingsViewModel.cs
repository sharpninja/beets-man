using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Captures one preference edit and its displayed revision.</summary>
public sealed record PreferenceEdit(string Key, PreferenceValue Value, long Revision);

/// <summary>Captures settings edits for their identified registry category.</summary>
public sealed record PreferenceBatch(string CategoryId, ImmutableDictionary<string, PreferenceValue> Changes, long Revision);

/// <summary>Owns category settings, effective sources, and a scoped reset proposal.</summary>
/// <remarks>2026-11-24: Bind the preference writers for FR-SETTINGS-001#ac-precedence and ac-availability.</remarks>
/// <remarks>2026-11-25: Stage the STB07 theme preview separately from its effective value for FR-SETTINGS-001#ac-precedence.</remarks>
/// <remarks>2026-11-25: Use the existing host configuration editor for SCR29 and FR-BEETS-001#ac-open.</remarks>
/// <remarks>2026-11-27: Keep the global spacing value independent of drafts, active category and theme for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
public sealed partial class SettingsViewModel(PresentationServices services, Guid ownerId, HostLibraryViewModel? importDefaultsEditor = null,
    Func<Guid?>? activeNativeSettingsCatalog = null, Guid setupProfileId = default,
    Func<NativeLibraryBinding, CancellationToken, Task>? openConfirmedNativeLibrary = null)
    : PresentationViewModel(services, ownerId)
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EffectiveAppearance))] private PreferenceCategorySnapshot? category;
    [ObservableProperty] private EffectivePreference? preference;
    [ObservableProperty] private PlaybackOutputProcessingSnapshot? outputProcessing;
    [ObservableProperty] private PreferenceEdit? appearanceDraft;
    [ObservableProperty] private EffectivePreference? effectiveWhitespace;
    [ObservableProperty] private PreferenceEdit? whitespaceDraft;
    [ObservableProperty] private PreferenceResetPlan? resetPlan;
    [ObservableProperty] private MediaSyncState? devices;
    private readonly Func<Guid?>? selectedNativeSettingsCatalog = activeNativeSettingsCatalog;
    private readonly Guid nativeSetupProfileId = setupProfileId;
    private readonly Func<NativeLibraryBinding, CancellationToken, Task>? openNativeSetupLibrary = openConfirmedNativeLibrary;

    /// <summary>Gets the active theme and its source independently of the theme proposed in the preview.</summary>
    public EffectivePreference? EffectiveAppearance =>
        Category?.Preferences.FirstOrDefault(item => item.Key == AppearancePreferences.Theme);

    /// <summary>Gets the workspace editor that owns the host import defaults, their revision, and save feedback.</summary>
    public HostLibraryViewModel? ImportDefaultsEditor { get; } = importDefaultsEditor;

    [RelayCommand]
    private Task OpenCategoryAsync(string categoryId, CancellationToken token) => ReadCategoryAsync(categoryId, token);

    [RelayCommand]
    private Task RefreshPreferenceAsync(string key, CancellationToken token) => ReadAsync(new GetPreference(key), "preference", ApplyPreference, token,
        result => result.Key == key && (Preference?.Key != key || result.Revision >= Preference.Revision));

    /// <summary>Stages one of the supported density choices without modifying the applied layout.</summary>
    /// <remarks>2026-11-27: Separate selection from Apply for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    [RelayCommand]
    private void StageWhitespace(string? value)
    {
        if (!CanWrite || EffectiveWhitespace is not { CanEditLocal: true } current || value is null)
            return;
        var choice = new PreferenceValue.Text(value);
        if (PreferenceRegistry.Find(current.Key)?.Accepts(choice) == true)
            WhitespaceDraft = choice == current.Value ? null : new(current.Key, choice,
                Category is { CategoryId: AppearancePreferences.Category } appearance ? appearance.Revision : current.Revision);
    }

    /// <summary>Applies only the staged density and reloads a stale revision for explicit confirmation.</summary>
    /// <remarks>2026-11-27: Preserve failure feedback and the user's retryable choice for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    [RelayCommand(CanExecute = nameof(CanApplyWhitespace))]
    private Task ApplyWhitespaceAsync(CancellationToken token) => CanApplyWhitespace() && WhitespaceDraft is { } draft
        ? WriteAsync(new SetLocalOverride(draft.Key, draft.Value, draft.Revision), result =>
        {
            ApplyPreference(result);
            if (WhitespaceDraft == draft)
                WhitespaceDraft = null;
            AdvanceAppearanceDrafts(draft.Revision, result.Revision);
        }, token, result => result.Key == draft.Key && result.Revision >= EffectiveWhitespace?.Revision,
            afterResult: () => Failure is { Kind: PresentationFailureKind.Conflict, Code: "stale-local-preferences" } && WhitespaceDraft == draft
                ? RefreshAppearanceAfterConflictAsync(draft, token) : Task.CompletedTask)
        : Task.CompletedTask;

    private bool CanApplyWhitespace() => CanWrite && WhitespaceDraft is not null;

    partial void OnWhitespaceDraftChanged(PreferenceEdit? value) => ApplyWhitespaceCommand.NotifyCanExecuteChanged();

    /// <summary>Reconciles accepted Appearance state and preserves the staged values after a conflict.</summary>
    /// <remarks>2026-11-27: Project the current theme while a failed whitespace write retains the previous layout for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    /// <remarks>2026-11-28: Preserve the rendered density during either Appearance conflict while a whitespace draft awaits Apply for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    private Task RefreshAppearanceAfterConflictAsync(PreferenceEdit draft, CancellationToken token) =>
        ReadAsync(new GetPreferenceCategory(AppearancePreferences.Category), "appearance-conflict", result =>
        {
            ApplyCategory(result, applyWhitespace: WhitespaceDraft is null);
            AdvanceAppearanceDrafts(draft.Revision, result.Revision);
        }, token, result => result.CategoryId == AppearancePreferences.Category && result.Revision > draft.Revision &&
            Category is { CategoryId: AppearancePreferences.Category } current && result.Revision >= current.Revision,
            preserveFailure: true);

    /// <summary>Rebases drafts staged against an Appearance revision that this ViewModel has replaced or refreshed.</summary>
    /// <remarks>2026-11-27: Allow both Apply orders without losing draft choices for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    private void AdvanceAppearanceDrafts(long previous, long accepted)
    {
        if (accepted <= previous)
            return;
        if (AppearanceDraft is { } themeDraft && themeDraft.Revision == previous)
            AppearanceDraft = themeDraft with { Revision = accepted };
        if (WhitespaceDraft is { } spacingDraft && spacingDraft.Revision == previous)
            WhitespaceDraft = spacingDraft with { Revision = accepted };
    }

    /// <summary>Stages a registered theme for the Appearance preview without dispatching a settings write.</summary>
    [RelayCommand]
    private void StageAppearance(string? theme)
    {
        if (!CanWrite || EffectiveAppearance is not { CanEditLocal: true } current || theme is null)
            return;
        var choice = new PreferenceValue.Text(theme);
        if (PreferenceRegistry.Find(current.Key)?.Accepts(choice) == true)
            AppearanceDraft = new(current.Key, choice, current.Revision);
    }

    /// <summary>Applies the staged or explicitly supplied theme at the revision seen when it was chosen.</summary>
    [RelayCommand]
    private Task ApplyAppearanceAsync(PreferenceEdit? edit, CancellationToken token) =>
        (edit ?? AppearanceDraft) is { Key: AppearancePreferences.Theme } draft
            ? WriteAsync(new SetLocalOverride(draft.Key, draft.Value, draft.Revision), result =>
            {
                ApplyPreference(result);
                if (AppearanceDraft == draft)
                    AppearanceDraft = null;
                AdvanceAppearanceDrafts(draft.Revision, result.Revision);
            }, token, result => result.Key == draft.Key,
                afterResult: () => Failure is { Kind: PresentationFailureKind.Conflict, Code: "stale-local-preferences" } && AppearanceDraft == draft
                    ? RefreshAppearanceAfterConflictAsync(draft, token) : Task.CompletedTask)
            : Task.CompletedTask;

    /// <summary>Clears the current theme override and projects its inherited value.</summary>
    [RelayCommand]
    private Task InheritAppearanceAsync(EffectivePreference? preference, CancellationToken token) =>
        (preference ?? EffectiveAppearance) is { Key: AppearancePreferences.Theme } current
            ? WriteAsync(new ClearLocalOverride(current.Key, current.Revision), result =>
            {
                ApplyPreference(result);
                AppearanceDraft = null;
                AdvanceAppearanceDrafts(current.Revision, result.Revision);
            }, token, result => result.Key == current.Key)
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanEditImportDefaults))]
    private Task EditImportDefaultsAsync(CancellationToken token) => CanEditImportDefaults()
        ? ImportDefaultsEditor!.ReadConfigurationAsync(token) : Task.CompletedTask;

    private bool CanEditImportDefaults() => IsActive && ImportDefaultsEditor is { IsActive: true };

    [RelayCommand]
    private Task OpenDevicesAsync(CancellationToken token) =>
        ReadAsync(new GetMediaSyncState(), "devices", result => Devices = result, token, result => result.Revision >= (Devices?.Revision ?? 0));

    [RelayCommand]
    private Task ApplyNotificationsAsync(PreferenceBatch changes, CancellationToken token) => ApplyLocalAsync(changes, token);

    [RelayCommand]
    private Task SetSyncDefaultsAsync(PreferenceBatch changes, CancellationToken token) => ApplyLocalAsync(changes, token);

    [RelayCommand]
    private Task ApplyLocalDefaultsAsync(PreferenceBatch changes, CancellationToken token) => ApplyLocalAsync(changes, token);

    [RelayCommand]
    private Task ApplySharedDefaultsAsync(PreferenceBatch changes, CancellationToken token) =>
        WriteAsync(new SetSharedPreferences(changes.CategoryId, changes.Changes, changes.Revision), ApplyCategory, token,
            result => result.CategoryId == changes.CategoryId && AcceptsCategoryWrite(result));

    [RelayCommand]
    private Task PreviewResetAsync(string categoryId, CancellationToken token) =>
        ReadAsync(new GetPreferenceResetPlan(categoryId), "reset", result => ResetPlan = result, token,
            result => result.CategoryId == categoryId && (Category is null ||
                Category.CategoryId == categoryId && result.Revision >= Category.Revision && result.HostRevision >= Category.HostRevision));

    [RelayCommand(CanExecute = nameof(CanConfirmReset))]
    private Task ConfirmResetAsync(CancellationToken token) => CanConfirmReset() && ResetPlan is { } plan
        ? WriteAsync(new ResetLocalPreferences(plan.PlanId, plan.Revision), result =>
        {
            ApplyCategory(result);
            if (result.CategoryId == AppearancePreferences.Category)
            {
                AppearanceDraft = null;
                WhitespaceDraft = null;
            }
            ResetPlan = null;
        }, token, result => result.CategoryId == plan.CategoryId && AcceptsCategoryWrite(result), blocksInteraction: true) : Task.CompletedTask;

    protected override void OnWriteAvailabilityChanged()
    {
        ConfirmResetCommand.NotifyCanExecuteChanged();
        EditImportDefaultsCommand.NotifyCanExecuteChanged();
        ApplyWhitespaceCommand.NotifyCanExecuteChanged();
        NotifyMetadataSourceCommands();
        NotifyNativeImportCommands();
        NotifyNativeCatalogSetupCommands();
    }

    partial void OnResetPlanChanged(PreferenceResetPlan? value) => ConfirmResetCommand.NotifyCanExecuteChanged();

    private bool CanConfirmReset() => CanWrite && ResetPlan is { Inherited.IsDefaultOrEmpty: false };
    private bool AcceptsCategoryWrite(PreferenceCategorySnapshot result) => Category is null ||
        Category.CategoryId == result.CategoryId && result.Revision >= Category.Revision && result.HostRevision >= Category.HostRevision;

    private void ApplyCategory(PreferenceCategorySnapshot result) => ApplyCategory(result, applyWhitespace: true);

    private void ApplyCategory(PreferenceCategorySnapshot result, bool applyWhitespace)
    {
        if (result.CategoryId != AppearancePreferences.Category)
        {
            AppearanceDraft = null;
            WhitespaceDraft = null;
        }
        else if (applyWhitespace && result.Preferences.FirstOrDefault(item => item.Key == AppearancePreferences.Whitespace) is { } whitespace)
            AcceptWhitespace(whitespace);
        if (ResetPlan is { } plan && (plan.CategoryId != result.CategoryId ||
                plan.Revision != result.Revision || plan.HostRevision != result.HostRevision))
            ResetPlan = null;
        Category = result;
    }

    private async Task ReadCategoryAsync(string categoryId, CancellationToken token)
    {
        if (await ReadAsync(new GetPreferenceCategory(categoryId), "category", ApplyCategory, token,
            result => result.CategoryId == categoryId && (Category?.CategoryId != categoryId || AcceptsCategoryWrite(result))) &&
            categoryId == PlaybackPreferences.Category)
            await ReadOutputProcessingAsync(token);
    }

    private Task ApplyLocalAsync(PreferenceBatch changes, CancellationToken token) =>
        WriteAsync(new SetLocalPreferences(changes.CategoryId, changes.Changes, changes.Revision), ApplyCategory, token,
            result => result.CategoryId == changes.CategoryId && AcceptsCategoryWrite(result),
            afterResult: changes.Changes.ContainsKey(PlaybackPreferences.SystemProcessingBypass) ? () => ReadOutputProcessingAsync(token) : null);

    /// <summary>Refreshes live playback capability independently of the saved output preference.</summary>
    /// <remarks>2026-12-27: Avoid treating a preference write as device proof for FR-PLAYBACKPROFILE-001#ac-system-processing.</remarks>
    [RelayCommand]
    private Task ReadOutputProcessingAsync(CancellationToken token) =>
        Category is { CategoryId: PlaybackPreferences.Category } playback &&
        playback.Preferences.Any(item => item.Key == PlaybackPreferences.SystemProcessingBypass)
            ? ReadAsync(new GetPlaybackOutputProcessing(), "output-processing", result => OutputProcessing = result, token,
                _ => Category is { CategoryId: PlaybackPreferences.Category }, preserveFailure: true)
            : Task.CompletedTask;

    /// <summary>Updates an open Playback Settings card after an app-stream observation.</summary>
    /// <remarks>2026-12-30: Apply exact scoped proof without a caller refresh for TEST-PLAYBACKPROFILE-001#ac-live-output-proof-publication.</remarks>
    internal async Task ReceiveOutputProcessingChangeAsync(CancellationToken token)
    {
        Task? refresh = null;
        await PostAsync(Scope, () => refresh = ReadOutputProcessingAsync(token)).ConfigureAwait(false);
        if (refresh is not null)
            await refresh.ConfigureAwait(false);
    }

    /// <summary>Publishes the single accepted preference and updates the cached category revision.</summary>
    /// <remarks>2026-11-28: Only a result for the whitespace key advances its applied value. A theme-only result can rebase the cached category without promoting a cached whitespace value for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    private void ApplyPreference(EffectivePreference incoming)
    {
        if (Preference?.Key == incoming.Key && Preference.Revision > incoming.Revision)
            return;
        if (incoming.Key == AppearancePreferences.Whitespace)
            AcceptWhitespace(incoming);
        Preference = incoming;
        if (Category is { } current)
        {
            var existing = current.Preferences.FirstOrDefault(item => item.Key == incoming.Key);
            if (existing is not null && incoming.Revision >= current.Revision)
                ApplyCategory(current with { Revision = incoming.Revision,
                    Preferences = [.. current.Preferences.Replace(existing, incoming).Select(item => item with { Revision = incoming.Revision })] },
                    applyWhitespace: false);
        }
    }

    private void AcceptWhitespace(EffectivePreference value)
    {
        if (EffectiveWhitespace is null || value.Revision >= EffectiveWhitespace.Revision)
            EffectiveWhitespace = value;
    }
}

/// <summary>Describes a captured shortcut and its contextual editor revision.</summary>
public sealed record ShortcutAssignment(ShortcutBinding Binding, long Revision);

/// <summary>Identifies a row selected for shortcut capture.</summary>
/// <remarks>2026-11-26: Keep the SCR32 action and scope stable through FR-SETTINGS-001#ac-shortcuts conflict recovery.</remarks>
public sealed record ShortcutTarget(string ActionId, string Scope);

/// <summary>Contains the explicitly requested system playback bindings.</summary>
public sealed record SystemShortcutSelection(bool Enabled, ImmutableArray<ShortcutBinding> Bindings, long Revision);

/// <summary>Owns contextual gesture capture and opt-in system playback shortcuts.</summary>
/// <remarks>2026-11-24: Bind FR-SETTINGS-001#ac-shortcuts while preserving the existing binding during conflicts.</remarks>
public sealed partial class ShortcutsViewModel(PresentationServices services, Guid ownerId)
    : PresentationViewModel(services, ownerId)
{
    [ObservableProperty] private ShortcutSnapshot? state;
    [ObservableProperty] private ShortcutAssignment? pendingAssignment;
    [ObservableProperty] private ShortcutBinding? winningBinding;
    [ObservableProperty] private bool requestedSystemPlaybackKeys;
    [ObservableProperty] private ShortcutTarget? captureTarget;
    [ObservableProperty] private ShortcutAssignment? captureDraft;
    [ObservableProperty] private bool isKeyboardCaptured;
    private long captureGeneration;
    private long? captureRevision;

    /// <summary>Reads the editor scope independently of opening a capture.</summary>
    /// <remarks>2026-11-26: Project the SCR32 binding table for FR-SETTINGS-001#ac-shortcuts.</remarks>
    [RelayCommand]
    private Task LoadBindingsAsync(string scope, CancellationToken token) => LoadScopeAsync(scope, token);

    /// <summary>Refreshes the visible binding revision before collecting a key for the selected action.</summary>
    /// <remarks>2026-11-26: Bind SCR32.C01 and SCR33.C01 without changing the selected editor filter.</remarks>
    [RelayCommand]
    private async Task BeginCaptureAsync(ShortcutTarget target, CancellationToken token)
    {
        if (!CanWrite || !ShortcutCatalog.AllowedInContext(target.ActionId, target.Scope) || State is not { } snapshot ||
            snapshot.Scope != ShortcutScopes.All && snapshot.Scope != target.Scope)
            return;
        CaptureTarget = null;
        CaptureDraft = null;
        captureRevision = null;
        var generation = ++captureGeneration;
        IsKeyboardCaptured = true;
        DiscardQuery("shortcut-input");
        var loaded = await StartCaptureAsync(snapshot.Scope, token);
        if (generation != captureGeneration)
            return;
        if (loaded && !token.IsCancellationRequested && State is { } current && current.Scope == snapshot.Scope)
        {
            captureRevision = current.Revision;
            CaptureTarget = target;
        }
        else
            EndKeyboardCapture();
    }

    /// <summary>Records the captured key as an unsaved draft for the selected row.</summary>
    /// <remarks>2026-12-04: Keep accepted mappings active until explicit Save under FR-DESKTOPNAV-001#ac-capture-owns-keys.</remarks>
    [RelayCommand]
    private void CaptureGesture(string gesture)
    {
        if (IsKeyboardCaptured && CanWrite && PendingAssignment is null &&
            CaptureTarget is { } target && captureRevision is { } revision && ShortcutCatalog.NormalizeGesture(gesture) is { } normalized)
            CaptureDraft = new(new(target.ActionId, target.Scope, normalized), revision);
    }

    /// <summary>Saves the captured gesture at the revision read for the selected editor row.</summary>
    /// <remarks>2026-12-04: Route explicit Save and leave accepted state intact on rejection for FR-DESKTOPNAV-001.</remarks>
    [RelayCommand]
    private Task SaveCapturedAsync(CancellationToken token) => IsKeyboardCaptured && PendingAssignment is null && CaptureDraft is { } draft
        ? AssignCapturedAsync(draft, token) : Task.CompletedTask;

    /// <summary>Discards pending capture without writing a shortcut override.</summary>
    /// <remarks>2026-11-26: Keep the winning shortcut active when leaving the STB17 conflict.</remarks>
    [RelayCommand]
    private void CancelCapture()
    {
        BeginCaptureCommand.Cancel();
        EndKeyboardCapture();
        PendingAssignment = null;
        WinningBinding = null;
        ClearFailure();
    }

    [RelayCommand]
    private Task OpenCaptureAsync(string scope, CancellationToken token) => StartCaptureAsync(scope, token);

    [RelayCommand]
    private Task ChooseAnotherAsync(string scope, CancellationToken token) => StartCaptureAsync(scope, token);

    /// <summary>Applies the returned scoped binding while retaining the other rows in the aggregate editor.</summary>
    /// <remarks>2026-11-26: Preserve unrelated bindings on the STB17 replacement path for FR-SETTINGS-001#ac-shortcuts.</remarks>
    [RelayCommand]
    private Task AssignCapturedAsync(ShortcutAssignment assignment, CancellationToken token)
    {
        if (!CanWrite)
            return Task.CompletedTask;
        PendingAssignment = assignment;
        WinningBinding = null;
        var binding = assignment.Binding;
        return WriteAsync(new AssignShortcut(binding.ActionId, binding.Scope, binding.Gesture, assignment.Revision), result =>
        {
            State = State is { Scope: ShortcutScopes.All } current && result.Scope != ShortcutScopes.All
                ? result with { Scope = ShortcutScopes.All, Bindings =
                    [.. current.Bindings.Where(item => item.Scope != binding.Scope), .. result.Bindings] }
                : result;
            EndKeyboardCapture();
            PendingAssignment = null;
        }, token, result => PendingAssignment == assignment && result.Scope == binding.Scope && Accepts(result),
            afterResult: () => RecoverCaptureAsync(assignment, token));
    }

    private Task RecoverCaptureAsync(ShortcutAssignment assignment, CancellationToken token)
    {
        if (!ReferenceEquals(PendingAssignment, assignment) || token.IsCancellationRequested || Failure is null)
            return Task.CompletedTask;
        if (Failure.Issues.Any(issue => issue.Code == "shortcut-gesture-in-use"))
            return ReadAsync(new GetShortcutBindings(assignment.Binding.Scope, assignment.Binding.Gesture), "shortcut-conflict",
                result => WinningBinding = result.WinningBinding, token, _ => ReferenceEquals(PendingAssignment, assignment),
                preserveFailure: true);

        PendingAssignment = null;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task ResetBindingsAsync(CancellationToken token) => State is { } current
        ? WriteAsync(new ResetShortcuts(current.Scope, current.Revision), result => State = result, token,
            result => result.Scope == current.Scope && Accepts(result)) : Task.CompletedTask;

    [RelayCommand]
    private Task SetSystemPlaybackKeysAsync(SystemShortcutSelection selection, CancellationToken token)
    {
        if (!CanWrite)
            return Task.CompletedTask;
        RequestedSystemPlaybackKeys = selection.Enabled;
        return WriteAsync(new SetGlobalPlaybackShortcuts(selection.Enabled, selection.Bindings, selection.Revision, State?.Scope ?? ShortcutScopes.All),
            result => State = result, token, Accepts, blocksInteraction: true);
    }

    private Task<bool> StartCaptureAsync(string scope, CancellationToken token)
    {
        PendingAssignment = null;
        WinningBinding = null;
        return LoadScopeAsync(scope, token);
    }

    /// <summary>Updates the accepted system state without changing the open contextual editor.</summary>
    /// <remarks>2026-11-25: Project OS registration changes for FR-SETTINGS-001#ac-shortcuts.</remarks>
    public Task ReceiveSystemRegistrationAsync(ShortcutSnapshot incoming) => PostAsync(Scope, () =>
    {
        if (State is { } current && incoming.SystemRevision > current.SystemRevision)
            State = current with { SystemRevision = incoming.SystemRevision, GlobalPlaybackKeysEnabled = incoming.GlobalPlaybackKeysEnabled,
                RegisteredSystemBindings = incoming.RegisteredSystemBindings };
    });

    private Task<bool> LoadScopeAsync(string scope, CancellationToken token) => ReadAsync(new GetShortcutBindings(scope), "bindings",
        result => State = result, token, result => result.Scope == scope && Accepts(result));

    /// <summary>Resolves an in-app key against the current bindings without changing editor feedback.</summary>
    /// <remarks>2026-11-26: Apply contextual precedence for FR-SETTINGS-001#ac-shortcuts with system registration independent.</remarks>
    internal async Task<ShortcutBinding?> ResolveAsync(ImmutableArray<string> scopes, string gesture, CancellationToken token)
    {
        if (IsKeyboardCaptured)
            return null;
        var generation = captureGeneration;
        ShortcutBinding? chosen = null;
        await ReadAsync(new ResolveContextualShortcut(scopes, gesture), "shortcut-input",
            result => chosen = result.Binding, token, _ => !IsKeyboardCaptured && generation == captureGeneration, preserveFailure: true);
        return !IsKeyboardCaptured && generation == captureGeneration ? chosen : null;
    }

    private void EndKeyboardCapture()
    {
        captureGeneration++;
        captureRevision = null;
        CaptureTarget = null;
        CaptureDraft = null;
        IsKeyboardCaptured = false;
    }

    private bool Accepts(ShortcutSnapshot incoming) => State is not { } current ||
        incoming.SystemRevision >= current.SystemRevision && incoming.Revision >= current.Revision;
}
