using BruTile;
using BruTile.Cache;
using BruTile.Predefined;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Extensions;
using Mapsui.Rendering.Skia;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class TileTransitionTests
{
    [Fact]
    public void UnmeasuredCachedParentDoesNotCoverTheColouredPreview()
    {
        using FadingTileRenderFetchStrategy strategy = new() { HasCanopyPreview = true };
        using MemoryCache<IFeature?> cache = new(8, 16);
        GlobalSphericalMercator schema = new();
        (double x, double y) = SphericalMercator.FromLonLat(27.948, 54.289);
        Extent centre = new(x, y, x + 1, y + 1);
        TileInfo parent = Assert.Single(schema.GetTileInfos(centre, 11));
        TileInfo detail = Assert.Single(schema.GetTileInfos(centre, 12));
        cache.Add(parent.Index, Raster(parent, SKColors.LightGreen));
        Assert.Empty(strategy.Get(Rect(centre), schema.Resolutions[12].UnitsPerPixel, schema, cache));
        cache.Add(detail.Index, Raster(detail, SKColors.DarkGreen));
        IFeature fallback = Assert.Single(strategy.Get(Rect(centre), schema.Resolutions[13].UnitsPerPixel, schema, cache));
        Assert.Equal(detail.Extent.Width, fallback.Extent!.Width);
    }

    [Fact]
    public void MissingOverviewUsesFourCachedChildrenUntilItsOwnTileIsReady()
    {
        using var strategy = new FadingTileRenderFetchStrategy();
        using var cache = new MemoryCache<IFeature?>(8, 16);
        var schema = new GlobalSphericalMercator();
        (_, TileInfo parent) = Tiles(schema);
        TileInfo[] children = schema.GetTileInfos(parent.Extent, 15).ToArray();
        Assert.Equal(4, children.Length);
        SKColor[] colors = [SKColors.Blue, SKColors.Yellow, SKColors.Green, SKColors.Magenta];
        for (int index = 0; index < children.Length; index++)
        {
            cache.Add(children[index].Index, Raster(children[index], colors[index]));
        }

        double resolution = schema.Resolutions[14].UnitsPerPixel;
        var viewport = new Viewport(parent.Extent.CenterX, parent.Extent.CenterY, resolution, 37, 512, 512);
        using SKBitmap pending = Render(strategy.Get(Rect(parent.Extent), resolution, schema, cache), viewport);
        cache.Add(parent.Index, Raster(parent, SKColors.Red));
        using SKBitmap loaded = Render(strategy.Get(Rect(parent.Extent), resolution, schema, cache), viewport);

        for (int index = 0; index < children.Length; index++)
        {
            MPoint screen = viewport.WorldToScreen(children[index].Extent.CenterX, children[index].Extent.CenterY);
            Assert.Equal(colors[index], pending.GetPixel((int)screen.X, (int)screen.Y));
            Assert.Equal(SKColors.Red, loaded.GetPixel((int)screen.X, (int)screen.Y));
        }
    }

    [Theory]
    [InlineData(14)]
    [InlineData(12)]
    public void ZoomOutUsesOneCompleteLevelUntilTheRequestedTileArrives(int targetLevel)
    {
        using var strategy = new FadingTileRenderFetchStrategy();
        using var cache = new MemoryCache<IFeature?>(8, 16);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, _) = Tiles(schema);
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        _ = strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache);
        var point = new Extent(child.Extent.CenterX, child.Extent.CenterY, child.Extent.CenterX, child.Extent.CenterY);
        TileInfo target = Assert.Single(schema.GetTileInfos(point, targetLevel));
        TileInfo ancestor = Assert.Single(schema.GetTileInfos(point, targetLevel - 1));
        cache.Add(ancestor.Index, Raster(ancestor, SKColors.Green));
        double resolution = schema.Resolutions[targetLevel].UnitsPerPixel;
        var viewport = new Viewport(target.Extent.CenterX, target.Extent.CenterY, resolution, 0, 256, 256);
        MPoint detail = viewport.WorldToScreen(child.Extent.CenterX, child.Extent.CenterY);

        using SKBitmap pending = Render(strategy.Get(Rect(target.Extent), resolution, schema, cache), viewport);
        Assert.Equal(SKColors.Green, pending.GetPixel((int)detail.X, (int)detail.Y));
        Assert.Equal(SKColors.Green, pending.GetPixel(255 - (int)detail.X, 255 - (int)detail.Y));

        cache.Add(target.Index, Raster(target, SKColors.Red));
        using SKBitmap loaded = Render(strategy.Get(Rect(target.Extent), resolution, schema, cache), viewport);
        Assert.Equal(SKColors.Red, loaded.GetPixel((int)detail.X, (int)detail.Y));
        Assert.Equal(SKColors.Red, loaded.GetPixel(255 - (int)detail.X, 255 - (int)detail.Y));
    }

    [Fact]
    public void ReversingZoomKeepsTheChildThatWasAlreadyDrawnOpaque()
    {
        using var strategy = new FadingTileRenderFetchStrategy(new ManualClock());
        using var cache = new MemoryCache<IFeature?>(8, 16);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, TileInfo parent) = Tiles(schema);
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        Assert.Single(strategy.Get(Rect(child.Extent), schema.Resolutions[14].UnitsPerPixel, schema, cache));
        cache.Add(parent.Index, Raster(parent, SKColors.Red));

        double resolution = schema.Resolutions[15].UnitsPerPixel;
        var viewport = new Viewport(child.Extent.CenterX, child.Extent.CenterY, resolution, 0, 256, 256);
        using SKBitmap zoomed = Render(strategy.Get(Rect(child.Extent), resolution, schema, cache), viewport);

        Assert.Equal(SKColors.Blue, zoomed.GetPixel(128, 128));
        Assert.False(strategy.IsAnimating);
    }

    [Fact]
    public void MissingOverviewUsesCompleteChildLevelWithoutGrandchildren()
    {
        using var strategy = new FadingTileRenderFetchStrategy();
        using var cache = new MemoryCache<IFeature?>(8, 16);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, TileInfo parent) = Tiles(schema);
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        _ = strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache);
        cache.Add(parent.Index, Raster(parent, SKColors.Red));
        _ = strategy.Get(Rect(parent.Extent), schema.Resolutions[14].UnitsPerPixel, schema, cache);
        double resolution = schema.Resolutions[13].UnitsPerPixel;
        var viewport = new Viewport(child.Extent.CenterX, child.Extent.CenterY, resolution, 0, 256, 256);

        using SKBitmap overview = Render(strategy.Get(Rect(parent.Extent), resolution, schema, cache), viewport);

        Assert.Equal(SKColors.Red, overview.GetPixel(128, 128));
    }

    private static SKBitmap Render(IEnumerable<IFeature> features, Viewport viewport)
    {
        using var layer = new MemoryLayer { Features = features, Style = null };
        using MemoryStream image = new MapRenderer().RenderToBitmapStream(viewport, [layer]);
        return SKBitmap.Decode(image.ToArray());
    }

    [Fact]
    public void ClosingTransitionReleasesTheDecodedNativeTile()
    {
        using var strategy = new FadingTileRenderFetchStrategy();
        using var cache = new MemoryCache<IFeature?>(8, 16);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, _) = Tiles(schema);
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        double resolution = schema.Resolutions[15].UnitsPerPixel;
        var view = new Viewport(child.Extent.CenterX, child.Extent.CenterY, resolution, 0, 256, 256);
        IFeature feature = Assert.Single(strategy.Get(Rect(child.Extent), resolution, schema, cache));
        using SKBitmap rendered = Render([feature], view);
        Mapsui.Styles.RasterStyle style = Assert.IsType<Mapsui.Styles.RasterStyle>(Assert.Single(feature.Styles));
        SKImage decoded = Assert.IsType<BitmapInfo>(Assert.Single(style.TileCache).Value).Bitmap!;

        strategy.Dispose();

        Assert.Equal(IntPtr.Zero, decoded.Handle);
    }

    [Theory]
    [InlineData(0, 255, 0, true)]
    [InlineData(100, 128, 127, true)]
    [InlineData(200, 0, 255, false)]
    [InlineData(300, 0, 255, false)]
    public void DetailTileFadesOverParentWithoutAnAbruptReplacement(int milliseconds, int red, int blue, bool animating)
    {
        var clock = new ManualClock();
        using var strategy = new FadingTileRenderFetchStrategy(clock);
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, TileInfo parent) = Tiles(schema);
        cache.Add(parent.Index, Raster(parent, SKColors.Red));
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        MRect extent = Rect(child.Extent);
        double resolution = schema.Resolutions[15].UnitsPerPixel;
        _ = strategy.Get(extent, resolution, schema, cache);
        clock.Advance(milliseconds);
        IList<IFeature> features = strategy.Get(extent, resolution, schema, cache);
        using var layer = new MemoryLayer { Features = features, Style = null };
        var viewport = new Viewport(child.Extent.CenterX, child.Extent.CenterY, resolution, 0, 256, 256);
        using MemoryStream image = new MapRenderer().RenderToBitmapStream(viewport, [layer]);
        using SKBitmap bitmap = SKBitmap.Decode(image.ToArray());
        SKColor pixel = bitmap.GetPixel(128, 128);

        Assert.InRange((int)pixel.Red, red - 1, red + 1);
        Assert.InRange((int)pixel.Blue, blue - 1, blue + 1);
        Assert.Equal((byte)255, pixel.Alpha);
        Assert.Equal(animating, strategy.IsAnimating);
    }

    [Fact]
    public void RotatedViewSwitchesAllNeighboursTogetherAfterStaggeredLoads()
    {
        var clock = new ManualClock();
        using var strategy = new FadingTileRenderFetchStrategy(clock);
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (_, TileInfo parent) = Tiles(schema);
        TileInfo[] children = schema.GetTileInfos(parent.Extent, 15).ToArray();
        cache.Add(parent.Index, Raster(parent, SKColors.Red));
        double resolution = schema.Resolutions[15].UnitsPerPixel;
        Viewport viewport = new(parent.Extent.CenterX, parent.Extent.CenterY, resolution, 37, 512, 512);
        foreach (TileInfo child in children.SkipLast(1))
        {
            cache.Add(child.Index, Raster(child, SKColors.Blue));
            CheckFrame(SKColors.Red);
            clock.Advance(300);
            CheckFrame(SKColors.Red);
        }
        cache.Add(children[^1].Index, Raster(children[^1], SKColors.Blue));
        CheckFrame(SKColors.Red);
        clock.Advance(100);
        CheckFrame(new SKColor(128, 0, 127));
        clock.Advance(100);
        CheckFrame(SKColors.Blue);
        Assert.False(strategy.IsAnimating);

        void CheckFrame(SKColor expected)
        {
            using SKBitmap bitmap = Render(strategy.Get(Rect(parent.Extent), resolution, schema, cache), viewport);
            foreach (TileInfo tile in children)
            {
                MPoint screen = viewport.WorldToScreen(tile.Extent.CenterX, tile.Extent.CenterY);
                SKColor pixel = bitmap.GetPixel((int)screen.X, (int)screen.Y);
                Assert.InRange((int)pixel.Red, expected.Red - 1, expected.Red + 1);
                Assert.InRange((int)pixel.Blue, expected.Blue - 1, expected.Blue + 1);
                Assert.Equal((byte)255, pixel.Alpha);
            }
        }
    }

    [Fact]
    public void PanningBeyondTheCacheUsesOnlyTheOverviewUntilTheEdgeIsReady()
    {
        using FadingTileRenderFetchStrategy strategy = new() { HasPreview = true };
        using MemoryCache<IFeature?> cache = new(8, 16);
        GlobalSphericalMercator schema = new();
        (TileInfo child, _) = Tiles(schema);
        double resolution = schema.Resolutions[15].UnitsPerPixel;
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        Assert.Single(strategy.Get(Rect(child.Extent), resolution, schema, cache));
        MRect moved = new(child.Extent.CenterX, child.Extent.MinY,
            child.Extent.CenterX + child.Extent.Width, child.Extent.MaxY);
        Assert.Empty(strategy.Get(moved, resolution, schema, cache));

        Extent area = new(moved.MinX, moved.MinY, moved.MaxX, moved.MaxY);
        TileInfo edge = Assert.Single(schema.GetTileInfos(area, 15), tile => tile.Index != child.Index);
        cache.Add(edge.Index, Raster(edge, SKColors.Green));
        Viewport view = new(moved.Centroid.X, moved.Centroid.Y, resolution, 0, 256, 256);
        using SKBitmap rendered = Render(strategy.Get(moved, resolution, schema, cache), view);
        Assert.Equal(SKColors.Blue, rendered.GetPixel(64, 128));
        Assert.Equal(SKColors.Green, rendered.GetPixel(192, 128));
    }

    [Fact]
    public void DistantAncestorNeverObscuresReadyDetail()
    {
        using FadingTileRenderFetchStrategy strategy = new(new ManualClock());
        using MemoryCache<IFeature?> cache = new(8, 16);
        GlobalSphericalMercator schema = new();
        (TileInfo child, _) = Tiles(schema);
        TileInfo distant = Assert.Single(schema.GetTileInfos(child.Extent, 9));
        cache.Add(distant.Index, Raster(distant, SKColors.Red));
        double resolution = schema.Resolutions[15].UnitsPerPixel;
        Assert.Empty(strategy.Get(Rect(child.Extent), resolution, schema, cache));
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        Viewport viewport = new(child.Extent.CenterX, child.Extent.CenterY, resolution, 0, 256, 256);
        using SKBitmap bitmap = Render(strategy.Get(Rect(child.Extent), resolution, schema, cache), viewport);
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(128, 128));
        Assert.False(strategy.IsAnimating);
    }

    [Fact]
    public void LateParentDoesNotMakeAlreadyVisibleDetailTranslucent()
    {
        var clock = new ManualClock();
        using var strategy = new FadingTileRenderFetchStrategy(clock);
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, TileInfo parent) = Tiles(schema);
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        _ = strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache);
        clock.Advance(100);
        cache.Add(parent.Index, Raster(parent, SKColors.Red));

        IFeature feature = Assert.Single(strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache));

        Assert.Equal(1, Assert.Single(feature.Styles).Opacity);
        Assert.False(strategy.IsAnimating);
    }

    [Fact]
    public void AnimationExpiresEvenWhenNoMoreFramesAreRendered()
    {
        var clock = new ManualClock();
        using var strategy = new FadingTileRenderFetchStrategy(clock);
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, TileInfo parent) = Tiles(schema);
        cache.Add(parent.Index, Raster(parent, SKColors.Red));
        cache.Add(child.Index, Raster(child, SKColors.Blue));
        _ = strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache);
        Assert.True(strategy.IsAnimating);

        clock.Advance(200);

        Assert.False(strategy.IsAnimating);
    }

    [Fact]
    public void TileWithoutCachedParentIsVisibleImmediatelyAndIdle()
    {
        using var strategy = new FadingTileRenderFetchStrategy();
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, _) = Tiles(schema);
        RasterFeature original = Raster(child, SKColors.Blue);
        cache.Add(child.Index, original);

        RasterFeature displayed = Assert.IsType<RasterFeature>(Assert.Single(
            strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache)));

        Assert.Same(original.Raster, displayed.Raster);
        Assert.Equal(1, Assert.Single(displayed.Styles).Opacity);
        Assert.False(strategy.IsAnimating);
    }

    [Fact]
    public void ReplacedCacheEntryIsDisplayedAndDisposedStrategyCannotRestart()
    {
        using var strategy = new FadingTileRenderFetchStrategy();
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, _) = Tiles(schema);
        cache.Add(child.Index, Raster(child, SKColors.Red));
        _ = strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache);
        RasterFeature replacement = Raster(child, SKColors.Blue);
        cache.Add(child.Index, replacement);

        RasterFeature displayed = Assert.IsType<RasterFeature>(Assert.Single(
            strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache)));
        Assert.Same(replacement.Raster, displayed.Raster);
        strategy.Dispose();
        Assert.False(strategy.IsAnimating);
        Assert.Throws<ObjectDisposedException>(() => strategy.Get(Rect(child.Extent), schema.Resolutions[15].UnitsPerPixel, schema, cache));
    }

    [Fact]
    public void ReturningToCachedDetailDoesNotRestartItsFade()
    {
        var clock = new ManualClock();
        using var strategy = new FadingTileRenderFetchStrategy(clock);
        using var cache = new MemoryCache<IFeature?>(2, 10);
        var schema = new GlobalSphericalMercator();
        (TileInfo child, TileInfo parent) = Tiles(schema);
        RasterFeature detail = Raster(child, SKColors.Blue);
        cache.Add(parent.Index, Raster(parent, SKColors.Red));
        cache.Add(child.Index, detail);
        MRect extent = Rect(child.Extent);
        double resolution = schema.Resolutions[15].UnitsPerPixel;
        _ = strategy.Get(extent, resolution, schema, cache);
        clock.Advance(300);
        _ = strategy.Get(extent, resolution, schema, cache);
        _ = strategy.Get(extent, schema.Resolutions[14].UnitsPerPixel, schema, cache);
        RasterFeature shown = strategy.Get(extent, resolution, schema, cache).OfType<RasterFeature>()
            .Single(feature => ReferenceEquals(feature.Raster, detail.Raster));
        Assert.Equal(1, Assert.Single(shown.Styles).Opacity);
        Assert.False(strategy.IsAnimating);
    }

    private static (TileInfo Child, TileInfo Parent) Tiles(GlobalSphericalMercator schema)
    {
        (double x, double y) = SphericalMercator.FromLonLat(27, 54);
        var point = new Extent(x, y, x + 1, y + 1);
        return (Assert.Single(schema.GetTileInfos(point, 15)), Assert.Single(schema.GetTileInfos(point, 14)));
    }

    private static MRect Rect(Extent extent) => new(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY);

    private static RasterFeature Raster(TileInfo tile, SKColor color)
    {
        using var bitmap = new SKBitmap(256, 256);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(color);
        }
        using SKData encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return new RasterFeature(new MRaster(encoded.ToArray(), Rect(tile.Extent)));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }
}
