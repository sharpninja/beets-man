using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

/// <summary>Checks native catalog fields, explicit tag directions and a fresh catalog/media observation.</summary>
/// <remarks>2026-12-12: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
internal static class NativeUpdateWriteAssertions
{
    internal enum Command { EditCatalogFields, ReadFileTags, WriteFileTags }
    internal enum Owner { Catalog, File }
    internal enum FieldDisposition { ReadOnly, Unsupported, Editable }
    internal sealed record Target(NativeEntityKind Kind, long Key);
    internal sealed record SelectedKeys(Target Album, Target Read, Target Write, Target Missing);
    internal sealed record Tags(string Genre, int Year);
    internal sealed record OtherFields(string Artist, string Album, string AlbumArtist, int Track, int Disc, string Comment);
    internal sealed record CatalogRow(Target Entity, string Title, long Revision, Tags Tags, string? File, OtherFields Other);
    internal sealed record AudioFile(string File, string EmbeddedTitle, Tags Tags, string FileDigest, string ReportedAudioDigest, OtherFields Other);
    internal sealed record DecodedAudio(string File, string FileDigest, int SampleRate, int Channels, int Samples, string PcmSha256);
    internal sealed record NativeState(CatalogRow[] Rows, AudioFile[] Files);
    internal sealed record PreviewRow(Target Entity, string? Path, long Revision, Owner Destination, Tags Before, Tags After);
    internal sealed record Effect(Command Command, PreviewRow[] Review, NativeState Before, NativeState Previewed, NativeState Applied,
        DecodedAudio? AudioBefore, DecodedAudio? AudioAfter);
    internal sealed record LibraryRow(Target Entity, string Title, Tags Tags, bool? FilePresent);
    internal sealed record Refresh(NativeState Before, NativeState After, LibraryRow[] Cached, LibraryRow[] BeforeRefresh, LibraryRow[] Refreshed);
    internal sealed record FieldCapability(Target Entity, string Field, FieldDisposition Disposition);
    internal sealed record FieldProposal(Target Entity, string Field, FieldDisposition Disposition, Guid? Approval);
    internal sealed record RestrictedFields(NativeState Before, FieldCapability[] Capabilities, FieldProposal ReadOnly,
        FieldProposal Unsupported, NativeState After);
    internal sealed record Journey(RestrictedFields Restricted, Effect Catalog, Effect Read, Effect Write, Refresh Refresh);

    // The shared driver is usable by both mock and production catalog, edit and external-observation adapters.
    internal interface IUpdateJourneyPort
    {
        NativeState Inspect();
        FieldCapability[] InspectFieldCapabilities(Target entity);
        FieldProposal ProposeField(Target entity, string field, string value);
        (Guid Approval, PreviewRow[] Rows) Preview(Command command, (Target Entity, Tags? NewTags)[] chosen);
        void Apply(Guid approval);
        LibraryRow[] ReadLibrary();
        void ExternalCatalogEdit(Target entity, string title, Tags tags);
        void ExternalFileRemoval(string path);
        LibraryRow[] Refresh();
    }

    internal static Journey Observe(IUpdateJourneyPort port, SelectedKeys keys, Func<string, DecodedAudio> readDecodedAudio)
    {
        var beforeRestricted = port.Inspect();
        var capabilities = port.InspectFieldCapabilities(keys.Write);
        var readOnly = port.ProposeField(keys.Write, "path", "library/unauthorized-relocation.flac");
        var unsupported = port.ProposeField(keys.Write, "unknown-field-for-fixture", "not a supported field");
        var restricted = new RestrictedFields(beforeRestricted, capabilities, readOnly, unsupported, port.Inspect());
        var fields = Apply(Command.EditCatalogFields, [(keys.Album, AlbumTags), (keys.Write, BulkTags), (keys.Missing, BulkTags)]);
        var read = Apply(Command.ReadFileTags, [(keys.Read, null)]);
        var write = Apply(Command.WriteFileTags, [(keys.Write, null)]);
        var cached = port.ReadLibrary();
        port.ExternalCatalogEdit(keys.Read, "Externally revised title", ExternalTags);
        port.ExternalFileRemoval(MissingPath);
        var beforeRefresh = port.ReadLibrary();
        var before = port.Inspect();
        var refreshed = port.Refresh();
        return new(restricted, fields, read, write, new(before, port.Inspect(), cached, beforeRefresh, refreshed));

        Effect Apply(Command command, (Target Entity, Tags? NewTags)[] chosen)
        {
            var initial = port.Inspect();
            var targetPath = command == Command.WriteFileTags ? Find(initial, keys.Write).File : null;
            var beforeAudio = targetPath is null ? null : readDecodedAudio(targetPath);
            var (review, rows) = port.Preview(command, chosen);
            var previewed = port.Inspect();
            port.Apply(review);
            var afterAudio = targetPath is null ? null : readDecodedAudio(targetPath);
            return new(command, rows, initial, previewed, port.Inspect(), beforeAudio, afterAudio);
        }
    }

