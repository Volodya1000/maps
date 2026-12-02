using BruTile;
using CableRoutePlanner.Application;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Fetcher;
using Mapsui.Layers;
using Mapsui.Rendering;
using Mapsui.Styles;
using Mapsui.Tiling.Fetcher;
using Mapsui.Tiling.Layers;

namespace CableRoutePlanner.UI.MapAdapters;

internal sealed class OfflineRasterLayer : TileLayer, ISourceLayer, IAsyncDataFetcher
{
    private readonly BackgroundTileSource _source;
    private readonly FadingTileRenderFetchStrategy _transition;
    private readonly TileCacheLifetime _cacheLifetime;
    private readonly RasterFeature? _country;
    private readonly Layer? _region;
    private readonly Navigator? _navigator;
    private static readonly TimeSpan NavigationPause = TimeSpan.FromMilliseconds(100);
    private readonly object _fetchGate = new();
    private Timer? _detailTimer;
    private FetchInfo? _pendingDetail;
    private long _requestedAt;
    private bool _initialDetailRequested;
    private readonly RasterStyle _previewStyle = new();
    private int _animationPending;
    private volatile bool _disposed;
    public ILayer SourceLayer { get; }

    public OfflineRasterLayer(ILayer source, IMapPreviewRepository? previews = null, Navigator? navigator = null)
        : this(source, new BackgroundTileSource(new OfflineRasterTileProvider(source)), new FadingTileRenderFetchStrategy())
    {
        _navigator = navigator;
        if (previews?.Overview is { } image)
        {
            _country = RegionalPreviewProvider.ToRaster(image, _previewStyle);
            _region = new Layer("Обзор региона")
            {
                DataSource = new RegionalPreviewProvider(previews, _country.Extent!, _previewStyle),
                MaxVisible = RegionalPreviewProvider.MaxResolution,
                Style = null
            };
            _region.DataChanged += OnPreviewCompleted;
        }
    }

    private OfflineRasterLayer(ILayer source, BackgroundTileSource tiles, FadingTileRenderFetchStrategy transition)
        : this(source, tiles, transition, new TileCacheLifetime(tiles))
    {
    }

    private OfflineRasterLayer(ILayer source, BackgroundTileSource tiles,
        FadingTileRenderFetchStrategy transition, TileCacheLifetime cacheLifetime)
        : base(tiles, minTiles: 96, maxTiles: 160,
            dataFetchStrategy: new DataFetchStrategy(maxLevelsUp: 1), renderFetchStrategy: transition,
            fetchTileAsFeature: cacheLifetime.FetchAsync)
    {
        SourceLayer = source;
        Name = source.Name;
        Style = null;
        _source = tiles;
        _transition = transition;
        _cacheLifetime = cacheLifetime;
        DataChanged += OnTileCompleted;
    }

    public override IEnumerable<Mapsui.IFeature> GetFeatures(Mapsui.MRect extent, double resolution)
    {
        if (_disposed)
        {
            return [];
        }
        IEnumerable<Mapsui.IFeature> features = base.GetFeatures(extent, resolution);
        if (_transition.IsAnimating && !_disposed)
        {
            Interlocked.Exchange(ref _animationPending, 1);
        }
        // Make the decision on the very selection that is about to be drawn:
        // an eviction or viewport change between two layers must not expose a hole.
        if (_country is null)
        {
            return features;
        }
        if (_transition.HasOpaqueExactCoverage)
        {
            // Rotated Skia bitmap edges can leave isolated subpixel seams even
            // when all tile rectangles cover the viewport. Keep the country
            // image underneath those seams, including independently drawn views.
            bool aligned = _navigator?.Viewport is { Rotation: 0 } view && view.Resolution == resolution
                && view.ToExtent() is { } visible && visible.MinX == extent.MinX && visible.MaxX == extent.MaxX
                && visible.MinY == extent.MinY && visible.MaxY == extent.MaxY;
            return aligned ? features : features.Prepend(_country);
        }
        RasterFeature[] regional = resolution <= RegionalPreviewProvider.MaxResolution
            ? _region!.GetFeatures(extent, resolution).OfType<RasterFeature>().ToArray() : [];
        // Mapsui caches decoded PNGs by MRaster identity. A regional query can
        // replace these objects while the country image remains in use.
        foreach (object key in _previewStyle.TileCache.Keys.ToArray())
        {
            if (!ReferenceEquals(key, _country.Raster) && !regional.Any(feature => ReferenceEquals(key, feature.Raster)))
            {
                RasterStyleImages.Release(_previewStyle, key);
            }
        }
        return regional.Prepend(_country).Concat(features);
    }

