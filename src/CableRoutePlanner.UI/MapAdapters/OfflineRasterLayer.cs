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
    // Mapsui 4.1.9 can trim a RasterStyle cache to 32 entries at the
    // start of each frame. Reserve one entry per country overview.
    private const int MaximumRegionalImages = 31;
    private readonly BackgroundTileSource _source;
    private readonly FadingTileRenderFetchStrategy _transition;
    private readonly TileCacheLifetime _cacheLifetime;
    private readonly RasterFeature? _country;
    private readonly RasterFeature? _canopyCountry;
    private readonly Layer? _region;
    private readonly RegionalPreviewProvider? _previewProvider;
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

    public OfflineRasterLayer(ILayer source, IMapPreviewRepository? previews = null, Navigator? navigator = null, double screenScale = 1)
        : this(source, new BackgroundTileSource(new OfflineRasterTileProvider(source, (float)Math.Clamp(screenScale, 1, 2))), new FadingTileRenderFetchStrategy())
    {
        _navigator = navigator;
        if (previews?.Overview is { } image)
        {
            _country = RegionalPreviewProvider.ToRaster(image.Bounds, image.Png, _previewStyle);
            if (image.CanopyPng is { } png)
            {
                _canopyCountry = RegionalPreviewProvider.ToRaster(image.Bounds, png, _previewStyle);
                _transition.HasCanopyPreview = true;
            }
            _previewProvider = new RegionalPreviewProvider(previews, _country.Extent!, _previewStyle);
            _region = new Layer("Обзор региона")
            {
                DataSource = _previewProvider,
                MaxVisible = RegionalPreviewProvider.MaxResolution,
                Style = null
            };
            if (_canopyCountry is not null)
            {
                _region.FetchingPostponedInMilliseconds = 0;
            }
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
        RasterFeature? country = _transition.UseCanopyPreview ? _canopyCountry : _country;
        if (country is null)
        {
            return features;
        }
        Viewport? camera = _navigator?.Viewport is { } current && current.Resolution == resolution
            && extent.Equals(current.ToExtent()) ? current : null;
        // Rotated exact tiles can leave subpixel seams. Keep the country beneath
        // them, also when a caller renders a view independently of the navigator.
        RasterFeature[] regional = !_transition.HasOpaqueExactCoverage && resolution <= RegionalPreviewProvider.MaxResolution
            ? SelectRegionalImages(extent, resolution, camera) : [];
        // Mapsui caches decoded PNGs by MRaster identity. A regional query can
        // replace these objects while the country image remains in use.
        // Keep the country decoded across settled and moving frames. Reopening
        // a cold area then needs no new decode on the screen thread.
        if (_previewStyle.TileCache.Count > 1 || (_previewStyle.TileCache.Count == 1
            && !_previewStyle.TileCache.ContainsKey(country.Raster!)))
        {
            foreach (object key in _previewStyle.TileCache.Keys.ToArray())
            {
                if (!ReferenceEquals(key, _country?.Raster) && !ReferenceEquals(key, _canopyCountry?.Raster)
                    && !regional.Any(feature => ReferenceEquals(key, feature.Raster)))
                {
                    RasterStyleImages.Release(_previewStyle, key);
                }
            }
        }
        return _transition.HasOpaqueExactCoverage && camera is { Rotation: 0 }
            ? features : regional.Prepend(country).Concat(features);
    }

    private RasterFeature[] SelectRegionalImages(MRect extent, double resolution, Viewport? camera)
    {
        MPoint center = extent.Centroid;
        double radians = (camera?.Rotation ?? 0) * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(radians)), sine = Math.Abs(Math.Sin(radians));
        // Render one atomically published page, not Mapsui's worker-populated
        // cache. The country always covers the periphery of the current page.
        return _previewProvider!.PublishedFeatures(_transition.UseCanopyPreview)
            .Where(feature => feature.Extent is { } bounds && extent.Intersects(bounds) && OnScreen(bounds))
            .OrderBy(feature => DistanceSquared(feature.Extent!.Centroid))
            .ThenBy(feature => feature.Extent!.MinX).ThenBy(feature => feature.Extent!.MinY)
            .Take(_canopyCountry is null ? MaximumRegionalImages : MaximumRegionalImages - 1).ToArray();

        bool OnScreen(MRect bounds)
        {
            if (camera is not { } view || view.Rotation == 0)
            {
                return true;
            }
            // The world-axis overlap was checked above. For two rectangles,
            // checking the screen axes as well gives the rotated intersection.
            MPoint tileCenter = bounds.Centroid;
            MPoint screen = view.WorldToScreen(tileCenter.X, tileCenter.Y);
            double halfWidth = (bounds.Width * cosine + bounds.Height * sine) / (2 * resolution);
            double halfHeight = (bounds.Width * sine + bounds.Height * cosine) / (2 * resolution);
            return screen.X + halfWidth > 0 && screen.X - halfWidth < view.Width
                && screen.Y + halfHeight > 0 && screen.Y - halfHeight < view.Height;
        }

        double DistanceSquared(MPoint point)
        {
            double dx = point.X - center.X, dy = point.Y - center.Y;
            return dx * dx + dy * dy;
        }
    }

    void IAsyncDataFetcher.RefreshData(FetchInfo fetchInfo)
    {
        lock (_fetchGate)
        {
            if (_disposed || fetchInfo.Extent?.GetArea() is not > 0)
            {
                return;
            }
            // Mapsui Layer ignores continuous changes. The offline previews are ready to
            // read, so let its dispatcher coalesce these requests while the finger moves.
            _region?.RefreshData(_canopyCountry is not null && fetchInfo.ChangeType == ChangeType.Continuous
                ? new FetchInfo(fetchInfo.Section, fetchInfo.CRS) : fetchInfo);
            // Mapsui replaces pending tile requests on viewport changes. Don't keep postponing
            // the first detailed forest tile for the entire duration of a continuous gesture.
            if (!_initialDetailRequested || _country is null || _canopyCountry is not null)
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
        _previewProvider?.ClearCache();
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
