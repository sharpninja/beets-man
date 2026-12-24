using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeUpdateWriteBindingTests
{
    /// <summary>Executes the original catalog-only, file-to-catalog, catalog-to-file and explicit refresh journey against both real owners.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001#ac-mock-then-bind preserve the original native and decoded-media assertions.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeUpdateAndWriteRemainSeparate()
    {
        using var fixture = new TagFixture();
        await fixture.SeedAsync();
        var observed = await Task.Run(() => Observe(fixture, MockKeys, fixture.Decode), fixture.Token);
        Verify(observed, MockKeys);
    }

    private sealed partial class TagFixture : IUpdateJourneyPort
    {
        private readonly Dictionary<Guid, NativeTagEffectReview> opened = [];
        private LibraryRow[]? previousLibrary;

        public NativeState Inspect() => Wait(StockStateAsync);

        public FieldCapability[] InspectFieldCapabilities(Target entity) => Wait(async () =>
        {
            var result = Accepted(await routes.QueryAsync(new InspectNativeLibrary(NativeCatalogScope.FromBinding(binding)), caller, Token));
            return result.Fields.Where(field => field.Kind == entity.Kind).Select(field => new FieldCapability(entity, field.Name,
                (FieldDisposition)field.Disposition)).ToArray();
        });

        public FieldProposal ProposeField(Target entity, string field, string value) => Wait(async () =>
        {
            var target = await TargetAsync(entity);
            var result = await routes.SendAsync(new PreviewEditNativeCatalogFields([new(target,
                [new(field, NativeFieldKind.Text, value)])]), CommandContext(), Token);
            Assert.IsType<Outcome<NativeTagEffectReview>.Invalid>(result);
            var disposition = InspectFieldCapabilities(entity).SingleOrDefault(candidate => candidate.Field == field)?.Disposition
                ?? FieldDisposition.Unsupported;
            return new FieldProposal(entity, field, disposition, null);
        });

        public (Guid Approval, PreviewRow[] Rows) Preview(Command command, (Target Entity, Tags? NewTags)[] chosen) => Wait(async () =>
        {
            var context = CommandContext();
            var selected = new List<NativeCatalogTagTarget>(chosen.Length);
            foreach (var item in chosen)
                selected.Add(await TargetAsync(item.Entity));
            var review = command switch
            {
                Command.EditCatalogFields => Accepted(await routes.SendAsync(new PreviewEditNativeCatalogFields(
                    [.. selected.Select((target, index) => new NativeCatalogTagEdit(target, Requested(chosen[index].NewTags!)))]), context, Token)),
                Command.ReadFileTags => Accepted(await routes.SendAsync(new PreviewReadNativeFileTags(Assert.Single(selected),
                    ["genre", "year"]), context, Token)),
                Command.WriteFileTags => Accepted(await routes.SendAsync(new PreviewWriteNativeFileTags(Assert.Single(selected),
                    ["genre", "year"]), context, Token)),
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };
            opened.Add(review.ReviewId, review);
            var destination = review.Direction == NativeTagEffectDirection.CatalogToFile ? Owner.File : Owner.Catalog;
            var rows = review.Targets.Select(effect => new PreviewRow(new(effect.Entity.Before.Kind, effect.Entity.Before.NativeKey),
                effect.Entity.Before.RelativeAudioPath, effect.Entity.Revision, destination,
                ObservedTags(effect.Entity.Fields.Select(field => field.Before!)), ObservedTags(effect.Entity.Fields.Select(field => field.Proposed))))
                .ToArray();
            return (review.ReviewId, rows);
        });

        public void Apply(Guid approval) => Wait(async () =>
        {
            var review = opened[approval];
            var context = CommandContext();
            var command = new ApplyNativeTagTransfer(approval, review.Revision);
            var result = Accepted(await routes.SendAsync(command, context, Token));
            Assert.Equal(NativeTagEffectStatus.Applied, result.Status);
            Assert.Equal(context.OperationId, result.OperationId);
            Assert.Equal(approval, result.Review.ReviewId);
            if (review.Direction == NativeTagEffectDirection.CatalogToFile)
            {
                Assert.Null(result.CatalogResult);
                Assert.NotNull(result.FileResult);
            }
            else
            {
                Assert.Null(result.FileResult);
                var catalogReceipt = Assert.IsType<NativeMaintenanceWorkerReadback>(result.CatalogResult);
                Assert.Equal(context.OperationId, catalogReceipt.OwningOperationId);
                Assert.Equal(review.Targets.Length, catalogReceipt.CatalogEffects.Length);
                await RefreshActiveAsync();
            }
            var prior = await StockStateAsync();
            var replay = Accepted(await routes.SendAsync(command, context, Token));
            Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(replay));
            var after = await StockStateAsync();
            Assert.Equal(prior.Rows, after.Rows);
            Assert.Equal(prior.Files, after.Files);
            return true;
        });

        public LibraryRow[] ReadLibrary() => previousLibrary ??= Wait(SnapshotGridAsync);

        public void ExternalCatalogEdit(Target entity, string title, Tags tags) =>
            Wait(async () => { await EditStockTrackAsync(entity, title, tags); return true; });

        public void ExternalFileRemoval(string path) => files.Remove(path);

        public LibraryRow[] Refresh() => Wait(async () =>
        {
            await RefreshActiveAsync();
            previousLibrary = await SnapshotGridAsync();
            return previousLibrary;
        });

        private async Task<NativeCatalogTagTarget> TargetAsync(Target entity)
        {
            var mapping = Assert.IsType<NativeEntityKey>(Accepted(await ((INativeLibraryBindingStore)store!)
                .ReadNativeEntityKeyAsync(library, catalog, entity.Kind, ids[entity], Token)));
            return new(NativeCatalogScope.FromBinding(binding), entity.Kind, mapping.StableEntityId, mapping.LastObservedRevision);
        }

        private async Task RefreshActiveAsync()
        {
            var refresh = new RefreshNativeLibraryCatalog { ExpectedOwner = NativeCatalogScope.FromBinding(binding) };
            var result = Accepted(await routes.SendAsync(refresh, CommandContext(), Token));
            Assert.True(result.Active);
        }

        private async Task<LibraryRow[]> SnapshotGridAsync()
        {
            var result = new List<LibraryRow>();
            var keyed = ids.ToDictionary(item => item.Value, item => item.Key);
            foreach (var category in new[] { CatalogCategory.Albums, CatalogCategory.Tracks })
            {
                var surface = Guid.NewGuid();
                var openedGrid = Accepted(await routes.QueryAsync(new OpenMusicGrid(surface, category, new(),
                    new(CatalogSortKey.Title)), caller, Token));
                var full = Accepted(await routes.QueryAsync(new ReadMusicGridRange(surface, openedGrid.ResultId, 0, openedGrid.Count),
                    caller, Token));
                foreach (var row in full.Rows)
                {
                    var record = row.Record;
                    var entity = keyed[row.Key.CatalogId];
                    var available = entity.Kind == NativeEntityKind.Item ? record.Availability == TrackAvailability.Downloaded : (bool?)null;
                    result.Add(new(entity, record.Title, new(record.Genre ?? string.Empty, record.Year ?? 0), available));
                }
            }
            return [.. result.OrderBy(row => row.Entity.Kind == NativeEntityKind.Item).ThenBy(row => row.Entity.Key)];
        }

        private CommandContext CommandContext() => new(caller, Guid.NewGuid());

        private static ImmutableArray<NativeField> Requested(Tags tags) =>
            [new("genre", NativeFieldKind.Text, tags.Genre), new("year", NativeFieldKind.Integer, tags.Year.ToString(CultureInfo.InvariantCulture))];

        private static Tags ObservedTags(IEnumerable<NativeField> fields)
        {
            var values = fields.ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
            return new(values["genre"]!, int.Parse(values["year"]!, NumberStyles.None, CultureInfo.InvariantCulture));
        }

        private T Wait<T>(Func<Task<T>> action) => Task.Run(action, Token).GetAwaiter().GetResult();
    }
}
