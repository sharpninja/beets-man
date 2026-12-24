using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Evidence = BeetsMan.Desktop.Tests.NativeCatalogRepairToolkitEvidence;

namespace BeetsMan.Desktop.Tests;

public sealed class NativeCatalogRepairToolkitBindingTests
{
    [Fact]
    public async Task ExactRelocationReopensSameLibraryAndReusesHistoricalReceipt()
    {
        var fixture = new RepairOwner();
        using var model = fixture.Model();
        await model.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        Assert.False(model.PreviewNativeCatalogRepairCommand.CanExecute(fixture.Case.CandidatePath));
        await model.CheckNativeCatalogSetupCommand.ExecuteAsync(null);
        Assert.Equal("native-catalog-unavailable", model.Failure?.Code);
        await model.PreviewNativeCatalogRepairCommand.ExecuteAsync(fixture.Case.CandidatePath);
        var review = Assert.IsType<NativeCatalogRepairReview>(model.NativeRepairReview);
        var beforeApply = fixture.Committed.Count == 0 ? null : Owner(fixture.Binding);
        Assert.Empty(fixture.Opened);
        Assert.Equal(fixture.Case.Current, Owner(Assert.IsType<NativeLibraryBinding>(model.NativeSetupBinding)));
        await model.CommitNativeCatalogRepairCommand.ExecuteAsync(review);

        var accepted = Assert.IsType<NativeLibraryBinding>(model.NativeSetupBinding);
        Assert.Equal(fixture.MigrationReceipt, model.NativeMigrationReceipt);
        Assert.True(model.NativeSetupActivation?.Active);
        Assert.True(fixture.MigrationReceipt.BindingRevision < accepted.Revision);
        Assert.Equal(["check", "preview", "commit", "check", "open"], fixture.Sequence);
        Evidence.AssertRelocation(fixture.Case, new(Review(review), beforeApply, Assert.Single(fixture.Committed), Owner(accepted),
            Owner(fixture.Refreshed.Last()), Owner(Assert.Single(fixture.Opened))));
    }

    [Fact]
    public async Task CanceledAndChangedOwnerCannotApplyPreviousReview()
    {
        var fixture = new RepairOwner();
        using var model = fixture.Model();
        await ReviewAsync(model, fixture);
        var canceled = Assert.IsType<NativeCatalogRepairReview>(model.NativeRepairReview);
        await model.CancelNativeCatalogRepairCommand.ExecuteAsync(null);
        Assert.Equal(canceled.ReviewId, Assert.Single(fixture.Canceled));
        Assert.Null(model.NativeRepairReview);
        await model.CommitNativeCatalogRepairCommand.ExecuteAsync(canceled);
        await model.PreviewNativeCatalogRepairCommand.ExecuteAsync(fixture.Case.CandidatePath);
        var stale = Assert.IsType<NativeCatalogRepairReview>(model.NativeRepairReview);
        fixture.Binding = fixture.Binding with { Revision = fixture.Binding.Revision + 1 };
        await model.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        Assert.Null(model.NativeRepairReview);
        Assert.False(model.CommitNativeCatalogRepairCommand.CanExecute(stale));
        await model.CommitNativeCatalogRepairCommand.ExecuteAsync(stale);
        Assert.Empty(fixture.Committed);
        Assert.Empty(fixture.Opened);
    }

    [Theory]
    [InlineData("foreign-scope")]
    [InlineData("old-location")]
    [InlineData("unmatched-location")]
    [InlineData("changed-config")]
    [InlineData("changed-root")]
    [InlineData("empty-verification")]
    public async Task PreviewMustProveTheRetainedOwnerAndExactRequestedPath(string drift)
    {
        var fixture = new RepairOwner { Drift = drift };
        using var model = fixture.Model();
        await ReviewAsync(model, fixture);
        Assert.Equal(["check", "preview"], fixture.Sequence);
        Assert.Null(model.NativeRepairReview);
        Assert.False(model.CommitNativeCatalogRepairCommand.CanExecute(null));
        Assert.Empty(fixture.Committed);
        Assert.Empty(fixture.Opened);
    }

