using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Verified = BeetsMan.Desktop.Tests.NativeCatalogSetupToolkitEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds approved native setup, repair, and migration interactions to their actual Toolkit commands and typed contracts.</summary>
public sealed class NativeCatalogSetupToolkitBindingTests
{
    [Fact]
    public async Task CatalogPreviewCannotSelectUntilExplicitConfirmation()
    {
        var fixture = new SetupOwner();
        using var model = fixture.Model();
        await model.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        await model.PreviewNativeCatalogSelectionCommand.ExecuteAsync(fixture.Paths);
        var first = Assert.IsType<NativeLibrarySelectionReview>(model.NativeSelectionReview);
        var beforeApplyWrote = fixture.Selections.Count != 0;
        Assert.Null(fixture.Binding);
        await model.CancelNativeCatalogSelectionCommand.ExecuteAsync(null);
        await model.ConfirmNativeCatalogSelectionCommand.ExecuteAsync(first);
        Assert.Empty(fixture.Selections);
        Assert.Null(model.NativeSelectionReview);
        Assert.Equal(first.ReviewId, Assert.Single(fixture.CanceledSelections));

        await model.PreviewNativeCatalogSelectionCommand.ExecuteAsync(fixture.Paths);
        var reviewed = Assert.IsType<NativeLibrarySelectionReview>(model.NativeSelectionReview);
        await model.ConfirmNativeCatalogSelectionCommand.ExecuteAsync(reviewed);
        var selection = Assert.Single(fixture.Selections);
        var accepted = Assert.IsType<NativeLibraryBinding>(model.NativeSetupBinding);
        Assert.True(model.NativeSetupActivation?.RequiresMigration);
        Assert.Equal(Paths(accepted), Paths(reviewed.Locations));
        Assert.Equal(reviewed.ReviewId, selection);
        Assert.False(model.OpenNativeSetupLibraryCommand.CanExecute(null));
        var proposal = new Verified.Selection(reviewed.ReviewId, Paths(reviewed.Locations));
        Verified.AssertSelection(new(proposal, beforeApplyWrote, null,
            new(selection, Paths(accepted)), model.NativeSetupActivation?.Active == true), proposal);
    }

    [Fact]
    public async Task MigrationRequiresTheCompleteExactReviewAndRetainsUnresolvedEntries()
    {
        var fixture = new SetupOwner();
        fixture.UseRetainedBinding();
        using var model = fixture.Model();
        await model.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        Assert.False(model.PreviewNativeCatalogMigrationCommand.CanExecute(null));
        await model.CheckNativeCatalogSetupCommand.ExecuteAsync(null);
        await model.PreviewNativeCatalogMigrationCommand.ExecuteAsync(null);
        var first = Assert.IsType<NativeReferenceMigrationReview>(model.NativeMigrationReview);
        await model.ApproveNativeCatalogMigrationCommand.ExecuteAsync(first);
        Assert.Empty(fixture.Approvals);
        await model.CancelNativeCatalogMigrationCommand.ExecuteAsync(null);
        Assert.Equal(first.ReviewId, Assert.Single(fixture.CanceledMigrations));
        var canceledMigrated = fixture.Approvals.Count != 0;
        Assert.Null(model.NativeMigrationReview);
        Assert.Empty(fixture.Opened);

        await model.PreviewNativeCatalogMigrationCommand.ExecuteAsync(null);
        var review = Assert.IsType<NativeReferenceMigrationReview>(model.NativeMigrationReview);
        model.ReviewNativeCatalogMappingsCommand.Execute(null);
        Assert.True(model.NativeMigrationDetailsVisible);
        var displayed = Entries(Assert.IsType<NativeReferenceMigrationReview>(model.NativeMigrationReview));
        Assert.True(model.ApproveNativeCatalogMigrationCommand.CanExecute(review));
        Assert.False(model.OpenNativeSetupLibraryCommand.CanExecute(null));
        await model.ApproveNativeCatalogMigrationCommand.ExecuteAsync(review);
        var receipt = Assert.IsType<NativeReferenceMigrationReceipt>(model.NativeMigrationReceipt);
        var approved = Assert.Single(fixture.Approvals);
        Assert.True(model.NativeSetupActivation?.Active);
        await model.OpenNativeSetupLibraryCommand.ExecuteAsync(null);
        Assert.Equal(receipt.Review.LocalCatalogId, Assert.Single(fixture.Opened).LocalCatalogId);

        Verified.AssertMigration(new(fixture.Commands[0] == "refresh", displayed, canceledMigrated, approved.ReviewId, approved.ReviewDigest,
            new(receipt.Review.Scope.ProfileId, receipt.Review.LocalCatalogId, receipt.BindingRevision, receipt.Moved + receipt.Reused, receipt.Retained),
            fixture.Commands.TakeLast(2).SequenceEqual(["refresh", "open"])),
            new(review.ReviewId, review.Scope.ProfileId, review.LocalCatalogId, review.BindingRevision, review.ComputeDigest(), Entries(review)));
    }

