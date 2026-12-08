using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Providers;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.UI.MapAdapters;

internal sealed class MapAnnotationFeatureProvider(IGeodataRepository geodata) : IProvider
{
    public string? CRS { get; set; } = "EPSG:3857";

    public MRect GetExtent()
    {
        Coordinate bottomLeft = MapsuiMapAdapter.Project(
            new GeoCoordinate(geodata.Info.Bounds.South, geodata.Info.Bounds.West));
        Coordinate topRight = MapsuiMapAdapter.Project(
            new GeoCoordinate(geodata.Info.Bounds.North, geodata.Info.Bounds.East));
        return new MRect(bottomLeft.X, bottomLeft.Y, topRight.X, topRight.Y);
    }

    public async Task<IEnumerable<IFeature>> GetFeaturesAsync(FetchInfo fetchInfo)
    {
        DataPackageInfo package = geodata.Info;
        MRect extent = fetchInfo.Extent;
        (double west, double south) = SphericalMercator.ToLonLat(extent.MinX, extent.MinY);
        (double east, double north) = SphericalMercator.ToLonLat(extent.MaxX, extent.MaxY);
        GeoBounds bounds = new(west, south, east, north);
        MRect mapExtent = fetchInfo.Resolution <= CityMapAnnotations.StreetLabelMaxResolution
            ? CityMapAnnotations.StreetFetchExtent(extent, fetchInfo.Resolution) : extent;
        (double mapWest, double mapSouth) = SphericalMercator.ToLonLat(mapExtent.MinX, mapExtent.MinY);
        (double mapEast, double mapNorth) = SphericalMercator.ToLonLat(mapExtent.MaxX, mapExtent.MaxY);
        GeoBounds mapBounds = new(mapWest, mapSouth, mapEast, mapNorth);
        IReadOnlyList<MapFeature> features = fetchInfo.Resolution > MapsuiStyleFactory.CrossingSymbolMaxResolution
            ? await geodata.QuerySettlementsAsync(bounds, fetchInfo.Resolution, CancellationToken.None).ConfigureAwait(false)
            : await geodata.QueryMapAsync(mapBounds, fetchInfo.Resolution, CancellationToken.None).ConfigureAwait(false);
        IReadOnlyList<MetroStation> stations = fetchInfo.Resolution <= CityMapAnnotations.MetroSymbolMaxResolution
            ? await geodata.QueryMetroStationsAsync(bounds, CancellationToken.None).ConfigureAwait(false)
            : [];
        return ReferenceEquals(geodata.Info, package)
            ? MapsuiMapAdapter.PrepareAnnotations(features, CancellationToken.None, package, stations, extent, fetchInfo.Resolution)
            : [];
    }
}
