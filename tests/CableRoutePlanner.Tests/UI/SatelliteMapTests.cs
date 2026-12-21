using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using BruTile;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Rendering.Skia;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Avalonia;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SatelliteMapTests
{
    [AvaloniaTheory]
    [InlineData(320, true)]
    [InlineData(1280, false)]
    public async Task TappingSatelliteShowsCreditedPixelsAndRestoresTheMapWithoutMovingIt(int width, bool android)
    {
        using TemporaryDirectory map = new();
        const string attribution = "© Synthetic satellite imagery, created for offline testing on desktop and mobile devices";
        SatelliteFixture.Create(map.DirectoryPath, attribution: attribution);
        using ServiceProvider services = CreateMapServices(map.DirectoryPath);
        MapView view = services.GetRequiredService<MapView>();
        view.ViewModel = services.GetRequiredService<MapViewModel>();
        using MapControl control = view.FindControl<MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = 780 };
        window.Show();
        try
        {
            view.FindControl<MapOverlayControlsView>("MapOverlay")!.SetAndroidLayout(android);
            using HeadlessTouch touch = new(window);
            ToggleButton toggle = view.GetVisualDescendants().OfType<ToggleButton>().Single(button => Equals(button.Content, "Спутник"));
            Avalonia.Point target = await touch.TargetAsync(toggle);
            Assert.True(toggle.Bounds.Height >= 48);
            Assert.False(toggle.IsChecked);
            TextBlock credit = view.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == attribution);
            Assert.False(credit.IsEffectivelyVisible);
            Viewport camera = control.Map.Navigator.Viewport;
            SKColor background = new(244, 242, 233);
            await HeadlessTouch.UntilAsync(() => CentrePixel(control) == background, "OSM was not rendered.");

            touch.Send(RawPointerEventType.TouchBegin, target);
            touch.Send(RawPointerEventType.TouchEnd, target);

            Assert.True(toggle.IsChecked);
            Assert.True(credit.IsEffectivelyVisible);
            Assert.Equal(camera, control.Map.Navigator.Viewport);
            SatelliteLayer satellite = Assert.Single(control.Map.Layers.OfType<SatelliteLayer>());
            await HeadlessTouch.UntilAsync(() => !satellite.Busy && CentrePixel(control) == SKColors.Magenta,
                "Satellite image was not rendered.");
            touch.Send(RawPointerEventType.TouchBegin, target);
            touch.Send(RawPointerEventType.TouchEnd, target);
            Assert.False(toggle.IsChecked);
            Assert.False(credit.IsEffectivelyVisible);
            Assert.Equal(camera, control.Map.Navigator.Viewport);
            Assert.Equal(background, CentrePixel(control));
            Assert.Empty(view.ViewModel.Points);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrBrokenDatabaseKeepsTheStandardMapAndHidesTheToggle(bool broken)
    {
        using TemporaryDirectory map = new();
        if (broken)
        {
            File.WriteAllText(Path.Combine(map.DirectoryPath, "satellite.mbtiles"), "Not SQLite");
        }
        using ServiceProvider services = CreateMapServices(map.DirectoryPath);
        MapView view = services.GetRequiredService<MapView>();
        view.ViewModel = services.GetRequiredService<MapViewModel>();
        using MapControl control = view.FindControl<MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = 360, Height = 780 };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<ToggleButton>(),
                button => button.IsEffectivelyVisible && Equals(button.Content, "Спутник"));
            Assert.Equal("Офлайн OSM", Assert.Single(control.Map.Layers.OfType<TileLayer>()).Name);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(256)]
    [InlineData(512)]
    public async Task OnlyDecodableStandardJpegTilesReachTheRenderer(int size)
    {
        using TemporaryDirectory directory = new();
        byte[] bytes = size == 0 ? [1, 2, 3] : SatelliteFixture.Image(SKEncodedImageFormat.Jpeg, size);
        SatelliteFixture.Create(directory.DirectoryPath, format: "jpg", image: bytes);
        using MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new MemoryData().Info.Bounds, null, new MbTilesSatellite(directory.DirectoryPath));
        adapter.SetSatelliteVisible(true);
        ITileSource source = Assert.Single(control.Map.Layers.OfType<TileLayer>()).TileSource;

        byte[]? tile = await source.GetTileAsync(new TileInfo { Index = new TileIndex(4710, 2630, 13) });

        Assert.Equal(size == 256 ? bytes : null, tile);
        Assert.Null(await source.GetTileAsync(new TileInfo { Index = new TileIndex(4711, 2630, 13) }));
    }

    [AvaloniaFact]
    public async Task RouteStaysAboveImageryAndContinuesAcrossAMissingTile()
    {
        using TemporaryDirectory directory = new();
        SatelliteFixture.Create(directory.DirectoryPath);
        using MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new MemoryData().Info.Bounds, null, new MbTilesSatellite(directory.DirectoryPath));
        adapter.SetSatelliteVisible(true);
        TileLayer layer = Assert.Single(control.Map.Layers.OfType<TileLayer>());
        ITileSchema schema = layer.TileSource.Schema;
        double resolution = schema.Resolutions[13].UnitsPerPixel;
        (double x, double y) = Mapsui.Projections.SphericalMercator.FromLonLat(27.003, 54.003);
        Extent tile = Assert.Single(schema.GetTileInfos(new Extent(x, y, x + 1, y + 1), 13)).Extent;
        Viewport viewport = new(tile.MaxX, tile.CenterY, resolution, 0, 256, 128);
        GeoCoordinate AtOffset(int pixels)
        {
            (double lon, double lat) = Mapsui.Projections.SphericalMercator.ToLonLat(tile.MaxX + pixels * resolution, tile.CenterY);
            return new(lat, lon);
        }
        RouteAlternative route = new(Guid.NewGuid(), "Synthetic", [AtOffset(-100), AtOffset(100)],
            new(562, 0, 562, 0, 0, 0, 562, null));
        adapter.SetRoutes([route], route.Id);
        layer.RefreshData(new FetchInfo(new MSection(viewport.ToExtent(), resolution)));
        await HeadlessTouch.UntilAsync(() => !layer.Busy && layer.GetFeatures(viewport.ToExtent(), resolution).Any(),
            "Tile was not loaded.");

        using MemoryStream image = new MapRenderer().RenderToBitmapStream(viewport, control.Map.Layers,
            new Mapsui.Styles.Color(244, 242, 233));
        using SKBitmap bitmap = SKBitmap.Decode(image.ToArray());

        Assert.Equal(SKColors.Magenta, bitmap.GetPixel(64, 32));
        Assert.Equal(new SKColor(244, 242, 233), bitmap.GetPixel(192, 32));
        Assert.Equal(new SKColor(26, 111, 210), bitmap.GetPixel(64, 64));
        Assert.Equal(new SKColor(26, 111, 210), bitmap.GetPixel(192, 64));
    }

    private static ServiceProvider CreateMapServices(string directory)
    {
        // The base map has independent background fetches that can outlive the window.
        // Keep the synthetic OSM data in memory and exercise the real MBTiles store.
        return new ServiceCollection()
            .AddInfrastructure()
            .AddPersistence(directory, Path.Combine(directory, "settings.json"))
            .AddSingleton<IGeodataRepository>(new MemoryData())
            .AddSingleton<IPlanningSession, PlanningSession>()
            .AddPresentation()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static SKColor CentrePixel(MapControl control)
    {
        Viewport viewport = control.Map.Navigator.Viewport;
        using MemoryStream image = new MapRenderer().RenderToBitmapStream(viewport, control.Map.Layers);
        using SKBitmap bitmap = SKBitmap.Decode(image.ToArray());
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }
}
