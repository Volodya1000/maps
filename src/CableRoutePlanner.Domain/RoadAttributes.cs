namespace CableRoutePlanner.Domain;

public enum RoadSurface { Unknown, Dirt, Sand, Asphalt, Other, Conflict }

/// <summary>Movement relative to the source OSM way coordinate order, never the screen orientation.</summary>
public enum RoadDirection { Unknown, Forward, Backward, Both, Reversible, Conflict }

/// <summary>Explicit source evidence; null lane counts are unknown, including when a total is present.</summary>
public sealed record RoadAttributes(
    string SourceId,
    RoadSurface Surface,
    string? SurfaceValue,
    RoadDirection Direction,
    int? TotalLanes,
    int? ForwardLanes,
    int? BackwardLanes,
    int? CentreLanes,
    IReadOnlyList<string> Conflicts,
    string SourceTags);
