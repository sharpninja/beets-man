using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Owns the mutually reviewed terms for a complete replica through the authenticated Registered Host.</summary>
public sealed partial class ReplicaViewModel
{
    private const string NativeEnrollmentSlot = "registered-native-enrollment";

    [ObservableProperty] private NativeReplicaEnrollmentDirectory? nativeEnrollmentDirectory;
    [ObservableProperty] private string? nativeEnrollmentDirectoryIssue;
    [ObservableProperty] private NativeReplicaEnrollmentSnapshot? nativeEnrollmentReview;

    [RelayCommand]
    private Task LoadNativeEnrollmentsAsync(CancellationToken token) => RefreshNativeEnrollmentsAsync(token);

    private async Task RefreshNativeEnrollmentsAsync(CancellationToken token, bool preserveAcknowledgedReview = false)
    {
        var loaded = await ReadAsync(new ListRegisteredNativeReplicaEnrollments(), NativeEnrollmentSlot, ApplyNativeDirectory, token,
            directory => RegisteredNativeReplicaEnrollmentResponse.MatchesDirectory(directory, RegisteredLibraryId, InstanceId),
            preserveFailure: true, observe: result => NativeEnrollmentDirectoryIssue = result switch
            {
                Outcome<NativeReplicaEnrollmentDirectory>.Success { Value: var reply } when
                    RegisteredNativeReplicaEnrollmentResponse.MatchesDirectory(reply, RegisteredLibraryId, InstanceId) => null,
                Outcome<NativeReplicaEnrollmentDirectory>.Cancelled => NativeEnrollmentDirectoryIssue,
                _ => "Could not refresh agreements from the registered host."
            });
        if (loaded || preserveAcknowledgedReview)
            await ApplyNativeCopyForReviewAsync(token);
    }

