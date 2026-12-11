using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SkiaSharp;

namespace CableRoutePlanner.UI.MapAdapters;

internal sealed class CanopyRasterFeature(MRaster raster) : RasterFeature(raster);

/// <summary>Samples display pixels without polygonising or dissolving the measured grid.</summary>
internal static class CanopyRasterizer
{
    private const int MaximumImageSide = 1024;
    private static readonly SKColor[] Colours =
    [SKColors.Transparent, new(219, 235, 185), new(171, 207, 143), new(116, 173, 112), new(52, 118, 78)];

    internal static CanopyRasterFeature Create(IReadOnlyList<MapFeature> forests, MRect extent,
        double resolution, CancellationToken cancellationToken)
    {
        // Match the highest supported screen density. Bound work for non-tile callers too.
        double pixelSize = Math.Max(resolution / 2, Math.Max(extent.Width, extent.Height) / MaximumImageSide);
        int width = Math.Clamp((int)Math.Ceiling(extent.Width / pixelSize), 1, MaximumImageSide);
        int height = Math.Clamp((int)Math.Ceiling(extent.Height / pixelSize), 1, MaximumImageSide);
        Dictionary<(int X, int Y), CanopyBlock> blocks = forests.SelectMany(forest => forest.CanopyBlocks)
            .DistinctBy(block => (block.Column, block.Row)).ToDictionary(block => (block.Column, block.Row));
        int[] columns = new int[width];
        for (int x = 0; x < width; x++)
        {
            (double longitude, _) = SphericalMercator.ToLonLat(extent.MinX + (x + 0.5) * extent.Width / width, 0);
            columns[x] = (int)Math.Floor(longitude * CanopyBlock.ColumnsPerDegree);
        }
        SKColor[] pixels = new SKColor[width * height];
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (_, double latitude) = SphericalMercator.ToLonLat(0, extent.MaxY - (y + 0.5) * extent.Height / height);
            int row = (int)Math.Floor(latitude * CanopyBlock.RowsPerDegree);
            for (int x = 0; x < width; x++)
            {
                int column = columns[x];
                if (blocks.TryGetValue((column / CanopyBlock.Side, row / CanopyBlock.Side), out CanopyBlock? block)
                    && block.DisplayClasses is { } bands)
                {
                    pixels[y * width + x] = Colours[bands[row % CanopyBlock.Side * CanopyBlock.Side + column % CanopyBlock.Side]];
                }
            }
        }
        using SKBitmap samples = new(width, height);
        samples.Pixels = pixels;
        using SKBitmap clipped = new(width, height);
        using SKCanvas canvas = new(clipped);
        canvas.Clear(SKColors.Transparent);
        using SKPaint paint = new() { IsAntialias = true };
        WKBReader reader = new();
        foreach (MapFeature forest in forests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry geometry = reader.Read(forest.Wkb);
            foreach (Polygon polygon in NetTopologySuite.Geometries.Utilities.PolygonExtracter.GetPolygons(geometry).Cast<Polygon>())
            {
                using SKPath path = new() { FillType = SKPathFillType.EvenOdd };
                AddRing(path, polygon.ExteriorRing);
                for (int hole = 0; hole < polygon.NumInteriorRings; hole++)
                {
                    AddRing(path, polygon.GetInteriorRingN(hole));
                }
                canvas.Save();
                canvas.ClipPath(path, antialias: true);
                canvas.DrawBitmap(samples, 0, 0, paint);
                canvas.Restore();
            }
        }
        using SKImage image = SKImage.FromBitmap(clipped);
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        CanopyRasterFeature result = new(new MRaster(png.ToArray(), extent));
        result.Styles.Add(new RasterStyle());
        return result;

        void AddRing(SKPath path, LineString ring)
        {
            CoordinateSequence coordinates = ring.CoordinateSequence;
            for (int i = 0; i < coordinates.Count; i++)
            {
                (double x, double y) = SphericalMercator.FromLonLat(coordinates.GetX(i), coordinates.GetY(i));
                float px = (float)((x - extent.MinX) / extent.Width * width);
                float py = (float)((extent.MaxY - y) / extent.Height * height);
                if (i == 0)
                {
                    path.MoveTo(px, py);
                }
                else
                {
                    path.LineTo(px, py);
                }
            }
            path.Close();
        }
    }
}
