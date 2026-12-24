using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Drives separate catalog-edit, file-read, file-write and owner-refresh operations through a test-only owner.</summary>
/// <remarks>2026-12-12: NativeUpdateAndWriteRemainSeparate is the mock-first case for FR-NATIVELIBRARY-001#ac-native-update-write.</remarks>
public sealed class NativeUpdateWriteMockTests
{
    [Fact]
    public void NativeUpdateAndWriteRemainSeparate() => Verify(Exercise("good"), MockKeys);

    [Fact]
    public void NativeWriteTagsPreservesExactEmbeddedTitle()
    {
        var outcome = Exercise("good");
        var before = Assert.Single(outcome.Write.Before.Files, file => file.File == WritePath);
        var catalog = Assert.Single(outcome.Write.Before.Rows, row => row.Entity == WriteTrack);
        Assert.Equal("Ferry (original disc tag)", before.EmbeddedTitle);
        Assert.Equal("Ferry", catalog.Title);
        Verify(outcome, MockKeys);
    }

    [Fact]
    public void NativeWriteTagsRejectsOwnerThatReplacesTitle()
    {
        var valid = Exercise("good");
        var damaged = Exercise("write-overwrites-embedded-title");
        var goodFile = Assert.Single(valid.Write.Applied.Files, file => file.File == WritePath);
        var damagedFile = Assert.Single(damaged.Write.Applied.Files, file => file.File == WritePath);
        Assert.Equal("Ferry", damagedFile.EmbeddedTitle);
        Assert.Equal(goodFile, damagedFile with { EmbeddedTitle = goodFile.EmbeddedTitle, FileDigest = goodFile.FileDigest });
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(damaged, MockKeys));
        Assert.StartsWith("[write-embedded-title-preserved]", rejection.Message);
    }

    [Fact]
    public void NativeWriteTagsPreservesIndependentlyDecodedAudio()
    {
        var outcome = Exercise("good");
        var before = Assert.IsType<DecodedAudio>(outcome.Write.AudioBefore);
        var after = Assert.IsType<DecodedAudio>(outcome.Write.AudioAfter);
        var pinnedPcm = NativeUpdateWriteEncodedMedia.ExpectedPcm(NativeUpdateWriteEncodedMedia.Signal.Write);
        Assert.Equal((WritePath, 44_100, 1, 32, pinnedPcm), (before.File, before.SampleRate, before.Channels, before.Samples, before.PcmSha256));
        Assert.Equal(pinnedPcm, after.PcmSha256);
        Assert.NotEqual(before.FileDigest, after.FileDigest);
        Verify(outcome, MockKeys);
    }

    [Fact]
    public void NativeWriteTagsRejectsChangedDecodedAudioWithIdenticalEmbeddedMetadata()
    {
        var correct = Exercise("good");
        var damaged = Exercise("write-damages-audio");
        var expectedFile = Assert.Single(correct.Write.Applied.Files, file => file.File == WritePath);
        var damagedFile = Assert.Single(damaged.Write.Applied.Files, file => file.File == WritePath);
        var original = Assert.IsType<DecodedAudio>(damaged.Write.AudioBefore);
        var altered = Assert.IsType<DecodedAudio>(damaged.Write.AudioAfter);
        Assert.NotEqual(expectedFile.FileDigest, damagedFile.FileDigest);
        Assert.Equal(expectedFile, damagedFile with { FileDigest = expectedFile.FileDigest });
        Assert.Equal(original.PcmSha256, damagedFile.ReportedAudioDigest);
        Assert.Equal(NativeUpdateWriteEncodedMedia.ExpectedPcm(NativeUpdateWriteEncodedMedia.Signal.Changed), altered.PcmSha256);
        Assert.NotEqual(original.PcmSha256, altered.PcmSha256);
        Assert.StartsWith("[write-audio-preserved]", Assert.ThrowsAny<XunitException>(() => Verify(damaged, MockKeys)).Message);
    }

    private static Journey Exercise(string fault)
    {
        using var media = new NativeUpdateWriteEncodedMedia();
        var owner = new TagOwner(fault, media);
        return Observe(owner, MockKeys, media.DecodeFile);
    }

    [Theory]
    [InlineData("drop-album")]
    [InlineData("add-unselected-track")]
    [InlineData("write-during-preview")]
    [InlineData("read-to-file")]
    [InlineData("write-to-catalog")]
    [InlineData("write-damages-audio")]
    [InlineData("refresh-stale-catalog")]
    [InlineData("refresh-hides-missing")]
    [InlineData("refresh-deletes-missing")]
    [InlineData("refresh-writes-files")]
    [InlineData("readonly-field-approved")]
    [InlineData("unsupported-field-approved")]
    [InlineData("rejected-field-mutates-catalog")]
    [InlineData("catalog-overwrites-artist")]
    [InlineData("write-drops-embedded-comment")]
    public void NativeUpdateAndWriteRemainSeparateRejectsUnsafeObservedBehavior(string fault)
    {
        var outcome = Exercise(fault);
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(outcome, MockKeys));
        Assert.StartsWith($"[{ExpectedRejection(fault)}]", rejection.Message);
    }

    internal static string ExpectedRejection(string fault) => fault switch
    {
        "drop-album" or "add-unselected-track" => "review-targets",
        "write-during-preview" => "review-catalog-unchanged",
        "read-to-file" => "read-catalog-result",
        "write-to-catalog" => "write-file-result",
        "write-damages-audio" => "write-audio-preserved",
        "refresh-stale-catalog" => "refresh-external-tags",
        "refresh-hides-missing" => "refresh-missing-file",
        "refresh-deletes-missing" => "refresh-read-only-catalog",
        "refresh-writes-files" => "refresh-read-only-file",
        "readonly-field-approved" => "readonly-field-rejected",
        "unsupported-field-approved" => "unsupported-field-rejected",
        "rejected-field-mutates-catalog" => "rejected-field-no-effect",
        "catalog-overwrites-artist" => "catalog-unrelated-fields-preserved",
        "write-drops-embedded-comment" => "write-unrelated-embedded-fields-preserved",
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    /// <summary>Separately stores native catalog, physical tag bytes and loaded Library projection.</summary>
    private sealed class TagOwner : IUpdateJourneyPort
    {
        private static readonly OtherFields OpenWater = new("Aster and the Coast", "Open Water", "Aster and the Coast", 11, 1, "catalog booklet");
        private static readonly OtherFields Ferry = new("Mara Vale", "Sea Passage", "Mara Vale", 2, 1, "catalog note");
        private static readonly OtherFields Tide = Ferry with { Track = 3 };
        private static readonly OtherFields Private = new("Private Artist", "Private Album", "Private Artist", 7, 2, "unrelated");
        private readonly string fault;
        private readonly NativeUpdateWriteEncodedMedia files;
        private readonly Dictionary<Target, CatalogRow> catalog = new()
        {
            [AlbumKey] = new(AlbumKey, "Open Water", 1, new("Folk", 2018), null, OpenWater with { Track = 0 }),
            [ReadTrack] = new(ReadTrack, "First Light", 2, new("Folk", 2018), ReadPath, OpenWater),
            [WriteTrack] = new(WriteTrack, "Ferry", 3, new("House", 2019), WritePath, Ferry),
            [MissingTrack] = new(MissingTrack, "Tide", 4, new("Electronic", 2019), MissingPath, Tide),
            [OtherTrack] = new(OtherTrack, "Private", 5, new("Jazz", 1999), OtherPath, Private)
        };

        private readonly Dictionary<Guid, PreviewRow[]> reviews = [];
        private LibraryRow[]? cached;

        internal TagOwner(string fault, NativeUpdateWriteEncodedMedia files)
        {
            this.fault = fault;
            this.files = files;
            files.Seed(ReadPath, "First Light", new("Indie Folk", 2025), OpenWater with { Comment = "embedded only" },
                NativeUpdateWriteEncodedMedia.Signal.Read);
            files.Seed(WritePath, "Ferry (original disc tag)", new("Electro", 2019), Ferry with { Comment = "preserve embedded comment" },
                NativeUpdateWriteEncodedMedia.Signal.Write);
            files.Seed(MissingPath, "Tide", new("Electronic", 2019), Tide, NativeUpdateWriteEncodedMedia.Signal.Missing);
            files.Seed(OtherPath, "Private", new("Jazz", 1999), Private, NativeUpdateWriteEncodedMedia.Signal.Unrelated);
        }

        public NativeState Inspect() => new([.. catalog.Values], files.ReadTagSnapshots());

        public FieldCapability[] InspectFieldCapabilities(Target entity) =>
            [new(entity, "genre", FieldDisposition.Editable), new(entity, "year", FieldDisposition.Editable),
                new(entity, "path", FieldDisposition.ReadOnly)];

        public FieldProposal ProposeField(Target entity, string field, string value)
        {
            var disposition = InspectFieldCapabilities(entity).SingleOrDefault(item => item.Field == field)?.Disposition ??
                FieldDisposition.Unsupported;
            if (field == "path" && fault == "readonly-field-approved" ||
                disposition == FieldDisposition.Unsupported && fault == "unsupported-field-approved")
                return new(entity, field, FieldDisposition.Editable, Guid.NewGuid());
            if (field == "path" && fault == "rejected-field-mutates-catalog")
                catalog[entity] = catalog[entity] with { Title = value };
            return new(entity, field, disposition, null);
        }

        public (Guid Approval, PreviewRow[] Rows) Preview(Command command, (Target Entity, Tags? NewTags)[] chosen)
        {
            IEnumerable<(Target Entity, Tags? NewTags)> targets = chosen;
            if (command == Command.EditCatalogFields && fault == "drop-album") targets = targets.Where(item => item.Entity != AlbumKey);
            if (command == Command.EditCatalogFields && fault == "add-unselected-track") targets = targets.Append((OtherTrack, BulkTags));
            var rows = targets.Select(target => Propose(command, target.Entity, target.NewTags)).ToArray();
            var id = Guid.NewGuid();
            reviews.Add(id, rows);
            if (command == Command.EditCatalogFields && fault == "write-during-preview") ApplyField(rows[0]);
            return (id, rows);
        }

        private PreviewRow Propose(Command command, Target entity, Tags? requested)
        {
            var owner = catalog[entity];
            return command switch
            {
                Command.EditCatalogFields => new(entity, owner.File, owner.Revision, Owner.Catalog, owner.Tags,
                    requested ?? throw new InvalidOperationException("A field edit requires requested tags.")),
                Command.ReadFileTags => new(entity, owner.File, owner.Revision, Owner.Catalog, owner.Tags, files.ReadTags(owner.File!).Tags),
                Command.WriteFileTags => new(entity, owner.File, owner.Revision, Owner.File, files.ReadTags(owner.File!).Tags, owner.Tags),
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };
        }

        public void Apply(Guid approval)
        {
            foreach (var reviewed in reviews[approval])
            {
                if (reviewed.Entity == ReadTrack && fault == "read-to-file")
                {
                    files.WriteGenreAndYear(ReadPath, reviewed.Before);
                }
                else if (reviewed.Destination == Owner.File && fault != "write-to-catalog")
                {
                    var path = reviewed.Path!;
                    var title = fault == "write-overwrites-embedded-title" ? catalog[reviewed.Entity].Title : null;
                    var comment = fault == "write-drops-embedded-comment" ? "" : null;
                    files.WriteGenreAndYear(path, reviewed.After, title, comment);
                    if (fault == "write-damages-audio") files.ChangeAudioOnly(path);
                }
                else
                    ApplyField(reviewed);
            }
        }

        private void ApplyField(PreviewRow review)
        {
            var current = catalog[review.Entity];
            var fields = fault == "catalog-overwrites-artist" ? current.Other with { Artist = "wrong artist" } : current.Other;
            catalog[review.Entity] = current with { Tags = review.After, Revision = current.Revision + 1, Other = fields };
        }

        public void ExternalCatalogEdit(Target entity, string title, Tags tags)
        {
            var current = catalog[entity];
            catalog[entity] = current with { Title = title, Tags = tags, Revision = current.Revision + 1 };
        }

        public void ExternalFileRemoval(string file) => files.Remove(file);

        public LibraryRow[] ReadLibrary() => cached ??= ReadProjection();

        public LibraryRow[] Refresh()
        {
            if (fault == "refresh-stale-catalog") return ReadLibrary();
            if (fault == "refresh-deletes-missing") catalog.Remove(MissingTrack);
            if (fault == "refresh-writes-files") files.Remove(OtherPath);
            return cached = ReadProjection();
        }

        private LibraryRow[] ReadProjection() => catalog.Values.Select(row => new LibraryRow(row.Entity, row.Title, row.Tags,
            row.File is null ? null : fault == "refresh-hides-missing" || files.Exists(row.File))).ToArray();
    }
}
