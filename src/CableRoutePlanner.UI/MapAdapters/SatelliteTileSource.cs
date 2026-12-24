using BruTile;
using BruTile.Predefined;
using CableRoutePlanner.Application;
using SkiaSharp;

namespace CableRoutePlanner.UI.MapAdapters;

internal sealed class SatelliteTileSource(ISatelliteTiles tiles, SatelliteTileSet info) : ITileSource
{
    private const int TilePixels = 256;

    // Keep coarse levels to prevent a country view from enumerating millions
    // of tiles when the package only contains a small high-detail area.
    public ITileSchema Schema { get; } = new GlobalSphericalMercator(0, info.MaximumZoom);
    public string Name => "Спутник";
    public Attribution Attribution { get; } = new();

    public Task<byte[]?> GetTileAsync(TileInfo tileInfo)
    {
        TileIndex index = tileInfo.Index;
        byte[]? data = tiles.ReadTile(index.Level, index.Col, index.Row);
        return Task.FromResult(data is not null && IsValidImage(data) ? data : null);
    }

    // Never pass a damaged or unexpectedly large image to the map renderer.
    private static bool IsValidImage(byte[] data)
    {
        using MemoryStream stream = new(data, writable: false);
        using SKCodec codec = SKCodec.Create(stream, out SKCodecResult result);
        if (result != SKCodecResult.Success || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png)
            || codec.Info.Width != TilePixels || codec.Info.Height != TilePixels)
        {
            return false;
        }
        using SKBitmap decoded = new(TilePixels, TilePixels);
        return codec.GetPixels(decoded.Info, decoded.GetPixels()) == SKCodecResult.Success;
    }
}
