using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CableRoutePlanner.Persistence;
using Microsoft.Data.Sqlite;
using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Rendering.Skia;
using Mapsui.Tiling.Layers;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class MapPreviewTests
{
    [AvaloniaFact]
    public async Task CanopyAppearsBeforeDetailAndSwitchesBackToOsmWhenZoomingOut()
    {
        using SKBitmap bitmap = new(8, 8);
        byte[] Png(SKColor colour)
        {
            bitmap.Erase(colour);
            using SKData png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return png.ToArray();
        }

        using SqliteGeodataFixture fixture = new([], null, bounds: new(27, 53, 28, 54));
        string database = Path.Combine(fixture.DirectoryPath, "geodata.sqlite");
        using (SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            connection.Open();
            using SqliteCommand sql = connection.CreateCommand();
            sql.CommandText = """
                CREATE TABLE canopy_blocks(x INTEGER,y INTEGER,payload BLOB,PRIMARY KEY(x,y)) WITHOUT ROWID;
                CREATE TABLE map_overview(png BLOB,canopy_png BLOB);
                CREATE TABLE regional_previews(west REAL,south REAL,east REAL,north REAL,png BLOB,canopy_png BLOB);
                INSERT INTO map_overview VALUES($base,$country);
                INSERT INTO regional_previews VALUES(27,53,28,54,$region,$forest);
                """;
            sql.Parameters.AddWithValue("$base", Png(SKColors.Beige));
            sql.Parameters.AddWithValue("$country", Png(SKColors.DarkGreen));
            sql.Parameters.AddWithValue("$region", Png(SKColors.LightGreen));
            sql.Parameters.AddWithValue("$forest", Png(SKColors.ForestGreen));
            sql.ExecuteNonQuery();
        }
        string manifest = Path.Combine(fixture.DirectoryPath, "manifest.json");
        JsonNode metadata = JsonNode.Parse(File.ReadAllText(manifest))!;
        metadata["canopy_grid_version"] = 3;
        metadata["canopy_previews"] = true;
        metadata["database_sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database)));
        File.WriteAllText(manifest, metadata.ToJsonString());
        SqliteGeodataRepository repository = new(fixture.DirectoryPath);
        TaskCompletionSource<IReadOnlyList<MapFeature>> details = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Layer source = new("test") { DataSource = new GeodataFeatureProvider(new PreviewRepository([], detail: details.Task)), Style = null };
        using OfflineRasterLayer layer = new(source, repository);
        (double x, double y) = SphericalMercator.FromLonLat(27.5, 53.5);
        Viewport view = new(x, y, 7, 17, 128, 128);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.DataChanged += OnChange;
        try
        {
            Assert.Equal(SKColors.DarkGreen, Centre(view));
            ((Mapsui.Fetcher.IAsyncDataFetcher)layer).RefreshData(new FetchInfo(new MSection(view.ToExtent()!, view.Resolution),
                changeType: ChangeType.Continuous));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // DataChanged can precede publication of the SQLite page. With detail
            // held back, both views must expose the country and regional rasters.
            Viewport overview = view with { Resolution = 76 };
            await HeadlessTouch.UntilAsync(() => HasRegionalPreview(view) && HasRegionalPreview(overview),
                "The regional preview did not become available at both scales.");
            Assert.Equal(SKColors.ForestGreen, Centre(view));
            Assert.Equal(SKColors.LightGreen, Centre(overview));
            Assert.Equal(SKColors.ForestGreen, Centre(view));
        }
        finally
        {
            layer.DataChanged -= OnChange;
            details.SetResult([]);
        }

        bool HasRegionalPreview(Viewport camera) =>
            layer.GetFeatures(camera.ToExtent()!, camera.Resolution).OfType<RasterFeature>().Count() == 2;

        SKColor Centre(Viewport camera)
        {
            using MemoryStream frame = new MapRenderer().RenderToBitmapStream(camera, [layer]);
            using SKBitmap rendered = SKBitmap.Decode(frame.ToArray());
            return rendered.GetPixel(64, 64);
        }

        void OnChange(object? sender, Mapsui.Fetcher.DataChangedEventArgs args)
        {
            if (args.Error is null && args.Info is not BruTile.TileInfo)
            {
                ready.TrySetResult();
            }
        }
    }

    [AvaloniaFact]
    public async Task RotatedViewUsesOnlyCompleteRegionalPagesAndReusesTheirImages()
    {
        using SKBitmap tileImage = new(8, 8);
        tileImage.Erase(SKColors.ForestGreen);
        using SKData country = tileImage.Encode(SKEncodedImageFormat.Png, 100);
        tileImage.Erase(SKColors.SteelBlue);
        using SKData region = tileImage.Encode(SKEncodedImageFormat.Png, 100);
        byte[] blue = region.ToArray();
        (double x, double y) = SphericalMercator.FromLonLat(27.5, 53.5);
        List<MapPreviewImage> pages = [];
        for (int column = -6; column <= 6; column++)
        {
            for (int row = -6; row <= 6; row++)
            {
                (double west, double south) = SphericalMercator.ToLonLat(x + column * 200 - 100, y + row * 200 - 100);
                (double east, double north) = SphericalMercator.ToLonLat(x + column * 200 + 100, y + row * 200 + 100);
                pages.Add(new MapPreviewImage(new(west, south, east, north), blue));
            }
        }
        TaskCompletionSource<IReadOnlyList<MapFeature>> details = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PreviewRepository repository = new(country.ToArray(), detail: details.Task, pages: pages);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        Viewport view = new(x, y, 5, 35, 320, 240);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.DataChanged += OnChange;
        try
        {
            control.Map.Navigator.SetViewport(view, 0);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using SKBitmap frame = new(320, 240);
            using SKCanvas canvas = new(frame);
            MapRenderer renderer = new();
            HashSet<SKImage> held = [];
            // The wide view exceeds the decode budget. The whole frame should
            // stay on the country overview, including the centre.
            renderer.Render(canvas, view, control.Map.Layers, [], new Mapsui.Styles.Color(255, 0, 255));
            Assert.Equal(SKColors.ForestGreen, frame.GetPixel(160, 120));
            Assert.Equal(SKColors.ForestGreen, frame.GetPixel(10, 10));
            Assert.Single(layer.GetFeatures(view.ToExtent()!, view.Resolution));
            view = new Viewport(x, y, 5, 0, 180, 180);
            control.Map.Navigator.SetViewport(view, 0);
            for (int i = 0; i < 3; i++)
            {
                renderer.Render(canvas, view, control.Map.Layers, [], new Mapsui.Styles.Color(255, 0, 255));
                RasterFeature first = Assert.IsType<RasterFeature>(layer.GetFeatures(view.ToExtent()!, view.Resolution).First());
                Mapsui.Styles.RasterStyle style = Assert.IsType<Mapsui.Styles.RasterStyle>(Assert.Single(first.Styles));
                held.UnionWith(style.TileCache.Values.Cast<BitmapInfo>().Select(info => info.Bitmap!));
            }
            Assert.Equal(SKColors.SteelBlue, frame.GetPixel(90, 90));
            Assert.Equal(SKColors.SteelBlue, frame.GetPixel(10, 10));
            Assert.Equal(26, held.Count);
            view = new Viewport(x, y, 5, 45, 40, 40);
            control.Map.Navigator.SetViewport(view, 0);
            Viewport applied = control.Map.Navigator.Viewport;
            RasterFeature[] narrow = layer.GetFeatures(applied.ToExtent()!, applied.Resolution).OfType<RasterFeature>().ToArray();
            // The rotated square intersects the central tile and its four
            // cardinal neighbours; the corners of its bounding box are outside.
            Assert.Equal(6, narrow.Length);
            Assert.Equal(6, held.Count(image => image.Handle != IntPtr.Zero));
            adapter.Dispose();
            Assert.All(held, image => Assert.Equal(IntPtr.Zero, image.Handle));
        }
        finally
        {
            layer.DataChanged -= OnChange;
            details.SetResult([]);
        }
        void OnChange(object? sender, Mapsui.Fetcher.DataChangedEventArgs args)
        {
            if (args.Error is null && args.Info is not BruTile.TileInfo)
            {
                ready.TrySetResult();
            }
        }
    }

    [AvaloniaFact]
    public async Task SettledViewportLoadsDetailAndSkipsTheSupersededView()
    {
        using SKBitmap tileImage = new(8, 8);
        tileImage.Erase(SKColors.ForestGreen);
        using SKData country = tileImage.Encode(SKEncodedImageFormat.Png, 100);
        PreviewRepository repository = new(country.ToArray());
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        double resolution = layer.TileSource.Schema.Resolutions[15].UnitsPerPixel;
        BruTile.TileInfo first = Tile(27.1), intermediate = Tile(27.5), last = Tile(27.9);
        TaskCompletionSource initialReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lastReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.DataChanged += OnChange;
        try
        {
            Refresh(first);
            await initialReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Refresh(intermediate);
            Refresh(last);
            await lastReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(HasDetail(intermediate));
            Assert.True(HasDetail(last));
        }
        finally
        {
            layer.DataChanged -= OnChange;
        }

        BruTile.TileInfo Tile(double longitude)
        {
            (double x, double y) = SphericalMercator.FromLonLat(longitude, 53.5);
            return Assert.Single(layer.TileSource.Schema.GetTileInfos(new BruTile.Extent(x, y, x + 1, y + 1), 15));
        }
        static MRect Area(BruTile.TileInfo tile) =>
            new(tile.Extent.CenterX, tile.Extent.CenterY, tile.Extent.CenterX + 1, tile.Extent.CenterY + 1);
        void Refresh(BruTile.TileInfo tile) =>
            ((Mapsui.Fetcher.IAsyncDataFetcher)layer).RefreshData(new FetchInfo(new MSection(Area(tile), resolution)));
        bool HasDetail(BruTile.TileInfo tile) => layer.GetFeatures(Area(tile), resolution)
            .Any(feature => feature.Extent?.Width == tile.Extent.Width);
        void OnChange(object? sender, Mapsui.Fetcher.DataChangedEventArgs args)
        {
            if (args.Info is BruTile.TileInfo completed)
            {
                if (completed.Index == first.Index)
                {
                    initialReady.TrySetResult();
                }
                if (completed.Index == last.Index)
                {
                    lastReady.TrySetResult();
                }
            }
        }
    }

    [AvaloniaFact]
    public async Task LateRegionalOverviewCannotReplaceTheNewerViewportPage()
    {
        using SKBitmap image = new(8, 8);
        image.Erase(SKColors.ForestGreen);
        using SKData country = image.Encode(SKEncodedImageFormat.Png, 100);
        image.Erase(SKColors.SteelBlue);
        using SKData regional = image.Encode(SKEncodedImageFormat.Png, 100);
        byte[] blue = regional.ToArray();
        TaskCompletionSource oldRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource newRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IReadOnlyList<MapPreviewImage>> oldPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IReadOnlyList<MapPreviewImage>> newPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IReadOnlyList<MapFeature>> details = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PreviewRepository repository = new(country.ToArray(), detail: details.Task, preview: bounds =>
        {
            if (bounds.West < 27.5)
            {
                oldRequested.TrySetResult();
                return oldPage.Task;
            }
            newRequested.TrySetResult();
            return newPage.Task;
        });
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.DataChanged += OnChange;
        try
        {
            (double oldX, double y) = SphericalMercator.FromLonLat(27.2, 53.5);
            control.Map.Navigator.SetViewport(new Viewport(oldX, y, 7, 0, 128, 128), 0);
            await oldRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (double newX, _) = SphericalMercator.FromLonLat(27.8, 53.5);
            Viewport current = new(newX, y, 7, 0, 128, 128);
            control.Map.Navigator.SetViewport(current, 0);
            await newRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            newPage.SetResult([new(new(27.65, 53, 28, 54), blue)]);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using MemoryStream firstFrame = new MapRenderer().RenderToBitmapStream(current, control.Map.Layers);
            using SKBitmap first = SKBitmap.Decode(firstFrame.ToArray());
            Assert.Equal(SKColors.SteelBlue, first.GetPixel(64, 64));
            changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            oldPage.SetResult([new(new(27, 53, 27.35, 54), blue)]);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using MemoryStream lastFrame = new MapRenderer().RenderToBitmapStream(current, control.Map.Layers);
            using SKBitmap last = SKBitmap.Decode(lastFrame.ToArray());
            Assert.Equal(SKColors.SteelBlue, last.GetPixel(64, 64));
            Assert.Equal(2, layer.GetFeatures(current.ToExtent()!, current.Resolution).Count());
            ((Mapsui.Fetcher.IAsyncDataFetcher)layer).ClearCache();
            using MemoryStream clearedFrame = new MapRenderer().RenderToBitmapStream(current, control.Map.Layers);
            using SKBitmap cleared = SKBitmap.Decode(clearedFrame.ToArray());
            Assert.Equal(SKColors.ForestGreen, cleared.GetPixel(64, 64));
            Assert.Single(layer.GetFeatures(current.ToExtent()!, current.Resolution));
        }
        finally
        {
            layer.DataChanged -= OnChange;
            oldPage.TrySetResult([]);
            newPage.TrySetResult([]);
            details.SetResult([]);
        }
        void OnChange(object? sender, Mapsui.Fetcher.DataChangedEventArgs args)
        {
            if (args.Error is null && args.Info is not BruTile.TileInfo)
            {
                changed.TrySetResult();
            }
        }
    }

    [AvaloniaFact]
    public async Task RegionalOverviewReachesScreenWhileDetailIsStillLoading()
    {
        using SKBitmap tileImage = new(8, 8);
        tileImage.Erase(SKColors.ForestGreen);
        using SKData country = tileImage.Encode(SKEncodedImageFormat.Png, 100);
        tileImage.Erase(SKColors.SteelBlue);
        using SKData region = tileImage.Encode(SKEncodedImageFormat.Png, 100);
        TaskCompletionSource<IReadOnlyList<MapFeature>> details = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PreviewRepository repository = new(country.ToArray(), region.ToArray(), details.Task);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        (double x, double y) = SphericalMercator.FromLonLat(27.5, 53.5);
        Viewport view = new(x, y, 7, 37, 128, 128);
        MRect extent = view.ToExtent()!;
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.DataChanged += OnChange;
        try
        {
            control.Map.Navigator.SetViewport(view, 0);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using MemoryStream frame = new MapRenderer().RenderToBitmapStream(view, control.Map.Layers);
            using SKBitmap rendered = SKBitmap.Decode(frame.ToArray());
            Assert.Equal(SKColors.SteelBlue, rendered.GetPixel(64, 64));
            Mapsui.Styles.RasterStyle style = Assert.IsType<Mapsui.Styles.RasterStyle>(
                layer.GetFeatures(extent, view.Resolution).First().Styles.Single());
            SKImage[] images = style.TileCache.Values.Cast<BitmapInfo>().Select(info => info.Bitmap!).ToArray();
            Assert.Equal(2, images.Length);
            SKImage decodedCountry = Assert.IsType<BitmapInfo>(style.TileCache[
                Assert.IsType<RasterFeature>(layer.GetFeatures(extent, view.Resolution).First()).Raster!]).Bitmap!;
            SKImage decodedRegion = Assert.Single(images, image => !ReferenceEquals(image, decodedCountry));
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (x, y) = SphericalMercator.FromLonLat(27.8, 53.8);
            view = new Viewport(x, y, 7, 37, 128, 128);
            control.Map.Navigator.SetViewport(view, 0);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using MemoryStream nextFrame = new MapRenderer().RenderToBitmapStream(view, control.Map.Layers);
            using SKBitmap nextRendered = SKBitmap.Decode(nextFrame.ToArray());
            Assert.Equal(SKColors.SteelBlue, nextRendered.GetPixel(64, 64));
            Assert.Equal(IntPtr.Zero, decodedRegion.Handle);
            Assert.NotEqual(IntPtr.Zero, decodedCountry.Handle);
            images = style.TileCache.Values.Cast<BitmapInfo>().Select(info => info.Bitmap!).ToArray();
            Assert.Equal(2, images.Length);
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (x, y) = SphericalMercator.FromLonLat(27.75, 53.75);
            view = new Viewport(x, y, 7, 37, 128, 128);
            control.Map.Navigator.SetViewport(view, 0);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using MemoryStream adjacent = new MapRenderer().RenderToBitmapStream(view, control.Map.Layers);
            Assert.All(images, image => Assert.NotEqual(IntPtr.Zero, image.Handle));
            adapter.Dispose();
            Assert.All(images, image => Assert.Equal(IntPtr.Zero, image.Handle));
        }
        finally
        {
            layer.DataChanged -= OnChange;
            details.SetResult([]);
        }

        void OnChange(object? sender, Mapsui.Fetcher.DataChangedEventArgs args)
        {
            if (args.Error is null && args.Info is not BruTile.TileInfo)
            {
                ready.TrySetResult();
            }
        }
    }

    [AvaloniaFact]
    public async Task ShortPanAndTurnKeepNativeDetailWithoutWaitingForAnotherFetch()
    {
        using SKBitmap thumbnail = new(8, 8);
        thumbnail.Erase(SKColors.ForestGreen);
        using SKData png = thumbnail.Encode(SKEncodedImageFormat.Png, 100);
        PreviewRepository repository = new(png.ToArray());
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        double resolution = layer.TileSource.Schema.Resolutions[17].UnitsPerPixel;
        (double x, double y) = SphericalMercator.FromLonLat(27.5, 53.5);
        BruTile.TileInfo center = Assert.Single(layer.TileSource.Schema.GetTileInfos(new BruTile.Extent(x, y, x + 1, y + 1), 17));
        Viewport view = new(center.Extent.CenterX, center.Extent.CenterY, resolution, 0, 720, 480);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(layer.Busy) && !layer.Busy)
            {
                ready.TrySetResult();
            }
        };
        layer.RefreshData(new FetchInfo(new MSection(view.ToExtent()!, resolution)));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _ = layer.GetFeatures(view.ToExtent()!, resolution).ToArray();
        await Task.Delay(FadingTileRenderFetchStrategy.TransitionDuration);
        Viewport moved = view with { CenterX = view.CenterX + resolution * 150, Rotation = 20 };
        RasterFeature[] visible = layer.GetFeatures(moved.ToExtent()!, resolution).OfType<RasterFeature>().ToArray();
        Assert.Contains(visible, tile => tile.Extent!.MinX > view.ToExtent()!.MaxX);
        using MemoryStream frame = new MapRenderer().RenderToBitmapStream(moved, [layer]);
        using SKBitmap rendered = SKBitmap.Decode(frame.ToArray());
        SKColor background = new(244, 242, 233);
        Assert.Equal(background, rendered.GetPixel(360, 240));
        Assert.Equal(background, rendered.GetPixel(700, 240));
    }

    [AvaloniaFact]
    public async Task CompleteDetailKeepsCountryBeneathRotatedSeamsAndSkipsItOnAlignedView()
    {
        using SKBitmap tileImage = new(8, 8);
        tileImage.Erase(SKColors.ForestGreen);
        using SKData green = tileImage.Encode(SKEncodedImageFormat.Png, 100);
        byte[] overview = green.ToArray();
        PreviewRepository repository = new(overview);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        double resolution = layer.TileSource.Schema.Resolutions[15].UnitsPerPixel;
        (double x, double y) = SphericalMercator.FromLonLat(27.5, 53.5);
        Viewport view = new(x, y, resolution, 45, 600, 400);
        MRect area = view.ToExtent()!;
        BruTile.TileInfo[] tiles = layer.TileSource.Schema.GetTileInfos(
            new BruTile.Extent(area.MinX, area.MinY, area.MaxX, area.MaxY), 15).ToArray();
        BruTile.TileInfo center = Assert.Single(tiles, tile =>
            tile.Extent.MinX < x && x < tile.Extent.MaxX && tile.Extent.MinY < y && y < tile.Extent.MaxY);
        Assert.Equal(SKColors.ForestGreen, CenterPixel());
        RasterFeature country = Assert.IsType<RasterFeature>(layer.GetFeatures(area, resolution).First());
        Mapsui.Styles.RasterStyle countryStyle = Assert.IsType<Mapsui.Styles.RasterStyle>(Assert.Single(country.Styles));
        SKImage countryImage = Assert.IsType<BitmapInfo>(countryStyle.TileCache[country.Raster!]).Bitmap!;
        foreach (BruTile.TileInfo tile in tiles.Where(tile => tile.Index != center.Index))
        {
            await Fetch(tile);
        }
        Assert.Contains(overview, SelectedImages());
        Assert.DoesNotContain(layer.GetFeatures(area, resolution), feature => feature.Extent!.Width == center.Extent.Width);
        await Fetch(center);
        _ = SelectedImages().ToArray();
        await Task.Delay(FadingTileRenderFetchStrategy.TransitionDuration + TimeSpan.FromMilliseconds(30));
        Assert.Contains(overview, SelectedImages());
        Assert.Equal(new SKColor(244, 242, 233), CenterPixel());
        Assert.NotEqual(IntPtr.Zero, countryImage.Handle);
        view = new Viewport(x, y, resolution, 0, 600, 400);
        control.Map.Navigator.SetViewport(view, 0);
        area = view.ToExtent()!;
        Assert.DoesNotContain(overview, SelectedImages());
        Assert.NotEqual(IntPtr.Zero, countryImage.Handle);
        adapter.Dispose();
        Assert.Equal(IntPtr.Zero, countryImage.Handle);

        async Task Fetch(BruTile.TileInfo tile)
        {
            double cx = tile.Extent.CenterX;
            double cy = tile.Extent.CenterY;
            TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded(object? sender, Mapsui.Fetcher.DataChangedEventArgs args)
            {
                if (args.Info is BruTile.TileInfo completed && completed.Index == tile.Index)
                {
                    ready.TrySetResult();
                }
            }
            layer.DataChanged += Loaded;
            try
            {
                layer.RefreshData(new FetchInfo(new MSection(new MRect(cx, cy, cx + 1, cy + 1), resolution)));
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                layer.DataChanged -= Loaded;
            }
        }
        IEnumerable<byte[]> SelectedImages() => control.Map.Layers.SelectMany(item => item.GetFeatures(area, resolution))
            .OfType<RasterFeature>().Select(item => item.Raster!.Data);
        SKColor CenterPixel()
        {
            using MemoryStream frame = new MapRenderer().RenderToBitmapStream(view, control.Map.Layers);
            using SKBitmap image = SKBitmap.Decode(frame.ToArray());
            return image.GetPixel(300, 200);
        }
    }

    [AvaloniaTheory]
    [InlineData(27.4, 53.5, 120, 0)]
    [InlineData(27.6, 53.4, 7, 45)]
    [InlineData(27.2, 53.8, 1, 167)]
    public void FirstFrameShowsGeoreferencedMapBeforeAnyTileArrives(double lon, double lat, double scale, double bearing)
    {
        using SKBitmap thumbnail = new(8, 8);
        thumbnail.Erase(SKColors.ForestGreen);
        using SKData encoded = thumbnail.Encode(SKEncodedImageFormat.Png, 100);
        PreviewRepository repository = new(encoded.ToArray());
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        (double x, double y) = SphericalMercator.FromLonLat(lon, lat);
        Viewport view = new(x, y, scale, bearing, 128, 128);
        using MemoryStream frame = new MapRenderer().RenderToBitmapStream(view, control.Map.Layers);
        using SKBitmap rendered = SKBitmap.Decode(frame.ToArray());
        foreach (int pixelX in new[] { 5, 64, 122 })
        {
            foreach (int pixelY in new[] { 5, 64, 122 })
            {
                Assert.Equal(SKColors.ForestGreen, rendered.GetPixel(pixelX, pixelY));
            }
        }
    }

    private sealed class PreviewRepository(byte[] image, byte[]? region = null, Task<IReadOnlyList<MapFeature>>? detail = null,
        IReadOnlyList<MapPreviewImage>? pages = null,
        Func<GeoBounds, Task<IReadOnlyList<MapPreviewImage>>>? preview = null)
        : IGeodataRepository, IMapPreviewRepository
    {
        public DataPackageInfo Info { get; } = new("test", new(27, 53, 28, 54), "test", false, "test");
        public MapPreviewImage Overview => new(Info.Bounds, image);
        public Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
            detail?.WaitAsync(cancellationToken) ?? Task.FromResult<IReadOnlyList<MapFeature>>([]);
        public Task<IReadOnlyList<MapPreviewImage>> QueryPreviewsAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
            preview?.Invoke(bounds) ?? Task.FromResult<IReadOnlyList<MapPreviewImage>>(pages ?? (region is null ? [] : [new MapPreviewImage(
                bounds.West < 27.65 ? new(27, 53, 27.65, 54) : new(27.65, 53, 28, 54), region)]));
    }
}
