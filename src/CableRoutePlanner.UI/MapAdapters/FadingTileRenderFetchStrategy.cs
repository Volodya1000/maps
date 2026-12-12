using BruTile;
using BruTile.Cache;
using CableRoutePlanner.Application;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Styles;
using Mapsui.Tiling.Rendering;

namespace CableRoutePlanner.UI.MapAdapters;

public sealed class FadingTileRenderFetchStrategy(TimeProvider? clock = null)
    : IRenderFetchStrategy, IDisposable
{
    public static TimeSpan TransitionDuration { get; } = TimeSpan.FromMilliseconds(200);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<TileIndex, TileState> _states = [];
    private readonly HashSet<TileIndex> _coveredByChildren = [];
    private double _lastUnitsPerPixel = double.PositiveInfinity;
    private bool _disposed;
    private long? _animationStarted;
    public bool IsAnimating => !_disposed && _animationStarted is { } started
        && _clock.GetElapsedTime(started) < TransitionDuration;
    internal bool HasCanopyPreview { get; set; }
    internal bool UseCanopyPreview { get; private set; }
    internal bool HasOpaqueExactCoverage { get; private set; }

    private sealed class TileState(RasterFeature original)
    {
        public RasterFeature Original { get; } = original;
        public RasterStyle Style { get; } = new();
        public RasterFeature Display { get; } = new(original.Raster);
        public long Started { get; set; }
        public bool DetailWasShown { get; set; }
        public bool CanFade { get; set; }
    }

    public IList<IFeature> Get(MRect extent, double resolution, ITileSchema schema, ITileCache<IFeature?> memoryCache)
    {
#if NET6_0
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(FadingTileRenderFetchStrategy));
        }
#else
        ObjectDisposedException.ThrowIf(_disposed, this);
