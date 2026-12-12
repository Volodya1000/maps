using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Providers;
using Mapsui.Styles;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.UI.MapAdapters;

internal sealed class RegionalPreviewProvider(IMapPreviewRepository repository, MRect extent, RasterStyle style) : IProvider
{
    private sealed record Preview(RasterFeature Base, RasterFeature? Canopy);
    private Dictionary<GeoBounds, Preview> _lastPage = [];
    private readonly object _publicationGate = new();
    private long _requestedPage;
    public IEnumerable<RasterFeature> PublishedFeatures(bool canopy) =>
        Volatile.Read(ref _lastPage).Values.Select(page => canopy ? page.Canopy ?? page.Base : page.Base);

    // At coarser scales the country overview already has comparable detail.
    public const double MaxResolution = 160;
    public string? CRS { get; set; } = "EPSG:3857";
    public MRect GetExtent() => extent;

    public void ClearCache()
    {
        Interlocked.Increment(ref _requestedPage);
        lock (_publicationGate)
        {
            Volatile.Write(ref _lastPage, []);
        }
    }


    public async Task<IEnumerable<IFeature>> GetFeaturesAsync(FetchInfo fetchInfo)
    {
        if (fetchInfo.Resolution > MaxResolution)
        {
            return [];
        }
        long request = Interlocked.Increment(ref _requestedPage);
        MRect area = fetchInfo.Extent;
        (double west, double south) = SphericalMercator.ToLonLat(area.MinX, area.MinY);
        (double east, double north) = SphericalMercator.ToLonLat(area.MaxX, area.MaxY);
        GeoBounds bounds = new(west, south, east, north);
        Dictionary<GeoBounds, Preview> published = Volatile.Read(ref _lastPage);
        if (published.Any(pair => pair.Value.Canopy is not null && pair.Key.Contains(bounds)))
        {
            return published.Values.Select(page => page.Base);
        }
        IReadOnlyList<MapPreviewImage> images = await repository.QueryPreviewsAsync(bounds, CancellationToken.None).ConfigureAwait(false);
        lock (_publicationGate)
        {
            // An older completion must not overwrite the page for a newer view.
            if (request != Volatile.Read(ref _requestedPage))
            {
                return [];
            }
            // Publish a complete immutable page. Mapsui 4.1.9's Layer cache is
            // cleared and populated separately by its background fetch workers.
            // Rendering that cache can observe mixed or duplicate responses.
            Dictionary<GeoBounds, Preview> previous = _lastPage;
            Dictionary<GeoBounds, Preview> next = [];
            foreach (MapPreviewImage image in images)
            {
                previous.TryGetValue(image.Bounds, out Preview? known);
                next[image.Bounds] = new(Reuse(known?.Base, image.Png),
                    image.CanopyPng is { } png ? Reuse(known?.Canopy, png) : null);

                RasterFeature Reuse(RasterFeature? prior, byte[] bytes) =>
                    prior is not null && prior.Raster!.Data.AsSpan().SequenceEqual(bytes)
                        ? prior : ToRaster(image.Bounds, bytes, style);
            }
            Volatile.Write(ref _lastPage, next);
            return next.Values.Select(page => page.Base);
        }
    }

    public static RasterFeature ToRaster(GeoBounds bounds, byte[] png, RasterStyle style)
    {
        Coordinate low = MapsuiMapAdapter.Project(new(bounds.South, bounds.West));
        Coordinate high = MapsuiMapAdapter.Project(new(bounds.North, bounds.East));
        return new RasterFeature(new MRaster(png, new MRect(low.X, low.Y, high.X, high.Y))) { Styles = [style] };
    }
}
