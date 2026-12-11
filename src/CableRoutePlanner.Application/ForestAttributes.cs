namespace CableRoutePlanner.Application;

/// <summary>OSM leaf classification, independent of tree density and spacing.</summary>
public enum ForestLeafType
{
    Unknown,
    Broadleaved,
    Needleleaved,
    Mixed
}

/// <summary>CHMv2 cover and mean height of canopy pixels in the local 20-metre window.</summary>
public sealed record CanopySample(double CoverPercent, double? MeanHeightMetres);

/// <summary>Source-reported metadata linked to the original OSM polygon or relation.</summary>
public sealed record ForestAttributes(ForestLeafType LeafType, string SourceId);
