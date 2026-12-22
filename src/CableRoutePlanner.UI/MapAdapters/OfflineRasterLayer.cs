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
    private static readonly TimeSpan DetailRefreshInterval = TimeSpan.FromMilliseconds(100);
    private readonly object _fetchGate = new();
    private Timer? _detailTimer;
    private FetchInfo? _pendingDetail;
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
            _transition.HasPreview = true;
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
        : base(tiles, minExtraTiles: 96, maxExtraTiles: 160,
            dataFetchStrategy: new ViewportFetchStrategy(), renderFetchStrategy: transition,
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

    private sealed class ViewportFetchStrategy : IDataFetchStrategy
    {
        private const double ParentPrefetchMaxMetresPerPixel = 5;
        private readonly DataFetchStrategy _visible = new(maxLevelsUp: 1);

        public IList<TileInfo> Get(ITileSchema schema, Extent extent, int level)
        {
            IList<TileInfo> requested = _visible.Get(schema, extent, level);
            double units = schema.Resolutions[level].UnitsPerPixel;
            double margin = schema.GetTileWidth(level) * units;
            if (extent.Width <= margin && extent.Height <= margin)
            {
                return requested;
            }

            // Visible work comes first. At street scale also warm the next
            // zoom-out view, which spans twice the world width and height.
            HashSet<TileIndex> known = requested.Select(tile => tile.Index).ToHashSet();
            AddMargin(level, margin, margin);
            if (units <= ParentPrefetchMaxMetresPerPixel && requested.FirstOrDefault(tile => tile.Index.Level != level) is { } parent)
            {
                AddMargin(parent.Index.Level, extent.Width / 2, extent.Height / 2);
            }
            return requested;

            void AddMargin(int zoom, double dx, double dy)
            {
                Extent padded = new(extent.MinX - dx, extent.MinY - dy, extent.MaxX + dx, extent.MaxY + dy);
                foreach (TileInfo tile in schema.GetTileInfos(padded, zoom))
                {
                    if (known.Add(tile.Index))
                    {
                        requested.Add(tile);
                    }
                }
            }
        }
    }

    public override IEnumerable<Mapsui.IFeature> GetFeatures(Mapsui.MRect extent, double resolution)
    {
        if (_disposed)
        {
            return [];
        }
        Viewport? camera = _navigator?.Viewport is { } current && current.Resolution == resolution
            && extent.Equals(current.ToExtent()) ? current : null;
        _transition.Camera = camera;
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
        // Rotated exact tiles can leave subpixel seams. Keep the country beneath
        // them, also when a caller renders a view independently of the navigator.
        RasterFeature[] regional = !features.Any() && resolution <= RegionalPreviewProvider.MaxResolution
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
        // Regional images form a non-overlapping grid. A page left from a pan
        // must cover this view too, or its edge cuts across the country image.
        const double projectionTolerancePixels = 0.01;
        int limit = _canopyCountry is null ? MaximumRegionalImages : MaximumRegionalImages - 1;
        List<RasterFeature> visible = [];
        double coveredArea = 0;
        foreach (RasterFeature feature in _previewProvider!.PublishedFeatures(_transition.UseCanopyPreview))
        {
            if (feature.Extent is not { } bounds || !extent.Intersects(bounds))
            {
                continue;
            }
            double width = Math.Min(bounds.MaxX, extent.MaxX) - Math.Max(bounds.MinX, extent.MinX);
            double height = Math.Min(bounds.MaxY, extent.MaxY) - Math.Max(bounds.MinY, extent.MinY);
            coveredArea += width * height;
            if (OnScreen(bounds, camera))
            {
                visible.Add(feature);
                if (visible.Count > limit)
                {
                    return [];
                }
            }
        }
        double tolerance = projectionTolerancePixels * resolution * (extent.Width + extent.Height);
        return coveredArea + tolerance >= extent.GetArea() ? visible.ToArray() : [];
    }

    internal static bool OnScreen(MRect bounds, Viewport? camera)
    {
        if (camera is not { } view || view.Rotation == 0)
        {
            return true;
        }
        // The world-axis overlap was checked above. Check the two screen axes too.
        double radians = view.Rotation * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(radians)), sine = Math.Abs(Math.Sin(radians));
        MPoint tileCenter = bounds.Centroid;
        MPoint screen = view.WorldToScreen(tileCenter.X, tileCenter.Y);
        double halfWidth = (bounds.Width * cosine + bounds.Height * sine) / (2 * view.Resolution);
        double halfHeight = (bounds.Width * sine + bounds.Height * cosine) / (2 * view.Resolution);
        return screen.X + halfWidth > 0 && screen.X - halfWidth < view.Width
            && screen.Y + halfHeight > 0 && screen.Y - halfHeight < view.Height;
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
            // Coalesce rapid camera changes without restarting the delay on
            // every mouse move. Long gestures still receive fresh detail.
            if (_pendingDetail is null)
            {
                _detailTimer ??= new Timer(ResumeDetail);
                _detailTimer.Change(DetailRefreshInterval, Timeout.InfiniteTimeSpan);
            }
            _pendingDetail = fetchInfo;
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