    [RelayCommand]
    private Task ReviewNativeEnrollmentAsync(NativeReplicaEnrollmentSnapshot? review, CancellationToken token) =>
        (review is null || NativeEnrollmentDirectory?.Agreements.Contains(review) == true) && CanWrite
            ? ApplyNativeReviewAsync(review, token)
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanOfferNativeEnrollment))]
    private Task OfferNativeEnrollmentAsync(NativeEnrollmentOfferDraft? draft, CancellationToken token)
    {
        if (!CanOfferNativeEnrollment(draft) || NativeEnrollmentDirectory?.NextScopeRevision is not { } revision)
            return Task.CompletedTask;
        var terms = new NativeReplicaEnrollmentTerms(NativeReplicaEnrollmentProtocol.Version, RegisteredLibraryId, Guid.NewGuid(),
            draft!.DesktopInstanceId, InstanceId, RegisteredLibraryId, revision, WritableMetadata: true, AllAudio: true);
        var expiry = draft.ExpiresAt.ToUniversalTime();
        return SubmitNativeEnrollmentAsync(new OfferRegisteredNativeReplicaEnrollment(terms, expiry), terms, token,
            incoming => incoming is { State: NativeReplicaEnrollmentState.Pending, AgreementRevision: 1, DesktopApproved: false,
                OperatorApproved: false } && incoming.ExpiresAtUtc == expiry);
    }

    private bool CanOfferNativeEnrollment(NativeEnrollmentOfferDraft? draft) => CanWrite &&
        draft is { DesktopInstanceId: var target } && target != InstanceId && draft.ExpiresAt > DateTimeOffset.UtcNow &&
        NativeEnrollmentDirectory is { Role: NativeReplicaEnrollmentRole.Operator, NextScopeRevision: not null } &&
        Instances?.Instances.Any(instance => instance.InstanceId == target && !instance.Revoked) == true;

    [RelayCommand(CanExecute = nameof(CanDecideNativeEnrollment))]
    private Task DecideNativeEnrollmentAsync(DecideRegisteredNativeReplicaEnrollment? decision, CancellationToken token)
    {
        if (decision is null || !CanDecideNativeEnrollment(decision))
            return Task.CompletedTask;
        var review = decision.Reviewed;
        var isDesktop = review.Terms.DesktopInstanceId == InstanceId;
        var desktopApproved = review.DesktopApproved || decision.Approve && isDesktop;
        var operatorApproved = review.OperatorApproved || decision.Approve && !isDesktop;
        var expected = !decision.Approve ? NativeReplicaEnrollmentState.Refused :
            desktopApproved && operatorApproved ? NativeReplicaEnrollmentState.Active : NativeReplicaEnrollmentState.Pending;
        return SubmitNativeEnrollmentAsync(decision, review.Terms, token, incoming => incoming.ExpiresAtUtc == review.ExpiresAtUtc &&
            incoming.AgreementRevision == review.AgreementRevision + 1 && incoming.State == expected &&
            incoming.DesktopApproved == desktopApproved && incoming.OperatorApproved == operatorApproved);
    }

    private bool CanDecideNativeEnrollment(DecideRegisteredNativeReplicaEnrollment? decision) => CanWrite &&
        decision is { Reviewed: { State: NativeReplicaEnrollmentState.Pending } review } && IsCurrentNativeReview(review) &&
        (review.Terms.DesktopInstanceId == InstanceId ? !review.DesktopApproved &&
            (!decision.Approve || NativeCopyEnrollment == review && NativeCopyReceivingRoot is not null) :
            NativeEnrollmentDirectory?.Role == NativeReplicaEnrollmentRole.Operator &&
            review.Terms.OperatorInstanceId == InstanceId && !review.OperatorApproved);

    [RelayCommand(CanExecute = nameof(CanRevokeNativeEnrollment))]
    private Task RevokeNativeEnrollmentAsync(NativeReplicaEnrollmentSnapshot? review, CancellationToken token) =>
        CanRevokeNativeEnrollment(review) && review is not null
            ? SubmitNativeEnrollmentAsync(new RevokeRegisteredNativeReplicaEnrollment(review), review.Terms, token,
                incoming => incoming.State == NativeReplicaEnrollmentState.Revoked && incoming.ExpiresAtUtc == review.ExpiresAtUtc &&
                    incoming.AgreementRevision == review.AgreementRevision + 1 &&
                    incoming.DesktopApproved == review.DesktopApproved && incoming.OperatorApproved == review.OperatorApproved)
            : Task.CompletedTask;

    private bool CanRevokeNativeEnrollment(NativeReplicaEnrollmentSnapshot? review) => CanWrite &&
        review is { State: NativeReplicaEnrollmentState.Active or NativeReplicaEnrollmentState.Pending } && IsCurrentNativeReview(review) &&
        (review.Terms.DesktopInstanceId == InstanceId ||
            review.Terms.OperatorInstanceId == InstanceId && NativeEnrollmentDirectory?.Role == NativeReplicaEnrollmentRole.Operator);

    private bool IsCurrentNativeReview(NativeReplicaEnrollmentSnapshot review) =>
        NativeEnrollmentReview == review && NativeEnrollmentDirectory?.Agreements.Contains(review) == true;

    private Task SubmitNativeEnrollmentAsync(ICommand<NativeReplicaEnrollmentSnapshot> request,
        NativeReplicaEnrollmentTerms terms, CancellationToken token, Predicate<NativeReplicaEnrollmentSnapshot> accepted)
    {
        DiscardQuery(NativeEnrollmentSlot);
        var confirm = false;
        return WriteAsync(request, incoming =>
        {
            if (NativeEnrollmentDirectory is not { } directory)
                return;
            var previous = directory.Agreements.FirstOrDefault(row => row.Terms.AgreementId == terms.AgreementId);
            if (previous is not null && previous.AgreementRevision > incoming.AgreementRevision)
                return;
            var agreements = previous is null ? directory.Agreements.Add(incoming) : directory.Agreements.Replace(previous, incoming);
            var latest = agreements.Max(snapshot => snapshot.Terms.ScopeRevision);
            NativeEnrollmentDirectory = directory with { Agreements = agreements, NextScopeRevision = latest == long.MaxValue ? null : latest + 1 };
            NativeEnrollmentReview = incoming;
            confirm = true;
        }, token, incoming => RegisteredNativeReplicaEnrollmentResponse.Matches(incoming, terms) && accepted(incoming),
            blocksInteraction: true, afterResult: () => confirm
                ? RefreshNativeEnrollmentsAsync(token, preserveAcknowledgedReview: true)
                : Task.CompletedTask);
    }

    private void ApplyNativeDirectory(NativeReplicaEnrollmentDirectory directory)
    {
        if (NativeEnrollmentDirectory is { } previous)
        {
            var known = previous.Agreements.ToDictionary(row => row.Terms.AgreementId);
            directory = directory with { Agreements = [.. directory.Agreements
                .Where(row => !known.TryGetValue(row.Terms.AgreementId, out var old) || old.Terms == row.Terms)
                .Select(row => known.TryGetValue(row.Terms.AgreementId, out var old) &&
                    (row.AgreementRevision < old.AgreementRevision ||
                        row.AgreementRevision == old.AgreementRevision && row.State != old.State &&
                            row.State != NativeReplicaEnrollmentState.Expired) ? old : row)] };
        }
        var selected = NativeEnrollmentReview;
        NativeEnrollmentDirectory = directory;
        if (selected is not null)
            NativeEnrollmentReview = directory.Agreements.FirstOrDefault(row => row.Terms == selected.Terms);
    }

    private Task ApplyNativeReviewAsync(NativeReplicaEnrollmentSnapshot? review, CancellationToken token)
    {
        NativeEnrollmentReview = review;
        return ApplyNativeCopyForReviewAsync(token);
    }

    private Task ApplyNativeCopyForReviewAsync(CancellationToken token) =>
        SelectNativeCopyAsync(NativeEnrollmentReview is { } review && review.Terms.DesktopInstanceId == InstanceId ? review : null, token);

    private void NotifyEnrollmentCommands()
    {
        OfferNativeEnrollmentCommand.NotifyCanExecuteChanged();
        DecideNativeEnrollmentCommand.NotifyCanExecuteChanged();
        RevokeNativeEnrollmentCommand.NotifyCanExecuteChanged();
    }

    partial void OnNativeEnrollmentDirectoryChanged(NativeReplicaEnrollmentDirectory? value) => NotifyEnrollmentCommands();
    partial void OnNativeEnrollmentReviewChanged(NativeReplicaEnrollmentSnapshot? value) => NotifyNativeCopyCommands();
    partial void OnInstancesChanged(RegisteredInstancesSnapshot? value) => NotifyEnrollmentCommands();
}

/// <summary>Contains the operator's exact recipient and expiration selection for a new offer.</summary>
public sealed record NativeEnrollmentOfferDraft(Guid DesktopInstanceId, DateTimeOffset ExpiresAt);