    internal static void Verify(Journey observed, SelectedKeys keys)
    {
        Check("field-capabilities", () =>
        {
            Assert.Contains(new FieldCapability(keys.Write, "genre", FieldDisposition.Editable), observed.Restricted.Capabilities);
            Assert.Contains(new FieldCapability(keys.Write, "year", FieldDisposition.Editable), observed.Restricted.Capabilities);
            Assert.Contains(new FieldCapability(keys.Write, "path", FieldDisposition.ReadOnly), observed.Restricted.Capabilities);
            Assert.DoesNotContain(observed.Restricted.Capabilities, field => field.Field == "unknown-field-for-fixture"
                && field.Disposition == FieldDisposition.Editable);
        });
        Check("readonly-field-rejected", () =>
            Assert.Equal(new(keys.Write, "path", FieldDisposition.ReadOnly, null), observed.Restricted.ReadOnly));
        Check("unsupported-field-rejected", () =>
            Assert.Equal(new(keys.Write, "unknown-field-for-fixture", FieldDisposition.Unsupported, null), observed.Restricted.Unsupported));
        Check("rejected-field-no-effect", () =>
        {
            Assert.Equal(observed.Restricted.Before.Rows, observed.Restricted.After.Rows);
            Assert.Equal(observed.Restricted.Before.Files, observed.Restricted.After.Files);
        });
        VerifyCatalogEdits(observed.Catalog, keys);
        VerifyReadFileTags(observed.Read, keys);
        VerifyWriteFileTags(observed.Write, keys);
        VerifyRefresh(observed.Refresh, keys);
    }

    internal static readonly Target AlbumKey = new(NativeEntityKind.Album, 41);
    internal static readonly Target ReadTrack = new(NativeEntityKind.Item, 71);
    internal static readonly Target WriteTrack = new(NativeEntityKind.Item, 72);
    internal static readonly Target MissingTrack = new(NativeEntityKind.Item, 73);
    internal static readonly Target OtherTrack = new(NativeEntityKind.Item, 90);
    internal static readonly SelectedKeys MockKeys = new(AlbumKey, ReadTrack, WriteTrack, MissingTrack);
    internal static readonly Tags BulkTags = new("Ambient", 2020);
    internal static readonly Tags AlbumTags = new("Indie Folk", 2025);
    internal static readonly Tags ExternalTags = new("Owner Change", 2026);
    internal const string ReadPath = "library/Aster/Open Water/11 First Light.flac";
    internal const string WritePath = "library/Mara/Sea Passage/02 Ferry.flac";
    internal const string MissingPath = "library/Mara/Sea Passage/03 Tide.flac";
    internal const string OtherPath = "library/Private/other.flac";

    internal static void VerifyCatalogEdits(Effect effect, SelectedKeys keys)
    {
        Assert.Equal(Command.EditCatalogFields, effect.Command);
        VerifyReview(effect, Owner.Catalog, keys.Album, keys.Write, keys.Missing);
        Assert.Equal([AlbumTags, BulkTags, BulkTags], effect.Review.Select(row => row.After));
        Assert.Equal(AlbumTags, Find(effect.Applied, keys.Album).Tags);
        Assert.Equal(BulkTags, Find(effect.Applied, keys.Write).Tags);
        Assert.Equal(BulkTags, Find(effect.Applied, keys.Missing).Tags);
        VerifyCatalogEffects(effect, keys.Album, keys.Write, keys.Missing);
        Assert.Equal(effect.Before.Files, effect.Applied.Files);
    }

    internal static void VerifyReadFileTags(Effect effect, SelectedKeys keys)
    {
        Assert.Equal(Command.ReadFileTags, effect.Command);
        VerifyReview(effect, Owner.Catalog, keys.Read);
        var originalFile = File(effect.Before, ReadPath);
        Assert.Equal(new Tags("Indie Folk", 2025), originalFile.Tags);
        Assert.Equal(originalFile.Tags, Assert.Single(effect.Review).After);
        Check("read-catalog-result", () => Assert.Equal(originalFile.Tags, Find(effect.Applied, keys.Read).Tags));
        VerifyCatalogEffects(effect, keys.Read);
        Assert.Equal(effect.Before.Files, effect.Applied.Files);
    }

