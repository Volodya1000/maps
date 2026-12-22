namespace CableRoutePlanner.Domain;

/// <summary>Exploratory preference for less climbing and descending, never an engineering limit.</summary>
public static class ElevationDetourPolicy
{
    public const double MaximumLengthFactor = 1.15;
    public const double MinimumSavingMetres = 2;
    public const double MinimumSavingFraction = 0.20;

    public static CostProfile Profile { get; } = CostProfile.Defaults[0] with { Name = "Меньше перепадов" };

    public static bool AllowsDetour(RouteAlternative baseline, RouteAlternative candidate) =>
        baseline.IsElevationCableLengthApplicable() && candidate.IsElevationCableLengthApplicable()
        && candidate.Metrics.DenseForestMetres <= baseline.Metrics.DenseForestMetres
        && candidate.Metrics.RoadCrossings <= baseline.Metrics.RoadCrossings
        && candidate.Metrics.RailwayCrossings <= baseline.Metrics.RailwayCrossings;

    public static bool Improves(RouteElevationProfile baseline, RouteElevationProfile candidate, bool combined = false)
    {
        if (!baseline.HasCompleteCoverage || !candidate.HasCompleteCoverage
            || !baseline.IsCableLengthApplicable || !candidate.IsCableLengthApplicable
            || baseline.Source != candidate.Source
            || candidate.HorizontalLengthMetres > baseline.HorizontalLengthMetres * MaximumLengthFactor)
        {
            return false;
        }

        double original = Variation(baseline);
        double saving = original - Variation(candidate);
        return saving >= MinimumSavingMetres && (combined || saving >= MinimumSavingFraction * original)
            && PeakGrade(candidate) <= PeakGrade(baseline);
    }

    public static double Variation(RouteElevationProfile profile) =>
        profile.AscentMetres + profile.DescentMetres ?? double.PositiveInfinity;

    private static double? PeakGrade(RouteElevationProfile profile) =>
        profile.Samples.Max(sample => sample.GradePercent is double grade ? Math.Abs(grade) : (double?)null);
}
