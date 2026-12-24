using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class SettingsViewModel
{
    private const string NativeSetupOwnerSlot = "native-setup-owner";
    private const string NativeMigrationReceiptSlot = "native-setup-migration-receipt";

    [ObservableProperty] private bool nativeSetupOwnerLoaded;
    [ObservableProperty] private NativeLibraryBinding? nativeSetupBinding;
    [ObservableProperty] private NativeLibrarySelectionReview? nativeSelectionReview;
    [ObservableProperty] private NativeLibraryActivation? nativeSetupActivation;
    [ObservableProperty] private NativeReferenceMigrationReview? nativeMigrationReview;
    [ObservableProperty] private bool nativeMigrationDetailsVisible;
    [ObservableProperty] private NativeReferenceMigrationReceipt? nativeMigrationReceipt;

    internal bool NativeCatalogSetupAvailable => nativeSetupProfileId != Guid.Empty && nativeSettingsDirectCatalog is null;
    internal bool NativeSetupUsesLocalOwner => NativeSetupBinding?.ProfileId == nativeSetupProfileId;

    [RelayCommand]
    private async Task LoadNativeCatalogSetupAsync(CancellationToken token)
    {
        if (!NativeCatalogSetupAvailable)
            return;
        var found = await ReadAsync(new GetNativeLibraryBinding(), NativeSetupOwnerSlot, binding =>
        {
            if (NativeSetupBinding != binding)
                ResetNativeCatalogRepair();
            if (NativeSetupBinding is { } previous && (binding is null || !SameNativeSetupOwner(previous, binding)))
            {
                NativeSetupActivation = null;
                NativeMigrationReview = null;
                NativeMigrationDetailsVisible = false;
                NativeMigrationReceipt = null;
            }
            NativeSetupBinding = binding;
            NativeSetupOwnerLoaded = true;
        }, token, binding => NativeCatalogSetupAvailable && (binding is null || NativeSetupBinding is not { } previous ||
            !SameNativeSetupOwner(previous, binding) || binding.Revision >= previous.Revision));
        if (found)
            await LoadNativeMigrationReceiptAsync(token);
    }

    [RelayCommand(CanExecute = nameof(CanPreviewNativeCatalogSelection))]
    private Task PreviewNativeCatalogSelectionAsync(NativeLibraryLocations? input, CancellationToken token)
    {
        if (!CanPreviewNativeCatalogSelection(input) || NormalizeNativeSetupLocations(input) is not { } requested)
            return Task.CompletedTask;
        DiscardQuery(NativeSetupOwnerSlot);
        return WriteAsync(new PreviewNativeLibrarySelection(requested), review => NativeSelectionReview = review, token,
            review => NativeCatalogSetupAvailable && NativeSetupBinding is null && review.ReviewId != Guid.Empty && review.Locations == requested &&
                review.Settings.Capabilities.ReadCatalog, blocksInteraction: true);
    }

    private bool CanPreviewNativeCatalogSelection(NativeLibraryLocations? input) => CanWrite && NativeCatalogSetupAvailable &&
        NativeSetupOwnerLoaded && NativeSetupBinding is null && NativeSelectionReview is null && NormalizeNativeSetupLocations(input) is not null;

    [RelayCommand(CanExecute = nameof(CanConfirmNativeCatalogSelection))]
    private Task ConfirmNativeCatalogSelectionAsync(NativeLibrarySelectionReview? requested, CancellationToken token)
    {
        if (requested is not { } reviewed || !CanConfirmNativeCatalogSelection(reviewed))
            return Task.CompletedTask;
        var accepted = false;
        DiscardQuery(NativeSetupOwnerSlot);
        return WriteAsync(new SelectNativeLibrary(reviewed.ReviewId), binding =>
        {
            NativeSetupBinding = binding;
            NativeSelectionReview = null;
            accepted = true;
        }, token, binding => NativeCatalogSetupAvailable && NativeSetupBinding is null && NativeSelectionReview == reviewed &&
            binding.ProfileId == nativeSetupProfileId && binding.LibraryId != Guid.Empty && binding.LocalCatalogId != Guid.Empty && binding.Revision > 0 &&
            MatchesNativeSetupLocations(binding, reviewed), blocksInteraction: true, operationId: reviewed.ReviewId,
            afterResult: () => accepted ? RefreshNativeSetupOwnerAsync(token) : Task.CompletedTask);
    }

    private bool CanConfirmNativeCatalogSelection(NativeLibrarySelectionReview? review) => CanWrite && NativeCatalogSetupAvailable &&
        NativeSetupBinding is null && review is not null && NativeSelectionReview == review;

    [RelayCommand]
    private Task CancelNativeCatalogSelectionAsync(CancellationToken token) =>
        CanWrite && NativeSelectionReview is { } review
            ? WriteAsync(new CancelNativeLibrarySelection(review.ReviewId), _ => NativeSelectionReview = null, token,
                _ => NativeSelectionReview == review)
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanCheckNativeCatalogSetup))]
    private Task CheckNativeCatalogSetupAsync(CancellationToken token) => CanCheckNativeCatalogSetup()
        ? RefreshNativeSetupOwnerAsync(token) : Task.CompletedTask;

    private bool CanCheckNativeCatalogSetup() => CanWrite && NativeCatalogSetupAvailable &&
        NativeSetupOwnerLoaded && NativeSetupUsesLocalOwner && NativeMigrationReview is null && NativeRepairReview is null;

    private Task RefreshNativeSetupOwnerAsync(CancellationToken token, string? configurationFingerprint = null)
    {
        if (!NativeCatalogSetupAvailable || NativeSetupBinding is not { } observed)
            return Task.CompletedTask;
        var activated = false;
        var priorFailure = Failure;
        DiscardQuery(NativeSetupOwnerSlot);
        DiscardQuery(NativeMigrationReceiptSlot);
        return WriteAsync(new RefreshNativeLibraryCatalog(configurationFingerprint), activation =>
        {
            NativeSetupBinding = activation.Binding;
            NativeSetupActivation = activation;
            ResetNativeCatalogRepair();
            activated = true;
        }, token, activation => NativeCatalogSetupAvailable && NativeSetupBinding is { } latest && SameNativeSetupOwner(latest, observed) &&
            activation.Binding is { } owner && SameNativeSetupOwner(owner, observed) && owner.Revision >= latest.Revision &&
            !(activation.RequiresMigration && activation.Active), blocksInteraction: true,
            afterResult: () =>
            {
                if (activated)
                    return LoadNativeMigrationReceiptAsync(token);
                RecordNativeRepairAvailability(observed, priorFailure);
                return Task.CompletedTask;
            });
    }

    [RelayCommand(CanExecute = nameof(CanPreviewNativeCatalogMigration))]
    private Task PreviewNativeCatalogMigrationAsync(CancellationToken token)
    {
        if (!CanPreviewNativeCatalogMigration() || NativeSetupBinding is not { } binding)
            return Task.CompletedTask;
        return WriteAsync(new PreviewNativeReferenceMigration(), review =>
        {
            NativeMigrationReview = review;
            NativeMigrationDetailsVisible = false;
        }, token, review => NativeCatalogSetupAvailable && NativeSetupBinding == binding && MatchesNativeMigration(review, binding),
            blocksInteraction: true);
    }

    private bool CanPreviewNativeCatalogMigration() => CanWrite && NativeCatalogSetupAvailable && NativeMigrationReview is null &&
        NativeSetupBinding is { } binding && NativeSetupActivation is { RequiresMigration: true, Active: false } activation && activation.Binding == binding;

    [RelayCommand]
    private void ReviewNativeCatalogMappings()
    {
        if (CanWrite && NativeMigrationReview is not null)
            NativeMigrationDetailsVisible = true;
    }

    [RelayCommand]
    private void BackToNativeCatalogMigration()
    {
        if (CanWrite)
            NativeMigrationDetailsVisible = false;
    }

    [RelayCommand]
    private Task CancelNativeCatalogMigrationAsync(CancellationToken token) =>
        CanWrite && NativeMigrationReview is { } review
            ? WriteAsync(new CancelNativeReferenceMigration(review.ReviewId), _ =>
            {
                NativeMigrationDetailsVisible = false;
                NativeMigrationReview = null;
            }, token, _ => NativeMigrationReview == review)
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanApproveNativeCatalogMigration))]
    private Task ApproveNativeCatalogMigrationAsync(NativeReferenceMigrationReview? requested, CancellationToken token)
    {
        if (!CanApproveNativeCatalogMigration(requested) || requested is not { } review)
            return Task.CompletedTask;
        var digest = review.ComputeDigest();
        var accepted = false;
        DiscardQuery(NativeMigrationReceiptSlot);
        return WriteAsync(new ApproveNativeReferenceMigration(review.ReviewId, digest), receipt =>
        {
            NativeMigrationReceipt = receipt;
            NativeMigrationDetailsVisible = false;
            NativeMigrationReview = null;
            accepted = true;
        }, token, receipt => NativeCatalogSetupAvailable && NativeMigrationReview == review && NativeSetupBinding is { } pending &&
            MatchesNativeMigration(review, pending) && MatchesNativeMigrationReceipt(receipt, review, digest), blocksInteraction: true,
            operationId: review.ReviewId, afterResult: () => accepted ? RefreshNativeSetupOwnerAsync(token) : Task.CompletedTask);
    }

    private bool CanApproveNativeCatalogMigration(NativeReferenceMigrationReview? review) => CanWrite && NativeCatalogSetupAvailable &&
        NativeMigrationDetailsVisible && review is not null && review == NativeMigrationReview &&
        NativeSetupBinding is { } binding && MatchesNativeMigration(review, binding);

    [RelayCommand(CanExecute = nameof(CanOpenNativeSetupLibrary))]
    private Task OpenNativeSetupLibraryAsync(CancellationToken token) =>
        CanOpenNativeSetupLibrary() && NativeSetupActivation is { Binding: { } selected } && openNativeSetupLibrary is { } open
            ? open(selected, token) : Task.CompletedTask;

    private bool CanOpenNativeSetupLibrary() => CanWrite && NativeCatalogSetupAvailable && openNativeSetupLibrary is not null &&
        NativeSetupActivation is { Active: true, RequiresMigration: false, Binding: { } binding } &&
        NativeSetupBinding == binding && SelectedNativeSettingsCatalog() == binding.LocalCatalogId;

    private Task LoadNativeMigrationReceiptAsync(CancellationToken token) =>
        NativeSetupBinding is { MigrationReviewId: { } review } binding && binding.ProfileId == nativeSetupProfileId
            ? ReadAsync(new GetNativeReferenceMigrationStatus(), NativeMigrationReceiptSlot, status => NativeMigrationReceipt = status.Receipt,
                token, status => NativeCatalogSetupAvailable && NativeSetupBinding == binding &&
                    status is { RequiresReview: false, Receipt: { } receipt } && receipt.Review.ReviewId == review &&
                    SameNativeMigrationScope(receipt.Review, binding) && receipt.BindingRevision <= binding.Revision &&
                    MatchesNativeMigrationReceipt(receipt, receipt.Review, receipt.Review.ComputeDigest()), preserveFailure: true)
            : Task.CompletedTask;

    private static bool MatchesNativeMigration(NativeReferenceMigrationReview review, NativeLibraryBinding binding) =>
        review is { Version: 1 } && review.ReviewId != Guid.Empty && !review.Entries.IsDefault &&
        SameNativeMigrationScope(review, binding) && review.BindingRevision == binding.Revision;

    private static bool SameNativeMigrationScope(NativeReferenceMigrationReview review, NativeLibraryBinding binding) =>
        review.Scope.ProfileId == binding.ProfileId && review.Scope.LegacyLibraryId == binding.LibraryId &&
        review.LibraryId == binding.LibraryId && review.LocalCatalogId == binding.LocalCatalogId;

    private static bool MatchesNativeMigrationReceipt(NativeReferenceMigrationReceipt receipt, NativeReferenceMigrationReview review, string digest) =>
        review.BindingRevision < long.MaxValue && receipt.BindingRevision == review.BindingRevision + 1 && receipt.Review.ReviewId == review.ReviewId &&
        string.Equals(receipt.ReviewDigest, digest, StringComparison.Ordinal) &&
        string.Equals(receipt.Review.ComputeDigest(), digest, StringComparison.Ordinal) &&
        receipt.Moved == review.Entries.Count(entry => entry.Disposition == NativeReferenceMigrationDisposition.Move) &&
        receipt.Reused == review.Entries.Count(entry => entry.Disposition == NativeReferenceMigrationDisposition.ReuseRating) &&
        receipt.Retained == review.Entries.Count(entry => !entry.CanApply);

    private static bool MatchesNativeSetupLocations(NativeLibraryBinding binding, NativeLibrarySelectionReview review) =>
        PathMatch(binding.ConfigPath, review.Locations.ConfigurationPath) && PathMatch(binding.CatalogPath, review.Locations.CatalogPath) &&
        PathMatch(binding.MusicRoot, review.Locations.MusicRoot) && binding.CapabilityDigest == review.Settings.Capabilities.CapabilityDigest;

    private static bool SameNativeSetupOwner(NativeLibraryBinding first, NativeLibraryBinding second) =>
        first.ProfileId == second.ProfileId && first.LibraryId == second.LibraryId && first.LocalCatalogId == second.LocalCatalogId &&
        PathMatch(first.ConfigPath, second.ConfigPath) && PathMatch(first.CatalogPath, second.CatalogPath) && PathMatch(first.MusicRoot, second.MusicRoot);

    private static bool PathMatch(string first, string second) => string.Equals(first, second,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static NativeLibraryLocations? NormalizeNativeSetupLocations(NativeLibraryLocations? input)
    {
        if (input is null || !Path.IsPathFullyQualified(input.ConfigurationPath) || !Path.IsPathFullyQualified(input.CatalogPath) ||
            !Path.IsPathFullyQualified(input.MusicRoot))
            return null;
        try
        {
            return new(Path.GetFullPath(input.ConfigurationPath), Path.GetFullPath(input.CatalogPath),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.MusicRoot)));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private void ResetNativeCatalogSetup()
    {
        DiscardQuery(NativeSetupOwnerSlot);
        DiscardQuery(NativeMigrationReceiptSlot);
        NativeSetupOwnerLoaded = false;
        NativeSetupBinding = null;
        NativeSetupActivation = null;
        NativeSelectionReview = null;
        NativeMigrationReview = null;
        NativeMigrationDetailsVisible = false;
        NativeMigrationReceipt = null;
        ResetNativeCatalogRepair();
        NotifyNativeCatalogSetupCommands();
    }

    private void NotifyNativeCatalogSetupCommands()
    {
        PreviewNativeCatalogSelectionCommand.NotifyCanExecuteChanged();
        ConfirmNativeCatalogSelectionCommand.NotifyCanExecuteChanged();
        CheckNativeCatalogSetupCommand.NotifyCanExecuteChanged();
        PreviewNativeCatalogMigrationCommand.NotifyCanExecuteChanged();
        ApproveNativeCatalogMigrationCommand.NotifyCanExecuteChanged();
        OpenNativeSetupLibraryCommand.NotifyCanExecuteChanged();
        NotifyNativeCatalogRepairCommands();
    }

    partial void OnNativeSetupOwnerLoadedChanged(bool value) => NotifyNativeCatalogSetupCommands();
    partial void OnNativeSetupBindingChanged(NativeLibraryBinding? value) => NotifyNativeCatalogSetupCommands();
    partial void OnNativeSelectionReviewChanged(NativeLibrarySelectionReview? value) => NotifyNativeCatalogSetupCommands();
    partial void OnNativeSetupActivationChanged(NativeLibraryActivation? value) => NotifyNativeCatalogSetupCommands();
    partial void OnNativeMigrationReviewChanged(NativeReferenceMigrationReview? value) => NotifyNativeCatalogSetupCommands();
    partial void OnNativeMigrationDetailsVisibleChanged(bool value) => NotifyNativeCatalogSetupCommands();
}
