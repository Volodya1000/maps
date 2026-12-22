using BruTile;
using BruTile.Cache;
using CableRoutePlanner.Application;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Styles;
using Mapsui.Tiling.Extensions;
using Mapsui.Tiling.Rendering;

namespace CableRoutePlanner.UI.MapAdapters;

public sealed class FadingTileRenderFetchStrategy(TimeProvider? clock = null)
    : IRenderFetchStrategy, IDisposable
{
    public static TimeSpan TransitionDuration { get; } = TimeSpan.FromMilliseconds(200);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<TileIndex, TileState> _states = [];
    private double _lastUnitsPerPixel = double.PositiveInfinity;
    private bool _zoomingOut;
    private bool _disposed;
    private long? _animationStarted;
    public bool IsAnimating => !_disposed && _animationStarted is { } started
        && _clock.GetElapsedTime(started) < TransitionDuration;
    internal bool HasPreview { get; set; }
    internal bool HasCanopyPreview { get; set; }
    internal bool UseCanopyPreview { get; private set; }
    internal bool HasOpaqueExactCoverage { get; private set; }
    internal Viewport? Camera { get; set; }

    private sealed class TileState(RasterFeature original)
    {
        public RasterFeature Original { get; } = original;
        public RasterStyle Style { get; } = new();
        public RasterFeature Display { get; } = new(original.Raster);
        public bool WasShown { get; set; }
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
        UseCanopyPreview = HasCanopyPreview && units <= CanopyBlock.DisplayMaxResolution;
        if (units != _lastUnitsPerPixel)
        {
            _zoomingOut = units > _lastUnitsPerPixel;
            _animationStarted = null;
            _lastUnitsPerPixel = units;
        }

        Extent area = new(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY);
        List<TileState> exact = ReadLevel(level, out bool complete);
        HasOpaqueExactCoverage = complete;
        if (complete && (_zoomingOut || (_animationStarted is null && exact.Any(tile => tile.WasShown))))
        {
            _animationStarted = null;
            return ShowTiles(exact);
        }

        // A fallback must cover the whole visible frame at one adjacent zoom.
        // Never stretch a distant ancestor or paste fragments of a previous zoom.
        int? parentLevel = schema.Resolutions.Where(pair => pair.Value.UnitsPerPixel > units
            && (!UseCanopyPreview || pair.Value.UnitsPerPixel <= CanopyBlock.DisplayMaxResolution))
            .OrderBy(pair => pair.Value.UnitsPerPixel).Select(pair => (int?)pair.Key).FirstOrDefault();
        List<TileState> parent = ReadLevel(parentLevel, out bool parentComplete);
        if (complete)
        {
            return ShowDetail(exact, parentComplete ? parent : []);
        }

        _animationStarted = null;
        int? childLevel = schema.Resolutions.Where(pair => pair.Value.UnitsPerPixel < units)
            .OrderByDescending(pair => pair.Value.UnitsPerPixel).Select(pair => (int?)pair.Key).FirstOrDefault();
        List<TileState> children = ReadLevel(childLevel, out bool childrenComplete);
        if (childrenComplete || parentComplete)
        {
            return ShowTiles(childrenComplete ? children : parent);
        }

        // Older packages have no georeferenced overview. Retain available data
        // at a single level there instead of blanking the entire screen.
        if (HasPreview)
        {
            return [];
        }
        return ShowTiles(exact.Count > 0 ? exact : parent.Count > 0 ? parent : children);

        List<TileState> ReadLevel(int? candidate, out bool covered)
        {
            List<TileState> tiles = [];
            covered = false;
            if (candidate is not { } index)
            {
                return tiles;
            }
            bool missing = false;
            foreach (TileInfo tile in schema.GetTileInfos(area, index))
            {
                if (Camera is { Rotation: not 0 } && !OfflineRasterLayer.OnScreen(tile.Extent.ToMRect(), Camera))
                {
                    continue;
                }
                if (memoryCache.Find(tile.Index) is RasterFeature feature)
                {
                    tiles.Add(State(tile.Index, feature));
                }
                else if (HasPreview)
                {
                    // A partial level cannot replace the preview. In particular,
                    // avoid probing all four children of every tile on a miss.
                    return [];
                }
                else
                {
                    missing = true;
                }
            }
            covered = !missing && tiles.Count > 0;
            return tiles;
        }
    }

    private List<IFeature> ShowDetail(List<TileState> exact, List<TileState> parent)
    {
        if (parent.Count > 0)
        {
            _animationStarted ??= _clock.GetTimestamp();
            double progress = _clock.GetElapsedTime(_animationStarted.Value).TotalMilliseconds / TransitionDuration.TotalMilliseconds;
            if (progress < 1)
            {
                HasOpaqueExactCoverage = false;
                return [.. ShowTiles(parent), .. ShowTiles(exact, (float)progress)];
            }
        }
        _animationStarted = null;
        return ShowTiles(exact);
    }

    private static List<IFeature> ShowTiles(List<TileState> tiles, float opacity = 1)
    {
        List<IFeature> result = new(tiles.Count);
        foreach (TileState tile in tiles)
        {
            tile.Style.Opacity = opacity;
            tile.WasShown = true;
            result.Add(tile.Display);
        }
        return result;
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

    public void Dispose()
    {
        _disposed = true;
        foreach (TileState state in _states.Values)
        {
            RasterStyleImages.Release(state.Style);
        }
        _states.Clear();
        _animationStarted = null;
    }
}
