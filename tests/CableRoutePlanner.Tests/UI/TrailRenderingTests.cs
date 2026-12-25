using BruTile;
using BruTile.Predefined;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui.Layers;
using Mapsui.Projections;
using NetTopologySuite.Geometries;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class TrailRenderingTests
{
    [Theory]
    [InlineData(13, false)]
    [InlineData(14, true)]
    [InlineData(17, true)]
    public async Task OfflineTrailsAreDashedAboveWoodlandAndBelowSolidRoadsAtDetailZoom(int zoom, bool visible)
    {
        GlobalSphericalMercator schema = new();
        (double x, double y) = SphericalMercator.FromLonLat(27.003, 54.003);
        TileInfo tile = Assert.Single(schema.GetTileInfos(new(x, y, x + 1, y + 1), zoom));
        double pixel = tile.Extent.Width / 256;
        Coordinate At(double column, double row)
        {
            (double lon, double lat) = SphericalMercator.ToLonLat(tile.Extent.MinX + column * pixel, tile.Extent.MaxY - row * pixel);
            return new(lon, lat);
        }
        Polygon Strip(int top, int bottom) => new(new LinearRing(
            [At(0, top), At(256, top), At(256, bottom), At(0, bottom), At(0, top)]));
        MapFeature forest = new(1, TerrainKind.Forest, Strip(0, 256).AsBinary(), "");
        MapFeature clearing = new(2, TerrainKind.Clearing, Strip(118, 138).AsBinary(), "");
        MapFeature road = new(3, TerrainKind.Road, new LineString([At(128.25, 0), At(128.25, 256)]).AsBinary(), "");
        MapTrail trail = new(3, new LineString([At(0, 60), At(256, 60)]).AsBinary());
        MapTrail alongCutline = new(4, new LineString([At(0, 128), At(256, 128)]).AsBinary());
        using SqliteGeodataFixture fixture = new([forest, clearing, road], 2, trails: [trail, alongCutline]);
        using Layer layer = new("map") { DataSource = new GeodataFeatureProvider(fixture.Repository), Style = null };
        OfflineRasterTileProvider provider = new(layer, 2);
        using SKBitmap image = SKBitmap.Decode(Assert.IsType<byte[]>(await provider.GetTileAsync(tile)));

        Assert.Equal(new SKColor(188, 214, 176), image.GetPixel(90, 80));
        SKColor clearingPixel = image.GetPixel(90, 245);
        Assert.True(clearingPixel.Green > clearingPixel.Red && clearingPixel.Green > clearingPixel.Blue);
        Assert.NotEqual(image.GetPixel(90, 80), clearingPixel);
        foreach (int row in new[] { 120, 256 })
        {
            bool[] ink = Enumerable.Range(20, 200).Select(column => image.GetPixel(column, row).Green < 140).ToArray();
            Assert.InRange(ink.Count(dark => dark), visible ? 60 : 0, visible ? 155 : 0);
            int transitions = ink.Zip(ink.Skip(1)).Count(pair => pair.First != pair.Second);
            Assert.True(!visible || transitions >= 20);
            SKColor roadPixel = image.GetPixel(256, row - 6);
            Assert.NotEqual(image.GetPixel(90, row - 6), roadPixel);
            Assert.Equal(roadPixel, image.GetPixel(256, row));
        }
    }
}
