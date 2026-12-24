using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Projects native Library results and exact scoped review actions through Toolkit commands.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query, ac-bulk-review, ac-native-update-write, ac-organize-remove and ac-inspection bind typed native workflows before any screen consumes them.</remarks>
public sealed partial class NativeLibraryViewModel(PresentationServices services, Guid ownerId, LibraryViewModel library)
    : PresentationViewModel(services, ownerId)
{
    private DirectPeerCatalogTarget? directCatalog;
    private (NativeMaintenanceReviewVersion Review, Guid? Consent, Guid Operation)? maintenanceAttempt;
    private (Guid Review, long Revision, Guid Operation)? tagAttempt;

    [ObservableProperty] private NativeCatalogScope? catalog;
    [ObservableProperty] private NativeLibraryInspectionResult? inspection;
    [ObservableProperty] private NativeMaintenanceReview? maintenanceReview;
    [ObservableProperty] private NativeMaintenanceResult? maintenanceResult;
    [ObservableProperty] private NativeDeletionConsent? deletionConsent;
    [ObservableProperty] private NativeTagEffectReview? tagReview;
    [ObservableProperty] private NativeTagEffectReceipt? tagReceipt;

    /// <summary>Fences every query and approval against a change of the exact selected catalog.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review leaves an old owner's review unavailable to another library.</remarks>
    internal void SelectCatalog(NativeCatalogScope? selected, DirectPeerCatalogTarget? direct)
    {
        if (Catalog == selected && directCatalog == direct)
            return;
        Activate(Scope.OwnerId);
        Catalog = selected;
        directCatalog = direct;
        Inspection = null;
        SetMaintenanceReview(null);
        SetTagReview(null);
    }

    /// <inheritdoc />
    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) => directCatalog;

    /// <summary>Opens the pinned stock query in the caller's shared music surface.</summary>
    [RelayCommand]
    private Task OpenQueryAsync(OpenNativeMusicGrid? query, CancellationToken token)
    {
        if (query is null || query.ExpectedOwner != Catalog)
            return Task.CompletedTask;
        return library.NavigateNativeMusicGridAsync(query, token);
    }

    /// <summary>Reads native statistics and field availability for the active owner.</summary>
    [RelayCommand]
    private Task InspectAsync(CancellationToken token) => Catalog is { } selected
        ? ReadAsync(new InspectNativeLibrary(selected), "native-library-inspection", result => Inspection = result, token,
            accepts: result => result.Owner == Catalog)
        : Task.CompletedTask;

    /// <summary>Retries the exact selected runtime or approved configuration resource.</summary>
    [RelayCommand]
    private Task RetryInspectionAsync(string? configurationPath, CancellationToken token) => Catalog is { } selected
        ? ReadAsync(new RetryNativeLibraryInspection(selected, configurationPath), "native-library-inspection", result => Inspection = result, token,
            accepts: result => result.Owner == Catalog)
        : Task.CompletedTask;

    /// <summary>Refreshes the selected local catalog and reopens the requested query through its current owner.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write retains the grid's exact query and header sort after explicit refresh.</remarks>
    [RelayCommand]
    private Task RefreshCatalogAsync(CancellationToken token) => Catalog is { } selected && CanWrite
        ? WriteAsync(new RefreshNativeLibraryCatalog { ExpectedOwner = selected }, _ => { }, token,
            accepts: value => value is { Active: true, Binding: { } binding } && Match(selected, binding), blocksInteraction: true,
            afterResult: () => library.RefreshAfterDirectSyncAsync(token))
        : Task.CompletedTask;

    /// <summary>Opens a review from exact rows or groups of the currently displayed result.</summary>
    [RelayCommand]
    private Task ReviewMaintenanceAsync(OpenNativeMaintenanceReview? request, CancellationToken token) =>
        request is not null && library is { HasActionableMusicResult: true, MusicResult: { } result } &&
            request.Selection.ResultId == result.ResultId && request.Selection.SurfaceId == result.SurfaceId && CanWrite
            ? WriteAsync(request, SetMaintenanceReview, token, accepts: review => Match(review.Scope), blocksInteraction: true)
            : Task.CompletedTask;

    /// <summary>Reads a retained maintenance proposal within the current owner.</summary>
    [RelayCommand]
    private Task LoadMaintenanceAsync(Guid reviewId, CancellationToken token) => Catalog is not null && reviewId != Guid.Empty && !IsWriting
        ? ReadAsync(new GetNativeMaintenanceReview(reviewId), "native-library-review", SetMaintenanceReview, token,
            accepts: review => review is null || review.Version.ReviewId == reviewId && Match(review.Scope))
        : Task.CompletedTask;

    /// <summary>Installs the successor edition returned by the exact reviewed collision decision.</summary>
    [RelayCommand]
    private Task ResolveCollisionAsync(ResolveNativeMaintenanceCollision? request, CancellationToken token) =>
        request is not null && MaintenanceReview?.Version == request.Version && CanWrite
            ? WriteAsync(request, SetMaintenanceReview, token, accepts: review => Match(review.Scope), blocksInteraction: true)
            : Task.CompletedTask;

    /// <summary>Obtains a separate consent for only the reviewed audio deletion targets.</summary>
    [RelayCommand]
    private Task ApproveDeletionAsync(CancellationToken token) =>
        MaintenanceReview is { Action: NativeMaintenanceAction.DeleteAudio } review && CanWrite
            ? WriteAsync(new ApproveNativeAudioDeletion(review.Version), value => DeletionConsent = value, token,
                accepts: value => value is null || value.Version == MaintenanceReview?.Version)
            : Task.CompletedTask;

    /// <summary>Confirms the retained reviewed paths, ordered choices, and optional separately issued consent.</summary>
    [RelayCommand]
    private Task ConfirmMaintenanceAsync(CancellationToken token)
    {
        if (MaintenanceReview is not { } review || !CanWrite ||
            MaintenanceResult?.Status is NativeMaintenanceStatus.Applied or NativeMaintenanceStatus.Staged)
            return Task.CompletedTask;
        var choices = review.Collisions.Select(choice => new NativeMaintenanceCollisionApproval(choice.ItemId, choice.Disposition, choice.Revision))
            .ToImmutableArray();
        var consent = DeletionConsent?.ConsentId;
        var operation = maintenanceAttempt is { } previous && previous.Review == review.Version && previous.Consent == consent
            ? previous.Operation : Guid.NewGuid();
        maintenanceAttempt = (review.Version, consent, operation);
        return WriteAsync(new ConfirmNativeMaintenance(review.Version, review.Action, consent, choices), ApplyMaintenanceResult,
            token, accepts: _ => MaintenanceReview?.Version == review.Version, blocksInteraction: true, operationId: operation);
    }

    /// <summary>Resumes the originally admitted operation under the current catalog after reopening its review.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove uses the exact retained consent and operation identity on recovery.</remarks>
    [RelayCommand]
    private Task ResumeMaintenanceAsync(CancellationToken token) => MaintenanceReview is { } review && CanWrite
        ? WriteAsync(new ResumeNativeMaintenance(review.Version.ReviewId), ApplyMaintenanceResult, token,
            accepts: _ => MaintenanceReview?.Version == review.Version, blocksInteraction: true)
        : Task.CompletedTask;

    /// <summary>Closes a native maintenance review through its existing selected owner.</summary>
    [RelayCommand]
    private Task CancelMaintenanceAsync(CancellationToken token) => MaintenanceReview is { } review && CanWrite
        ? WriteAsync(new CancelNativeMaintenanceReview(review.Version), cancelled =>
        {
            if (cancelled)
                SetMaintenanceReview(null);
        }, token, accepts: _ => MaintenanceReview?.Version == review.Version)
        : Task.CompletedTask;

    /// <summary>Reviews catalog-only changes across the exact selected native records.</summary>
    [RelayCommand]
    private Task ReviewCatalogFieldsAsync(PreviewEditNativeCatalogFields? request, CancellationToken token) =>
        request is not null && !request.Targets.IsDefaultOrEmpty && request.Targets.All(target => target.Target.Owner == Catalog)
            ? BeginTagReviewAsync(request, token)
            : Task.CompletedTask;

    /// <summary>Reviews embedded tags as proposed changes to the selected native Item.</summary>
    [RelayCommand]
    private Task ReviewReadFileTagsAsync(PreviewReadNativeFileTags? request, CancellationToken token) =>
        request is not null && request.Item.Owner == Catalog ? BeginTagReviewAsync(request, token) : Task.CompletedTask;

    /// <summary>Reviews the selected catalog tags as proposed changes to the separately owned media file.</summary>
    [RelayCommand]
    private Task ReviewWriteFileTagsAsync(PreviewWriteNativeFileTags? request, CancellationToken token) =>
        request is not null && request.Item.Owner == Catalog ? BeginTagReviewAsync(request, token) : Task.CompletedTask;

    /// <summary>Applies only the currently displayed tag direction and revision.</summary>
    [RelayCommand]
    private Task ApplyTagsAsync(CancellationToken token)
    {
        if (TagReview is not { } review || !CanWrite)
            return Task.CompletedTask;
        var operation = tagAttempt is { } previous && previous.Review == review.ReviewId && previous.Revision == review.Revision
            ? previous.Operation : Guid.NewGuid();
        tagAttempt = (review.ReviewId, review.Revision, operation);
        return WriteAsync(new ApplyNativeTagTransfer(review.ReviewId, review.Revision), value =>
        {
            TagReceipt = value;
            if (value.LocalStage is { } stage)
                Services.PresentBatchStage(stage);
        }, token,
            accepts: value => TagReview is { } current && value.OperationId == operation &&
                value.Review.ReviewId == current.ReviewId && value.Review.Revision == current.Revision,
            blocksInteraction: true, operationId: operation);
    }

    /// <summary>Cancels the exact reviewed tag effects before applying them.</summary>
    [RelayCommand]
    private Task CancelTagsAsync(CancellationToken token) => TagReview is { } review && CanWrite
        ? WriteAsync(new CancelNativeTagTransfer(review.ReviewId, review.Revision), cancelled =>
        {
            if (cancelled)
                SetTagReview(null);
        }, token, accepts: _ => TagReview?.ReviewId == review.ReviewId)
        : Task.CompletedTask;

    /// <summary>Uses the same selected owner for the three separate tag-effect commands.</summary>
    private Task BeginTagReviewAsync(ICommand<NativeTagEffectReview> request, CancellationToken token) =>
        Catalog is not null && CanWrite ? WriteAsync(request, SetTagReview, token, accepts: value => Match(value.Scope), blocksInteraction: true)
            : Task.CompletedTask;

    /// <summary>Replaces maintenance feedback and invalidates a consent belonging to the old review.</summary>
    private void SetMaintenanceReview(NativeMaintenanceReview? review)
    {
        DiscardQuery("native-library-review");
        MaintenanceReview = review;
        DeletionConsent = null;
        MaintenanceResult = null;
        maintenanceAttempt = null;
    }

    /// <summary>Projects independently verified maintenance or the exact private batch stage.</summary>
    private void ApplyMaintenanceResult(NativeMaintenanceResult result)
    {
        MaintenanceResult = result;
        if (result.LocalStage is { } stage)
            Services.PresentBatchStage(stage);
        if (result.Status == NativeMaintenanceStatus.Applied)
            DeletionConsent = null;
    }

    /// <summary>Sets an approved tag draft with its own result state.</summary>
    private void SetTagReview(NativeTagEffectReview? review)
    {
        TagReview = review;
        TagReceipt = null;
        tagAttempt = null;
    }

    /// <summary>Compares a returned review with the selected native owner.</summary>
    private bool Match(NativeMaintenanceScope scope) => Catalog ==
        new NativeCatalogScope(scope.LibraryId, scope.LocalCatalogId, scope.BindingRevision);

    /// <summary>Compares a readback activation with the exact requested owner.</summary>
    private static bool Match(NativeCatalogScope selected, NativeLibraryBinding binding) =>
        selected == new NativeCatalogScope(binding.LibraryId, binding.LocalCatalogId, binding.Revision);
}
