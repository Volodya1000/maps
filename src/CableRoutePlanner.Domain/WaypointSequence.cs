namespace CableRoutePlanner.Domain;

public static class WaypointSequence
{
    /// <summary>Returns the zero-based second index of the first coincident neighbouring pair.</summary>
    public static int? FindCoincidentNeighbor(IReadOnlyList<Waypoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        for (int index = 1; index < points.Count; index++)
        {
            if (points[index - 1].Coordinate == points[index].Coordinate)
            {
                return index;
            }
        }
        return null;
    }
}
