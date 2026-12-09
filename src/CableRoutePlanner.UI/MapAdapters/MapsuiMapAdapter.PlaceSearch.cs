using CableRoutePlanner.Application;
using System.Reactive.Linq;
using System.Reactive.Subjects;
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
    private readonly Subject<PlaceSearchResult> _searchFocusFailed = new();
    private PendingSearchFocus? _pendingSearchFocus;

    public IObservable<PlaceSearchResult> SearchFocusFailedStream => _searchFocusFailed.AsObservable();

    public void SetSearchResult(PlaceSearchResult? result)
    {
        if (result is null)
        {
            _pendingSearchFocus = null;
            _placeSearch.Features = [];
        }
        else
        {
            Geometry geometry = new MercatorTransformer().Transform(new WKBReader().Read(result.Wkb));
            Coordinate markerCoordinate = Project(result.Coordinate);
            Envelope envelope = new(geometry.EnvelopeInternal);
            envelope.ExpandToInclude(markerCoordinate);
            MRect content = new(envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY);
            if (geometry.IsEmpty || !SearchViewportFit.IsCovered(content, _extent))
            {
                RejectSearchFocus(result);
                return;
            }
            GeometryFeature outline = new(geometry);
            Color highlight = new(163, 64, 13);
            outline.Styles.Add(new VectorStyle
            {
                Fill = new Brush(new Color(163, 64, 13, 48)),
                Outline = new Pen(highlight, 3),
                Line = new Pen(highlight, 5)
            });
            GeometryFeature marker = new(new Point(markerCoordinate));
            marker.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Ellipse,
                SymbolScale = 1,
                Fill = new Brush(highlight),
                Outline = new Pen(Color.White, 3)
            });
            _placeSearch.Features = [outline, marker];
            double padding = Math.Max(100, Math.Max(content.Width, content.Height) * 0.15);
            _following = false;
            _pendingSearchFocus = new(result, content, new MRect(content.MinX - padding, content.MinY - padding,
                content.MaxX + padding, content.MaxY + padding));
            TryFocusPendingSearchExtent();
        }
        _placeSearch.DataHasChanged();
        _control.RefreshGraphics();
    }

    private bool TryFocusPendingSearchExtent()
    {
        Viewport previous = _control.Map.Navigator.Viewport;
        if (_pendingSearchFocus is not { } pending || previous.Width <= 0 || previous.Height <= 0)
        {
            return false;
        }

        // Consume before navigation emits viewport events. Later gestures and
        // resizes preserve the camera; a new selection alone requests another fit.
        _pendingSearchFocus = null;
        if (!SearchViewportFit.TryFit(_control.Map.Navigator, pending.Content, pending.Padded, _extent,
            out Viewport fitted))
        {
            RejectSearchFocus(pending.Result);
            return false;
        }
        // Apply the already-limited witness. Submitting the original goal can
        // trigger Mapsui's additional proportional pan adjustment when zoom clamps.
        _control.Map.Navigator.SetViewport(fitted, 0);
        if (!SearchViewportFit.Contains(_control.Map.Navigator.Viewport, pending.Content))
        {
            _control.Map.Navigator.SetViewport(previous, 0);
            RejectSearchFocus(pending.Result);
            return false;
        }
        _cameraWasUsed = true;
        _restoredViewportState = null;
        return true;
    }

    private void RejectSearchFocus(PlaceSearchResult result)
    {
        SetSearchResult(null);
        _searchFocusFailed.OnNext(result);
    }

    private sealed record PendingSearchFocus(PlaceSearchResult Result, MRect Content, MRect Padded);
}
