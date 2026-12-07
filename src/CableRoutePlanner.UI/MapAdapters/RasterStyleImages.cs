using Mapsui.Rendering.Skia;
using Mapsui.Styles;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class RasterStyleImages
{
    // Each offline style owns the images decoded for its raster keys by Mapsui.
    // BitmapInfo wraps the native image but does not implement IDisposable.
    public static void Release(RasterStyle style)
    {
        foreach (object key in style.TileCache.Keys.ToArray())
        {
            Release(style, key);
        }
    }

    public static void Release(RasterStyle style, object raster)
    {
        if (style.TileCache.TryGetValue(raster, out Mapsui.Rendering.IBitmapInfo? info) && info is BitmapInfo decoded)
        {
            decoded.Bitmap?.Dispose();
        }
        style.TileCache.Remove(raster);
    }
}
