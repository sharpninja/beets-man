using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.NativeImportDefaultOverrideEvidence;

namespace BeetsMan.Desktop.Tests;

/// <summary>Pins the native Library settings override before binding its Toolkit commands and app-owned persistence.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config and TEST-SETTINGS-002 require review before the native default is saved and retain selection across compact layout.</remarks>
public sealed class NativeImportDefaultOverrideMockTests
{
    [Theory]
    [InlineData("valid", null)]
    [InlineData("reset compact draft", "retain the exact reviewed choice")]
    [InlineData("persist canceled draft", "Cancel leaves inherited")]
    [InlineData("change artwork", "keep existing artwork")]
    [InlineData("mutate YAML", "file bytes")]
    [InlineData("switch catalog", "same selected catalog")]
    [InlineData("notify remote", "local preference only")]
    [InlineData("share across profiles", "Keep the other profile")]
    public void ReviewedOverrideIsLocalAndSurvivesCompactLayoutAndRestart(string variation, string? rejection)
    {
        var owner = CreateScope();
        var second = owner with { ProfileId = Guid.NewGuid(), LocalCatalogId = Guid.NewGuid() };
        var fixture = new PreferencesFixture(owner, variation);
        var original = fixture.Read(owner);
        var proposed = new ReviewedDefault(original, ImportFileMode.InPlace);
        fixture.Stage(proposed);
        var compact = fixture.Resize();
        fixture.Cancel();
        var afterCancel = fixture.Read(owner);
        var canceledWrites = fixture.AcceptedWrites;
        fixture.Stage(proposed);
        var accepted = fixture.Apply(owner, OwnerActor, false);
        var restarted = fixture.Reopen(owner);
        Verify(rejection, () => AssertOverrideLifecycle(new(original, proposed, compact, afterCancel, canceledWrites, accepted, restarted,
            fixture.Reopen(second), fixture.AcceptedWrites, fixture.ConfigBytesChanged, fixture.PhysicalOrRemoteRequests), owner, second));
    }

    [Theory]
    [InlineData(false, 700, 480, "", null)]
    [InlineData(false, 1007, 680, "", null)]
    [InlineData(false, 1008, 680, "", null)]
    [InlineData(false, 1280, 800, "", null)]
    [InlineData(true, 700, 480, "", null)]
    [InlineData(true, 1007, 680, "", null)]
    [InlineData(true, 1008, 680, "", null)]
    [InlineData(true, 1280, 800, "", null)]
    [InlineData(true, 700, 480, "clip apply", "Both review actions")]
    [InlineData(false, 1007, 680, "save during resize", "leave the persisted default")]
    [InlineData(true, 1008, 680, "lose accepted mode", "keep the approved default")]
    [InlineData(false, 1280, 800, "wrong reopen", "Reopen")]
    public void ResponsiveOverrideKeepsBothDecisionsAndReopensTheApprovedValue(bool dark, int width, int height, string defect, string? rejection)
    {
        var owner = CreateScope();
        var fixture = new PreferencesFixture(owner, "valid");
        var target = new ImportViewport(dark, width, height);
        ImportViewport wide = new(dark, 1280, 800);
        var inherited = fixture.Read(owner);
        var proposal = new ReviewedDefault(inherited, ImportFileMode.InPlace);

        fixture.Stage(proposal);
        var cancelWide = Observe(wide);
        var cancelTarget = Observe(target);
        fixture.Cancel();
        var canceled = DefaultAt(target, fixture.Reopen(owner));
        var canceledWide = DefaultAt(wide, fixture.Reopen(owner));
        fixture.Stage(proposal);
        var applyWide = Observe(wide);
        var applyTarget = Observe(target);
        var accepted = Assert.IsType<SettingsSnapshot>(fixture.Apply(owner, OwnerActor, false));
        var applied = DefaultAt(target, accepted);
        var appliedWide = DefaultAt(wide, defect == "lose accepted mode" ? inherited : accepted);
        var reopened = DefaultAt(target, defect == "wrong reopen" ? accepted with { CatalogPath = "/other.db" } : fixture.Reopen(owner));

        Verify(rejection, () => AssertAdaptiveOverride(new([cancelWide, cancelTarget, applyWide, applyTarget], canceled, canceledWide,
            applied, appliedWide, reopened), target, inherited, accepted));

        ReviewAtViewport Observe(ImportViewport viewport)
        {
            var reviewed = fixture.Resize();
            var current = fixture.Read(owner);
            if (defect == "save during resize" && viewport == target)
                current = current with { Override = ImportFileMode.InPlace };
            return new(viewport, reviewed, current, true, defect != "clip apply", true);
        }

        static DefaultAtViewport DefaultAt(ImportViewport viewport, SettingsSnapshot current) =>
            new(viewport, current, current.Effective, current.CatalogPath);
    }

