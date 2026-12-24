using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Continuity = BeetsMan.Desktop.Tests.RegisteredEnrollmentContinuityEvidence;
using SetupEvidence = BeetsMan.Desktop.Tests.RegisteredSetupPresentationEvidence;

namespace BeetsMan.Desktop.Tests;

public sealed partial class RegisteredSetupToolkitViewModelTests
{
    [Fact]
    public async Task AuthenticatedRefreshRemovesOmittedAgreementAndPreservesExactReturnedRevision()
    {
        var fixture = new SetupPort();
        var operatorTerms = fixture.Active.Terms with
        {
            AgreementId = Continuity.RemovedId,
            DesktopInstanceId = SetupEvidence.OtherActor,
            OperatorInstanceId = SetupEvidence.Recipient
        };
        var removed = fixture.Active with { Terms = operatorTerms, ScopeDigest = NativeReplicaEnrollmentProtocol.ComputeScopeDigest(operatorTerms) };
        fixture.Directory = fixture.Directory with { Role = NativeReplicaEnrollmentRole.Operator, Agreements = [removed, fixture.Active] };
        using var shell = fixture.MakeShell();
        using var model = fixture.MakeReplica(shell);
        await SelectThroughDirectoryAsync(model, removed);
        Assert.Equal(removed, model.NativeEnrollmentReview);

        fixture.Directory = fixture.Directory with { Role = NativeReplicaEnrollmentRole.Desktop, Agreements = [fixture.Pending] };
        await model.LoadNativeEnrollmentsCommand.ExecuteAsync(null);
        var projected = Assert.IsType<NativeReplicaEnrollmentDirectory>(model.NativeEnrollmentDirectory);
        Continuity.AssertDirectory(new(projected.Role == NativeReplicaEnrollmentRole.Operator,
            [.. projected.Agreements.Select(ContinuityMembership)], model.NativeEnrollmentReview?.Terms.AgreementId), ContinuityMembership(fixture.Active));
        Assert.Null(model.NativeCopyEnrollment);
        Assert.False(model.RevokeNativeEnrollmentCommand.CanExecute(removed));
    }

