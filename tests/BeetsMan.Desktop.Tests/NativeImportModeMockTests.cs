using System.IO.Compression;
using System.Security.Cryptography;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeImportModeAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the approved import modes and repaired archive boundary without the product worker or UI.</summary>
/// <remarks>2026-12-12: NativeImportModesAndRetagging is the mock-first case for FR-NATIVELIBRARY-001#ac-import-retag.</remarks>
public sealed class NativeImportModeMockTests
{
    [Fact]
    public void NativeImportModesAndRetagging()
    {
        var observed = ObserveImport("good");
        Verify(observed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGuidedImportRecoversFromUnsupportedProvider(bool embedded) =>
        VerifyProviderRecovery(ObserveRecovery("good", embedded), embedded);

    [Theory]
    [InlineData(false, "fallback-ignore-explicit-provider", "fallback-provider-route")]
    [InlineData(false, "fallback-musicbrainz-wrong-input", "musicbrainz-recovery-exact-lookup")]
    [InlineData(true, "fallback-embedded-sends-lookup", "embedded-recovery-no-network")]
    [InlineData(true, "fallback-preview-publishes-audio", "fallback-review-read-only")]
    public void NativeGuidedImportRecoveryRejectsWrongOwner(bool embedded, string fault, string expected)
    {
        var observed = ObserveRecovery(fault, embedded);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyProviderRecovery(observed, embedded));
        Assert.StartsWith($"[{expected}]", rejection.Message);
    }

    [Theory]
    [InlineData(false, "fallback-aliases-absent-approval", "fallback-absent-approval-rejected")]
    [InlineData(true, "fallback-aliases-absent-approval", "fallback-absent-approval-rejected")]
    [InlineData(false, "fallback-aliases-wrong-approval", "fallback-wrong-approval-rejected")]
    [InlineData(true, "fallback-aliases-wrong-approval", "fallback-wrong-approval-rejected")]
    [InlineData(false, "fallback-aliases-prior-approval", "fallback-prior-approval-rejected")]
    [InlineData(true, "fallback-aliases-prior-approval", "fallback-prior-approval-rejected")]
    public void NativeGuidedImportRejectsImplicitLatestApproval(bool embedded, string fault, string expected)
    {
        var observed = ObserveRecovery(fault, embedded);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyProviderRecovery(observed, embedded));
        Assert.StartsWith($"[{expected}]", rejection.Message);
    }