    [Theory]
    [InlineData("wrong-path")]
    [InlineData("wrong-receipt")]
    [InlineData("wrong-local-owner")]
    [InlineData("unavailable-after-commit")]
    [InlineData("wrong-active-owner")]
    public async Task ReadbackMustProveExactRelocationBeforeOpeningLibrary(string drift)
    {
        var fixture = new RepairOwner { Drift = drift };
        using var model = fixture.Model();
        await ReviewAsync(model, fixture);
        var review = Assert.IsType<NativeCatalogRepairReview>(model.NativeRepairReview);
        await model.CommitNativeCatalogRepairCommand.ExecuteAsync(review);
        Assert.Equal(review.ReviewId, Assert.Single(fixture.Committed));
        Assert.Empty(fixture.Opened);
        Assert.False(model.OpenNativeSetupLibraryCommand.CanExecute(null));
        Assert.Equal(drift is "unavailable-after-commit" or "wrong-active-owner" ? 2 : 1, fixture.Refreshed.Count);
    }

    private static async Task ReviewAsync(SettingsViewModel model, RepairOwner fixture)
    {
        await model.LoadNativeCatalogSetupCommand.ExecuteAsync(null);
        await model.CheckNativeCatalogSetupCommand.ExecuteAsync(null);
        await model.PreviewNativeCatalogRepairCommand.ExecuteAsync(fixture.Case.CandidatePath);
    }

    private static Evidence.Owner Owner(NativeLibraryBinding binding) => new(binding.ProfileId, binding.LibraryId, binding.LocalCatalogId,
        binding.ConfigPath, binding.CatalogPath, binding.MusicRoot, binding.MigrationReviewId, binding.Revision);

    private static Evidence.Review Review(NativeCatalogRepairReview review) => new(review.ReviewId, Owner(review.Current),
        review.Locations.ConfigurationPath, review.Locations.CatalogPath, review.Locations.MusicRoot, review.VerifiedItems, review.VerifiedAlbums);

