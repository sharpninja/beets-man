using System.Security.Cryptography;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

public sealed partial class ReplicaViewModel
{
    private const string RegisteredSetupSlot = "registered-native-setup";
    private const string RecoverySnapshotSlot = "registered-recovery-snapshot";
    private RegisteredBaselineAttempt? registeredBaselineAttempt;

    [ObservableProperty] private NativeReplicaEnrollmentSnapshot? nativeCopyEnrollment;
    [ObservableProperty] private RegisteredNativeReplicaSetup? nativeCopySetup;
    [ObservableProperty] private bool isNativeCopySetupLoaded;
    [ObservableProperty] private DirectPeerReceivingRoot? nativeCopyReceivingRoot;
    [ObservableProperty] private RegisteredNativeReplicaAudioProgress? nativeCopyAudio;
    [ObservableProperty] private NativeRecoverySnapshot? recoverySnapshot;
    [ObservableProperty] private bool recoverySnapshotMissing;

    /// <summary>Shows the exact selected desktop agreement and restores its owned local admission without changing the catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume restores the approved root and original operation after restart.</remarks>
    [RelayCommand]
    private Task SelectNativeCopyAsync(NativeReplicaEnrollmentSnapshot? reviewed, CancellationToken token)
    {
        if (reviewed is not null && !MatchesRecipient(reviewed))
            return Task.CompletedTask;
        var previous = NativeCopyEnrollment;
        if (reviewed is not null && previous is not null && previous.Terms == reviewed.Terms &&
            (reviewed.AgreementRevision < previous.AgreementRevision ||
                reviewed.AgreementRevision == previous.AgreementRevision && reviewed.State != previous.State &&
                reviewed.State != NativeReplicaEnrollmentState.Expired))
            return Task.CompletedTask;
        if (reviewed != NativeCopyEnrollment)
        {
            DiscardQuery(RegisteredSetupSlot);
            DiscardQuery(RecoverySnapshotSlot);
            registeredBaselineAttempt = null;
            if (previous?.Terms != reviewed?.Terms || previous?.State != NativeReplicaEnrollmentState.Pending ||
                reviewed?.State is not (NativeReplicaEnrollmentState.Active or NativeReplicaEnrollmentState.Pending))
                NativeCopyReceivingRoot = null;
            NativeCopyAudio = null;
            NativeCopySetup = null;
            IsNativeCopySetupLoaded = false;
            RecoverySnapshot = null;
            RecoverySnapshotMissing = false;
            NativeCopyEnrollment = reviewed;
        }
        return ReadNativeCopySetupAsync(token);
    }

