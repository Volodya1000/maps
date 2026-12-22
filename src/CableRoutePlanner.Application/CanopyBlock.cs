using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Application;

/// <summary>Northward rows in the same longitude/latitude grid as the Minsk experiment.</summary>
public sealed record CanopyBlock(int Column, int Row, byte[] Classes)
{
    public const int DisplayBandCount = 10;

    /// <summary>Zero for unknown, otherwise equal-width bands from 1 (0–&lt;10%) to 10 (90–100%).</summary>
    public byte[]? DisplayClasses { get; init; }

    // Projected metres per logical pixel. Both tile selection and the offline fallback use this limit.
    public const double DisplayMaxResolution = 40;
    public const int Side = 128;
    public const int ColumnsPerDegree = 10000;
    public const int RowsPerDegree = 20000;
}

public interface ICanopyForestGeometry
{
    IReadOnlyList<MapFeature> Apply(IReadOnlyList<MapFeature> features, IReadOnlyList<CanopyBlock> blocks,
        GeoBounds bounds, bool routing, CancellationToken cancellationToken);
}
