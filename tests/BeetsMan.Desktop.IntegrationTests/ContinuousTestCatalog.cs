using System.Collections.Immutable;
using System.Collections.Concurrent;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Projects existing screen fixtures through the production continuous range and selection index.</summary>
/// <remarks>2026-12-04: Keep older screen fixtures available when their UI now uses the TEST-MUSICGRID-001 entry points.</remarks>
internal sealed class ContinuousTestCatalog(IQueryHandler<BrowseCatalog, CatalogPage> fixture, Action<ResolveMusicGridSelection>? observeSelection) :
    IQueryHandler<OpenMusicGrid, MusicGridResult>, IQueryHandler<ReadMusicGridRange, MusicGridRange>,
    IQueryHandler<ResolveMusicGridSelection, MusicGridSelection>
{
    private readonly MusicGridCatalogIndex index = new();
    private readonly ConcurrentDictionary<Guid, MusicGridCatalogRevision> revisions = new();
    private readonly Guid catalog = Guid.NewGuid();
    private readonly ConcurrentDictionary<Guid, TrackAvailability> availability = new();

    internal static RequestDispatcher.Builder Register(RequestDispatcher.Builder builder, IQueryHandler<BrowseCatalog, CatalogPage> fixture,
        Action<ResolveMusicGridSelection>? observeSelection = null)
    {
        var routes = new ContinuousTestCatalog(fixture, observeSelection);
        return builder.RegisterQuery<BrowseCatalog, CatalogPage>(fixture)
            .RegisterQuery<OpenMusicGrid, MusicGridResult>(routes)
            .RegisterQuery<ReadMusicGridRange, MusicGridRange>(routes)
            .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(routes);
    }

    public async Task<Outcome<MusicGridResult>> HandleAsync(OpenMusicGrid request, RequestContext context, CancellationToken token)
    {
        var attempt = index.BeginOpen(request.SurfaceId, context.OriginInstanceId);
        var response = await fixture.HandleAsync(new(request.Category, request.Filter, request.Sort), context, token);
        return response switch
        {
            Outcome<CatalogPage>.Success success => Open(success.Value),
            Outcome<CatalogPage>.DependencyFailure failure => new Outcome<MusicGridResult>.DependencyFailure(failure.Code, failure.Retryable),
            Outcome<CatalogPage>.Invalid invalid => new Outcome<MusicGridResult>.Invalid(invalid.Issues),
            Outcome<CatalogPage>.Conflict conflict => new Outcome<MusicGridResult>.Conflict(conflict.Code, conflict.ActualRevision),
            _ => new Outcome<MusicGridResult>.Cancelled()
        };

        Outcome<MusicGridResult> Open(CatalogPage page)
        {
            token.ThrowIfCancellationRequested();
            var revision = new MusicGridCatalogRevision(catalog, page.Revision, null, 0);
            var groups = ImmutableArray.CreateBuilder<MusicGridGroup>();
            if (request.Sort.Grouping != CatalogGrouping.None)
            {
                var start = 0;
                foreach (var group in page.Rows.GroupBy(row => GroupLabel(row, request.Sort.Grouping), StringComparer.OrdinalIgnoreCase))
                {
                    var count = group.Count();
                    groups.Add(new(groups.Count, group.Key, start, count));
                    start += count;
                }
            }
            foreach (var row in page.Rows)
                availability[row.Id] = row.Availability;
            var rows = page.Rows.Select(row => new IndexedMusicGridRow(new(new(row.Id, row.PlaylistEntryId), row), true, null)).ToImmutableArray();
            var result = index.Open(request, context.OriginInstanceId, attempt, revision, page.IsOffline, rows, groups.ToImmutable(), Availability, token);
            if (result is Outcome<MusicGridResult>.Success)
                revisions[request.SurfaceId] = revision;
            return result;
        }
    }

    public Task<Outcome<MusicGridRange>> HandleAsync(ReadMusicGridRange request, RequestContext context, CancellationToken token) =>
        Task.FromResult(index.Read(request, context.OriginInstanceId, Revision(request.SurfaceId), Availability, token));

    public Task<Outcome<MusicGridSelection>> HandleAsync(ResolveMusicGridSelection request, RequestContext context, CancellationToken token)
    {
        observeSelection?.Invoke(request);
        return Task.FromResult(index.Resolve(request, context.OriginInstanceId, Revision(request.SurfaceId), Availability, token));
    }

    private MusicGridCatalogRevision Revision(Guid surface) => revisions.GetValueOrDefault(surface) ?? new(catalog, 0, null, 0);
    private TrackAvailability Availability(Guid id, string? _) => availability.GetValueOrDefault(id);

    private static string GroupLabel(CatalogRow row, CatalogGrouping grouping)
    {
        var value = grouping switch
        {
            CatalogGrouping.Artist => row.Artist,
            CatalogGrouping.Album => row.Album,
            CatalogGrouping.Genre => row.Genre,
            CatalogGrouping.Year => row.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };
        return string.IsNullOrWhiteSpace(value) ? "Unknown" : value.Trim();
    }
}
