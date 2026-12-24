using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Pins the displayed native configuration while the profile-local import default is in review.</summary>
public sealed record NativeImportDefaultReview(NativeLibraryEffectiveSettings Before, NativeImportFileOperation Proposed);

public sealed partial class SettingsViewModel
{
    private const string NativeLibrarySettingsSlot = "native-library-settings";
    private DirectPeerCatalogTarget? nativeSettingsDirectCatalog;

    [ObservableProperty] private NativeLibraryEffectiveSettings? nativeLibrarySettings;
    [ObservableProperty] private NativeImportDefaultReview? nativeImportReview;

    internal void SelectNativeSettingsCatalog(DirectPeerCatalogTarget? target)
    {
        if (nativeSettingsDirectCatalog == target)
            return;
        nativeSettingsDirectCatalog = target;
        ResetNativeCatalogSetup();
        DiscardQuery(NativeLibrarySettingsSlot);
        NativeImportReview = null;
        NativeLibrarySettings = null;
        if (Failure?.RequestType == typeof(SetNativeImportDefaultOverride))
            ClearFailure();
        NotifyNativeImportCommands();
    }

    [RelayCommand]
    private Task LoadNativeLibrarySettingsAsync(CancellationToken token)
    {
        if (SelectedNativeSettingsCatalog() is not { } selected)
        {
            NativeImportReview = null;
            NativeLibrarySettings = null;
            return Task.CompletedTask;
        }

        return ReadAsync(new GetNativeLibraryEffectiveSettings(), NativeLibrarySettingsSlot, settings =>
        {
            if (NativeImportReview is { } review &&
                review.Before.ProfileImportDefaults?.Stamp != settings.ProfileImportDefaults?.Stamp)
                NativeImportReview = null;
            NativeLibrarySettings = settings;
        }, token, settings => SelectedNativeSettingsCatalog() == selected && settings.Binding?.LocalCatalogId == selected,
            preserveFailure: true);
    }

    [RelayCommand(CanExecute = nameof(CanReviewNativeImportDefault))]
    private void ReviewNativeImportDefault(NativeImportFileOperation? proposed)
    {
        if (proposed is { } operation && CanReviewNativeImportDefault(operation) && NativeLibrarySettings is { } reviewed)
        {
            if (Failure?.RequestType == typeof(SetNativeImportDefaultOverride))
                ClearFailure();
            NativeImportReview = new(reviewed, operation);
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyNativeImportDefault))]
    private Task ApplyNativeImportDefaultAsync(CancellationToken token)
    {
        if (!CanApplyNativeImportDefault() || NativeImportReview is not { Before.ProfileImportDefaults: { } reviewed } review)
            return Task.CompletedTask;

        DiscardQuery(NativeLibrarySettingsSlot);
        return WriteAsync(new SetNativeImportDefaultOverride(reviewed.Stamp, review.Proposed), accepted =>
        {
            NativeLibrarySettings = accepted;
            NativeImportReview = null;
        }, token, accepted => NativeImportReview == review && SelectedNativeSettingsCatalog() == reviewed.Stamp.LocalCatalogId &&
            accepted.Binding == review.Before.Binding && accepted.ProfileImportDefaults is { } current &&
            current.Stamp == (reviewed.Stamp with { OverrideRevision = reviewed.Stamp.OverrideRevision + 1 }) &&
            current.Inherited == reviewed.Inherited && current.Override == review.Proposed, blocksInteraction: true);
    }

    [RelayCommand]
    private void CancelNativeImportDefault()
    {
        if (!CanWrite)
            return;
        NativeImportReview = null;
        if (Failure?.RequestType == typeof(SetNativeImportDefaultOverride))
            ClearFailure();
    }

    private bool CanReviewNativeImportDefault(NativeImportFileOperation? proposed) =>
        CanWrite && proposed is { } operation && Enum.IsDefined(operation) && NativeImportReview is null &&
        NativeLibrarySettings?.ProfileImportDefaults is { } ready && SelectedNativeSettingsCatalog() == ready.Stamp.LocalCatalogId &&
        ready.Stamp.OverrideRevision < long.MaxValue && ready.Effective != operation;

    private bool CanApplyNativeImportDefault() => CanWrite && NativeImportReview is { Before.ProfileImportDefaults: { } reviewed } &&
        reviewed.Stamp.OverrideRevision < long.MaxValue && NativeLibrarySettings?.ProfileImportDefaults?.Stamp == reviewed.Stamp &&
        SelectedNativeSettingsCatalog() == reviewed.Stamp.LocalCatalogId;

    private Guid? SelectedNativeSettingsCatalog() => nativeSettingsDirectCatalog is null ? selectedNativeSettingsCatalog?.Invoke() : null;

    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) =>
        request is GetNativeLibraryEffectiveSettings or SetNativeImportDefaultOverride or GetNativeLibraryBinding or
            PreviewNativeLibrarySelection or SelectNativeLibrary or CancelNativeLibrarySelection or RefreshNativeLibraryCatalog or
            PreviewNativeReferenceMigration or ApproveNativeReferenceMigration or CancelNativeReferenceMigration or GetNativeReferenceMigrationStatus
            ? nativeSettingsDirectCatalog : null;

    private void NotifyNativeImportCommands()
    {
        ReviewNativeImportDefaultCommand.NotifyCanExecuteChanged();
        ApplyNativeImportDefaultCommand.NotifyCanExecuteChanged();
    }

    partial void OnNativeLibrarySettingsChanged(NativeLibraryEffectiveSettings? value) => NotifyNativeImportCommands();
    partial void OnNativeImportReviewChanged(NativeImportDefaultReview? value) => NotifyNativeImportCommands();
}
