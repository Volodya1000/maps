using BruTile;
using BruTile.Predefined;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Rendering.Skia;
using NetTopologySuite.Geometries;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class CanopyRasterTests
{
    [Fact]
    public void TenShadesRespectHolesUnknownMeasurementsAndBlockSeams()
    {
        const int X = 270076, Y = 1080010;
        Coordinate At(double x, double y) => new((X + x) / 10000, (Y + y) / 20000);
        LinearRing Box(double left, double bottom, double right, double top) => new(
            [At(left, bottom), At(right, bottom), At(right, top), At(left, top), At(left, bottom)]);
        byte[] bands = [1, 2, 3, 4, 4, 5, 6, 7, 8, 9, 10, 0];
        Polygon forest = new(Box(0, 0, bands.Length, 4), [Box(1.2, 2.2, 1.8, 2.8)]);
        CanopyBlock left = new(X / 128, Y / 128, new byte[128 * 128]) { DisplayClasses = new byte[128 * 128] };
        CanopyBlock right = new(X / 128 + 1, Y / 128, new byte[128 * 128]) { DisplayClasses = new byte[128 * 128] };
        for (int y = Y; y < Y + 4; y++)
        {
            for (int x = X; x < X + bands.Length; x++)
            {
                CanopyBlock block = x / 128 == left.Column ? left : right;
                block.DisplayClasses![y % 128 * 128 + x % 128] = bands[x - X];
            }
        }
        MapFeature measured = new(1, TerrainKind.Forest, forest.AsBinary(), "") { CanopyBlocks = [left, right] };
        (double west, double south) = SphericalMercator.FromLonLat(At(-1, -1).X, At(-1, -1).Y);
        (double east, double north) = SphericalMercator.FromLonLat(At(bands.Length + 1, 5).X, At(bands.Length + 1, 5).Y);
        MRect extent = new(west, south, east, north);
        CanopyRasterFeature raster = CanopyRasterizer.Create([measured], extent, extent.Width / 450, default);
        using SKBitmap bitmap = SKBitmap.Decode(raster.Raster!.Data);
        SKColor ColourAt(double x, double y)
        {
            (double mx, double my) = SphericalMercator.FromLonLat(At(x, y).X, At(x, y).Y);
            return bitmap.GetPixel((int)((mx - west) / extent.Width * bitmap.Width),
                (int)((north - my) / extent.Height * bitmap.Height));
        }
        Assert.Equal(new SKColor(228, 241, 189), ColourAt(0.5, 1));
        Assert.Equal(new SKColor(208, 233, 165), ColourAt(1.5, 1));
        Assert.Equal(new SKColor(185, 223, 144), ColourAt(2.5, 1));
        Assert.Equal(new SKColor(160, 210, 127), ColourAt(3.5, 1));
        Assert.Equal(ColourAt(3.5, 1), ColourAt(4.5, 1));
        Assert.Equal(new SKColor(133, 197, 113), ColourAt(5.5, 1));
        Assert.Equal(new SKColor(104, 182, 103), ColourAt(6.5, 1));
        Assert.Equal(new SKColor(75, 165, 97), ColourAt(7.5, 1));
        Assert.Equal(new SKColor(49, 137, 90), ColourAt(8.5, 1));
        Assert.Equal(new SKColor(27, 107, 75), ColourAt(9.5, 1));
        Assert.Equal(new SKColor(11, 75, 57), ColourAt(10.5, 1));
        Assert.Equal(0, ColourAt(1.5, 2.5).Alpha);
        Assert.Equal(0, ColourAt(11.5, 1).Alpha);
        Assert.Equal(0, ColourAt(-0.5, 1).Alpha);

        MapFeature field = new(2, TerrainKind.Field, new Polygon(Box(2, 0, 3, 1)).AsBinary(), "");
        using MemoryLayer layer = new()
        {
            Features = MapsuiMapAdapter.PrepareFeatures([measured, field], default, extent.Width / 450,
                includeAnnotations: false, canopyExtent: extent),
            Style = null
        };
        Viewport viewport = new(extent.Centroid.X, extent.Centroid.Y, extent.Width / 450, 0, 450,
            450 * extent.Height / extent.Width);
        using MemoryStream rendered = new MapRenderer().RenderToBitmapStream(viewport, [layer]);
        using SKBitmap map = SKBitmap.Decode(rendered.ToArray());
        (double fx, double fy) = SphericalMercator.FromLonLat(At(2.5, 0.5).X, At(2.5, 0.5).Y);
        Assert.Equal(new SKColor(231, 224, 179), map.GetPixel((int)((fx - west) / extent.Width * map.Width),
            (int)((north - fy) / extent.Height * map.Height)));
        foreach (CanopyRasterFeature feature in layer.Features.OfType<CanopyRasterFeature>())
        {
            foreach (Mapsui.Styles.RasterStyle style in feature.Styles.OfType<Mapsui.Styles.RasterStyle>())
            {
                RasterStyleImages.Release(style);
            }
        }
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(14, true)]
    public async Task CutlinesDoNotPunchWhiteStripsThroughMeasuredTiles(int level, bool showCutline)
    {
        GlobalSphericalMercator schema = new();
        (double x, double y) = SphericalMercator.FromLonLat(27.948, 54.289);
        TileInfo left = Assert.Single(schema.GetTileInfos(new(x, y, x + 1, y + 1), level));
        TileInfo right = Assert.Single(schema.GetTileInfos(new(left.Extent.MaxX + 1, y, left.Extent.MaxX + 2, y + 1), level));
        double pixel = left.Extent.Width / 256;
        Coordinate At(double column, double row)
        {
            (double lon, double lat) = SphericalMercator.ToLonLat(left.Extent.MinX + column * pixel, left.Extent.MaxY - row * pixel);
            return new(lon, lat);
        }
        LinearRing Box(double west, double north, double east, double south) => new(
            [At(west, north), At(east, north), At(east, south), At(west, south), At(west, north)]);
        Polygon woodland = new(Box(-1, -1, 513, 257), [Box(32, 32, 64, 64)]);
        List<CanopyBlock> blocks = [];
        byte[] dense = Enumerable.Repeat((byte)10, CanopyBlock.Side * CanopyBlock.Side).ToArray();
        for (int i = (int)(At(0, 0).X * 10000) / 128; i <= (int)(At(512, 0).X * 10000) / 128; i++)
        {
            for (int j = (int)(At(0, 256).Y * 20000) / 128; j <= (int)(At(0, 0).Y * 20000) / 128; j++)
            {
                blocks.Add(new(i, j, []) { DisplayClasses = dense });
            }
        }
        MapFeature forest = new(1, TerrainKind.Forest, woodland.AsBinary(), "") { CanopyBlocks = blocks };
        MapFeature cutline = new(2, TerrainKind.Clearing, new Polygon(Box(-1, 125, 513, 131)).AsBinary(), "");
        MapFeature lake = new(3, TerrainKind.Lake, new Polygon(Box(80, 76, 120, 100)).AsBinary(), "");
        using Layer layer = new("forest") { DataSource = new GeodataFeatureProvider(new Woodland([forest, cutline, lake])), Style = null };
        OfflineRasterTileProvider provider = new(layer, 2);
        using SKBitmap a = SKBitmap.Decode(Assert.IsType<byte[]>(await provider.GetTileAsync(left)));
        using SKBitmap b = SKBitmap.Decode(Assert.IsType<byte[]>(await provider.GetTileAsync(right)));
        SKColor green = new(11, 75, 57);
        Assert.Equal(new SKColor(244, 242, 233), a.GetPixel(96, 96));
        Assert.Equal(new SKColor(151, 196, 218), a.GetPixel(200, 170));
        Assert.All(Enumerable.Range(0, 512), column => Assert.Equal(green, a.GetPixel(column, 320)));
        Assert.Equal(green, b.GetPixel(0, 320));
        SKColor strip = a.GetPixel(511, 256);
        Assert.Equal(strip, b.GetPixel(0, 256));
        Assert.Equal(showCutline, strip != green);
        Assert.True(strip.Green > strip.Red && strip.Green > strip.Blue);
    }

    private sealed class Woodland(IReadOnlyList<MapFeature> features) : IGeodataRepository
    {
        public DataPackageInfo Info { get; } = new("test", new(27, 54, 29, 55), "", false, "") { HasCanopySamples = true };
        public Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
            Task.FromResult(features);
    }
}
