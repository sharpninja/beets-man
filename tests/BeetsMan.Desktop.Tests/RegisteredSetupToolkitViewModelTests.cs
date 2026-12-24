using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Desktop.Tests.RegisteredSetupPresentationEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds the mock-qualified Registered setup assertions through the actual CommunityToolkit commands and typed dispatcher.</summary>
public sealed partial class RegisteredSetupToolkitViewModelTests
{
    [Fact]
    public async Task ReviewsExactRecipientAndRestoresRootAndPendingMetadataAfterRelaunch()
    {
        var fixture = new SetupPort();
        using var shell = fixture.MakeShell();
        using var original = fixture.MakeReplica(shell);
        await original.LoadNativeEnrollmentsCommand.ExecuteAsync(null);
        await original.ReviewNativeEnrollmentCommand.ExecuteAsync(fixture.Pending);
        var decision = new DecideRegisteredNativeReplicaEnrollment(fixture.Pending, Approve: true);
        Assert.False(original.DecideNativeEnrollmentCommand.CanExecute(decision));
        await original.ChooseRegisteredMusicRootCommand.ExecuteAsync(fixture.ReceivingRoot.AbsolutePath);
        Assert.True(original.DecideNativeEnrollmentCommand.CanExecute(decision));
        await original.DecideNativeEnrollmentCommand.ExecuteAsync(decision);
        Assert.Equal(fixture.Active, original.NativeEnrollmentReview);
        var rootAfterApproval = original.NativeCopyReceivingRoot?.Id ?? Guid.Empty;

        fixture.RetainAdmission();
        using var restarted = fixture.MakeReplica(shell);
        await SelectThroughDirectoryAsync(restarted, fixture.Active);
        Assert.Equal(fixture.Active, Assert.Single(fixture.SetupReads.Distinct()));
        var setup = Assert.IsType<RegisteredNativeReplicaSetup>(restarted.NativeCopySetup);
        fixture.Directory = fixture.Directory with { Agreements = [fixture.WrongRecipient] };
        await restarted.LoadNativeEnrollmentsCommand.ExecuteAsync(null);
        await restarted.ReviewNativeEnrollmentCommand.ExecuteAsync(fixture.WrongRecipient);
        Assert.Equal(fixture.Active, restarted.NativeEnrollmentReview);
        Assert.Equal(setup, restarted.NativeCopySetup);
        Reload(new(restarted.NativeCopyEnrollment!.Terms.DesktopInstanceId, rootAfterApproval,
            new(setup.SnapshotId, setup.LocalCatalogId, setup.ReceivingRootId), fixture.MetadataWrites.Count));
    }