    private sealed class RepairOwner :
        IQueryHandler<GetNativeLibraryBinding, NativeLibraryBinding?>,
        IQueryHandler<GetNativeReferenceMigrationStatus, NativeReferenceMigrationStatus>,
        ICommandHandler<RefreshNativeLibraryCatalog, NativeLibraryActivation>,
        ICommandHandler<PreviewNativeCatalogRepair, NativeCatalogRepairReview>,
        ICommandHandler<CommitNativeCatalogRepair, NativeLibraryBinding>,
        ICommandHandler<CancelNativeCatalogRepair, bool>
    {
        private static readonly string CapabilityDigest = new('A', 64);
        private readonly Guid actor = Guid.NewGuid();
        private Guid? activeCatalog;
        private int reviews;
        private NativeCatalogRepairReview? offered;
        internal Evidence.Case Case { get; } = Evidence.NewCase();
        internal NativeLibraryBinding Binding { get; set; }
        internal NativeReferenceMigrationReceipt MigrationReceipt { get; }
        internal string? Drift { get; init; }

        internal List<string> Sequence { get; } = [];
        internal List<Guid> Committed { get; } = [];
        internal List<Guid> Canceled { get; } = [];
        internal List<NativeLibraryBinding> Refreshed { get; } = [];
        internal List<NativeLibraryBinding> Opened { get; } = [];

        internal RepairOwner()
        {
            var before = Case.Current;
            Binding = new(before.ProfileId, before.LibraryId, before.LocalCatalogId, before.ConfigurationPath, before.Path, before.MusicRoot,
                CapabilityDigest, before.MigrationReviewId, before.Revision);
            var migration = new NativeReferenceMigrationReview(1, before.MigrationReviewId!.Value,
                new(before.ProfileId, before.LibraryId, Guid.NewGuid(), before.MusicRoot), before.LibraryId, before.LocalCatalogId, before.Revision - 1, []);
            MigrationReceipt = new(migration, migration.ComputeDigest(), before.Revision, 0, 0, 0);
        }

        internal SettingsViewModel Model()
        {
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<GetNativeLibraryBinding, NativeLibraryBinding?>(this)
                .RegisterQuery<GetNativeReferenceMigrationStatus, NativeReferenceMigrationStatus>(this)
                .RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(this)
                .RegisterCommand<PreviewNativeCatalogRepair, NativeCatalogRepairReview>(this)
                .RegisterCommand<CommitNativeCatalogRepair, NativeLibraryBinding>(this)
                .RegisterCommand<CancelNativeCatalogRepair, bool>(this).Build();
            return new(new(dispatcher, new InlineScheduler(), actor), Guid.NewGuid(), activeNativeSettingsCatalog: () => activeCatalog,
                setupProfileId: Case.Current.ProfileId, openConfirmedNativeLibrary: (binding, _) =>
                {
                    Assert.Equal(activeCatalog, binding.LocalCatalogId);
                    Sequence.Add("open");
                    Opened.Add(binding);
                    return Task.CompletedTask;
                });
        }

        public Task<Outcome<NativeLibraryBinding?>> HandleAsync(GetNativeLibraryBinding _, RequestContext context, CancellationToken token) =>
            Success<NativeLibraryBinding?>(Binding);

        public Task<Outcome<NativeReferenceMigrationStatus>> HandleAsync(GetNativeReferenceMigrationStatus _, RequestContext context, CancellationToken token) =>
            Success(new NativeReferenceMigrationStatus(false, MigrationReceipt));

        public Task<Outcome<NativeLibraryActivation>> HandleAsync(RefreshNativeLibraryCatalog _, CommandContext context, CancellationToken token)
        {
            Sequence.Add("check");
            Refreshed.Add(Binding);
            if (Binding.CatalogPath == Case.Current.Path || Drift == "unavailable-after-commit")
                return Task.FromResult<Outcome<NativeLibraryActivation>>(new Outcome<NativeLibraryActivation>.DependencyFailure("native-catalog-unavailable", true));
            var active = Drift == "wrong-active-owner" ? Binding with { LocalCatalogId = Guid.NewGuid() } : Binding;
            activeCatalog = active.LocalCatalogId;
            return Success(new NativeLibraryActivation(active, false, true, 19, 3));
        }

        public Task<Outcome<NativeCatalogRepairReview>> HandleAsync(PreviewNativeCatalogRepair command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(Case.CandidatePath, command.CatalogPath);
            Sequence.Add("preview");
            var locations = new NativeLibraryLocations(Binding.ConfigPath, command.CatalogPath, Binding.MusicRoot);
            var settings = new NativeLibraryEffectiveSettings([locations.ConfigurationPath], locations.MusicRoot, [], "copy", "embedded",
                new("2.14.1", "3.14", CapabilityDigest, true, true));
            var exact = new NativeCatalogRepairReview(++reviews == 1 ? Case.Review.ReviewId : Guid.NewGuid(), Binding, locations, settings, 19, 3);
            return Success(offered = Drift switch
            {
                "foreign-scope" => exact with { Current = Binding with { ProfileId = Guid.NewGuid() } },
                "old-location" => exact with { Locations = locations with { CatalogPath = Binding.CatalogPath } },
                "unmatched-location" => exact with { Locations = locations with { CatalogPath = locations.CatalogPath + ".other" } },
                "changed-config" => exact with { Locations = locations with { ConfigurationPath = locations.ConfigurationPath + ".changed" } },
                "changed-root" => exact with { Locations = locations with { MusicRoot = locations.MusicRoot + ".changed" } },
                "empty-verification" => exact with { VerifiedItems = 0, VerifiedAlbums = 0 },
                _ => exact
            });
        }

        public Task<Outcome<NativeLibraryBinding>> HandleAsync(CommitNativeCatalogRepair command, CommandContext context, CancellationToken token)
        {
            var review = Assert.IsType<NativeCatalogRepairReview>(offered);
            Assert.Equal(review.ReviewId, context.OperationId);
            Assert.Equal(review.ReviewId, command.ReviewId);
            Sequence.Add("commit");
            Committed.Add(command.ReviewId);
            var accepted = Binding with { CatalogPath = review.Locations.CatalogPath, Revision = Binding.Revision + 1 };
            return Success(Drift switch
            {
                "wrong-path" => accepted with { CatalogPath = Case.Current.Path },
                "wrong-local-owner" => accepted with { LocalCatalogId = Guid.NewGuid() },
                "wrong-receipt" => accepted with { MigrationReviewId = Guid.NewGuid() },
                _ => Binding = accepted
            });
        }

        public Task<Outcome<bool>> HandleAsync(CancelNativeCatalogRepair command, CommandContext context, CancellationToken token)
        {
            Assert.Equal(offered?.ReviewId, command.ReviewId);
            Canceled.Add(command.ReviewId);
            offered = null;
            return Success(true);
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }
}