    [Theory]
    [InlineData("profile", false)]
    [InlineData("catalog", false)]
    [InlineData("binding revision", false)]
    [InlineData("configuration revision", false)]
    [InlineData("override revision", false)]
    [InlineData("actor", false)]
    [InlineData("Direct selection", false)]
    [InlineData("profile", true)]
    [InlineData("catalog", true)]
    [InlineData("binding revision", true)]
    [InlineData("configuration revision", true)]
    [InlineData("override revision", true)]
    [InlineData("actor", true)]
    [InlineData("Direct selection", true)]
    public void ApplyRefusesScopeOrAuthorityChangesBeforeAnyWrite(string mismatch, bool bypass)
    {
        var owner = CreateScope();
        var fixture = new PreferencesFixture(owner, bypass ? "skip authority and comparison" : "valid");
        fixture.Stage(new(fixture.Read(owner), ImportFileMode.InPlace));
        var current = mismatch switch
        {
            "profile" => owner with { ProfileId = Guid.NewGuid() },
            "catalog" => owner with { LocalCatalogId = Guid.NewGuid() },
            "binding revision" => owner with { BindingRevision = owner.BindingRevision + 1 },
            "configuration revision" => owner with { ConfigurationDigest = new('C', 64) },
            "override revision" => owner with { OverrideRevision = owner.OverrideRevision + 1 },
            _ => owner
        };
        var actor = mismatch == "actor" ? Guid.NewGuid() : OwnerActor;
        var attempted = fixture.Apply(current, actor, mismatch == "Direct selection");
        Verify(bypass ? "changed authority or exact revision" : null,
            () => AssertRejected(new(attempted, fixture.AcceptedWrites, fixture.Reopen(owner))));
    }

    private static ScopeStamp CreateScope() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 7, new('A', 64), 0);

    private static void Verify(string? rejection, Action assert)
    {
        if (rejection is null)
            assert();
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(assert).Message, StringComparison.Ordinal);
    }

    private sealed class PreferencesFixture(ScopeStamp owner, string variation)
    {
        private readonly Dictionary<Guid, (ImportFileMode Mode, long Revision)> saved = [];
        private ReviewedDefault? draft;

        internal int AcceptedWrites { get; private set; }
        internal bool ConfigBytesChanged { get; private set; }
        internal int PhysicalOrRemoteRequests { get; private set; }

        internal SettingsSnapshot Read(ScopeStamp scope) => Reopen(scope);

        internal SettingsSnapshot Reopen(ScopeStamp scope)
        {
            var key = variation == "share across profiles" ? owner.ProfileId : scope.ProfileId;
            var present = saved.TryGetValue(key, out var record);
            return new(scope with { OverrideRevision = present ? record.Revision : scope.OverrideRevision }, ImportFileMode.Copy,
                present ? record.Mode : null, KeepArtwork: variation != "change artwork" || !present,
                ConfigPath: "/catalog/beets/config.yaml", CatalogPath: "/catalog/beets/library.db", MusicRoot: "/music/native");
        }

        internal void Stage(ReviewedDefault review) => draft = review;

        internal ReviewedDefault? Resize() => variation == "reset compact draft" ? null : draft;

        internal void Cancel()
        {
            if (variation == "persist canceled draft")
                _ = Apply(owner, OwnerActor, false);
            draft = null;
        }

        internal SettingsSnapshot? Apply(ScopeStamp current, Guid actor, bool direct)
        {
            if (draft is not { } reviewed || variation != "skip authority and comparison" &&
                (actor != OwnerActor || direct || current != reviewed.Before.Scope || current != owner))
                return null;
            AcceptedWrites++;
            saved[owner.ProfileId] = (reviewed.Proposed, current.OverrideRevision + 1);
            ConfigBytesChanged |= variation == "mutate YAML";
            PhysicalOrRemoteRequests += variation == "notify remote" ? 1 : 0;
            var readback = Reopen(owner);
            return variation == "switch catalog" ? readback with { CatalogPath = "/private/another.db" } : readback;
        }
    }
}

internal static class NativeImportDefaultOverrideEvidence
{
    internal static readonly Guid OwnerActor = Guid.Parse("e6b84ffe-cf83-4bbb-b8d8-548f5eb39cf0");
    internal enum ImportFileMode { Copy, InPlace }
    internal sealed record ScopeStamp(Guid ProfileId, Guid LibraryId, Guid LocalCatalogId, long BindingRevision, string ConfigurationDigest,
        long OverrideRevision);
    internal sealed record SettingsSnapshot(ScopeStamp Scope, ImportFileMode Inherited, ImportFileMode? Override, bool KeepArtwork,
        string ConfigPath, string CatalogPath, string MusicRoot)
    {
        internal ImportFileMode Effective => Override ?? Inherited;
    }