    [Fact]
    public async Task StaleRootCannotAuthorizeASecondRecipientReview()
    {
        var fixture = new SetupPort();
        var terms = fixture.Pending.Terms with { AgreementId = Continuity.RemovedId };
        var other = fixture.Pending with { Terms = terms, ScopeDigest = NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms) };
        fixture.Directory = fixture.Directory with { Agreements = [fixture.Pending, other] };
        using var shell = fixture.MakeShell();
        using var model = fixture.MakeReplica(shell);
        await SelectThroughDirectoryAsync(model, fixture.Pending);
        await model.ChooseRegisteredMusicRootCommand.ExecuteAsync(fixture.ReceivingRoot.AbsolutePath);
        Assert.Equal(fixture.ReceivingRoot, model.NativeCopyReceivingRoot);
        var approval = new DecideRegisteredNativeReplicaEnrollment(other, true);
        var staleCanApprove = false;
        Task staleAttempt = Task.CompletedTask;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ReplicaViewModel.NativeEnrollmentReview) && model.NativeEnrollmentReview == other)
            {
                staleCanApprove = model.DecideNativeEnrollmentCommand.CanExecute(approval);
                if (staleCanApprove)
                    staleAttempt = model.DecideNativeEnrollmentCommand.ExecuteAsync(approval);
            }
        };

        await model.ReviewNativeEnrollmentCommand.ExecuteAsync(other);
        await staleAttempt;
        Assert.Empty(fixture.ApprovalWrites);
        Assert.Null(model.NativeCopyReceivingRoot);
        Assert.False(model.DecideNativeEnrollmentCommand.CanExecute(approval));
        await model.ChooseRegisteredMusicRootCommand.ExecuteAsync(fixture.ReceivingRoot.AbsolutePath);
        Assert.True(model.DecideNativeEnrollmentCommand.CanExecute(approval));
        var root = Assert.IsType<BeetsMan.Desktop.Application.PeerSync.DirectPeerReceivingRoot>(model.NativeCopyReceivingRoot);
        var rootedReview = Assert.IsType<NativeReplicaEnrollmentSnapshot>(model.NativeCopyEnrollment);
        await model.DecideNativeEnrollmentCommand.ExecuteAsync(approval);
        var command = Assert.Single(fixture.ApprovalWrites);
        Continuity.AssertRootApproval(new(staleCanApprove, ContinuityMembership(command.Reviewed),
            new(rootedReview.Terms.AgreementId, rootedReview.ScopeDigest, root.Id),
            model.DecideNativeEnrollmentCommand.CanExecute(approval)), ContinuityMembership(other),
            new(other.Terms.AgreementId, other.ScopeDigest, fixture.ReceivingRoot.Id));
        Assert.Equal(other.Terms, Assert.Single(fixture.SetupReads).Terms);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredLibraryActionWaitsForExactLocalSelectionAndRefusesUnrelatedOwner(bool fromRecovery)
    {
        var fixture = new SetupPort();
        fixture.RetainAdmission();
        fixture.FinishMetadata();
        fixture.RecoveryRows[SetupEvidence.Recovery] = fixture.Projection;
        using var shell = fixture.MakeShell();
        var expected = (AgreementId: SetupEvidence.Agreement, SnapshotId: SetupEvidence.Snapshot, LocalCatalogId: SetupEvidence.Catalog);
        var trusted = (Continuity.RemovedId, SetupEvidence.OtherSnapshot, SetupEvidence.OtherCatalog);
        var requests = new List<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)>();
        var selection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directShowing = true;
        var settledBeforeNavigation = false;
        using var model = fixture.MakeReplica(shell, () => trusted, async (requested, token) =>
        {
            requests.Add(requested);
            if (trusted != expected || requested != expected)
                return false;
            var accepted = await selection.Task.WaitAsync(token);
            if (accepted)
                directShowing = false;
            return accepted;
        });
        await SelectThroughDirectoryAsync(model, fixture.Active);
        if (fromRecovery)
        {
            await model.OpenRecoverySnapshotCommand.ExecuteAsync(null);
            Assert.Equal(fixture.Projection, model.RecoverySnapshot);
        }
        shell.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ShellViewModel.State) && shell.State?.Route.Workspace == Workspace.Library)
                settledBeforeNavigation = !directShowing;
        };

        await model.OpenRegisteredLibraryCommand.ExecuteAsync(null);
        var acceptedWrongOwner = !directShowing || requests.Count > 0 || shell.State?.Route.Workspace != Workspace.Sync;
        trusted = expected;
        Assert.True(model.OpenRegisteredLibraryCommand.CanExecute(null));
        var opening = model.OpenRegisteredLibraryCommand.ExecuteAsync(null);
        Assert.Equal(expected, Assert.Single(requests));
        Assert.Equal(Workspace.Sync, shell.State?.Route.Workspace);
        Assert.True(directShowing);
        selection.SetResult(true);
        await opening;
        var selected = shell.State?.Route.Workspace == Workspace.Library && !directShowing
            ? new Continuity.LocalCopy(SetupEvidence.Library, trusted.Item1, trusted.Item2, trusted.Item3) : null;
        Continuity.AssertNavigation(new(fromRecovery ? "choose from recovery" : "open local", true, selected,
            acceptedWrongOwner, settledBeforeNavigation),
            new(SetupEvidence.Library, expected.AgreementId, expected.SnapshotId, expected.LocalCatalogId));
    }

    private static Continuity.DirectoryMembership ContinuityMembership(NativeReplicaEnrollmentSnapshot review) =>
        new(review.Terms.AgreementId, review.ScopeDigest, review.AgreementRevision);
}