    [Fact]
    public async Task MetadataConfirmationUsesTheOriginalOperationAfterRelaunch()
    {
        var fixture = new SetupPort();
        fixture.RetainAdmission();
        using var shell = fixture.MakeShell();
        using var restarted = fixture.MakeReplica(shell);
        await SelectThroughDirectoryAsync(restarted, fixture.Active);
        Assert.Empty(fixture.MetadataWrites);
        Assert.True(restarted.StartRegisteredBaselineCommand.CanExecute(null));
        var result = restarted.StartRegisteredBaselineCommand.ExecuteAsync(null);
        var blocked = restarted.IsInteractionBlocked;
        var publishedBeforeReceipt = restarted.NativeCopySetup?.Baseline is not null;
        Assert.False(restarted.StartRegisteredBaselineCommand.CanExecute(null));
        fixture.FinishMetadata();
        await result;
        Assert.Equal(fixture.AcceptedBaseline, restarted.NativeCopySetup?.Baseline);
        Assert.False(restarted.IsInteractionBlocked);
        Resume(new(Assert.Single(fixture.MetadataWrites), blocked, publishedBeforeReceipt));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryLookupReusesVerifiedCopyAndClosesOnlyTheNamedLocalProjection(bool alreadyRetained)
    {
        var fixture = new SetupPort();
        fixture.RetainAdmission();
        fixture.FinishMetadata();
        if (alreadyRetained)
            fixture.RecoveryRows[Recovery] = fixture.Projection;
        using var shell = fixture.MakeShell();
        using var reviewed = fixture.MakeReplica(shell);
        await SelectThroughDirectoryAsync(reviewed, fixture.Active);
        fixture.RecoveryRows[Recovery] = fixture.Projection with
        {
            Receipt = fixture.Projection.Receipt with { RecipientInstanceId = OtherActor }
        };
        await reviewed.OpenRecoverySnapshotCommand.ExecuteAsync(null);
        var foreignShown = reviewed.RecoverySnapshot is not null;
        Assert.Empty(fixture.RecoveryCaptures);
        if (alreadyRetained)
            fixture.RecoveryRows[Recovery] = fixture.Projection;
        else
            Assert.True(fixture.RecoveryRows.Remove(Recovery));

        await reviewed.OpenRecoverySnapshotCommand.ExecuteAsync(null);
        Assert.Equal(fixture.Projection, reviewed.RecoverySnapshot);
        Assert.True(reviewed.RecoverySnapshot!.IsReadOnly);
        Assert.Equal(fixture.AcceptedBaseline, reviewed.NativeCopySetup?.Baseline);
        var lookup = fixture.RecoveryReads.Last();
        var captured = alreadyRetained ? (Guid?)null : Assert.Single(fixture.RecoveryCaptures);
        if (alreadyRetained)
            Assert.Empty(fixture.RecoveryCaptures);

        fixture.AddOtherProjection();
        using var later = fixture.MakeReplica(shell);
        await SelectThroughDirectoryAsync(later, fixture.OtherReview);
        await later.OpenRecoverySnapshotCommand.ExecuteAsync(null);
        Assert.Equal(fixture.OtherProjection, later.RecoverySnapshot);

        fixture.ConfirmClose = false;
        await reviewed.CloseRecoverySnapshotCommand.ExecuteAsync(null);
        var hidWithoutConfirmedDispose = reviewed.RecoverySnapshot is null;
        fixture.ConfirmClose = true;
        await reviewed.CloseRecoverySnapshotCommand.ExecuteAsync(null);
        Assert.Null(reviewed.RecoverySnapshot);
        Assert.Equal(fixture.AcceptedBaseline, reviewed.NativeCopySetup?.Baseline);
        Assert.Equal(fixture.OtherProjection, fixture.RecoveryRows[fixture.OtherProjection.Receipt.SnapshotId]);
        Assert.All(fixture.RecoveryCloses, id => Assert.Equal(Recovery, id));
        Recover(new(lookup, alreadyRetained, captured, foreignShown,
            Assert.Single(fixture.RecoveryCloses.Distinct()), hidWithoutConfirmedDispose, later.RecoverySnapshot is null));
    }

    private static async Task SelectThroughDirectoryAsync(ReplicaViewModel model, NativeReplicaEnrollmentSnapshot review)
    {
        await model.LoadNativeEnrollmentsCommand.ExecuteAsync(null);
        await model.ReviewNativeEnrollmentCommand.ExecuteAsync(review);
    }

    private sealed class SetupPort :
        IQueryHandler<ListRegisteredNativeReplicaEnrollments, NativeReplicaEnrollmentDirectory>,
        ICommandHandler<DecideRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>,
        ICommandHandler<ApproveDirectPeerReceivingRoot, DirectPeerReceivingRoot>,
        IQueryHandler<GetRegisteredNativeReplicaSetup, RegisteredNativeReplicaSetup?>,
        ICommandHandler<StartRegisteredNativeReplicaBaseline, RegisteredNativeReplicaBaselineReceipt>,
        IQueryHandler<GetNativeRecoverySnapshot, NativeRecoverySnapshot?>,
        ICommandHandler<OpenNativeRecoverySnapshot, NativeRecoverySnapshot>,
        ICommandHandler<CloseNativeRecoverySnapshot, bool>
    {
        private static readonly Guid SecondaryAgreement = Guid.Parse("5e7f6b6c-97a0-43d2-b4bf-e69d7f056712");
        private static readonly Guid SecondaryRecovery = Guid.Parse("7ee6d7c8-7136-5130-7c63-9b4d1cf20880");
        private static readonly string ManifestDigest = new('A', 64);
        private static readonly string ApprovalDigest = new('B', 64);
        private static readonly string CatalogDigest = new('C', 64);
        private static readonly string ProjectionDigest = new('D', 64);
        private readonly ShellState shell;
        private readonly PresentationServices services;
        private readonly TaskCompletionSource<Outcome<RegisteredNativeReplicaBaselineReceipt>> metadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<Guid, RegisteredNativeReplicaSetup> setup = [];

        internal SetupPort()
        {
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Recipient, RegisteredSetupPresentationEvidence.Host, Library, 8, true, true);
            Pending = new(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 2, NativeReplicaEnrollmentState.Pending,
                new(2099, 12, 5, 22, 0, 0, TimeSpan.Zero), false, true);
            Active = Pending with { AgreementRevision = 3, State = NativeReplicaEnrollmentState.Active, DesktopApproved = true };
            WrongRecipient = ExactReview(terms with { DesktopInstanceId = OtherActor });
            OtherReview = ExactReview(terms with { AgreementId = SecondaryAgreement });
            Directory = new(Library, Recipient, NativeReplicaEnrollmentRole.Desktop, [Pending], 9);
            ReceivingRoot = new(Root, Path.GetFullPath("approved-music", Path.GetTempPath()));
            AcceptedBaseline = new(Library, Agreement, Snapshot, Catalog, Guid.NewGuid(), 43, ManifestDigest, ApprovalDigest, CatalogDigest);
            Projection = CreateRecovery(Active, AcceptedBaseline, Recovery);
            OtherProjection = CreateRecovery(OtherReview, AcceptedBaseline with
            {
                AgreementId = SecondaryAgreement, SnapshotId = OtherSnapshot, LocalCatalogId = OtherCatalog
            }, SecondaryRecovery);
            var window = Guid.NewGuid();
            shell = new(window, 0, new(Workspace.Sync), PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var dispatcher = new ShellHandlers(shell, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<ListRegisteredNativeReplicaEnrollments, NativeReplicaEnrollmentDirectory>(this)
                .RegisterCommand<DecideRegisteredNativeReplicaEnrollment, NativeReplicaEnrollmentSnapshot>(this)
                .RegisterCommand<ApproveDirectPeerReceivingRoot, DirectPeerReceivingRoot>(this)
                .RegisterQuery<GetRegisteredNativeReplicaSetup, RegisteredNativeReplicaSetup?>(this)
                .RegisterCommand<StartRegisteredNativeReplicaBaseline, RegisteredNativeReplicaBaselineReceipt>(this)
                .RegisterQuery<GetNativeRecoverySnapshot, NativeRecoverySnapshot?>(this)
                .RegisterCommand<OpenNativeRecoverySnapshot, NativeRecoverySnapshot>(this)
                .RegisterCommand<CloseNativeRecoverySnapshot, bool>(this).Build();
            services = new(dispatcher, new InlineScheduler(), Recipient);
        }

        internal NativeReplicaEnrollmentDirectory Directory { get; set; }
        internal NativeReplicaEnrollmentSnapshot Pending { get; }
        internal NativeReplicaEnrollmentSnapshot Active { get; }
        internal NativeReplicaEnrollmentSnapshot WrongRecipient { get; }
        internal NativeReplicaEnrollmentSnapshot OtherReview { get; }
        internal DirectPeerReceivingRoot ReceivingRoot { get; }
        internal RegisteredNativeReplicaBaselineReceipt AcceptedBaseline { get; }
        internal NativeRecoverySnapshot Projection { get; }
        internal NativeRecoverySnapshot OtherProjection { get; }
        internal Dictionary<Guid, NativeRecoverySnapshot> RecoveryRows { get; } = [];
        internal List<NativeReplicaEnrollmentSnapshot> SetupReads { get; } = [];
        internal List<Admission> MetadataWrites { get; } = [];
        internal List<Guid> RecoveryReads { get; } = [];
        internal List<Guid> RecoveryCaptures { get; } = [];
        internal List<Guid> RecoveryCloses { get; } = [];
        internal List<DecideRegisteredNativeReplicaEnrollment> ApprovalWrites { get; } = [];
        internal bool ConfirmClose { get; set; }

        internal ShellViewModel MakeShell() => new(services, shell.WindowId, shell);
        internal ReplicaViewModel MakeReplica(ShellViewModel owner,
            Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? registeredNativeSelection = null,
            Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId), CancellationToken, Task<bool>>? selectRegisteredLibrary = null) =>
            new(services, Guid.NewGuid(), Library, Recipient, owner, registeredNativeSelection: registeredNativeSelection,
                selectRegisteredLibrary: selectRegisteredLibrary);
        internal void RetainAdmission()
        {
            Directory = Directory with { Agreements = [Active] };
            setup[Agreement] = new(Library, Agreement, Snapshot, Catalog, Root, ReceivingRoot.AbsolutePath, null);
        }

        internal void FinishMetadata()
        {
            setup[Agreement] = setup[Agreement] with { Baseline = AcceptedBaseline };
            metadata.SetResult(new Outcome<RegisteredNativeReplicaBaselineReceipt>.Success(AcceptedBaseline));
        }

        internal void AddOtherProjection()
        {
            var baseline = AcceptedBaseline with { AgreementId = SecondaryAgreement, SnapshotId = OtherSnapshot, LocalCatalogId = OtherCatalog };
            setup[SecondaryAgreement] = new(Library, SecondaryAgreement, OtherSnapshot, OtherCatalog, OtherRoot, ReceivingRoot.AbsolutePath, baseline);
            Directory = Directory with { Agreements = [Active, OtherReview] };
            RecoveryRows[SecondaryRecovery] = OtherProjection;
        }

        public Task<Outcome<NativeReplicaEnrollmentDirectory>> HandleAsync(ListRegisteredNativeReplicaEnrollments query, RequestContext context,
            CancellationToken token)
        {
            Assert.Equal(Recipient, context.OriginInstanceId);
            return Success(Directory);
        }

        public Task<Outcome<NativeReplicaEnrollmentSnapshot>> HandleAsync(DecideRegisteredNativeReplicaEnrollment command, CommandContext context,
            CancellationToken token)
        {
            Assert.True(command.Approve);
            Assert.Contains(command.Reviewed, Directory.Agreements);
            Assert.Equal(Recipient, context.Request.OriginInstanceId);
            ApprovalWrites.Add(command);
            var accepted = command.Reviewed with { AgreementRevision = command.Reviewed.AgreementRevision + 1,
                State = NativeReplicaEnrollmentState.Active, DesktopApproved = true };
            Directory = Directory with { Agreements = Directory.Agreements.Replace(command.Reviewed, accepted) };
            return Success(accepted);
        }

        public Task<Outcome<DirectPeerReceivingRoot>> HandleAsync(ApproveDirectPeerReceivingRoot command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(ReceivingRoot.AbsolutePath, command.AbsolutePath);
            return Success(ReceivingRoot);
        }

        public Task<Outcome<RegisteredNativeReplicaSetup?>> HandleAsync(GetRegisteredNativeReplicaSetup query, RequestContext context, CancellationToken token)
        {
            Assert.Equal(Recipient, context.OriginInstanceId);
            Assert.Contains(query.Reviewed, Directory.Agreements);
            SetupReads.Add(query.Reviewed);
            return Success(setup.GetValueOrDefault(query.Reviewed.Terms.AgreementId));
        }

        public Task<Outcome<RegisteredNativeReplicaBaselineReceipt>> HandleAsync(StartRegisteredNativeReplicaBaseline command, CommandContext context,
            CancellationToken token)
        {
            Assert.Equal(Active, command.Reviewed);
            Assert.Equal(Recipient, context.Request.OriginInstanceId);
            MetadataWrites.Add(new(context.OperationId, command.LocalCatalogId, command.ReceivingRootId));
            return metadata.Task;
        }

        public Task<Outcome<NativeRecoverySnapshot?>> HandleAsync(GetNativeRecoverySnapshot query, RequestContext context, CancellationToken token)
        {
            Assert.Equal(Recipient, context.OriginInstanceId);
            RecoveryReads.Add(query.SnapshotId);
            return Success(RecoveryRows.GetValueOrDefault(query.SnapshotId));
        }

        public Task<Outcome<NativeRecoverySnapshot>> HandleAsync(OpenNativeRecoverySnapshot command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(new OpenNativeRecoverySnapshot(Active, Snapshot), command);
            RecoveryCaptures.Add(context.OperationId);
            RecoveryRows[Recovery] = Projection;
            return Success(Projection);
        }

        public Task<Outcome<bool>> HandleAsync(CloseNativeRecoverySnapshot command, CommandContext context, CancellationToken token)
        {
            RecoveryCloses.Add(command.SnapshotId);
            return Success(ConfirmClose && RecoveryRows.Remove(command.SnapshotId));
        }

        private NativeReplicaEnrollmentSnapshot ExactReview(NativeReplicaEnrollmentTerms terms) => Active with
        {
            Terms = terms, ScopeDigest = NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms)
        };

        private static NativeRecoverySnapshot CreateRecovery(NativeReplicaEnrollmentSnapshot review, RegisteredNativeReplicaBaselineReceipt receipt, Guid id) =>
            new(1, new(id, new(Library, review.Terms.AgreementId, RegisteredSetupPresentationEvidence.Host, receipt.SnapshotId), Library, Recipient,
                review.AgreementRevision, review.ScopeDigest, receipt.StartingCheckpoint, ManifestDigest, ProjectionDigest),
                [new(Guid.NewGuid(), "Night Drive", "Aster and the Coast", "Open Water")]);

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }
}