    internal static void VerifyWriteFileTags(Effect effect, SelectedKeys keys)
    {
        Assert.Equal(Command.WriteFileTags, effect.Command);
        VerifyReview(effect, Owner.File, keys.Write);
        var originalFile = File(effect.Before, WritePath);
        var updatedFile = File(effect.Applied, WritePath);
        var tags = Find(effect.Before, keys.Write).Tags;
        Assert.Equal(BulkTags, tags);
        Assert.Equal(tags, Assert.Single(effect.Review).After);
        Check("write-file-result", () => Assert.Equal(tags, updatedFile.Tags));
        Check("write-audio-observed", () =>
        {
            var before = Assert.IsType<DecodedAudio>(effect.AudioBefore);
            var after = Assert.IsType<DecodedAudio>(effect.AudioAfter);
            Assert.Equal((originalFile.File, originalFile.FileDigest), (before.File, before.FileDigest));
            Assert.Equal((updatedFile.File, updatedFile.FileDigest), (after.File, after.FileDigest));
            Assert.True(before.Samples > 0 && before.Channels > 0 && before.SampleRate > 0);
        });
        Check("write-audio-preserved", () => Assert.Equal(effect.AudioBefore! with { FileDigest = updatedFile.FileDigest }, effect.AudioAfter));
        Check("write-unrelated-embedded-fields-preserved", () => Assert.Equal(originalFile.Other, updatedFile.Other));
        Check("write-embedded-title-preserved", () => Assert.Equal(originalFile.EmbeddedTitle, updatedFile.EmbeddedTitle));
        Assert.NotEqual(originalFile.FileDigest, updatedFile.FileDigest);
        Assert.Equal(effect.Before.Rows, effect.Applied.Rows);
        Assert.Equal(effect.Before.Files.Where(file => file.File != WritePath), effect.Applied.Files.Where(file => file.File != WritePath));
    }

    internal static void VerifyRefresh(Refresh observation, SelectedKeys keys)
    {
        Check("refresh-read-only-catalog", () => Assert.Equal(observation.Before.Rows, observation.After.Rows));
        Check("refresh-read-only-file", () => Assert.Equal(observation.Before.Files, observation.After.Files));
        Assert.Equal(observation.Cached, observation.BeforeRefresh);
        var previous = Assert.Single(observation.Cached, row => row.Entity == keys.Read);
        var external = Assert.Single(observation.Refreshed, row => row.Entity == keys.Read);
        var missing = Assert.Single(observation.Refreshed, row => row.Entity == keys.Missing);
        Assert.NotEqual(ExternalTags, previous.Tags);
        Assert.Equal(ExternalTags, Find(observation.Before, keys.Read).Tags);
        Assert.Equal("Externally revised title", Find(observation.Before, keys.Read).Title);
        Check("refresh-external-tags", () =>
        {
            Assert.Equal(ExternalTags, external.Tags);
            Assert.Equal("Externally revised title", external.Title);
        });
        Assert.True(Assert.Single(observation.Cached, row => row.Entity == keys.Missing).FilePresent);
        Check("refresh-missing-file", () => Assert.False(missing.FilePresent));
        Assert.DoesNotContain(observation.Before.Files, file => file.File == MissingPath);
        Assert.Equal(BulkTags, Find(observation.Before, keys.Missing).Tags);
        Assert.Equal(observation.Cached.Select(row => row.Entity), observation.Refreshed.Select(row => row.Entity));
        Assert.Equal(observation.Cached.Where(row => row.Entity != keys.Read && row.Entity != keys.Missing),
            observation.Refreshed.Where(row => row.Entity != keys.Read && row.Entity != keys.Missing));
    }

    private static void VerifyReview(Effect effect, Owner owner, params Target[] targets)
    {
        Check("review-catalog-unchanged", () => Assert.Equal(effect.Before.Rows, effect.Previewed.Rows));
        Assert.Equal(effect.Before.Files, effect.Previewed.Files);
        Check("review-targets", () => Assert.Equal(targets, effect.Review.Select(row => row.Entity)));
        foreach (var row in effect.Review)
        {
            var catalog = Find(effect.Before, row.Entity);
            Assert.Equal((catalog.File, catalog.Revision, owner), (row.Path, row.Revision, row.Destination));
            Assert.Equal(owner == Owner.File ? File(effect.Before, catalog.File!).Tags : catalog.Tags, row.Before);
            Assert.NotEqual(row.Before, row.After);
        }
    }

    private static void VerifyCatalogEffects(Effect effect, params Target[] edited)
    {
        Assert.Equal(effect.Before.Rows.Select(item => item.Entity), effect.Applied.Rows.Select(item => item.Entity));
        foreach (var original in effect.Before.Rows)
        {
            var current = Find(effect.Applied, original.Entity);
            if (!edited.Contains(original.Entity))
                Assert.Equal(original, current);
            else
            {
                Assert.True(current.Revision > original.Revision);
                Check("catalog-unrelated-fields-preserved", () =>
                    Assert.Equal(original with { Revision = current.Revision, Tags = current.Tags }, current));
            }
        }
    }

    private static CatalogRow Find(NativeState state, Target key) => Assert.Single(state.Rows, item => item.Entity == key);
    private static AudioFile File(NativeState state, string path) => Assert.Single(state.Files, file => file.File == path);

    private static void Check(string reason, Action verify)
    {
        try { verify(); }
        catch (XunitException failure) { throw new XunitException($"[{reason}] {failure.Message}", failure); }
    }
}
