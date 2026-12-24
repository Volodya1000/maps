namespace CableRoutePlanner.Application;

public sealed record SatelliteTileSet(int MinimumZoom, int MaximumZoom, string Attribution);

public interface ISatelliteTiles
{
    SatelliteTileSet? Info { get; }

    // Web Mercator XYZ coordinates, with row zero at the northern edge.
    byte[]? ReadTile(int zoom, int column, int row);
}