    [Theory]
    [InlineData("retry-silently-republishes-complete-source", "retry-only-reviewed-archive-effects")]
    [InlineData("replay-rewrites-identical-audio", "replay-no-owner-mutation-attempts")]
    [InlineData("replay-writes-identical-native-item", "replay-no-owner-mutation-attempts")]
    public void NativeImportLowLevelWriteBypassIsObserved(string fault, string expected)
    {
        var good = ObserveImport("good");
        var wrong = ObserveImport(fault);
        VerifyUnchanged(good.AfterRetry, wrong.AfterRetry);
        VerifyUnchanged(good.AfterReplay, wrong.AfterReplay);
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(wrong));
        Assert.StartsWith($"[{expected}]", rejection.Message);
    }

    [Fact]
    public void NativeImportReplayRejectsReceiptSourceSubstitution()
    {
        var observed = ObserveImport("relabel-replay-source");
        var original = observed.Retried[1];
        var substituted = observed.Replayed[1];
        Assert.Equal("intake/unreviewed.flac", substituted.Source);
        Assert.Equal(original, substituted with { Source = original.Source });
        VerifyUnchanged(observed.AfterRetry, observed.AfterReplay);
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(observed));
        Assert.StartsWith("[replay-receipt-source]", rejection.Message);
    }

    [Theory]
    [InlineData("write-during-review")]
    [InlineData("wrong-match")]
    [InlineData("copy-removes-source")]
    [InlineData("move-keeps-source")]
    [InlineData("in-place-relocates")]
    [InlineData("retag-replaces")]
    [InlineData("duplicate-lookalike")]
    [InlineData("skip-imports")]
    [InlineData("corrupt-reported-complete")]
    [InlineData("retry-accepts-extra-member")]
    [InlineData("retry-replays-complete-sources")]
    [InlineData("retry-duplicates-effects")]
    [InlineData("wrong-native-album-key")]
    [InlineData("wrong-archive-membership")]
    [InlineData("wrong-provider-capability")]
    [InlineData("wrong-provider-scope")]
    [InlineData("unsupported-provider-looked-up")]
    [InlineData("unsupported-provider-hides-alternatives")]
    [InlineData("unsupported-lookup-replaces-history")]
    [InlineData("wrong-native-item-key")]
    [InlineData("retry-silently-republishes-complete-source")]
    [InlineData("replay-rewrites-identical-audio")]
    [InlineData("replay-writes-identical-native-item")]
    public void NativeImportModesAndRetaggingRejectsUnsafeObservedBehavior(string fault)
    {
        var observed = ObserveImport(fault);
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(observed));
        Assert.StartsWith($"[{ExpectedRejection(fault)}]", rejection.Message);
    }

    internal static string ExpectedRejection(string fault) => fault switch
    {
        "write-during-review" => "review-ownership",
        "wrong-match" => "selected-match",
        "copy-removes-source" => "copy-source-retained",
        "move-keeps-source" => "move-source-retired",
        "in-place-relocates" => "in-place-path",
        "retag-replaces" => "retag-native-identity",
        "duplicate-lookalike" => "duplicate-disposition",
        "skip-imports" => "skip-disposition",
        "corrupt-reported-complete" => "archive-failure-disposition",
        "retry-accepts-extra-member" => "archive-member-selection",
        "retry-replays-complete-sources" => "retry-preserves-current-catalog",
        "retry-duplicates-effects" => "replay-no-new-effects",
        "retry-silently-republishes-complete-source" => "retry-only-reviewed-archive-effects",
        "replay-rewrites-identical-audio" or "replay-writes-identical-native-item" => "replay-no-owner-mutation-attempts",
        "wrong-native-album-key" => "import-native-album-identity",
        "wrong-native-item-key" => "import-native-album-identity",
        "wrong-archive-membership" => "archive-native-album-membership",
        "wrong-provider-capability" => "selected-provider-capability",
        "wrong-provider-scope" => "selected-provider-call",
        "unsupported-provider-looked-up" or "unsupported-lookup-replaces-history" => "unsupported-provider-no-lookup",
        "unsupported-provider-hides-alternatives" => "unsupported-provider-alternatives",
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    private static Journey ObserveImport(string fault)
    {
        var (port, readback) = CreateFixture(fault);
        return Observe(port, readback);
    }

    private static ProviderRecovery ObserveRecovery(string fault, bool embedded)
    {
        var (port, readback) = CreateFixture(fault);
        return ObserveProviderRecovery(port, readback, embedded);
    }

    private static (IImportJourneyPort Port, IImportOwnerReadback Readback) CreateFixture(string fault)
    {
        var writes = new StoreMutationSpy();
        var files = new MediaFileStore(writes.Record);
        var native = new NativeCatalogStore(writes.Record);
        var drafts = new DraftStore();
        return (new ImportOwner(fault, files, native, drafts), new OwnerReadback(files, native, drafts, writes));
    }

    private const string ArchivePath = "intake/archive.zip";
    private sealed record MutationOrigin(Guid Approval, string Source, string Member);

    /// <summary>The workflow can request store operations. The store readback is wired independently by the fixture.</summary>
    private sealed class ImportOwner(string fault, MediaFileStore files, NativeCatalogStore native, DraftStore drafts) : IImportJourneyPort
    {
        private readonly ProviderLookupOwner lookupOwner = new();
        private string activeProvider = AlbumProvider;
        private ProviderRoute providerRoute = new(AlbumProvider, [Capability.AlbumLookup], ProviderStatus.Resolved, []);
        private readonly Dictionary<Guid, Result[]> receipts = [];
        private readonly Dictionary<string, Result> results = new(StringComparer.Ordinal);
        private Guid? currentFallback;

        public Lookup[] InspectLookupCalls()
        {
            var history = lookupOwner.Inspect();
            return fault == "unsupported-lookup-replaces-history" && activeProvider == DiscOnlyProvider ? history[^1..] : history;
        }

        public void SelectProvider(string providerId) => activeProvider = providerId;

        public string InspectConfiguredProvider() => activeProvider;

        public ProviderRoute InspectProviderRoute() => providerRoute;

        public void RepairArchive() => files.RepairArchive(ArchiveFixture.CreateReviewedArchive());

        public Approval Preview(Selection[] selections, string? providerOverride = null)
        {
            var reviewed = selections.Select(pick => Discover(pick, providerOverride)).ToArray();
            var approval = new Approval(Guid.NewGuid(), reviewed);
            var applicable = !reviewed.Any(row => row.Selected.Source == "Open Water" && providerRoute.Status == ProviderStatus.Unsupported);
            drafts.Preview(applicable ? approval : null);
            currentFallback = applicable && providerOverride is not null ? approval.Token : null;
            if (fault == "write-during-review" && selections.Length > 1)
                files.Copy(new(approval.Token, "Open Water", CopySource), CopySource, CopyTarget);
            if (fault == "fallback-preview-publishes-audio" && providerOverride == Embedded)
                files.Copy(new(approval.Token, "Open Water", CopySource), CopySource, EmbeddedTarget);
            return approval;
        }

        public bool TryApply(Guid approval, out Result[] receipt)
        {
            if (receipts.TryGetValue(approval, out var earlier))
            {
                var archive = new MutationOrigin(approval, "archive.zip", ZipMember1);
                if (fault == "retry-duplicates-effects")
                    native.Insert(archive, ZipTarget1, "One More", "Second Hand", "Mara Vale");
                if (fault == "replay-rewrites-identical-audio")
                    files.Copy(archive, ZipTarget1, ZipTarget1);
                if (fault == "replay-writes-identical-native-item")
                {
                    var unchanged = native.Find(ZipTarget1)!;
                    native.Upsert(archive, unchanged.NativeKey, unchanged);
                }
                if (fault == "relabel-replay-source")
                {
                    receipt = [.. earlier];
                    receipt[1] = receipt[1] with { Source = "intake/unreviewed.flac" };
                    return true;
                }
                receipt = earlier;
                return true;
            }

            var chosen = ResolveApproval(approval);
            if (drafts.ReadPending() is not { } pending || pending.Token != chosen)
            {
                receipt = [];
                return false;
            }
            var entries = pending.Entries;
            if (entries.Length == 1 && entries[0].Selected.Shape == Intake.Zip)
            {
                var earlierSource = new MutationOrigin(chosen, "Open Water", CopySource);
                if (fault == "retry-replays-complete-sources")
                    native.Remove(earlierSource, CopyTarget);
                if (fault == "retry-silently-republishes-complete-source")
                    files.Copy(earlierSource, CopySource, CopyTarget);
            }
            foreach (var entry in entries)
                results[entry.Selected.Source] = Publish(chosen, entry);
            receipt = results.Values.ToArray();
            receipts.Add(chosen, receipt);
            drafts.Consume(chosen);
            currentFallback = null;
            return true;
        }

        private Guid ResolveApproval(Guid submitted)
        {
            if (currentFallback is not { } fallback || submitted == fallback)
                return submitted;
            return fault switch
            {
                "fallback-aliases-absent-approval" when submitted == Guid.Empty => fallback,
                "fallback-aliases-wrong-approval" when submitted != Guid.Empty && !drafts.WasIssued(submitted) => fallback,
                "fallback-aliases-prior-approval" when drafts.WasIssued(submitted) => fallback,
                _ => submitted
            };
        }

        private ReviewedSource Discover(Selection pick, string? providerOverride) => pick.Source switch
        {
            "Open Water" => DiscoverMatch(pick, fault == "fallback-ignore-explicit-provider" ? null : providerOverride),
            "Winter Signals" => new(pick, [DuplicateSource], [DuplicateTarget], []),
            "northbound.flac" => new(pick, [RetagTarget], [RetagTarget], []),
            "Sea Passage" => new(pick, [MoveSource], [MoveTarget], []),
            "demo.flac" => new(pick, [InPlaceSource], [InPlaceSource], []),
            "quiet.flac" => new(pick, [SkipSource], [], []),
            "archive.zip" => ReviewArchive(pick),
            _ => throw new ArgumentOutOfRangeException(nameof(pick))
        };

        private ReviewedSource DiscoverMatch(Selection pick, string? providerOverride)
        {
            var effective = providerOverride ?? activeProvider;
            if (effective == DiscOnlyProvider)
            {
                providerRoute = new(effective, [Capability.DiscLookup], ProviderStatus.Unsupported,
                    fault == "unsupported-provider-hides-alternatives" ? [] : [MusicBrainz, Embedded]);
                if (fault is "unsupported-provider-looked-up" or "unsupported-lookup-replaces-history")
                    lookupOwner.FindMatches(new(effective, Capability.AlbumLookup, pick.Source, [CopySource]));
                return new(pick, [CopySource], [], []);
            }

            if (effective == Embedded)
            {
                providerRoute = new(effective, [], ProviderStatus.Resolved, []);
                if (fault == "fallback-embedded-sends-lookup")
                    lookupOwner.FindMatches(new(MusicBrainz, Capability.AlbumLookup, pick.Source, [CopySource]));
                return new(pick, [CopySource], [EmbeddedTarget], []);
            }

            providerRoute = new(effective, [fault == "wrong-provider-capability" ? Capability.DiscLookup : Capability.AlbumLookup],
                ProviderStatus.Resolved, []);
            var input = fault is "wrong-provider-scope" or "fallback-musicbrainz-wrong-input" ? MoveSource : CopySource;
            var matches = lookupOwner.FindMatches(new(effective, Capability.AlbumLookup, pick.Source, [input]));
            return new(pick, [CopySource], [effective == MusicBrainz ? MusicBrainzTarget : CopyTarget], matches);
        }

        private ReviewedSource ReviewArchive(Selection pick)
        {
            try
            {
                using var input = OpenArchive();
                var members = input.Entries.Select(entry => entry.FullName).Where(name =>
                    fault == "retry-accepts-extra-member" || name.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)).ToArray();
                return new(pick, members, members.Select(name => $"library/Mara/Second Hand/{name}").ToArray(), []);
            }
            catch (InvalidDataException)
            {
                return new(pick, [ArchivePath], [], []);
            }
        }

        private Result Publish(Guid approval, ReviewedSource reviewed)
        {
            var pick = reviewed.Selected;
            if (pick.Shape == Intake.Zip) return PublishArchive(approval, reviewed);
            var source = Assert.Single(reviewed.Inputs);
            var origin = new MutationOrigin(approval, pick.Source, source);
            if (pick.Choice == ImportChoiceKind.Skip)
            {
                var existing = reviewed.ExactTargets.Select(native.Find).FirstOrDefault(item => item is not null);
                if (existing is not null)
                    return new(pick.Source, fault == "duplicate-lookalike" ? Status.Skipped : Status.Duplicate, [],
                        existing.AlbumKey, [existing.NativeKey]);
                if (fault != "skip-imports") return new(pick.Source, Status.Skipped, []);
                native.Insert(origin, source, files.Read(source).EmbeddedTitle, null, "");
                return new(pick.Source, Status.Imported, [source]);
            }

            var audio = files.Read(source);
            var target = Assert.Single(reviewed.ExactTargets);
            if (pick.FileMode == Mode.Retag)
            {
                var item = native.Find(source)!;
                var updated = item with { Title = audio.EmbeddedTitle, NativeKey = fault == "retag-replaces" ? native.NextItemKey() : item.NativeKey };
                native.Upsert(origin, item.NativeKey, updated);
                return new(pick.Source, Status.Retagged, [source], updated.AlbumKey, [updated.NativeKey]);
            }

            if (pick.FileMode == Mode.InPlace && fault == "in-place-relocates") target = "library/moved-demo.flac";
            if (target != source) files.Copy(origin, source, target);
            if (pick.FileMode == Mode.Move && fault != "move-keeps-source" ||
                pick.FileMode == Mode.Copy && fault == "copy-removes-source")
                files.Remove(origin, source);

            var tags = pick.MatchId switch
            {
                SelectedMatch when fault != "wrong-match" => ("First Light (2025)", "Open Water (2025)", "Aster and the Coast"),
                SelectedMatch => ("First Light", "Open Water", "Aster and the Coast"),
                MusicBrainzMatch => ("First Light", "Open Water", "Aster and the Coast"),
                _ when target == EmbeddedTarget => (audio.EmbeddedTitle, "Open Water", "Aster and the Coast"),
                _ => (audio.EmbeddedTitle, pick.Shape == Intake.AlbumFolder ? pick.Source : null, "Mara Vale")
            };
            var itemAfter = native.Insert(origin, target, tags.Item1, tags.Item2, tags.Item3);
            var album = fault == "wrong-native-album-key" && pick.MatchId == SelectedMatch ? 45 : itemAfter.AlbumKey;
            var itemKey = fault == "wrong-native-item-key" && pick.MatchId == SelectedMatch ? 81 : itemAfter.NativeKey;
            return new(pick.Source, Status.Imported, [target], album, [itemKey]);
        }

        private Result PublishArchive(Guid approval, ReviewedSource review)
        {
            if (review.ExactTargets.Length == 0)
                return new(review.Selected.Source, fault == "corrupt-reported-complete" ? Status.Imported : Status.Failed, []);
            using var input = OpenArchive();
            var registered = new List<CatalogItem>();
            foreach (var (member, target) in review.Inputs.Zip(review.ExactTargets))
            {
                using var stream = input.GetEntry(member)!.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var bytes = buffer.ToArray();
                var tags = member.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)
                    ? ArchiveFixture.ReadTags(bytes) : ("Cover", "Second Hand", "Mara Vale");
                var (title, album, artist) = tags;
                var origin = new MutationOrigin(approval, review.Selected.Source, member);
                files.WriteBytes(origin, target, title, bytes);
                var item = native.Insert(origin, target, title, album, artist);
                registered.Add(item);
                if (fault == "wrong-archive-membership" && member == ZipMember2)
                    native.Upsert(origin, item.NativeKey, item with { AlbumKey = 45 });
            }
            return new(review.Selected.Source, Status.Imported, review.ExactTargets, registered[0].AlbumKey,
                registered.Select(item => item.NativeKey).ToArray());
        }

        private ZipArchive OpenArchive() => new(new MemoryStream(files.ReadBytes(ArchivePath), writable: false));
    }

    private sealed class DraftStore
    {
        private readonly HashSet<Guid> issued = [];
        private Approval? pending;

        internal void Preview(Approval? review)
        {
            pending = Snapshot(review);
            if (pending is not null)
                issued.Add(pending.Token);
        }

        internal Approval? ReadPending() => Snapshot(pending);
        internal bool WasIssued(Guid approval) => issued.Contains(approval);

        internal void Consume(Guid approval)
        {
            if (pending?.Token == approval)
                pending = null;
        }

        private static Approval? Snapshot(Approval? review) =>
            review is null ? null : new(review.Token, review.Entries.Select(entry => entry with
            {
                Inputs = [.. entry.Inputs], ExactTargets = [.. entry.ExactTargets], AvailableMatches = [.. entry.AvailableMatches]
            }).ToArray());
    }

    // The workflow has no access to this spy. Each actual store mutator receives its callback when the fixture is composed.
    private sealed class StoreMutationSpy
    {
        private readonly List<Mutation> history = [];
        internal void Record(Mutation mutation) => history.Add(mutation);
        internal Mutation[] Inspect() => [.. history];
    }

    private sealed class OwnerReadback(MediaFileStore files, NativeCatalogStore native, DraftStore drafts, StoreMutationSpy spy)
        : IImportOwnerReadback
    {
        public State Inspect() => new(native.InspectItems(), files.InspectFiles(), native.InspectAlbums());
        public Approval? InspectPendingReview() => drafts.ReadPending();
        public Mutation[] InspectMutations() => spy.Inspect();
    }

    /// <summary>Owns fixture file state and observes the actual write, copy and delete operations.</summary>
    private sealed class MediaFileStore(Action<Mutation> observe)
    {
        private sealed record StoredFile(AudioFile Metadata, byte[]? Bytes = null);

        private readonly Dictionary<string, StoredFile> files = new(StringComparer.Ordinal)
        {
            [CopySource] = new(new(CopySource, "First Light demo", "first-audio")),
            [DuplicateSource] = new(new(DuplicateSource, "Orbit", "orbit-other-copy")),
            [DuplicateTarget] = new(new(DuplicateTarget, "Orbit", "orbit-original")),
            [RetagTarget] = new(new(RetagTarget, "Northbound", "northbound-original")),
            [MoveSource] = new(new(MoveSource, "Ferry", "ferry-original")),
            [InPlaceSource] = new(new(InPlaceSource, "Unreleased Demo", "demo-original")),
            [SkipSource] = new(new(SkipSource, "Quiet", "quiet-original")),
            [ArchivePath] = NewFile(ArchivePath, "", [0x50, 0x4b, 0x00]),
            ["library/Private/untouched.flac"] = new(new("library/Private/untouched.flac", "Private", "unrelated-original")),
        };

        internal AudioFile Read(string path) => files[path].Metadata;
        internal byte[] ReadBytes(string path) => files[path].Bytes!.ToArray();
        internal AudioFile[] InspectFiles() => files.Values.Select(file => file.Metadata).ToArray();
        internal void RepairArchive(byte[] bytes) => WriteBytes(new(Guid.Empty, "archive.zip", ArchivePath), ArchivePath, "", bytes);

        internal void Copy(MutationOrigin origin, string source, string target)
        {
            var existing = files[source];
            Write(origin, target, existing with { Metadata = existing.Metadata with { Path = target } });
        }

        internal void WriteBytes(MutationOrigin origin, string path, string title, byte[] bytes) =>
            Write(origin, path, NewFile(path, title, bytes));

        internal void Remove(MutationOrigin origin, string path)
        {
            observe(new(origin.Approval, origin.Source, origin.Member, path, MutationKind.RemoveAudio));
            files.Remove(path);
        }

        private void Write(MutationOrigin origin, string path, StoredFile file)
        {
            observe(new(origin.Approval, origin.Source, origin.Member, path, MutationKind.PublishAudio));
            files[path] = file;
        }

        private static StoredFile NewFile(string path, string title, byte[] bytes) =>
            new(new(path, title, Convert.ToHexString(SHA256.HashData(bytes))), bytes.ToArray());
    }

    /// <summary>Owns native keys and rows and records each mutation at the backing item or album store.</summary>
    private sealed class NativeCatalogStore(Action<Mutation> observe)
    {
        private readonly Dictionary<long, CatalogItem> catalog = new()
        {
            [81] = new(81, DuplicateTarget, "Orbit", "Winter Signals", 45),
            [91] = new(91, RetagTarget, "Old Northbound", null),
        };
        private readonly Dictionary<long, CatalogAlbum> albums = new() { [45] = new(45, "Winter Signals", "Juniper") };
        private long nextItem = 100;
        private long nextAlbum = 50;

        internal CatalogItem[] InspectItems() => [.. catalog.Values];
        internal CatalogAlbum[] InspectAlbums() => [.. albums.Values];
        internal CatalogItem? Find(string path) => catalog.Values.FirstOrDefault(item => item.Path == path);
        internal long NextItemKey() => nextItem++;

        internal CatalogItem Insert(MutationOrigin origin, string path, string title, string? album, string artist)
        {
            CatalogAlbum? group = null;
            if (album is not null)
            {
                group = albums.Values.FirstOrDefault(row => row.Title == album && row.Artist == artist);
                if (group is null)
                {
                    group = new(nextAlbum++, album, artist);
                    WriteAlbum(origin, group);
                }
            }
            var item = new CatalogItem(NextItemKey(), path, title, album, group?.NativeKey);
            Upsert(origin, item.NativeKey, item);
            return item;
        }

        internal void Upsert(MutationOrigin origin, long previousKey, CatalogItem item)
        {
            if (previousKey != item.NativeKey)
                RemoveItem(origin, catalog[previousKey]);
            observe(new(origin.Approval, origin.Source, origin.Member, item.Path, MutationKind.WriteNativeItem, item.NativeKey, item.AlbumKey));
            catalog[item.NativeKey] = item;
        }

        internal void Remove(MutationOrigin origin, string path) => RemoveItem(origin, Find(path)!);

        private void RemoveItem(MutationOrigin origin, CatalogItem item)
        {
            observe(new(origin.Approval, origin.Source, origin.Member, item.Path, MutationKind.RemoveNativeItem, item.NativeKey, item.AlbumKey));
            catalog.Remove(item.NativeKey);
        }

        private void WriteAlbum(MutationOrigin origin, CatalogAlbum album)
        {
            observe(new(origin.Approval, origin.Source, "", album.Title, MutationKind.WriteNativeAlbum, NativeAlbumKey: album.NativeKey));
            albums[album.NativeKey] = album;
        }
    }

    /// <summary>Records incoming remote calls before independently returning provider-owned matches.</summary>
    private sealed class ProviderLookupOwner
    {
        private readonly List<Lookup> history = [];

        internal Lookup[] Inspect() => history.Select(call => call with { Inputs = [.. call.Inputs] }).ToArray();

        internal string[] FindMatches(Lookup incoming)
        {
            history.Add(incoming with { Inputs = [.. incoming.Inputs] });
            return incoming.ProviderId switch
            {
                AlbumProvider => [OriginalMatch, SelectedMatch],
                MusicBrainz => [MusicBrainzMatch],
                _ => []
            };
        }
    }
}
