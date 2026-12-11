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
    public void FourColoursRespectHolesUnknownMeasurementsAndBlockSeams()
    {
        const int X = 270076, Y = 1080010;
        Coordinate At(double x, double y) => new((X + x) / 10000, (Y + y) / 20000);
        LinearRing Box(double left, double bottom, double right, double top) => new(
            [At(left, bottom), At(right, bottom), At(right, top), At(left, top), At(left, bottom)]);
        Polygon forest = new(Box(0, 0, 7, 4), [Box(1.2, 2.2, 1.8, 2.8)]);
        CanopyBlock left = new(X / 128, Y / 128, new byte[128 * 128]) { DisplayClasses = new byte[128 * 128] };
        CanopyBlock right = new(X / 128 + 1, Y / 128, new byte[128 * 128]) { DisplayClasses = new byte[128 * 128] };
        for (int y = Y; y < Y + 4; y++)
        {
            for (int x = X; x < X + 7; x++)
            {
                CanopyBlock block = x / 128 == left.Column ? left : right;
                block.DisplayClasses![y % 128 * 128 + x % 128] = x - X < 5 ? (byte)Math.Min(x - X + 1, 4) : (byte)0;
            }
        }
        MapFeature measured = new(1, TerrainKind.Forest, forest.AsBinary(), "") { CanopyBlocks = [left, right] };
        (double west, double south) = SphericalMercator.FromLonLat(At(-1, -1).X, At(-1, -1).Y);
        (double east, double north) = SphericalMercator.FromLonLat(At(8, 5).X, At(8, 5).Y);
        MRect extent = new(west, south, east, north);
        CanopyRasterFeature raster = CanopyRasterizer.Create([measured], extent, extent.Width / 450, default);
        using SKBitmap bitmap = SKBitmap.Decode(raster.Raster!.Data);
        SKColor ColourAt(double x, double y)
        {
            (double mx, double my) = SphericalMercator.FromLonLat(At(x, y).X, At(x, y).Y);
            return bitmap.GetPixel((int)((mx - west) / extent.Width * bitmap.Width),
                (int)((north - my) / extent.Height * bitmap.Height));
        }
        Assert.Equal(new SKColor(219, 235, 185), ColourAt(0.5, 1));
        Assert.Equal(new SKColor(171, 207, 143), ColourAt(1.5, 1));
        Assert.Equal(new SKColor(116, 173, 112), ColourAt(2.5, 1));
        Assert.Equal(new SKColor(52, 118, 78), ColourAt(3.5, 1));
        Assert.Equal(ColourAt(3.5, 1), ColourAt(4.5, 1));
        Assert.Equal(0, ColourAt(1.5, 2.5).Alpha);
        Assert.Equal(0, ColourAt(5.5, 1).Alpha);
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
}
