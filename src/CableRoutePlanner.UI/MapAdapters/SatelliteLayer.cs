using BruTile;
using CableRoutePlanner.Application;
using Mapsui;
using Mapsui.Fetcher;
using Mapsui.Layers;
using Mapsui.Rendering;
using Mapsui.Styles;
using Mapsui.Tiling.Fetcher;
using Mapsui.Tiling.Layers;

namespace CableRoutePlanner.UI.MapAdapters;

internal sealed class SatelliteLayer : TileLayer
{
    private readonly BackgroundTileSource _source;
    private readonly TileCacheLifetime _cacheLifetime;
    private bool _disposed;

    public SatelliteLayer(ISatelliteTiles tiles, SatelliteTileSet info)
        : this(new BackgroundTileSource(new SatelliteTileSource(tiles, info)))
    {
        MaxVisible = TileSource.Schema.Resolutions[info.MinimumZoom].UnitsPerPixel * Math.Sqrt(2);
    }

    private SatelliteLayer(BackgroundTileSource source) : this(source, new TileCacheLifetime(source))
    {
    }

    private SatelliteLayer(BackgroundTileSource source, TileCacheLifetime lifetime)
        : base(source, minTiles: 32, maxTiles: 64,
            dataFetchStrategy: new DataFetchStrategy(maxLevelsUp: 0),
            fetchTileAsFeature: lifetime.FetchAsync)
    {
        _source = source;
        _cacheLifetime = lifetime;
        Name = source.Name;
        Enabled = false;
        DataChanged += OnTileCompleted;
    }

    private void OnTileCompleted(object sender, DataChangedEventArgs args)
    {
        if (args.Info is TileInfo tile)
        {
            _cacheLifetime.Complete(tile);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(false);
            return;
        }
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Enabled = false;
        AbortFetch();
        _source.Dispose();
        // Finish any frame that already selected this layer before releasing Skia images.
        using MemoryLayer empty = new();
        VisibleFeatureIterator.IterateLayers(new Viewport(0, 0, 1, 0, 1, 1), [empty], 0,
            static (_, _, _, _, _, _) => { });
        if (Style is RasterStyle raster)
        {
            RasterStyleImages.Release(raster);
        }
        _cacheLifetime.Close(DisposeCache);
    }

    private void DisposeCache()
    {
        DataChanged -= OnTileCompleted;
        base.Dispose(true);
    }
}
