namespace CableRoutePlanner.Domain;

public enum ProjectGoal { Baseline, LessForest, LessBuiltUp, FewerCrossings }

public sealed record ProjectComparison(ProjectGoal Goal, double BuiltUpMetres);

/// <summary>Automatic two-point alternatives. The length ceiling is relative to the endpoint chord.</summary>
public static class ProjectDetourPolicy
{
    public const double MaximumLengthFactor = 1.35;
    public const double BuildingRadiusMetres = 50;
    public const int MinimumBuildings = 3;

    public static CostProfile Crossings { get; } = new("Меньше пересечений", 0, 0, 400, 1);
    public static CostProfile Forest { get; } = new("Меньше леса", 8, 0, 150, 1);
    public static CostProfile BuiltUp { get; } = new("Меньше застройки", 0.5, 0, 150, 1) { BuiltUp = 5 };
}
