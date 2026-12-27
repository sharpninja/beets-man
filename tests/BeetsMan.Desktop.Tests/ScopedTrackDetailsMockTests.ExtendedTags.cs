using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ScopedTrackDetailsMockTests
{
    /// <summary>Checks distinct tag owners and the verified writer's edit permissions from either entry point.</summary>
    /// <remarks>2026-12-27: Exercise FR-PLAYBACKPROFILE-001#ac-track-details and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind before binding the dialog.</remarks>
    [Theory]
    [InlineData("Library")]
    [InlineData("NowPlaying")]
    public void TrackDetailsShowsExtendedTagsWithSeparateOwners(string entry)
    {
        var shown = new TagObservation(entry,
            [new("title", "Catalog title", "Embedded title", true),
                new("composer", "Catalog composer", "Embedded composer", false),
                new("comments", "Catalog comment", null, false),
                new("tracktotal", null, "12", false)]);

        VerifyExtendedTags(entry, shown);
        Assert.ThrowsAny<XunitException>(() => VerifyExtendedTags(entry, shown with { Entry = "Other" }));
        Assert.ThrowsAny<XunitException>(() => VerifyExtendedTags(entry, shown with { Rows = [.. shown.Rows.Where(row => row.Key != "composer")] }));
        Assert.ThrowsAny<XunitException>(() => VerifyExtendedTags(entry, shown with
        {
            Rows = ChangeComposer(shown.Rows, row => row with { Embedded = row.Catalog })
        }));
        Assert.ThrowsAny<XunitException>(() => VerifyExtendedTags(entry, shown with
        {
            Rows = ChangeComposer(shown.Rows, row => row with { Editable = true })
        }));
    }

    private static void VerifyExtendedTags(string entry, TagObservation observed)
    {
        Assert.Equal(entry, observed.Entry);
        Assert.Contains(new TagRow("title", "Catalog title", "Embedded title", true), observed.Rows);
        Assert.Contains(new TagRow("composer", "Catalog composer", "Embedded composer", false), observed.Rows);
        Assert.Contains(new TagRow("comments", "Catalog comment", null, false), observed.Rows);
        Assert.Contains(new TagRow("tracktotal", null, "12", false), observed.Rows);
    }

    private static TagRow[] ChangeComposer(TagRow[] rows, Func<TagRow, TagRow> change) =>
        [.. rows.Select(row => row.Key == "composer" ? change(row) : row)];

    private sealed record TagObservation(string Entry, TagRow[] Rows);

    private sealed record TagRow(string Key, string? Catalog, string? Embedded, bool Editable);
}
