using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CableRoutePlanner.Domain;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EnclosureReason { Unknown, ClosedRoadBoundaryWithoutPermittedExits, LocalRoadAfterConventionalSearch, RoadAfterConventionalSearch }

/// <summary>A model-only barrier witness; it makes no statement about construction or engineering approval.</summary>
public sealed record EnclosedRoadWitness(long RoadId, string SourceId,
    IReadOnlyList<GeoCoordinate> Boundary, EnclosureReason Reason, RoadAttributes Attributes);

public sealed record ConceptualRoadCrossing(EnclosedRoadWitness Witness, GeoCoordinate Location);

public static class ConceptualCrossingPolicy
{
    public const int MaximumBoundaryVertices = 256;
    /// <summary>A local model proposal may retain unknown lane counts; it never certifies 1+1 or an enclosure.</summary>
    public static bool IsEligibleLocalRoad(RoadAttributes? attributes)
    {
        if (attributes is null || string.IsNullOrWhiteSpace(attributes.SourceId)
            || string.IsNullOrWhiteSpace(attributes.SourceTags) || attributes.Conflicts is not { Count: 0 }
            || attributes.Direction is not (RoadDirection.Unknown or RoadDirection.Both)
            || attributes.TotalLanes is < 1 or > 2 || attributes.ForwardLanes is < 0 or > 1
            || attributes.BackwardLanes is < 0 or > 1 || attributes.CentreLanes is < 0 or > 0)
        {
            return false;
        }
        int knownLanes = (attributes.ForwardLanes ?? 0) + (attributes.BackwardLanes ?? 0) + (attributes.CentreLanes ?? 0);
        if (attributes.TotalLanes is { } total && (knownLanes > total
            || attributes.ForwardLanes.HasValue && attributes.BackwardLanes.HasValue && knownLanes != total))
        {
            return false;
        }
        try
        {
            using JsonDocument tags = JsonDocument.Parse(attributes.SourceTags);
            JsonElement root = tags.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && !root.EnumerateObject().Any(tag => tag.Name.EndsWith(":conditional", StringComparison.Ordinal))
                && Value("highway") is "TRACK" or "RESIDENTIAL" or "SERVICE" or "UNCLASSIFIED" or "TERTIARY" or "SECONDARY" or "PRIMARY"
                && (attributes.Surface == RoadSurface.Asphalt && attributes.SurfaceValue == "asphalt" && Value("surface") == "ASPHALT"
                    || attributes.Surface == RoadSurface.Other && attributes.SurfaceValue == "gravel" && Value("surface") == "GRAVEL")
                && (attributes.Direction == RoadDirection.Unknown ? Value("oneway") is null : Value("oneway") is "NO" or "0" or "FALSE")
                && Value("lanes") == attributes.TotalLanes?.ToString(CultureInfo.InvariantCulture)
                && Value("lanes:forward") == attributes.ForwardLanes?.ToString(CultureInfo.InvariantCulture)
                && Value("lanes:backward") == attributes.BackwardLanes?.ToString(CultureInfo.InvariantCulture)
                && Value("lanes:both_ways") == attributes.CentreLanes?.ToString(CultureInfo.InvariantCulture)
                && Value("dual_carriageway") is null or "NO"
                && Value("reversible") is null or "NO"
                && Value("lanes:reversible") is null or "0";

            string? Value(string name) => root.TryGetProperty(name, out JsonElement value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().ToUpperInvariant() : "" : null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Requires explicit two-way 1+1 evidence, including absence of an extra shared lane.</summary>
    public static bool IsEligibleRoad(RoadAttributes? attributes)
    {
        if (attributes is not
            {
                Direction: RoadDirection.Both, Surface: RoadSurface.Asphalt, TotalLanes: 2,
                ForwardLanes: 1, BackwardLanes: 1, CentreLanes: 0, Conflicts.Count: 0
            }
            || string.IsNullOrWhiteSpace(attributes.SourceId))
        {
            return false;
        }
        try
        {
            using JsonDocument tags = JsonDocument.Parse(attributes.SourceTags);
            JsonElement root = tags.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && !root.EnumerateObject().Any(tag => tag.Name.EndsWith(":conditional", StringComparison.Ordinal))
                && Value("surface") == "ASPHALT"
                && Value("highway") is "RESIDENTIAL" or "SERVICE" or "UNCLASSIFIED" or "TERTIARY" or "SECONDARY" or "PRIMARY"
                && Value("oneway") is "NO" or "0" or "FALSE"
                && Value("lanes") == "2" && Value("lanes:forward") == "1" && Value("lanes:backward") == "1"
                && Value("lanes:both_ways") == "0"
                && Value("dual_carriageway") is null or "NO"
                && Value("reversible") is null or "NO"
                && Value("lanes:reversible") is null or "0";

            string? Value(string name) => root.TryGetProperty(name, out JsonElement value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().ToUpperInvariant() : "" : null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool MatchesSavedGeometry(ConceptualRoadCrossing crossing, IReadOnlyList<GeoCoordinate> route)
    {
        IReadOnlyList<GeoCoordinate> boundary = crossing.Witness.Boundary;
        if (crossing.Witness.Reason == EnclosureReason.RoadAfterConventionalSearch)
        {
            // This witness is the contacted source segment, not an enclosure or the complete source way.
            return boundary.Count == 2 && boundary[0] != boundary[1]
                && Enumerable.Range(1, Math.Max(0, route.Count - 1)).Any(index =>
                    MatchesFallbackSegment(crossing, route[index - 1], route[index]));
        }
        bool local = crossing.Witness.Reason == EnclosureReason.LocalRoadAfterConventionalSearch;
        if (route.Count != 2 || boundary.Count < (local ? 2 : 4) || boundary.Count > MaximumBoundaryVertices
            || !GeoCoverage.OnSegment(route[0], route[1], crossing.Location))
        {
            return false;
        }
        if (local)
        {
            if (boundary[0] == boundary[^1] || crossing.Location == boundary[0] || crossing.Location == boundary[^1]
                || !IsEligibleLocalRoad(crossing.Witness.Attributes))
            {
                return false;
            }
            for (int index = 1; index < boundary.Count; index++)
            {
                if (boundary[index - 1] == boundary[index]
                    || index + 1 < boundary.Count && (GeoCoverage.OnSegment(boundary[index - 1], boundary[index], boundary[index + 1])
                        || GeoCoverage.OnSegment(boundary[index], boundary[index + 1], boundary[index - 1])))
                {
                    return false;
                }
                for (int other = index + 2; other < boundary.Count; other++)
                {
                    if (GeoCoverage.Intersects(boundary[index - 1], boundary[index], boundary[other - 1], boundary[other]))
                    {
                        return false;
                    }
                }
            }
        }
        else
        {
            GeoCoverage enclosure = new(boundary);
            if (enclosure.Contains(route[0]) == enclosure.Contains(route[1]))
            {
                return false;
            }
        }
        int contacts = 0;
        for (int index = 1; index < boundary.Count; index++)
        {
            GeoCoordinate start = boundary[index - 1];
            GeoCoordinate end = boundary[index];
            if (GeoCoverage.OnSegment(start, end, route[0]) || GeoCoverage.OnSegment(start, end, route[1]))
            {
                return false;
            }
            if (GeoCoverage.Intersects(route[0], route[1], start, end))
            {
                if (!GeoCoverage.OnSegment(start, end, crossing.Location)
                    || !IsTransverseContact(start, end, route[0], route[1], crossing.Location))
                {
                    return false;
                }
                contacts++;
            }
        }
        return contacts == 1;
    }

    private static bool MatchesFallbackSegment(ConceptualRoadCrossing crossing, GeoCoordinate start, GeoCoordinate end)
    {
        IReadOnlyList<GeoCoordinate> boundary = crossing.Witness.Boundary;
        return crossing.Location != start && crossing.Location != end
            && crossing.Location != boundary[0] && crossing.Location != boundary[1]
            && OppositeSides(boundary[0], boundary[1], start, end)
            && OppositeSides(start, end, boundary[0], boundary[1])
            && GeoCoverage.OnSegment(start, end, crossing.Location)
            && GeoCoverage.OnSegment(boundary[0], boundary[1], crossing.Location)
            && IsTransverseContact(boundary[0], boundary[1], start, end, crossing.Location, overhead: true);
    }

    private static bool OppositeSides(GeoCoordinate start, GeoCoordinate end, GeoCoordinate first, GeoCoordinate second)
    {
        double firstSide = (end.Longitude - start.Longitude) * (first.Latitude - start.Latitude)
            - (end.Latitude - start.Latitude) * (first.Longitude - start.Longitude);
        double secondSide = (end.Longitude - start.Longitude) * (second.Latitude - start.Latitude)
            - (end.Latitude - start.Latitude) * (second.Longitude - start.Longitude);
        return firstSide * secondSide < 0;
    }

    private static bool IsTransverseContact(GeoCoordinate start, GeoCoordinate end,
        GeoCoordinate routeStart, GeoCoordinate routeEnd, GeoCoordinate contact, bool overhead = false)
    {
        // Reconstruct local software vectors from the saved coordinates; apply the same Domain rule as fresh planning.
        double longitudeScale = Math.Cos(contact.Latitude * Math.PI / 180);
        double axisX = (end.Longitude - start.Longitude) * longitudeScale;
        double axisY = end.Latitude - start.Latitude;
        double routeX = (routeEnd.Longitude - routeStart.Longitude) * longitudeScale;
        double routeY = routeEnd.Latitude - routeStart.Latitude;
        double axisLength = Math.Sqrt(axisX * axisX + axisY * axisY);
        double routeLength = Math.Sqrt(routeX * routeX + routeY * routeY);
        double cosine = Math.Abs(axisX * routeX + axisY * routeY) / (axisLength * routeLength);
        double angle = Math.Acos(Math.Min(1, cosine)) * 180 / Math.PI;
        return overhead ? TerrainTraversalPolicy.AllowsOverheadRoadContact(angle, sideToSide: true)
            : TerrainTraversalPolicy.AllowsTransverseRoadContact(angle, sideToSide: true);
    }
}