    internal sealed record ReviewedDefault(SettingsSnapshot Before, ImportFileMode Proposed);
    internal sealed record OverrideLifecycle(SettingsSnapshot Original, ReviewedDefault Review, ReviewedDefault? CompactReview,
        SettingsSnapshot AfterCancel, int WritesBeforeConfirmation, SettingsSnapshot? Accepted, SettingsSnapshot Reopened,
        SettingsSnapshot OtherProfile, int TotalWrites, bool ConfigBytesChanged, int PhysicalOrRemoteRequests);
    internal sealed record RejectedOverride(SettingsSnapshot? Accepted, int Writes, SettingsSnapshot Reopened);
    internal sealed record ImportViewport(bool Dark, int Width, int Height);
    internal sealed record ReviewAtViewport(ImportViewport Viewport, ReviewedDefault? Draft, SettingsSnapshot Persisted,
        bool CancelReachable, bool ApplyReachable, bool ArtworkUnchangedShown);
    internal sealed record DefaultAtViewport(ImportViewport Viewport, SettingsSnapshot Current, ImportFileMode? DisplayedMode, string? DisplayedCatalog);
    internal sealed record AdaptiveOverride(ReviewAtViewport[] Reviews, DefaultAtViewport Canceled, DefaultAtViewport CanceledWide,
        DefaultAtViewport Applied, DefaultAtViewport AppliedWide, DefaultAtViewport Reopened);

    internal static void AssertAdaptiveOverride(AdaptiveOverride result, ImportViewport target, SettingsSnapshot inherited, SettingsSnapshot accepted)
    {
        var wide = target with { Width = 1280, Height = 800 };
        Assert.Equal([wide, target, wide, target], result.Reviews.Select(observation => observation.Viewport));
        foreach (var observation in result.Reviews)
        {
            Assert.Equal(new ReviewedDefault(inherited, ImportFileMode.InPlace), observation.Draft);
            Assert.True(observation.Persisted == inherited, "Both resize paths leave the persisted default unchanged during review.");
            Assert.True(observation.ApplyReachable && observation.CancelReachable, "Both review actions must remain fully reachable.");
            Assert.True(observation.ArtworkUnchangedShown, "The retained artwork policy must stay visible during review.");
        }

        Assert.True(result.Canceled == ExpectedDefault(target, inherited) && result.CanceledWide == ExpectedDefault(wide, inherited),
            "Cancel must keep the inherited default on the original catalog through the next resize.");
        Assert.True(result.Applied == ExpectedDefault(target, accepted) && result.AppliedWide == ExpectedDefault(wide, accepted),
            "Apply must keep the approved default and catalog through the next resize.");
        Assert.True(result.Reopened == ExpectedDefault(target, accepted), "Reopen on the same catalog must display the approved default.");
    }

    private static DefaultAtViewport ExpectedDefault(ImportViewport viewport, SettingsSnapshot snapshot) =>
        new(viewport, snapshot, snapshot.Effective, snapshot.CatalogPath);

    internal static void AssertOverrideLifecycle(OverrideLifecycle result, ScopeStamp owner, ScopeStamp other)
    {
        Assert.Equal(owner, result.Original.Scope);
        Assert.Equal((ImportFileMode.Copy, ImportFileMode.Copy, true), (result.Original.Inherited, result.Original.Effective, result.Original.KeepArtwork));
        Assert.True(result.Review == result.CompactReview && result.Review.Proposed == ImportFileMode.InPlace,
            "The compact card must retain the exact reviewed choice and its scope.");
        Assert.True(result.AfterCancel == result.Original && result.WritesBeforeConfirmation == 0,
            "Cancel leaves inherited values and writes no preferences.");
        var accepted = Assert.IsType<SettingsSnapshot>(result.Accepted);
        Assert.True(accepted.Scope == (owner with { OverrideRevision = owner.OverrideRevision + 1 }) &&
            (accepted.ConfigPath, accepted.CatalogPath, accepted.MusicRoot) == (result.Original.ConfigPath, result.Original.CatalogPath, result.Original.MusicRoot),
            "Keep the same selected catalog, configuration paths, root and binding revision.");
        Assert.True(accepted.Inherited == ImportFileMode.Copy && accepted.Effective == ImportFileMode.InPlace && accepted.KeepArtwork,
            "Apply In place and keep existing artwork from the reviewed owner.");
        Assert.Equal(accepted, result.Reopened);
        Assert.True(result.OtherProfile.Scope == other && result.OtherProfile.Effective == ImportFileMode.Copy,
            "Keep the other profile on its independently inherited default.");
        Assert.False(result.ConfigBytesChanged, "Keep native configuration and media file bytes unchanged.");
        Assert.True(result.TotalWrites == 1 && result.PhysicalOrRemoteRequests == 0,
            "Write the local preference only after explicit confirmation.");
    }

    internal static void AssertRejected(RejectedOverride result)
    {
        Assert.True(result.Accepted is null && result.Writes == 0 && result.Reopened.Override is null,
            "Reject changed authority or exact revision without a local write.");
    }
}
