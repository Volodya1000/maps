using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Rendering;
using Mapsui.Rendering.Skia;
using Mapsui.Rendering.Skia.Cache;
using Mapsui.Rendering.Skia.Extensions;
using Mapsui.Rendering.Skia.SkiaStyles;
using Mapsui.Styles;
using Mapsui.Styles.Thematics;
using Mapsui.Tiling.Provider;
using Mapsui.Widgets;
using SkiaSharp;

namespace CableRoutePlanner.UI.MapAdapters;

// Keep Mapsui's tile query, extent expansion and cache. Its Skia tile renderer
// otherwise waits on the process-wide VisibleFeatureIterator lock used by the UI.
internal sealed class OfflineRasterTileProvider(ILayer layer, float pixelDensity = 1) : RasterizingTileProvider(layer, new TileRenderer(), pixelDensity)
{
    private sealed class TileRenderer : MapRenderer, IRenderer
    {
        private readonly object _renderGate = new();
        private long _iteration;

        MemoryStream IRenderer.RenderToBitmapStream(Viewport viewport, IEnumerable<ILayer> layers,
            Color? background, float pixelDensity, IEnumerable<IWidget>? widgets, RenderFormat renderFormat)
        {
            if (renderFormat != RenderFormat.Png || widgets is not null)
            {
                return RenderToBitmapStream(viewport, layers, background, pixelDensity, widgets, renderFormat);
            }

            SKImageInfo imageInfo = new((int)Math.Round(viewport.Width * pixelDensity),
                (int)Math.Round(viewport.Height * pixelDensity), SKImageInfo.PlatformColorType, SKAlphaType.Unpremul);
            using SKSurface surface = SKSurface.Create(imageInfo);
            SKCanvas canvas = surface.Canvas;
            if (background is not null)
            {
                canvas.Clear(background.ToSkia());
            }

            canvas.Scale(pixelDensity, pixelDensity);
            if (viewport.ToExtent() is { } extent)
            {
                // This gate belongs to the tile renderer. It protects Mapsui's
                // mutable style renderers from parallel tile workers only.
                lock (_renderGate)
                {
                    using TileCache tile = new(RenderCache);
                    foreach (ILayer layer in layers)
                    {
                        if (layer.Enabled && layer.MinVisible <= viewport.Resolution && layer.MaxVisible >= viewport.Resolution)
                        {
                            DrawLayer(canvas, viewport, extent, layer, tile);
                        }
                    }

                    _iteration++;
                }
            }

            // These lossless PNGs only live in the memory cache. Prefer latency over maximum compression.
            using SKPixmap pixels = surface.PeekPixels();
            using SKData png = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.None, 1));
            return new MemoryStream(png.ToArray(), writable: false);
        }

        private void DrawLayer(SKCanvas canvas, Viewport viewport, MRect extent, ILayer layer, TileCache tile)
        {
            IFeature[] features = layer.GetFeatures(extent, viewport.Resolution).ToArray();
            foreach (IStyle configured in layer.Style.GetStylesToApply(viewport.Resolution))
            {
                foreach (IFeature feature in features)
                {
                    if (configured is IThemeStyle theme)
                    {
                        foreach (IStyle style in theme.GetStyle(feature).GetStylesToApply(viewport.Resolution))
                        {
                            DrawFeature(canvas, viewport, layer, feature, style, tile);
                        }
                    }
                    else
                    {
                        DrawFeature(canvas, viewport, layer, feature, configured, tile);
                    }
                }
            }

            foreach (IFeature feature in features)
            {
                if (feature is CanopyTileFeature canopy)
                {
                    int saved = canvas.Save();
                    try
                    {
                        canvas.ResetMatrix();
                        SKSizeI size = canvas.DeviceClipBounds.Size;
                        CanopyRasterizer.Draw(canvas, canopy.Forests, extent, size.Width, size.Height,
                            MapsuiStyleFactory.ForestFill.ToSkia(), CancellationToken.None);
                    }
                    finally
                    {
                        canvas.RestoreToCount(saved);
                    }
                    continue;
                }
                foreach (IStyle style in feature.Styles ?? Enumerable.Empty<IStyle>())
                {
                    if (style is not (IThemeStyle or StyleCollection) && style.ShouldBeApplied(viewport.Resolution))
                    {
                        DrawFeature(canvas, viewport, layer, feature, style, tile);
                    }
                }
            }
        }

        private void DrawFeature(SKCanvas canvas, Viewport viewport, ILayer layer, IFeature feature, IStyle style, TileCache tile)
        {
            if (StyleRenderers.TryGetValue(style.GetType(), out IStyleRenderer? renderer)
                && renderer is ISkiaStyleRenderer skia)
            {
                int saveCount = canvas.Save();
                try
                {
                    _ = skia.Draw(canvas, viewport, layer, feature, style, tile.Cache, _iteration);
                }
                finally
                {
                    canvas.RestoreToCount(saveCount);
                    tile.ReleaseDrawResources();
                    if (feature is CanopyRasterFeature && style is RasterStyle raster)
                    {
                        RasterStyleImages.Release(raster);
                    }
                }
            }
        }
    }

    private sealed class TileCache : IVectorCache, ILabelCache, IDisposable
    {
        private const int MaximumPaintsPerKind = 64;
        private readonly Dictionary<(Pen?, float), object> _pens = [];
        private readonly Dictionary<(Brush?, float, double), object> _brushes = [];
        private readonly List<IDisposable> _drawResources = [];
        private readonly ILabelCache _fonts;
        public IRenderCache Cache { get; }

        public TileCache(IRenderCache shared)
        {
            _fonts = shared.LabelCache;
            Cache = new RenderCache(1) { VectorCache = this, LabelCache = this, SymbolCache = shared.SymbolCache };
        }

        public T GetOrCreatePaint<T>(Pen? pen, float opacity, Func<Pen?, float, T> create) where T : class =>
            GetPaint(_pens, (pen, opacity), () => create(pen, opacity));

        public T GetOrCreatePaint<T>(Brush? brush, float opacity, double rotation,
            Func<Brush?, float, double, ISymbolCache, T> create) where T : class =>
            GetPaint(_brushes, (brush, opacity, rotation), () => create(brush, opacity, rotation, Cache.SymbolCache));

        public TPath GetOrCreatePath<TPath, TGeometry>(Viewport viewport, TGeometry geometry, float lineWidth,
            Func<TGeometry, Viewport, float, TPath> create) where TPath : class where TGeometry : class
        {
            // The raster surface paints synchronously. Projected native geometry
            // is never needed by the next draw, even when the tile has many paths.
            TPath path = create(geometry, viewport, lineWidth);
            RetainForDraw(path);
            return path;
        }

        public T GetOrCreateTypeface<T>(Font font, Func<Font, T> create) where T : class =>
            _fonts.GetOrCreateTypeface(font, create);

        public T GetOrCreateLabel<T>(string? text, LabelStyle style, float opacity,
            Func<LabelStyle, string?, float, ILabelCache, T> create) where T : IBitmapInfo
        {
            T label = create(style, text, opacity, this);
            if (label is BitmapInfo { Type: BitmapType.Bitmap, Bitmap: { } bitmap })
            {
                RetainForDraw(bitmap);
            }

            return label;
        }

        private T GetPaint<TKey, T>(Dictionary<TKey, object> paints, TKey key, Func<T> create)
            where TKey : notnull where T : class
        {
            if (paints.TryGetValue(key, out object? entry))
            {
                return (T)entry;
            }

            T paint = create();
            if (paints.Count < MaximumPaintsPerKind)
            {
                paints.Add(key, paint);
            }
            else
            {
                RetainForDraw(paint);
            }

            return paint;
        }

        private void RetainForDraw<T>(T resource) where T : class
        {
            if (resource is IDisposable disposable)
            {
                _drawResources.Add(disposable);
            }
        }

        public void ReleaseDrawResources()
        {
            foreach (IDisposable resource in _drawResources)
            {
                resource.Dispose();
            }

            _drawResources.Clear();
        }

        public void Dispose()
        {
            ReleaseDrawResources();
            foreach (IDisposable paint in _pens.Values.Concat(_brushes.Values).OfType<IDisposable>())
            {
                paint.Dispose();
            }
        }
    }
}