#endif
        foreach (TileIndex key in _states.Keys.ToArray())
        {
            if (!ReferenceEquals(memoryCache.Find(key), _states[key].Original))
            {
                RasterStyleImages.Release(_states[key].Style);
                _states.Remove(key);
            }
        }
        int level = BruTile.Utilities.GetNearestLevel(schema.Resolutions, resolution);
        double units = schema.Resolutions[level].UnitsPerPixel;
        // An unmeasured parent would hide the precoloured overview until its children arrive.
        UseCanopyPreview = HasCanopyPreview && units <= CanopyBlock.DisplayMaxResolution;
        KeyValuePair<int, Resolution>[] coarser = schema.Resolutions.Where(pair => pair.Value.UnitsPerPixel > units
            && (!UseCanopyPreview || pair.Value.UnitsPerPixel <= CanopyBlock.DisplayMaxResolution))
            .OrderBy(pair => pair.Value.UnitsPerPixel).ToArray();
        var selected = new Dictionary<TileIndex, TileState>();
        List<TileInfo> missing = [];
        _animationStarted = null;
        foreach (TileInfo tile in schema.GetTileInfos(new Extent(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY), level))
        {
            if (memoryCache.Find(tile.Index) is not RasterFeature current)
            {
                missing.Add(tile);
                if (FindParent(tile, units, schema, memoryCache, coarser) is { } fallback)
                {
                    TileState state = State(fallback.Index, fallback.Feature);
                    state.Style.Opacity = 1;
                    selected[fallback.Index] = state;
                }
                continue;
            }
            TileState detail = State(tile.Index, current);
            (TileIndex Index, RasterFeature Feature)? parent = null;
            if (!detail.DetailWasShown)
            {
                detail.Started = _clock.GetTimestamp();
                detail.DetailWasShown = true;
                parent = FindParent(tile, units, schema, memoryCache, coarser);
                detail.CanFade = parent.HasValue;
            }
            // Zooming out or replacing visible children must not briefly reveal a
            // coarser ancestor underneath the area we have already drawn.
            if (units > _lastUnitsPerPixel || _coveredByChildren.Contains(tile.Index))
            {
                detail.CanFade = false;
            }
            double progress = _clock.GetElapsedTime(detail.Started).TotalMilliseconds / TransitionDuration.TotalMilliseconds;
            detail.Style.Opacity = 1;
            if (detail.CanFade && progress < 1)
            {
                parent ??= FindParent(tile, units, schema, memoryCache, coarser);
                if (parent is { } backdrop)
                {
                    TileState state = State(backdrop.Index, backdrop.Feature);
                    state.Style.Opacity = 1;
                    selected[backdrop.Index] = state;
                    detail.Style.Opacity = (float)Math.Clamp(progress, 0, 1);
                    _animationStarted = _animationStarted is { } latest ? Math.Max(latest, detail.Started) : detail.Started;
                }
                else
                {
                    detail.CanFade = false;
                }
            }
            selected[tile.Index] = detail;
        }
        _coveredByChildren.Clear();
        _lastUnitsPerPixel = units;
        HasOpaqueExactCoverage = selected.Count > 0 && missing.Count == 0 && _animationStarted is null;
        if (missing.Count > 0)
        {
            AddCachedChildren(missing, units, schema, memoryCache, selected);
        }
        return selected.OrderByDescending(pair => schema.Resolutions[pair.Key.Level].UnitsPerPixel)
            .Select(pair => (IFeature)pair.Value.Display).ToArray();
    }

    private void AddCachedChildren(List<TileInfo> missing, double units, ITileSchema schema,
        ITileCache<IFeature?> cache, Dictionary<TileIndex, TileState> selected)
    {
        int? nextLevel = schema.Resolutions.Where(pair => pair.Value.UnitsPerPixel < units)
            .OrderByDescending(pair => pair.Value.UnitsPerPixel).Select(pair => (int?)pair.Key).FirstOrDefault();
        if (nextLevel is not { } childLevel)
        {
            return;
        }

        // Probe just the four immediate children per missing tile. For a zoom
        // across several levels, inspect only previously rendered, resident tiles.
        // Enumerating every possible descendant would grow as 4^levels.
        Dictionary<TileIndex, TileIndex> holes = [];
        foreach (TileInfo tile in missing)
        {
            foreach (TileInfo child in schema.GetTileInfos(tile.Extent, childLevel))
            {
                if (cache.Find(child.Index) is RasterFeature cached)
                {
                    ShowChild(tile.Index, child.Index, State(child.Index, cached), selected);
                }
                else
                {
                    holes[child.Index] = tile.Index;
                }
            }
        }
        if (holes.Count == 0)
        {
            return;
        }
        double childUnits = schema.Resolutions[childLevel].UnitsPerPixel;
        List<MRect> covered = [];
        foreach ((TileIndex index, TileState state) in _states.Where(item => schema.Resolutions[item.Key.Level].UnitsPerPixel < childUnits)
            .OrderByDescending(item => schema.Resolutions[item.Key.Level].UnitsPerPixel))
        {
            MRect bounds = state.Original.Extent!;
            MPoint center = bounds.Centroid;
            if (covered.Any(area => area.Contains(center)))
            {
                continue;
            }
            var point = new Extent(center.X, center.Y, center.X, center.Y);
            foreach (TileInfo child in schema.GetTileInfos(point, childLevel))
            {
                if (holes.TryGetValue(child.Index, out TileIndex target))
                {
                    ShowChild(target, index, state, selected);
                    covered.Add(bounds);
                }
            }
        }
    }

    private void ShowChild(TileIndex target, TileIndex child, TileState state, Dictionary<TileIndex, TileState> selected)
    {
        state.DetailWasShown = true;
        state.CanFade = false;
        state.Style.Opacity = 1;
        selected[child] = state;
        _coveredByChildren.Add(target);
    }

    private TileState State(TileIndex index, RasterFeature feature)
    {
        if (!_states.TryGetValue(index, out TileState? state))
        {
            state = new TileState(feature);
            state.Display.Styles.Add(state.Style);
            _states.Add(index, state);
        }
        return state;
    }

    private static (TileIndex Index, RasterFeature Feature)? FindParent(TileInfo tile, double units,
        ITileSchema schema, ITileCache<IFeature?> cache, IEnumerable<KeyValuePair<int, Resolution>> parentLevels)
    {
        var point = new Extent(tile.Extent.CenterX, tile.Extent.CenterY, tile.Extent.CenterX + units, tile.Extent.CenterY + units);
        foreach (KeyValuePair<int, Resolution> coarser in parentLevels)
        {
            foreach (TileInfo parent in schema.GetTileInfos(point, coarser.Key))
            {
                if (cache.Find(parent.Index) is RasterFeature feature)
                {
                    return (parent.Index, feature);
                }
            }
        }
        return null;
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (TileState state in _states.Values)
        {
            RasterStyleImages.Release(state.Style);
        }
        _states.Clear();
        _coveredByChildren.Clear();
        _animationStarted = null;
    }
}
