namespace CableRoutePlanner.UI.Views;

public readonly record struct BottomSheetLayout(
    bool IsNarrow,
    bool IsExpanded,
    double? Height,
    double Padding,
    string HandleText)
{
    private const double MobileBreakpoint = 760;

    // Keep the two-line card below the map controls while the route report is open.
    private const double CrossingMapHeight = 360;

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
                Height: expanded ? expandedHeight : 52,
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
