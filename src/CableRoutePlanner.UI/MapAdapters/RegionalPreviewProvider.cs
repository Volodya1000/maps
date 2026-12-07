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
    private Dictionary<GeoBounds, RasterFeature> _lastPage = [];
    private readonly object _publicationGate = new();
    private long _requestedPage;
    public IEnumerable<RasterFeature> PublishedFeatures => Volatile.Read(ref _lastPage).Values;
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
        IReadOnlyList<MapPreviewImage> images = await repository.QueryPreviewsAsync(new GeoBounds(west, south, east, north),
            CancellationToken.None).ConfigureAwait(false);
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
            Dictionary<GeoBounds, RasterFeature> previous = _lastPage;
            Dictionary<GeoBounds, RasterFeature> next = [];
            foreach (MapPreviewImage image in images)
            {
                RasterFeature feature = previous.TryGetValue(image.Bounds, out RasterFeature? known)
                    && known.Raster!.Data.AsSpan().SequenceEqual(image.Png) ? known : ToRaster(image, style);
                next[image.Bounds] = feature;
            }
            Volatile.Write(ref _lastPage, next);
            return next.Values;
        }
    }

    public static RasterFeature ToRaster(MapPreviewImage image, RasterStyle style)
    {
        Coordinate low = MapsuiMapAdapter.Project(new(image.Bounds.South, image.Bounds.West));
        Coordinate high = MapsuiMapAdapter.Project(new(image.Bounds.North, image.Bounds.East));
        return new RasterFeature(new MRaster(image.Png, new MRect(low.X, low.Y, high.X, high.Y))) { Styles = [style] };
    }
}
