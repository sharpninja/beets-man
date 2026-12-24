using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeManagement;
using Xunit;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeUpdateWriteBindingTests
{
    /// <summary>Confirms that an altered approval or changed embedded source leaves both actual owners untouched by apply.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and ac-bulk-review keep the typed reviewed generation immutable.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task StaleFileAndWrongReviewHaveNoTagEffect()
    {
        using var fixture = new TagFixture();
        await fixture.SeedAsync();
        await fixture.CheckRejectedReadAsync();
    }

    private sealed partial class TagFixture
    {
        internal async Task CheckRejectedReadAsync()
        {
            var before = await StockStateAsync();
            var target = await TargetAsync(ReadTrack);
            var review = Accepted(await routes.SendAsync(new PreviewReadNativeFileTags(target, ["genre", "year"]),
                CommandContext(), Token));
            var wrongEdition = await routes.SendAsync(new ApplyNativeTagTransfer(review.ReviewId, review.Revision + 1),
                CommandContext(), Token);
            Assert.Equal("native-tag-effect-approval-stale",
                Assert.IsType<Outcome<NativeTagEffectReceipt>.Conflict>(wrongEdition).Code);
            AssertState(before, await StockStateAsync());

            files.WriteGenreAndYear(ReadPath, new("Independent File Change", 2026));
            var changedOutsideApp = await StockStateAsync();
            var stale = await routes.SendAsync(new ApplyNativeTagTransfer(review.ReviewId, review.Revision),
                CommandContext(), Token);
            Assert.Equal("native-tag-effect-file-changed", Assert.IsType<Outcome<NativeTagEffectReceipt>.Conflict>(stale).Code);
            AssertState(changedOutsideApp, await StockStateAsync());
        }

        private static void AssertState(NativeState expected, NativeState current)
        {
            Assert.Equal(expected.Rows, current.Rows);
            Assert.Equal(expected.Files, current.Files);
        }
    }
}
