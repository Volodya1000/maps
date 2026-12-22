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

// Only sent to OfflineRasterTileProvider, which can paint directly into its final surface.
internal sealed class CanopyTileFeature(MRect extent, MapFeature[] forests) : RectFeature(extent)
{
    public MapFeature[] Forests { get; } = forests;
}

/// <summary>Samples display pixels without polygonising or dissolving the measured grid.</summary>
internal static class CanopyRasterizer
{
    private const int MaximumImageSide = 1024;
    // Match the country and regional PNGs in research/chmv2/country/previews.py.
    // Larger lightness steps at the dense end keep 60%, 70%, 80% and 90% distinct.
    private static readonly SKColor[] Colours = new SKColor[CanopyBlock.DisplayBandCount + 1]
    {
        SKColors.Transparent,
        new(228, 241, 189), new(208, 233, 165), new(185, 223, 144), new(160, 210, 127), new(133, 197, 113),
        new(104, 182, 103), new(75, 165, 97), new(49, 137, 90), new(27, 107, 75), new(11, 75, 57)
    };

    internal static CanopyRasterFeature Create(IReadOnlyList<MapFeature> forests, MRect extent,
        double resolution, CancellationToken cancellationToken)
    {
        // Match the highest supported screen density. Bound work for non-tile callers too.
        double pixelSize = Math.Max(resolution / 2, Math.Max(extent.Width, extent.Height) / MaximumImageSide);
        int width = Math.Clamp((int)Math.Ceiling(extent.Width / pixelSize), 1, MaximumImageSide);
        int height = Math.Clamp((int)Math.Ceiling(extent.Height / pixelSize), 1, MaximumImageSide);
        using SKBitmap clipped = new(width, height);
        using SKCanvas canvas = new(clipped);
        canvas.Clear(SKColors.Transparent);
        Draw(canvas, forests, extent, width, height, SKColors.Transparent, cancellationToken);
        using SKData png = clipped.Encode(SKEncodedImageFormat.Png, 100);
        CanopyRasterFeature result = new(new MRaster(png.ToArray(), extent));
        result.Styles.Add(new RasterStyle());
        return result;
    }

    internal static void Draw(SKCanvas canvas, IReadOnlyList<MapFeature> forests, MRect extent,
        int width, int height, SKColor unknown, CancellationToken cancellationToken)
    {
        using SKBitmap samples = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        SampleGrid(samples, forests, extent, unknown, cancellationToken);
        using SKShader shader = samples.ToShader();
        using SKPaint paint = new() { Shader = shader, IsAntialias = true };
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
                canvas.DrawPath(path, paint);
            }
        }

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

    private static void SampleGrid(SKBitmap samples, IReadOnlyList<MapFeature> forests, MRect extent,
        SKColor unknown, CancellationToken token)
    {
        // A database query shares one block list among all its woodland polygons.
        Dictionary<(int X, int Y), CanopyBlock> blocks = [];
        foreach (IReadOnlyList<CanopyBlock> group in forests.Select(forest => forest.CanopyBlocks).Distinct())
        {
            foreach (CanopyBlock block in group)
            {
                blocks.TryAdd((block.Column, block.Row), block);
            }
        }
        int width = samples.Width, height = samples.Height;
        int[] columns = new int[width];
        for (int x = 0; x < width; x++)
        {
            (double longitude, _) = SphericalMercator.ToLonLat(extent.MinX + (x + 0.5) * extent.Width / width, 0);
            columns[x] = (int)Math.Floor(longitude * CanopyBlock.ColumnsPerDegree);
        }

        // BGRA bytes are the native word layout of SKColor on our little-endian targets.
        using SKPixmap pixmap = samples.PeekPixels();
        Span<SKColor> pixels = pixmap.GetPixelSpan<SKColor>();
        int previous = int.MinValue;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            (_, double latitude) = SphericalMercator.ToLonLat(0, extent.MaxY - (y + 0.5) * extent.Height / height);
            int row = (int)Math.Floor(latitude * CanopyBlock.RowsPerDegree);
            Span<SKColor> line = pixels.Slice(y * width, width);
            if (row == previous)
            {
                pixels.Slice((y - 1) * width, width).CopyTo(line);
                continue;
            }
            previous = row;
            FillRow(line, columns, row, blocks, unknown);
        }
    }

    private static void FillRow(Span<SKColor> line, int[] columns, int row,
        Dictionary<(int X, int Y), CanopyBlock> blocks, SKColor unknown)
    {
        const int Side = CanopyBlock.Side;
        int offset = row % Side * Side;
        int x = 0;
        while (x < line.Length)
        {
            int blockX = columns[x] / Side;
            int limit = (blockX + 1) * Side;
            blocks.TryGetValue((blockX, row / Side), out CanopyBlock? block);
            byte[]? bands = block?.DisplayClasses;
            do
            {
                int band = bands?[offset + columns[x] % Side] ?? 0;
                line[x] = band == 0 ? unknown : Colours[band];
                x++;
            }
            while (x < line.Length && columns[x] < limit);
        }
    }
}
