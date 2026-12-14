namespace CableRoutePlanner.UI.Views;

public readonly record struct BottomSheetLayout(
    bool IsNarrow,
    bool IsExpanded,
    double? Height,
    double Padding,
    string HandleText)
{
    internal const double CollapsedHeight = 52;
    private const double MobileBreakpoint = 760;

    // Leave room for the crossing and the map controls above the route statistics.
    private const double CrossingMapHeight = 270;

    public static BottomSheetLayout Create(double width, double height, bool expanded, bool hasAirCrossing = false)
    {
        double expandedHeight = Math.Min(height * 0.68, 560);
        if (hasAirCrossing)
        {
            expandedHeight = Math.Min(expandedHeight, height - Math.Min(CrossingMapHeight, height * 0.6));
        }
        return width < MobileBreakpoint
            ? new(
                IsNarrow: true,
                IsExpanded: expanded,
                Height: expanded ? expandedHeight : CollapsedHeight,
                Padding: expanded ? 10 : 0,
                HandleText: expanded
                    ? "⌄ Свернуть панель"
                    : "↑ Показать точки и маршруты")
            : new(
                IsNarrow: false,
                IsExpanded: expanded,
                Height: null,
                Padding: 18,
                HandleText: "Точки и маршруты · потяните вниз, чтобы свернуть");
    }
}