    void IAsyncDataFetcher.RefreshData(FetchInfo fetchInfo)
    {
        lock (_fetchGate)
        {
            if (_disposed || fetchInfo.Extent?.GetArea() is not > 0)
            {
                return;
            }
            _region?.RefreshData(fetchInfo);
            if (!_initialDetailRequested || _country is null)
            {
                _initialDetailRequested = true;
                RefreshData(fetchInfo);
                return;
            }
            if (_pendingDetail is null)
            {
                AbortFetch();
            }
            _pendingDetail = fetchInfo;
            _requestedAt = TimeProvider.System.GetTimestamp();
            _detailTimer ??= new Timer(ResumeDetail);
            _detailTimer.Change(NavigationPause, Timeout.InfiniteTimeSpan);
        }
    }

    private void ResumeDetail(object? state)
    {
        lock (_fetchGate)
        {
            if (_disposed || _pendingDetail is null)
            {
                return;
            }
            TimeSpan remaining = NavigationPause - TimeProvider.System.GetElapsedTime(_requestedAt);
            if (remaining > TimeSpan.Zero)
            {
                _detailTimer!.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            FetchInfo latest = _pendingDetail;
            _pendingDetail = null;
            RefreshData(latest);
        }
    }

    void IAsyncDataFetcher.AbortFetch()
    {
        _region?.AbortFetch();
        lock (_fetchGate)
        {
            _pendingDetail = null;
            _detailTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            AbortFetch();
        }
    }

    void IAsyncDataFetcher.ClearCache()
    {
        _region?.ClearCache();
        ClearCache();
    }

    private void OnPreviewCompleted(object sender, DataChangedEventArgs args) => OnDataChanged(args);

    public override bool UpdateAnimations()
    {
        // Keep one final frame when the transition expires, so opacity reaches 1.
        if (_disposed)
        {
            return false;
        }
        return _transition.IsAnimating || Interlocked.Exchange(ref _animationPending, 0) != 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(false);
            return;
        }

        if (!_disposed)
        {
            _disposed = true;
            lock (_fetchGate)
            {
                _pendingDetail = null;
                _detailTimer?.Dispose();
                _detailTimer = null;
            }
            Enabled = false;
            // Mapsui materializes features before drawing them. Synchronize once
            // with its screen iterator so an already selected image can finish
            // painting before releasing its native handle.
            using MemoryLayer empty = new();
            VisibleFeatureIterator.IterateLayers(new Viewport(0, 0, 1, 0, 1, 1), [empty], 0,
                static (_, _, _, _, _, _) => { });
            if (_region is not null)
            {
                _region.DataChanged -= OnPreviewCompleted;
                _region.AbortFetch();
                _region.Dispose();
                RasterStyleImages.Release(_previewStyle);
            }
            AbortFetch();
            _source.Dispose();
            _transition.Dispose();
            _cacheLifetime.Close(DisposeCache);
        }
    }

    private void OnTileCompleted(object sender, DataChangedEventArgs args)
    {
        if (args.Info is TileInfo tile)
        {
            _cacheLifetime.Complete(tile);
        }
    }

    private void DisposeCache()
    {
        // BruTile 5's Dispose enumerates without locking. Wait for dispatcher
        // acknowledgements, not only source completion, before disposing it.
        DataChanged -= OnTileCompleted;
        base.Dispose(true);
        SourceLayer.Dispose();
    }
}
