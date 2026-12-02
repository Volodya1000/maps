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
    // At coarser scales the country overview already has comparable detail.
    public const double MaxResolution = 160;
    public string? CRS { get; set; } = "EPSG:3857";
    public MRect GetExtent() => extent;

    public async Task<IEnumerable<IFeature>> GetFeaturesAsync(FetchInfo fetchInfo)
    {
        if (fetchInfo.Resolution > MaxResolution)
        {
            return [];
        }
        MRect area = fetchInfo.Extent;
        (double west, double south) = SphericalMercator.ToLonLat(area.MinX, area.MinY);
        (double east, double north) = SphericalMercator.ToLonLat(area.MaxX, area.MaxY);
        IReadOnlyList<MapPreviewImage> images = await repository.QueryPreviewsAsync(new GeoBounds(west, south, east, north),
            CancellationToken.None).ConfigureAwait(false);
        // Adjacent viewport queries return many of the same PNGs as new byte
        // arrays. Preserve their MRaster identity and its decoded screen image.
        // Only the most recent response is retained by the provider.
        Dictionary<GeoBounds, RasterFeature> previous = Volatile.Read(ref _lastPage);
        Dictionary<GeoBounds, RasterFeature> next = [];
        RasterFeature[] features = new RasterFeature[images.Count];
        for (int i = 0; i < images.Count; i++)
        {
            MapPreviewImage image = images[i];
            RasterFeature feature = previous.TryGetValue(image.Bounds, out RasterFeature? known)
                && known.Raster!.Data.AsSpan().SequenceEqual(image.Png) ? known : ToRaster(image, style);
            next[image.Bounds] = feature;
            features[i] = feature;
        }
        Volatile.Write(ref _lastPage, next);
        return features;
    }

    public static RasterFeature ToRaster(MapPreviewImage image, RasterStyle style)
    {
        Coordinate low = MapsuiMapAdapter.Project(new(image.Bounds.South, image.Bounds.West));
        Coordinate high = MapsuiMapAdapter.Project(new(image.Bounds.North, image.Bounds.East));
        return new RasterFeature(new MRaster(image.Png, new MRect(low.X, low.Y, high.X, high.Y))) { Styles = [style] };
    }
}
