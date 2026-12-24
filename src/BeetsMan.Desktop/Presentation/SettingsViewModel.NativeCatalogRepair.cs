using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class SettingsViewModel
{
    [ObservableProperty] private NativeLibraryBinding? unavailableNativeRepairOwner;
    [ObservableProperty] private string? nativeRepairFailureCode;
    [ObservableProperty] private NativeCatalogRepairReview? nativeRepairReview;

    internal bool NativeCatalogRepairAvailable => NativeCatalogSetupAvailable && NativeSetupUsesLocalOwner &&
        NativeSetupBinding == UnavailableNativeRepairOwner && NativeMigrationReview is null;

    internal NativeCatalogRepairTarget? NativeRepairTarget => !NativeCatalogRepairAvailable ? null :
        NativeConfigurationRepairErrors.IsRepairable(NativeRepairFailureCode) ? NativeCatalogRepairTarget.Configuration : NativeCatalogRepairTarget.Catalog;

    [RelayCommand(CanExecute = nameof(CanPreviewNativeCatalogRepair))]
    private Task PreviewNativeCatalogRepairAsync(string? path, CancellationToken token) =>
        PreviewNativeRepairAsync(path, NativeCatalogRepairTarget.Catalog, token);

    [RelayCommand(CanExecute = nameof(CanPreviewNativeConfigurationRepair))]
    private Task PreviewNativeConfigurationRepairAsync(string? path, CancellationToken token) =>
        PreviewNativeRepairAsync(path, NativeCatalogRepairTarget.Configuration, token);

    private Task PreviewNativeRepairAsync(string? path, NativeCatalogRepairTarget target, CancellationToken token)
    {
        if (!CanPreviewNativeRepair(path, target) || NativeSetupBinding is not { } binding || NormalizeNativeRepairPath(path) is not { } requested)
            return Task.CompletedTask;
        DiscardQuery(NativeSetupOwnerSlot);
        ICommand<NativeCatalogRepairReview> command = target == NativeCatalogRepairTarget.Configuration
            ? new PreviewNativeConfigurationRepair(requested) : new PreviewNativeCatalogRepair(requested);
        return WriteAsync(command, review => NativeRepairReview = review, token,
            review => NativeRepairTarget == target && NativeSetupBinding == binding && NativeRepairReview is null &&
                MatchesNativeRepairReview(review, binding, requested, target), blocksInteraction: true);
    }

    private bool CanPreviewNativeCatalogRepair(string? path) => CanPreviewNativeRepair(path, NativeCatalogRepairTarget.Catalog);

    private bool CanPreviewNativeConfigurationRepair(string? path) => CanPreviewNativeRepair(path, NativeCatalogRepairTarget.Configuration);

    private bool CanPreviewNativeRepair(string? path, NativeCatalogRepairTarget target) => CanWrite && NativeRepairTarget == target &&
        NativeRepairReview is null && NativeSetupBinding is { } binding && NormalizeNativeRepairPath(path) is { } requested &&
            !PathMatch(requested, binding.ConfigPath) && !PathMatch(requested, binding.CatalogPath);

    [RelayCommand(CanExecute = nameof(CanCommitNativeCatalogRepair))]
    private Task CommitNativeCatalogRepairAsync(NativeCatalogRepairReview? requested, CancellationToken token)
    {
        if (requested is not { } review || !CanCommitNativeCatalogRepair(review))
            return Task.CompletedTask;
        var accepted = false;
        DiscardQuery(NativeSetupOwnerSlot);
        DiscardQuery(NativeMigrationReceiptSlot);
        return WriteAsync(new CommitNativeCatalogRepair(review.ReviewId), binding =>
        {
            NativeSetupActivation = null;
            NativeSetupBinding = binding;
            ResetNativeCatalogRepair();
            accepted = true;
        }, token, binding => NativeCatalogRepairAvailable && NativeRepairReview == review && NativeSetupBinding == review.Current &&
            MatchesNativeRepairReadback(binding, review), blocksInteraction: true, operationId: review.ReviewId,
            afterResult: () => accepted ? OpenRepairedNativeCatalogAsync(review, token) : Task.CompletedTask);
    }

    private bool CanCommitNativeCatalogRepair(NativeCatalogRepairReview? review) => CanWrite && NativeCatalogRepairAvailable &&
        review is not null && NativeRepairReview == review && NativeSetupBinding == review.Current;

    private async Task OpenRepairedNativeCatalogAsync(NativeCatalogRepairReview review, CancellationToken token)
    {
        await RefreshNativeSetupOwnerAsync(token, review.ConfigurationFingerprint);
        if (NativeSetupActivation?.Binding is { } owner && SameNativeSetupOwner(owner, RepairedBinding(review)) &&
            owner.Revision > review.Current.Revision &&
            (review.Current.MigrationReviewId is null || owner.MigrationReviewId == review.Current.MigrationReviewId))
            await OpenNativeSetupLibraryAsync(token);
    }

    [RelayCommand(CanExecute = nameof(CanCancelNativeCatalogRepair))]
    private Task CancelNativeCatalogRepairAsync(CancellationToken token) =>
        CanCancelNativeCatalogRepair() && NativeRepairReview is { } review
            ? WriteAsync(new CancelNativeCatalogRepair(review.ReviewId), _ => NativeRepairReview = null, token,
                _ => NativeCatalogRepairAvailable && NativeRepairReview == review, blocksInteraction: true)
            : Task.CompletedTask;

    private bool CanCancelNativeCatalogRepair() => CanWrite && NativeCatalogRepairAvailable && NativeRepairReview is not null;

    private void RecordNativeRepairAvailability(NativeLibraryBinding observed, PresentationFailure? priorFailure)
    {
        if (!NativeCatalogSetupAvailable || NativeSetupBinding != observed || !NativeSetupUsesLocalOwner ||
            Failure is not { RequestType: { } action } failure || action != typeof(RefreshNativeLibraryCatalog) || failure == priorFailure)
            return;
        if (failure.Kind is PresentationFailureKind.Dependency or PresentationFailureKind.Invalid)
            RecordNativeRepairAvailability(observed, failure.Issues.FirstOrDefault()?.Code ?? failure.Code);
        else
            ResetNativeCatalogRepair();
    }

    /// <summary>Projects an existing native startup failure onto the repair controls for its exact local owner.</summary>
    internal void RecordNativeRepairAvailability(NativeLibraryBinding observed, string? failureCode)
    {
        if (!NativeCatalogSetupAvailable || !NativeSetupUsesLocalOwner || NativeSetupBinding != observed)
            return;
        if (failureCode != "native-catalog-unavailable" && !NativeConfigurationRepairErrors.IsRepairable(failureCode))
        {
            ResetNativeCatalogRepair();
            return;
        }
        NativeSetupActivation = null;
        NativeRepairFailureCode = failureCode;
        UnavailableNativeRepairOwner = observed;
    }

    private void ResetNativeCatalogRepair()
    {
        UnavailableNativeRepairOwner = null;
        NativeRepairFailureCode = null;
        NativeRepairReview = null;
    }

    private void NotifyNativeCatalogRepairCommands()
    {
        PreviewNativeCatalogRepairCommand.NotifyCanExecuteChanged();
        PreviewNativeConfigurationRepairCommand.NotifyCanExecuteChanged();
        CommitNativeCatalogRepairCommand.NotifyCanExecuteChanged();
        CancelNativeCatalogRepairCommand.NotifyCanExecuteChanged();
    }

    partial void OnUnavailableNativeRepairOwnerChanged(NativeLibraryBinding? value) => NotifyNativeCatalogRepairCommands();
    partial void OnNativeRepairFailureCodeChanged(string? value) => NotifyNativeCatalogRepairCommands();
    partial void OnNativeRepairReviewChanged(NativeCatalogRepairReview? value) => NotifyNativeCatalogRepairCommands();

    private static bool MatchesNativeRepairReview(NativeCatalogRepairReview review, NativeLibraryBinding binding, string candidate,
        NativeCatalogRepairTarget target) =>
        review.ReviewId != Guid.Empty && review.Target == target && review.Current == binding && binding.Revision < long.MaxValue &&
        PathMatch(review.Locations.MusicRoot, binding.MusicRoot) &&
        review.Settings.Capabilities.ReadCatalog && review.Settings.Capabilities.CapabilityDigest == binding.CapabilityDigest &&
        review.VerifiedItems >= 0 && review.VerifiedAlbums >= 0 &&
        (target == NativeCatalogRepairTarget.Configuration
            ? PathMatch(review.Locations.ConfigurationPath, candidate) && PathMatch(review.Locations.CatalogPath, binding.CatalogPath) &&
                NativeReplicaEnrollmentProtocol.IsScopeDigest(review.ConfigurationFingerprint)
            : PathMatch(review.Locations.CatalogPath, candidate) && PathMatch(review.Locations.ConfigurationPath, binding.ConfigPath) &&
                review.ConfigurationFingerprint is null && (review.VerifiedItems > 0 || review.VerifiedAlbums > 0));

    private static NativeLibraryBinding RepairedBinding(NativeCatalogRepairReview review) => review.Target == NativeCatalogRepairTarget.Configuration
        ? review.Current with { ConfigPath = review.Locations.ConfigurationPath, Revision = review.Current.Revision + 1 }
        : review.Current with { CatalogPath = review.Locations.CatalogPath, Revision = review.Current.Revision + 1 };

    private static bool MatchesNativeRepairReadback(NativeLibraryBinding accepted, NativeCatalogRepairReview review) =>
        accepted == RepairedBinding(review);

    private static string? NormalizeNativeRepairPath(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path))
            return null;
        try { return Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}
