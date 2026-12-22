namespace CableRoutePlanner.Domain;

/// <summary>Measured terrain contributions for one geometrically valid route segment.</summary>
public sealed record SegmentTerrainFacts(
    double LengthMetres,
    double ForestMetres,
    double FieldMetres,
    double ClearingMetres,
    int RoadCrossings,
    int BridgeCandidates,
    int ApprovedCrossings,
    int OverheadGasCandidates = 0,
    double BuiltUpMetres = 0,
    double DenseForestMetres = 0)
{
    public void Validate()
    {
        ValidateDistance(LengthMetres, nameof(LengthMetres), "Длина участка");
        ValidateDistance(ForestMetres, nameof(ForestMetres), "Длина участка в лесу");
        ValidateDistance(DenseForestMetres, nameof(DenseForestMetres), "Длина в густом лесу");
        if (DenseForestMetres > LengthMetres)
        {
            throw new ArgumentOutOfRangeException(nameof(DenseForestMetres), DenseForestMetres,
                "Длина в густом лесу не может превышать длину участка.");
        }
        ValidateDistance(FieldMetres, nameof(FieldMetres), "Длина участка в поле");
        ValidateDistance(ClearingMetres, nameof(ClearingMetres), "Длина участка по просеке");
        ValidateDistance(BuiltUpMetres, nameof(BuiltUpMetres), "Длина в зоне застройки");
        if (BuiltUpMetres > LengthMetres)
        {
            throw new ArgumentOutOfRangeException(nameof(BuiltUpMetres), BuiltUpMetres,
                "Длина в зоне застройки не может превышать физическую длину участка.");
        }
        if (ClearingMetres > LengthMetres)
        {
            throw new ArgumentOutOfRangeException(nameof(ClearingMetres), ClearingMetres,
                "Длина просеки не может превышать физическую длину участка.");
        }
        if (ForestMetres > LengthMetres)
        {
            throw new ArgumentOutOfRangeException(nameof(ForestMetres), ForestMetres,
                "Длина в лесу не может превышать физическую длину участка.");
        }
        if (FieldMetres > LengthMetres)
        {
            throw new ArgumentOutOfRangeException(nameof(FieldMetres), FieldMetres,
                "Длина в поле не может превышать физическую длину участка.");
        }
        ValidateCount(RoadCrossings, nameof(RoadCrossings), "Количество пересечений дорог");
        ValidateCount(BridgeCandidates, nameof(BridgeCandidates), "Количество потенциальных мостовых переходов");
        ValidateCount(ApprovedCrossings, nameof(ApprovedCrossings), "Количество одобренных переходов");
        ValidateCount(OverheadGasCandidates, nameof(OverheadGasCandidates), "Количество воздушных кандидатов");
        if (OverheadGasCandidates > RoadCrossings)
        {
            throw new ArgumentOutOfRangeException(nameof(OverheadGasCandidates), OverheadGasCandidates,
                "Число воздушных кандидатов не может превышать число пересечений дорог.");
        }
    }

    private static void ValidateDistance(double value, string parameterName, string label)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value,
                $"{label} должна быть конечной и неотрицательной.");
        }
    }

    private static void ValidateCount(int value, string parameterName, string label)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value,
                $"{label} не может быть отрицательным.");
        }
    }
}

/// <summary>Prices measured segment facts without geometry or infrastructure dependencies.</summary>
/// <remarks>
/// Base length receives independent forest/field penalties, a clearing discount,
/// and crossing penalties. Only matched gas crossings can remove their road penalty.
/// Nonnegative weights and CostProfile.MinimumCostPerMetre underpin the A* lower bound.
/// </remarks>
public static class RouteCostCalculator
{
    /// <summary>Applies one engineering profile to a geometrically permitted segment.</summary>
    /// <param name="facts">Finite lengths and consistent per-segment crossing counts.</param>
    /// <param name="profile">Nonnegative penalties and a clearing multiplier in its declared range.</param>
    /// <returns>A finite, nonnegative weighted cost in metre-equivalent units.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Facts, weights or resulting cost violate their invariants.</exception>
    public static double Calculate(SegmentTerrainFacts facts, CostProfile profile)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(profile);
        facts.Validate();
        profile.Validate();
        double cost = facts.LengthMetres
            - facts.ClearingMetres * (1 - profile.Clearing)
            + facts.ForestMetres * profile.Forest
            + facts.DenseForestMetres * profile.Forest
            + facts.FieldMetres * profile.Field
            + facts.BuiltUpMetres * profile.BuiltUp
            + ((double)facts.RoadCrossings - facts.OverheadGasCandidates + facts.BridgeCandidates) * profile.RoadCrossingMetres;
        if (!double.IsFinite(cost) || cost < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(facts), facts,
                "Стоимость участка должна быть конечной и неотрицательной; проверьте длины и штрафы пересечений.");
        }

        return cost;
    }
}

public static class AlternativeRoutePolicy
{
    public const double MaximumCorridorOverlap = 0.90;
}
