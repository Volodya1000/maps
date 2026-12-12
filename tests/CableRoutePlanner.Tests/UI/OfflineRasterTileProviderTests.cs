using BruTile;
using BruTile.Predefined;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Rendering;
using Mapsui.Rendering.Skia;
using Mapsui.Styles;
using Mapsui.Tiling.Provider;
using NetTopologySuite.Geometries;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class OfflineRasterTileProviderTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(18)]
    public async Task TerrainRailBridgeGasAndLabelMatchTheOriginalTile(int level)
    {
        TileInfo tile = TileAt(level);
        using MemoryLayer originalLayer = CreateLayer(tile);
        using MemoryLayer updatedLayer = CreateLayer(tile);
        RasterizingTileProvider original = new(originalLayer, new MapRenderer());
        OfflineRasterTileProvider updated = new(updatedLayer);

        using SKBitmap expected = SKBitmap.Decode(Assert.IsType<byte[]>(await original.GetTileAsync(tile)));
        using SKBitmap actual = SKBitmap.Decode(Assert.IsType<byte[]>(await updated.GetTileAsync(tile)));

        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(expected.Pixels, actual.Pixels);
        Assert.Equal(new SKColor(188, 214, 176), actual.GetPixel(30, 30));
        Assert.Equal(new SKColor(244, 242, 233), actual.GetPixel(80, 80));
        Assert.Contains(Enumerable.Range(67, 25), y =>
            Enumerable.Range(120, 35).Any(x =>
            {
                SKColor color = actual.GetPixel(x, y);
                return color.Red < 100 && color.Green < 100 && color.Blue < 100;
            }));
    }

    [Fact]
    public async Task HighDensityTileRendersForestBoundariesAtScreenResolution()
    {
        TileInfo tile = TileAt(15);
        using MemoryLayer layer = CreateLayer(tile);
        OfflineRasterTileProvider provider = new(layer, pixelDensity: 2);
        using SKBitmap bitmap = SKBitmap.Decode(Assert.IsType<byte[]>(await provider.GetTileAsync(tile)));
        Assert.Equal(512, bitmap.Width);
        Assert.Equal(512, bitmap.Height);
        Assert.Equal(new SKColor(188, 214, 176), bitmap.GetPixel(60, 60));
        Assert.Equal(new SKColor(244, 242, 233), bitmap.GetPixel(160, 160));
    }

    [Fact]
    public async Task BackgroundTileCompletesWhileScreenHoldsTheMapsuiIterator()
    {
        TileInfo tile = TileAt(18);
        using MemoryLayer map = CreateLayer(tile);
        using MemoryLayer source = CreateLayer(tile);
        using ManualResetEventSlim release = new();
        TaskCompletionSource frameEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Viewport screen = new(tile.Extent.CenterX, tile.Extent.CenterY, tile.Extent.Width / 256, 0, 256, 256);
        Task frame = Task.Run(() => VisibleFeatureIterator.IterateLayers(screen, [map], 0,
            (_, _, _, _, _, _) =>
            {
                frameEntered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15));
            }));
        Task<byte[]?>? pending = null;
        try
        {
            await frameEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pending = Task.Run(() => new OfflineRasterTileProvider(source).GetTileAsync(tile));
            Assert.NotNull(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(frame.IsCompleted);
        }
        finally
        {
            release.Set();
            await frame;
            if (pending is not null)
            {
                await pending;
            }
        }
    }

    private static TileInfo TileAt(int level)
    {
        GlobalSphericalMercator schema = new();
        (double x, double y) = Mapsui.Projections.SphericalMercator.FromLonLat(27, 54);
        return Assert.Single(schema.GetTileInfos(new(x, y, x + 1, y + 1), level));
    }

    private static MemoryLayer CreateLayer(TileInfo tile)
    {
        double pixel = tile.Extent.Width / 256;
        Coordinate At(double x, double y) => new(tile.Extent.MinX + x * pixel, tile.Extent.MaxY - y * pixel);
        LinearRing Box(double left, double top, double right, double bottom) => new(
            [At(left, top), At(right, top), At(right, bottom), At(left, bottom), At(left, top)]);
        GeometryFeature Make(Geometry geometry, TerrainKind kind)
        {
            GeometryFeature styled = new(geometry);
            foreach (IStyle style in MapsuiStyleFactory.ForTerrain(kind, pixel))
            {
                styled.Styles.Add(style);
            }

            return styled;
        }

        GeometryFeature background = new(new Polygon(Box(-20, -20, 276, 276)));
        background.Styles.Add(new VectorStyle { Fill = new Brush(MapsuiStyleFactory.MapBackground), Outline = null });
        GeometryFeature forest = Make(new Polygon(Box(15, 15, 235, 230), [Box(60, 60, 120, 120)]), TerrainKind.Forest);
        GeometryFeature road = Make(new LineString([At(-20, 165), At(205, 200), At(275, 140)]), TerrainKind.Road);
        GeometryFeature rail = Make(new LineString([At(180, 240), At(160, 120), At(240, 80)]), TerrainKind.Railway);
        GeometryFeature bridge = Make(new LineString([At(80, 210), At(148, 193)]), TerrainKind.BridgeCandidate);
        GeometryFeature gas = Make(new LineString([At(120, 142), At(145, 183)]), TerrainKind.GasPipelineCrossingCandidate);
        GeometryFeature label = new(new Point(At(135, 80)));
        label.Styles.Add(MapsuiStyleFactory.MapLabel("Most", Color.Black, new Brush(Color.White), new(0, 0), 100));
        return new MemoryLayer { Features = [background, forest, road, rail, bridge, gas, label], Style = null };
    }
}