    /// <summary>Retains the local folder selected for the review separately from any consent or transfer.</summary>
    [RelayCommand(CanExecute = nameof(CanChooseRegisteredMusicRoot))]
    private Task ChooseRegisteredMusicRootAsync(string? path, CancellationToken token)
    {
        if (!CanChooseRegisteredMusicRoot(path) || NativeCopyEnrollment is not { } reviewed)
            return Task.CompletedTask;
        return WriteAsync(new ApproveDirectPeerReceivingRoot(path!), root =>
        {
            NativeCopyReceivingRoot = root;
            if (registeredBaselineAttempt?.ReceivingRootId != root.Id)
                registeredBaselineAttempt = null;
        }, token, root => NativeCopyEnrollment == reviewed && root.Id != Guid.Empty && Path.IsPathFullyQualified(root.AbsolutePath) &&
            string.Equals(Path.TrimEndingDirectorySeparator(root.AbsolutePath), Path.TrimEndingDirectorySeparator(path!),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            blocksInteraction: true);
    }

    private bool CanChooseRegisteredMusicRoot(string? path) => path is not null && Path.IsPathFullyQualified(path) && CanChooseNativeCopyRoot;

    internal bool CanChooseNativeCopyRoot => CanWrite &&
        (NativeCopyEnrollment is { State: NativeReplicaEnrollmentState.Pending } ||
            NativeCopyEnrollment is { State: NativeReplicaEnrollmentState.Active } && IsNativeCopySetupLoaded) &&
        NativeCopySetup is null;

    /// <summary>Starts or resumes one exact native baseline, keeping prior owner files private until independent acceptance.</summary>
    [RelayCommand(CanExecute = nameof(CanStartRegisteredBaseline))]
    private Task StartRegisteredBaselineAsync(CancellationToken token)
    {
        if (!CanStartRegisteredBaseline() || NativeCopyEnrollment is not { } reviewed)
            return Task.CompletedTask;
        var attempt = NativeCopySetup is { } setup
            ? new RegisteredBaselineAttempt(setup.SnapshotId, setup.LocalCatalogId, setup.ReceivingRootId, setup.MusicRoot)
            : registeredBaselineAttempt ??= new(Guid.NewGuid(), Guid.NewGuid(), NativeCopyReceivingRoot!.Id, NativeCopyReceivingRoot.AbsolutePath);
        var command = new StartRegisteredNativeReplicaBaseline(reviewed, attempt.LocalCatalogId, attempt.ReceivingRootId);
        DiscardQuery(RegisteredSetupSlot);
        return WriteAsync(command, accepted =>
        {
            NativeCopySetup = new(RegisteredLibraryId, reviewed.Terms.AgreementId, accepted.SnapshotId, accepted.LocalCatalogId,
                attempt.ReceivingRootId, attempt.MusicRoot, accepted);
            registeredBaselineAttempt = null;
        }, token, receipt => NativeCopyEnrollment == reviewed && MatchesReceipt(receipt, reviewed, attempt.SnapshotId, attempt.LocalCatalogId),
            blocksInteraction: true, operationId: attempt.SnapshotId,
            afterResult: () => NativeCopyEnrollment == reviewed ? ReadNativeCopySetupAsync(CancellationToken.None, true) : Task.CompletedTask);
    }

    private bool CanStartRegisteredBaseline() => CanWrite && NativeCopyEnrollment is { } reviewed && Active(reviewed) &&
        IsNativeCopySetupLoaded && NativeCopySetup is not { Baseline: not null } && (NativeCopySetup is not null || NativeCopyReceivingRoot is not null);

    /// <summary>Transfers and verifies only the audio for the independently accepted local metadata baseline.</summary>
    [RelayCommand(CanExecute = nameof(CanStartRegisteredAudio))]
    private Task StartRegisteredAudioAsync(CancellationToken token)
    {
        if (!CanStartRegisteredAudio() || NativeCopyEnrollment is not { } reviewed || NativeCopySetup?.Baseline is not { } baseline)
            return Task.CompletedTask;
        return WriteAsync(new StartRegisteredNativeReplicaAudio(reviewed, baseline.SnapshotId, baseline.LocalCatalogId),
            progress => NativeCopyAudio = progress, token,
            progress => NativeCopyEnrollment == reviewed && NativeCopySetup?.Baseline == baseline && MatchesAudio(progress, reviewed, baseline),
            blocksInteraction: true,
            afterResult: () => NativeCopyEnrollment == reviewed ? ReadNativeCopySetupAsync(CancellationToken.None, true) : Task.CompletedTask);
    }

    private bool CanStartRegisteredAudio() => CanWrite && NativeCopyEnrollment is { } reviewed && Active(reviewed) &&
        NativeCopySetup?.Baseline is not null && NativeCopyAudio is not { AudioComplete: true };

    /// <summary>Opens the independent read-only projection. An existing verified copy can reopen while the Host is offline.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenRecoverySnapshot))]
    private async Task OpenRecoverySnapshotAsync(CancellationToken token)
    {
        if (!CanOpenRecoverySnapshot())
            return;
        RecoverySnapshotMissing = false;
        if (NativeCopyEnrollment is not { } reviewed || NativeCopySetup?.Baseline is not { } baseline || !Active(reviewed))
        {
            await OpenRetainedLocalRecoveryAsync(token);
            return;
        }
        var id = RecoveryIdentity(baseline.SnapshotId);
        var read = await ReadAsync(new GetNativeRecoverySnapshot(id), RecoverySnapshotSlot, snapshot => RecoverySnapshot = snapshot, token,
            snapshot => NativeCopyEnrollment == reviewed && NativeCopySetup?.Baseline == baseline &&
                (snapshot is null || MatchesRecovery(snapshot, reviewed, baseline, id)));
        if (!read || RecoverySnapshot is not null || NativeCopyEnrollment != reviewed || NativeCopySetup?.Baseline != baseline)
            return;
        await WriteAsync(new OpenNativeRecoverySnapshot(reviewed, baseline.SnapshotId), snapshot => RecoverySnapshot = snapshot, token,
            snapshot => NativeCopyEnrollment == reviewed && NativeCopySetup?.Baseline == baseline && MatchesRecovery(snapshot, reviewed, baseline, id),
            blocksInteraction: true, operationId: id);
    }

    private Task OpenRetainedLocalRecoveryAsync(CancellationToken token)
    {
        if (readRegisteredNativeSelection?.Invoke() is not { } selected)
            return Task.CompletedTask;
        var id = RecoveryIdentity(selected.SnapshotId);
        return ReadAsync(new GetNativeRecoverySnapshot(id), RecoverySnapshotSlot, snapshot =>
        {
            RecoverySnapshot = snapshot;
            RecoverySnapshotMissing = snapshot is null;
        }, token, snapshot => readRegisteredNativeSelection?.Invoke() == selected && (snapshot is null || snapshot is { IsReadOnly: true, Version: 1 } &&
                snapshot.Receipt is { } receipt && receipt.SnapshotId == id && receipt.RecipientInstanceId == InstanceId &&
                receipt.SourceNativeCatalogId == RegisteredLibraryId && receipt.SourceScope.LibraryId == RegisteredLibraryId &&
                receipt.SourceScope.AgreementId == selected.AgreementId && receipt.SourceScope.OperationId == selected.SnapshotId));
    }

    internal bool HasRecoverySource => NativeCopyEnrollment is { } reviewed && Active(reviewed) && NativeCopySetup?.Baseline is not null ||
        readRegisteredNativeSelection?.Invoke() is not null;

    internal bool HasSelectedLocalCopy(Guid agreement) => readRegisteredNativeSelection?.Invoke()?.AgreementId == agreement;

    [RelayCommand(CanExecute = nameof(CanOpenRegisteredLibrary))]
    private async Task OpenRegisteredLibraryAsync(CancellationToken token)
    {
        if (!CanWrite || selectExactRegisteredLibrary is null || ReviewedLibraryForNavigation() is not { } expected)
            return;
        if (await selectExactRegisteredLibrary(expected, token) && ReviewedLibraryForNavigation() == expected && !token.IsCancellationRequested)
            await registeredReplicaShell.NavigateCommand.ExecuteAsync(new WorkspaceRoute(Workspace.Library));
    }

    private bool CanOpenRegisteredLibrary() => CanWrite && selectExactRegisteredLibrary is not null &&
        ReviewedLibraryForNavigation() is not null;

    private (Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)? ReviewedLibraryForNavigation()
    {
        if (readRegisteredNativeSelection?.Invoke() is not { } selected || selected.AgreementId == Guid.Empty ||
            selected.SnapshotId == Guid.Empty || selected.LocalCatalogId == Guid.Empty)
            return null;
        if (RecoverySnapshot is { } snapshot)
            return snapshot.Receipt.SourceScope.LibraryId == RegisteredLibraryId && snapshot.Receipt.RecipientInstanceId == InstanceId &&
                (snapshot.Receipt.SourceScope.AgreementId, snapshot.Receipt.SourceScope.OperationId) == (selected.AgreementId, selected.SnapshotId)
                ? selected : null;
        if (NativeCopySetup?.Baseline is { } baseline)
            return (baseline.AgreementId, baseline.SnapshotId, baseline.LocalCatalogId) == selected ? selected : null;
        return NativeEnrollmentReview is { State: NativeReplicaEnrollmentState.Revoked } revoked && MatchesRecipient(revoked) &&
            revoked.Terms.AgreementId == selected.AgreementId ? selected : null;
    }

    private bool CanOpenRecoverySnapshot() => CanWrite && RecoverySnapshot is null && HasRecoverySource;

    /// <summary>Disposes the specific projection without switching, editing, or replacing the writable native library.</summary>
    [RelayCommand(CanExecute = nameof(CanCloseRecoverySnapshot))]
    private Task CloseRecoverySnapshotAsync(CancellationToken token) =>
        CanCloseRecoverySnapshot() && RecoverySnapshot is { } snapshot
            ? WriteAsync(new CloseNativeRecoverySnapshot(snapshot.Receipt.SnapshotId), _ => RecoverySnapshot = null, token,
                removed => removed && ReferenceEquals(RecoverySnapshot, snapshot), blocksInteraction: true)
            : Task.CompletedTask;

    private bool CanCloseRecoverySnapshot() => CanWrite && RecoverySnapshot is not null;

    private Task ReadNativeCopySetupAsync(CancellationToken token, bool preserveFailure = false) =>
        NativeCopyEnrollment is { } reviewed && Active(reviewed)
            ? ReadAsync(new GetRegisteredNativeReplicaSetup(reviewed), RegisteredSetupSlot, setup =>
            {
                if (setup is null && NativeCopySetup?.Baseline is not null)
                    return;
                if (NativeCopySetup?.Baseline != setup?.Baseline)
                    NativeCopyAudio = null;
                NativeCopySetup = setup;
                IsNativeCopySetupLoaded = true;
            }, token, setup => NativeCopyEnrollment == reviewed && (setup is null || MatchesSetup(setup, reviewed)), preserveFailure)
            : Task.CompletedTask;

    private bool MatchesRecipient(NativeReplicaEnrollmentSnapshot review) => review.Terms.LibraryId == RegisteredLibraryId &&
        review.Terms.DesktopInstanceId == InstanceId && RegisteredNativeReplicaEnrollmentResponse.Matches(review, review.Terms);

    private bool Active(NativeReplicaEnrollmentSnapshot review) =>
        RegisteredNativeReplicaBaselineHandlers.IsAuthorized(review, RegisteredLibraryId, InstanceId);

    private static bool MatchesSetup(RegisteredNativeReplicaSetup setup, NativeReplicaEnrollmentSnapshot reviewed) =>
        setup.LibraryId == reviewed.Terms.LibraryId && setup.AgreementId == reviewed.Terms.AgreementId && setup.ReceivingRootId != Guid.Empty &&
        setup.SnapshotId != Guid.Empty && setup.LocalCatalogId != Guid.Empty && Path.IsPathFullyQualified(setup.MusicRoot) &&
        (setup.Baseline is null || MatchesReceipt(setup.Baseline, reviewed, setup.SnapshotId, setup.LocalCatalogId)) &&
        (setup.Audio is null || setup.Baseline is not null && setup.Audio.VerifiedFiles >= 0 && setup.Audio.VerifiedFiles <= setup.Audio.ExpectedFiles &&
            NativeReplicaMedia.IsDigest(setup.Audio.ManifestDigest));

    private static bool MatchesReceipt(RegisteredNativeReplicaBaselineReceipt receipt, NativeReplicaEnrollmentSnapshot review, Guid snapshot, Guid catalog) =>
        receipt.LibraryId == review.Terms.LibraryId && receipt.AgreementId == review.Terms.AgreementId &&
        receipt.SnapshotId == snapshot && receipt.LocalCatalogId == catalog && receipt.ProfileId != Guid.Empty &&
        receipt.StartingCheckpoint >= 0 && NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.ManifestDigest) &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.ApprovalDigest) && NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.CatalogSha256);

    private static bool MatchesAudio(RegisteredNativeReplicaAudioProgress progress, NativeReplicaEnrollmentSnapshot review,
        RegisteredNativeReplicaBaselineReceipt baseline) => NativeReplicaEnrollmentProtocol.IsScopeDigest(progress.ManifestDigest) &&
        !progress.Files.IsDefault && progress.Files.Select(file => file.File.FileId).Distinct().Count() == progress.Files.Length &&
        progress.Files.All(file => file.File.FileId != Guid.Empty && file.File.ApprovedManifestDigest == progress.ManifestDigest &&
            file.File.Scope == new NativeReplicaMediaScope(new(baseline.LibraryId, baseline.AgreementId, review.Terms.OperatorInstanceId, baseline.SnapshotId),
                baseline.LocalCatalogId, baseline.ManifestDigest, baseline.ApprovalDigest) &&
            (!progress.AudioComplete || file.Status is NativeReplicaMediaStatus.Complete or NativeReplicaMediaStatus.Reused &&
                file.VerifiedBytes >= 0 && NativeReplicaEnrollmentProtocol.IsScopeDigest(file.Sha256)));

    private static bool MatchesRecovery(NativeRecoverySnapshot snapshot, NativeReplicaEnrollmentSnapshot review,
        RegisteredNativeReplicaBaselineReceipt baseline, Guid id) => snapshot is { Version: 1, IsReadOnly: true } && !snapshot.Tracks.IsDefault &&
        snapshot.Receipt is { } receipt && receipt.SnapshotId == id &&
        receipt.SourceScope == new NativeReplicaOperationKey(baseline.LibraryId, baseline.AgreementId, review.Terms.OperatorInstanceId, baseline.SnapshotId) &&
        receipt.RecipientInstanceId == review.Terms.DesktopInstanceId && receipt.AgreementRevision == review.AgreementRevision &&
        receipt.ScopeDigest == review.ScopeDigest && receipt.SourceNativeCatalogId == review.Terms.SourceNativeCatalogId &&
        receipt.StartingCheckpoint == baseline.StartingCheckpoint && receipt.ManifestDigest == baseline.ManifestDigest &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(receipt.ProjectionDigest);

    private static Guid RecoveryIdentity(Guid source)
    {
        ReadOnlySpan<byte> domain = "beetsman-registered-recovery-v1"u8;
        Span<byte> input = stackalloc byte[domain.Length + 16];
        domain.CopyTo(input);
        source.TryWriteBytes(input[domain.Length..]);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        return new Guid(digest[..16]);
    }

    private void NotifyNativeCopyCommands()
    {
        ChooseRegisteredMusicRootCommand.NotifyCanExecuteChanged();
        StartRegisteredBaselineCommand.NotifyCanExecuteChanged();
        StartRegisteredAudioCommand.NotifyCanExecuteChanged();
        OpenRecoverySnapshotCommand.NotifyCanExecuteChanged();
        CloseRecoverySnapshotCommand.NotifyCanExecuteChanged();
        OpenRegisteredLibraryCommand.NotifyCanExecuteChanged();
        NotifyEnrollmentCommands();
    }

    partial void OnNativeCopyEnrollmentChanged(NativeReplicaEnrollmentSnapshot? value) => NotifyNativeCopyCommands();
    partial void OnNativeCopySetupChanged(RegisteredNativeReplicaSetup? value) => NotifyNativeCopyCommands();
    partial void OnIsNativeCopySetupLoadedChanged(bool value) => NotifyNativeCopyCommands();
    partial void OnNativeCopyReceivingRootChanged(DirectPeerReceivingRoot? value) => NotifyNativeCopyCommands();
    partial void OnNativeCopyAudioChanged(RegisteredNativeReplicaAudioProgress? value) => NotifyNativeCopyCommands();
    partial void OnRecoverySnapshotChanged(NativeRecoverySnapshot? value) => NotifyNativeCopyCommands();

    private sealed record RegisteredBaselineAttempt(Guid SnapshotId, Guid LocalCatalogId, Guid ReceivingRootId, string MusicRoot);
}