    [Fact]
    public async Task UnboundRepairReviewsANewCandidateAndBoundRepairRetriesOnlyItsOwner()
    {
        var draft = new SetupOwner { RejectPreview = true };
        using var unbound = draft.Model();
        await unbound.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        await unbound.PreviewNativeCatalogSelectionCommand.ExecuteAsync(draft.Paths);
        var problem = Assert.IsType<PresentationFailure>(unbound.Failure).Code;
        Assert.Null(unbound.NativeSelectionReview);
        Assert.Null(draft.Binding);
        var repaired = draft.Paths with { ConfigurationPath = Path.Combine(Path.GetDirectoryName(draft.Paths.ConfigurationPath)!, "recovered.yaml") };
        draft.RejectPreview = false;
        await unbound.PreviewNativeCatalogSelectionCommand.ExecuteAsync(repaired);

        var retained = new SetupOwner { RejectRefresh = true, NeedsMigration = false };
        retained.UseRetainedBinding();
        using var bound = retained.Model();
        await bound.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        await bound.CheckNativeCatalogSetupCommand.ExecuteAsync(null);
        Assert.Equal("native-config-include-unavailable", bound.Failure?.Code);
        Assert.False(bound.OpenNativeSetupLibraryCommand.CanExecute(null));
        var retainedAfterFailure = Assert.IsType<NativeLibraryBinding>(bound.NativeSetupBinding);
        await bound.PreviewNativeCatalogSelectionCommand.ExecuteAsync(repaired);
        Assert.Empty(retained.Selections);
        Assert.Empty(retained.PreviewedPaths);
        retained.RejectRefresh = false;
        await bound.CheckNativeCatalogSetupCommand.ExecuteAsync(null);
        Assert.True(bound.NativeSetupActivation?.Active);
        Assert.Equal(2, retained.Refreshed.Count);
        var last = retained.Refreshed.Last();
        var current = Assert.IsType<NativeLibrarySelectionReview>(unbound.NativeSelectionReview);
        Verified.AssertRepair(new(draft.Paths.ConfigurationPath, problem!, Paths(retainedAfterFailure), Paths(last),
            current.Locations == repaired && draft.PreviewedPaths.SequenceEqual([draft.Paths, repaired]), Paths(current.Locations)),
            Paths(draft.Paths), Paths(repaired));
    }

    private static Verified.Paths Paths(NativeLibraryLocations locations) => new(locations.ConfigurationPath, locations.CatalogPath, locations.MusicRoot);
    private static Verified.Paths Paths(NativeLibraryBinding binding) => new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
    private static Verified.Entry[] Entries(NativeReferenceMigrationReview review) => [.. review.Entries.Select((entry, index) => new Verified.Entry(index + 1, entry.CanApply))];

