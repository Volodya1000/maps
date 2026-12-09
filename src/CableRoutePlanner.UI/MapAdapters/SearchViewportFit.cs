using Mapsui;
using Mapsui.Extensions;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class SearchViewportFit
{
    private const int RefinementSteps = 32;
    private const double ScreenTolerancePixels = 0.001;

    public static bool IsCovered(MRect content, MRect coverage) =>
        double.IsFinite(content.MinX) && double.IsFinite(content.MinY)
        && double.IsFinite(content.MaxX) && double.IsFinite(content.MaxY)
        && content.MinX >= coverage.MinX && content.MaxX <= coverage.MaxX
        && content.MinY >= coverage.MinY && content.MaxY <= coverage.MaxY;

    public static bool Contains(Viewport viewport, MRect content) =>
        IsVisible(viewport, content.MinX, content.MinY)
        && IsVisible(viewport, content.MinX, content.MaxY)
        && IsVisible(viewport, content.MaxX, content.MinY)
        && IsVisible(viewport, content.MaxX, content.MaxY);

    public static bool TryFit(Navigator navigator, MRect content, MRect padded, MRect coverage, out Viewport fitted)
    {
        Viewport current = navigator.Viewport;
        fitted = current;
        if (current.Width <= 0 || current.Height <= 0 || !IsCovered(content, coverage))
        {
            return false;
        }

        Viewport requested = current with
        {
            CenterX = (content.MinX + content.MaxX) / 2,
            CenterY = (content.MinY + content.MaxY) / 2,
            Resolution = Resolution(padded, current)
        };
        Viewport limited = Limit(navigator, requested);
        if (Contains(limited, content))
        {
            fitted = limited;
            return true;
        }

        // A covered object has a verified full-package witness at this rotation.
        // Keep the limiter and its ordinary coverage policy unchanged.
        fitted = Limit(navigator, current with
        {
            CenterX = (coverage.MinX + coverage.MaxX) / 2,
            CenterY = (coverage.MinY + coverage.MaxY) / 2,
            Resolution = Resolution(coverage, current)
        });
        if (!Contains(fitted, content))
        {
            return false;
        }

        double lower = Math.Min(limited.Resolution, fitted.Resolution);
        double upper = fitted.Resolution;
        for (int step = 0; step < RefinementSteps; step++)
        {
            double middle = lower + (upper - lower) / 2;
            if (middle <= lower || middle >= upper)
            {
                break;
            }
            Viewport candidate = Limit(navigator, requested with { Resolution = middle });
            if (Contains(candidate, content))
            {
                // Retain an actual containing witness. No monotonicity assumption
                // about the limiter's piecewise center adjustments is required.
                fitted = candidate;
                upper = middle;
            }
            else
            {
                lower = middle;
            }
        }
        return true;
    }

    private static Viewport Limit(Navigator navigator, Viewport requested) =>
        navigator.Limiter.Limit(requested, navigator.PanBounds, navigator.ZoomBounds);

    private static double Resolution(MRect extent, Viewport viewport)
    {
        double radians = viewport.Rotation * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(radians));
        double sine = Math.Abs(Math.Sin(radians));
        return Math.Max((extent.Width * cosine + extent.Height * sine) / viewport.Width,
            (extent.Width * sine + extent.Height * cosine) / viewport.Height);
    }

    private static bool IsVisible(Viewport viewport, double x, double y)
    {
        MPoint screen = viewport.WorldToScreen(x, y);
        return double.IsFinite(screen.X) && double.IsFinite(screen.Y)
            && screen.X >= -ScreenTolerancePixels && screen.X <= viewport.Width + ScreenTolerancePixels
            && screen.Y >= -ScreenTolerancePixels && screen.Y <= viewport.Height + ScreenTolerancePixels;
    }
}
