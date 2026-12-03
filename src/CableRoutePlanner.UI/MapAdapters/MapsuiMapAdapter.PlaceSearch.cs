using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace CableRoutePlanner.UI.MapAdapters;

public sealed partial class MapsuiMapAdapter
{
    private readonly MemoryLayer _placeSearch = new("Результат поиска") { Style = null };
    private MRect? _pendingSearchExtent;

    public void SetSearchResult(PlaceSearchResult? result)
    {
        if (result is null)
        {
            _pendingSearchExtent = null;
            _placeSearch.Features = [];
        }
        else
        {
            Geometry geometry = new MercatorTransformer().Transform(new WKBReader().Read(result.Wkb));
            GeometryFeature outline = new(geometry);
            Color highlight = new(163, 64, 13);
            outline.Styles.Add(new VectorStyle
            {
                Fill = new Brush(new Color(163, 64, 13, 48)),
                Outline = new Pen(highlight, 3),
                Line = new Pen(highlight, 5)
            });
            GeometryFeature marker = new(new Point(Project(result.Coordinate)));
            marker.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Ellipse,
                SymbolScale = 1,
                Fill = new Brush(highlight),
                Outline = new Pen(Color.White, 3)
            });
            _placeSearch.Features = [outline, marker];
            Coordinate lower = Project(new GeoCoordinate(result.Bounds.South, result.Bounds.West));
            Coordinate upper = Project(new GeoCoordinate(result.Bounds.North, result.Bounds.East));
            double padding = Math.Max(100, Math.Max(upper.X - lower.X, upper.Y - lower.Y) * 0.15);
            _following = false;
            _pendingSearchExtent = new MRect(lower.X - padding, lower.Y - padding,
                upper.X + padding, upper.Y + padding);
            TryFocusPendingSearchExtent();
        }
        _placeSearch.DataHasChanged();
        _control.RefreshGraphics();
    }

    private bool TryFocusPendingSearchExtent()
    {
        Viewport viewport = _control.Map.Navigator.Viewport;
        if (_pendingSearchExtent is not { } extent || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return false;
        }

        // Consume before navigation emits viewport events. Later resizes and map
        // gestures preserve the user's camera; only a new selection requests a fit.
        _pendingSearchExtent = null;
        _cameraWasUsed = true;
        _restoredViewportState = null;
        double radians = viewport.Rotation * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(radians));
        double sine = Math.Abs(Math.Sin(radians));
        double resolution = Math.Max((extent.Width * cosine + extent.Height * sine) / viewport.Width,
            (extent.Width * sine + extent.Height * cosine) / viewport.Height);
        _control.Map.Navigator.CenterOnAndZoomTo(new MPoint((extent.MinX + extent.MaxX) / 2,
            (extent.MinY + extent.MaxY) / 2), resolution);
        return true;
    }
}
