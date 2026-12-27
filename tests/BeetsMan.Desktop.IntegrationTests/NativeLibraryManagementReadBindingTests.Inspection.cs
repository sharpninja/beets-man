using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    private static readonly Field[] SelectedFields =
    [
        new(EntityKind.Item, "id", false),
        new(EntityKind.Item, "title", true),
        new(EntityKind.Album, "album", true)
    ];

    /// <summary>Checks independently measured native counts, exact field capabilities and one scoped repair readback.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection and TEST-NATIVELIBRARY-001#ac-mock-then-bind compare the original approved recovery assertion with real worker receipts.</remarks>
    [Theory]
    [InlineData("ready")]
    [InlineData("invalid")]
    [InlineData("invalid-include")]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeLibraryInspection(string scenario)
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync();
        var ready = new Inspection(fixture.ExpectedOwner, await fixture.StockStatisticsAsync(), SelectedFields, null);
        var expected = ready;
        string? candidate = null;
        if (scenario != "ready")
        {
            var invalidInclude = scenario == "invalid-include";
            var data = invalidInclude ? fixture.ConfigurationFor(fixture.MissingInclude) : "directory: [unsupported-directory-shape]";
            await File.WriteAllTextAsync(fixture.Locations.ConfigurationPath, data, fixture.Token);
            candidate = fixture.Candidate;
            var subject = invalidInclude ? fixture.MissingInclude : fixture.Locations.ConfigurationPath;
            var code = invalidInclude ? "native-config-include-unavailable" : "native-effective-config-unavailable";
            expected = Failure(fixture, code, DiagnosticAction.ReviewConfiguration, subject);
        }

        var port = new StockReadPort(fixture);
        await VerifyInspectionAsync(expected, port, fixture.ProofLocations, candidate, ready,
            new(StockReadPort.Adapter, port.ReadOwner));
    }

    /// <summary>Verifies the selected installed adapter reports unavailability truthfully on both initial and retry attempts.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection proves unavailable native API readback remains absent despite an explicit same-owner retry.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeLibraryInspectionKeepsRuntimeFailureOnSameOwner()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync();
        var independentBeetsModule = StockFixture.StockModule();
        var ready = new Inspection(fixture.ExpectedOwner, await fixture.StockStatisticsAsync(), SelectedFields, null);
        await File.WriteAllBytesAsync(fixture.Locations.CatalogPath, [6, 1, 8, 0, 3], fixture.Token);
        var failure = Failure(fixture, "native-library-api-unavailable", DiagnosticAction.ReviewNativeOperation, independentBeetsModule);
        var port = new StockReadPort(fixture);
        await VerifyInspectionAsync(failure, port, fixture.ProofLocations, null, ready,
            new(StockReadPort.Adapter, port.ReadOwner), NativeWorkerStatus.Unavailable);
    }

    /// <summary>Rereads a formerly held native owner once the independent lock is released, without replacing its contents.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection retains the exact independently observed runtime resource and fresh readback on retry.</remarks>
    /// <remarks>2026-12-26: FR-NATIVELIBRARY-001#ac-inspection and TEST-NATIVELIBRARY-001#ac-mock-then-bind hold the stock read blocker only during the initial inspection. The blocker is released before the independent byte observations and explicit same-owner retry.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeLibraryInspectionRecoversAfterIndependentReadBlocker()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync();
        var ready = new Inspection(fixture.ExpectedOwner, await fixture.StockStatisticsAsync(), SelectedFields, null);
        var failure = Failure(fixture, "native-library-api-unavailable", DiagnosticAction.ReviewNativeOperation, StockFixture.StockModule());
        var port = new StockReadPort(fixture, blockInitialInspection: true);
        await VerifyInspectionAsync(failure, port, fixture.ProofLocations, null, ready,
            new(StockReadPort.Adapter, port.ReadOwner));
    }

    private static Inspection Failure(StockFixture fixture, string code, DiagnosticAction action, string subject) =>
        new(fixture.ExpectedOwner, null, [], new(code, action, string.Empty,
            new(fixture.ExpectedOwner, fixture.Locations.CatalogPath, fixture.Locations.ConfigurationPath,
                fixture.Locations.MusicRoot, subject, NativeWorkerOperation.Inspect)));

    private sealed partial class StockReadPort
    {
        internal const string Adapter = "BeetsMan.Desktop native beets";

        /// <summary>Reads the selected stock owner, using the fixture blocker only around the initial inspection when enabled.</summary>
        /// <remarks>2026-12-26: FR-NATIVELIBRARY-001#ac-inspection releases and stops the blocker even if the bound query or its assertions fail, keeping readback and retry separate.</remarks>
        public async Task<Inspection> InspectAsync(Owner owner)
        {
            Assert.Equal(fixture.ExpectedOwner, owner);
            // FR-NATIVELIBRARY-001#ac-inspection: exercise the actual read under lock while leaving the independent byte observations readable.
            using var blocker = blockInitialInspection ? await fixture.AcquireReadBlockerAsync() : null;
            try
            {
                var result = Accepted(await fixture.Routes.QueryAsync(new InspectNativeLibrary(fixture.Scope), fixture.Context, fixture.Token));
                VerifyMedia(result);
                return Displayed(result);
            }
            finally
            {
                if (blocker is not null)
                {
                    try { await fixture.ReleaseReadBlockerAsync(blocker); }
                    finally { await StockFixture.StopAsync(blocker); }
                }
            }
        }

        public async Task<RecoveryObservation> PreviewRecoveryAsync(RecoveryInput input)
        {
            var result = Accepted(await fixture.Routes.QueryAsync(
                new RetryNativeLibraryInspection(fixture.Scope, input.SelectedConfiguration), fixture.Context, fixture.Token));
            VerifyMedia(result);
            return new(input.Target, input.SelectedConfiguration, ObserveFile(input.SelectedConfiguration ?? input.Target.Subject),
                result.Statistics is null ? null : Displayed(result));
        }

        private void VerifyMedia(NativeLibraryInspectionResult result)
        {
            if (result.Statistics is null)
            {
                Assert.Null(result.Media);
                return;
            }
            var actualPaths = new[] { "Cedar/Arrival.flac", "Cedar/Atlantic.flac", "Juniper/Arrival.flac",
                "Juniper/Aurora.flac", "Birch/Larch.flac", "Night Arrival.flac" };
            var available = actualPaths.Count(path => File.Exists(Path.Combine(fixture.Locations.MusicRoot, path)));
            Assert.Equal(new NativeLibraryMediaAvailability(available, actualPaths.Length - available, 0), result.Media);
        }

        internal RecoveryReadback[] ReadOwner() => [.. fixture.Calls.Where(call => call.Request.Operation == NativeWorkerOperation.Inspect)
            .Select(call => new RecoveryReadback(new(fixture.ExpectedOwner, call.Request, Adapter), call.Reply.Status,
                call.Reply.Inspection is { } inspection ? FromWorker(inspection) : null))];

        private Inspection FromWorker(NativeCatalogInspection readback)
        {
            var stats = new Statistics(readback.Items.Length, readback.Albums.Length,
                readback.Items.Count(item => item.AlbumNativeKey is null), (int)readback.Items.Sum(item => item.DurationSeconds));
            // The retained assertion checks the approved fields independently from the presentation projection.
            Assert.All(readback.Items, item => Assert.Contains(item.Fields, field => field is { Name: "title", Kind: NativeFieldKind.Text }));
            Assert.All(readback.Albums, album => Assert.Contains(album.Fields, field => field is { Name: "album", Kind: NativeFieldKind.Text }));
            return new(fixture.ExpectedOwner, stats,
                [new(EntityKind.Item, "id", false), new(EntityKind.Item, "title", readback.Capabilities.CreateMetadataOnly),
                    new(EntityKind.Album, "album", readback.Capabilities.CreateMetadataOnly)], null);
        }

        private static Inspection Displayed(NativeLibraryInspectionResult value)
        {
            var owner = new Owner(value.Owner.LibraryId, value.Owner.LocalCatalogId, value.Owner.BindingRevision);
            var stats = value.Statistics is { } observed ? new Statistics(observed.Items, observed.Albums, observed.Singletons,
                (int)observed.Duration.TotalSeconds) : null;
            var capabilities = value.Fields.Where(field => field is { Kind: NativeEntityKind.Item, Name: "id" or "title" } or
                { Kind: NativeEntityKind.Album, Name: "album" }).Select(field => new Field(Kind(field.Kind), field.Name,
                    field.Disposition == NativeFieldDisposition.Editable)).ToArray();
            var diagnostic = value.Diagnostic is { } failure ? new Diagnostic(failure.Code,
                failure.Action == NativeInspectionAction.ReviewConfiguration ? DiagnosticAction.ReviewConfiguration : DiagnosticAction.ReviewNativeOperation,
                failure.Detail, new(owner, failure.Locations.CatalogPath, failure.Locations.ConfigurationPath, failure.Locations.MusicRoot,
                    failure.Subject, NativeWorkerOperation.Inspect)) : null;
            return new(owner, stats, capabilities, diagnostic);
        }
    }
}