    private sealed class SetupOwner :
        IQueryHandler<GetNativeLibraryBinding, NativeLibraryBinding?>,
        ICommandHandler<PreviewNativeLibrarySelection, NativeLibrarySelectionReview>,
        ICommandHandler<SelectNativeLibrary, NativeLibraryBinding>,
        ICommandHandler<CancelNativeLibrarySelection, bool>,
        ICommandHandler<RefreshNativeLibraryCatalog, NativeLibraryActivation>,
        ICommandHandler<PreviewNativeReferenceMigration, NativeReferenceMigrationReview>,
        ICommandHandler<ApproveNativeReferenceMigration, NativeReferenceMigrationReceipt>,
        ICommandHandler<CancelNativeReferenceMigration, bool>,
        IQueryHandler<GetNativeReferenceMigrationStatus, NativeReferenceMigrationStatus>
    {
        private static readonly string CapabilityDigest = new('A', 64);
        private readonly Guid profile = Guid.NewGuid();
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid catalog = Guid.NewGuid();
        private readonly Guid actor = Guid.NewGuid();
        private NativeLibrarySelectionReview? sharedSelection;
        private NativeReferenceMigrationReview? sharedMigration;
        private NativeReferenceMigrationReceipt? receipt;
        private Guid? activatedCatalog;
        internal bool RejectPreview { get; set; }
        internal bool RejectRefresh { get; set; }
        internal bool NeedsMigration { get; set; } = true;
        internal NativeLibraryBinding? Binding { get; private set; }
        internal NativeLibraryLocations Paths { get; } = new(Path.GetFullPath("beets.yaml", Path.GetTempPath()),
            Path.GetFullPath("beets-native-test.db", Path.GetTempPath()), Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        internal List<Guid> Selections { get; } = [];
        internal List<Guid> CanceledSelections { get; } = [];
        internal List<Guid> CanceledMigrations { get; } = [];
        internal List<ApproveNativeReferenceMigration> Approvals { get; } = [];
        internal List<NativeLibraryLocations> PreviewedPaths { get; } = [];
        internal List<NativeLibraryBinding> Refreshed { get; } = [];
        internal List<NativeLibraryBinding> Opened { get; } = [];
        internal List<string> Commands { get; } = [];

        internal void UseRetainedBinding() => Binding = ToBinding(Paths);

        internal SettingsViewModel Model()
        {
            var routes = new RequestDispatcher.Builder()
                .RegisterQuery<GetNativeLibraryBinding, NativeLibraryBinding?>(this)
                .RegisterCommand<PreviewNativeLibrarySelection, NativeLibrarySelectionReview>(this)
                .RegisterCommand<SelectNativeLibrary, NativeLibraryBinding>(this)
                .RegisterCommand<CancelNativeLibrarySelection, bool>(this)
                .RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(this)
                .RegisterCommand<PreviewNativeReferenceMigration, NativeReferenceMigrationReview>(this)
                .RegisterCommand<ApproveNativeReferenceMigration, NativeReferenceMigrationReceipt>(this)
                .RegisterCommand<CancelNativeReferenceMigration, bool>(this)
                .RegisterQuery<GetNativeReferenceMigrationStatus, NativeReferenceMigrationStatus>(this).Build();
            return new(new(routes, new InlineSetupScheduler(), actor), Guid.NewGuid(), activeNativeSettingsCatalog: () => activatedCatalog,
                setupProfileId: profile, openConfirmedNativeLibrary: (binding, _) =>
                {
                    Assert.Equal(activatedCatalog, binding.LocalCatalogId);
                    Commands.Add("open");
                    Opened.Add(binding);
                    return Task.CompletedTask;
                });
        }

        public Task<Outcome<NativeLibraryBinding?>> HandleAsync(GetNativeLibraryBinding _, RequestContext context, CancellationToken token)
        {
            Assert.Equal(actor, context.OriginInstanceId);
            return Success(Binding);
        }

        public Task<Outcome<NativeLibrarySelectionReview>> HandleAsync(PreviewNativeLibrarySelection command, CommandContext context, CancellationToken token)
        {
            PreviewedPaths.Add(command.Locations);
            if (RejectPreview)
                return Unavailable<NativeLibrarySelectionReview>();
            return Success(sharedSelection = new(Guid.NewGuid(), command.Locations,
                new([command.Locations.ConfigurationPath], command.Locations.MusicRoot, [], "copy", "embedded",
                    new("2.14.1", "3.14", CapabilityDigest, true, true))));
        }

        public Task<Outcome<NativeLibraryBinding>> HandleAsync(SelectNativeLibrary command, CommandContext context, CancellationToken token)
        {
            var proposal = Assert.IsType<NativeLibrarySelectionReview>(sharedSelection);
            Assert.Equal(proposal.ReviewId, command.ReviewId);
            Selections.Add(command.ReviewId);
            Binding = ToBinding(proposal.Locations);
            return Success(Binding!);
        }

        public Task<Outcome<bool>> HandleAsync(CancelNativeLibrarySelection command, CommandContext context, CancellationToken token)
        {
            CanceledSelections.Add(command.ReviewId);
            Assert.Equal(sharedSelection?.ReviewId, command.ReviewId);
            sharedSelection = null;
            return Success(true);
        }

        public Task<Outcome<NativeLibraryActivation>> HandleAsync(RefreshNativeLibraryCatalog _, CommandContext context, CancellationToken token)
        {
            var owner = Assert.IsType<NativeLibraryBinding>(Binding);
            Commands.Add("refresh");
            Refreshed.Add(owner);
            if (RejectRefresh)
                return Unavailable<NativeLibraryActivation>();
            if (NeedsMigration)
                return Success(new NativeLibraryActivation(owner, true, false, 6, 1));
            activatedCatalog = owner.LocalCatalogId;
            return Success(new NativeLibraryActivation(owner, false, true, 6, 1));
        }

        public Task<Outcome<NativeReferenceMigrationReview>> HandleAsync(PreviewNativeReferenceMigration _, CommandContext context, CancellationToken token)
        {
            Commands.Add("preview");
            Assert.NotEmpty(Refreshed);
            var owner = Assert.IsType<NativeLibraryBinding>(Binding);
            var scope = new NativeReferenceMigrationScope(profile, library, Guid.NewGuid(), owner.MusicRoot);
            var entries = Enumerable.Range(1, 6).Select(index => new NativeReferenceMigrationEntry(
                new(NativeLegacyReferenceKind.Playlist, "evening-mix", Guid.NewGuid(), Guid.NewGuid(), null, $"track-{index}.flac", null, CapabilityDigest, CapabilityDigest),
                index <= 4 ? NativeReferenceMigrationDisposition.Move : NativeReferenceMigrationDisposition.Ambiguous,
                index <= 4 ? new(library, NativeEntityKind.Item, Guid.NewGuid(), catalog, index, 0, CapabilityDigest) : null, null, null)).ToArray();
            return Success(sharedMigration = new(1, Guid.NewGuid(), scope, library, catalog, owner.Revision, [.. entries]));
        }

        public Task<Outcome<NativeReferenceMigrationReceipt>> HandleAsync(ApproveNativeReferenceMigration command, CommandContext context, CancellationToken token)
        {
            var review = Assert.IsType<NativeReferenceMigrationReview>(sharedMigration);
            Assert.Equal(review.ReviewId, command.ReviewId);
            Assert.Equal(review.ComputeDigest(), command.ReviewDigest);
            Approvals.Add(command);
            Commands.Add("approve");
            var owner = Assert.IsType<NativeLibraryBinding>(Binding);
            Binding = owner with { Revision = owner.Revision + 1, MigrationReviewId = review.ReviewId };
            NeedsMigration = false;
            return Success(receipt = new(review, command.ReviewDigest, Binding.Revision, 4, 0, 2));
        }

        public Task<Outcome<bool>> HandleAsync(CancelNativeReferenceMigration command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(sharedMigration?.ReviewId, command.ReviewId);
            CanceledMigrations.Add(command.ReviewId);
            sharedMigration = null;
            return Success(true);
        }

        public Task<Outcome<NativeReferenceMigrationStatus>> HandleAsync(GetNativeReferenceMigrationStatus _, RequestContext context, CancellationToken token) =>
            Success(new NativeReferenceMigrationStatus(NeedsMigration, receipt));

        private NativeLibraryBinding ToBinding(NativeLibraryLocations paths) =>
            new(profile, library, catalog, paths.ConfigurationPath, paths.CatalogPath, paths.MusicRoot, CapabilityDigest, null, 7);

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
        private static Task<Outcome<T>> Unavailable<T>() =>
            Task.FromResult<Outcome<T>>(new Outcome<T>.DependencyFailure("native-config-include-unavailable", true));
    }

    private sealed class InlineSetupScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }
}
