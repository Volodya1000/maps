using CableRoutePlanner.Domain;
using CableRoutePlanner.Application;

namespace CableRoutePlanner.ViewModels;

public static class RouteMetricsFormatter
{
    internal const string ConceptualCrossingLabel = "Воздушный переход (две мачты по 9 м)";

    public static string Format(RouteAlternative route, RoutingOptions options)
    {
        RouteMetrics metrics = route.Metrics;
        List<string> lines = [];
        AddLengthLines(lines, route);
        string cableBasis = metrics.SurfaceLengthMetres.HasValue ? "по поверхности" : "по горизонтали";
        lines.Add($"Кабель с запасом {options.ReserveFraction:P0}: "
            + $"{metrics.CableLengthMetres(options.ReserveFraction):N0} м ({cableBasis})");
        if (metrics.DenseForestMetres > 0)
        {
            lines.Add($"Густой лес: {DenseLength(metrics.DenseForestMetres)} из {DenseLength(metrics.ForestMetres)} леса. "
                + "Обход не найден. Участок требует проверки на месте.");
        }
        lines.AddRange(
        [
            $"Лес: {metrics.ForestMetres:N0} м · поле: {metrics.FieldMetres:N0} м",
            $"Пересечения дорог: {route.RoadCrossingEvents?.Count ?? metrics.RoadCrossings}",
            $"Пересечений железнодорожных путей: {metrics.RailwayCrossings}",
            $"Разрешённых водных переходов: {metrics.ApprovedWaterCrossings}",
            $"Переходов по мостам: {metrics.PotentialBridgeCrossings}"
        ]);
        if (route.ProjectComparison is { } comparison)
        {
            lines.Add($"В зоне застройки: {comparison.BuiltUpMetres:N0} м");
        }
        if (metrics.ProposedOverheadCrossings is int proposed && proposed > 0)
        {
            lines.Add($"{ConceptualCrossingLabel} × {proposed}");
        }
        lines.Add($"Кандидатов по газопроводам: {metrics.PotentialGasPipelineCrossings}");
        lines.Add($"Взвешенная стоимость: {metrics.WeightedCost:N0} усл. м");
        if (route.RoadCrossingEvents is not null)
        {
            foreach (IGrouping<RoadCrossingKind, RoadCrossingEvent> crossings in route.RoadCrossingEvents
                .Where(crossing => crossing.Kind != RoadCrossingKind.ConceptualOverhead).GroupBy(crossing => crossing.Kind))
            {
                string name = crossings.Key switch
                {
                    RoadCrossingKind.OverheadGasPipeline => "По надземному газопроводу",
                    RoadCrossingKind.PedestrianUnderpass => "Через подземный пешеходный переход",
                    RoadCrossingKind.Bridge => "По мосту",
                    RoadCrossingKind.DirectDirt => "Напрямую через грунт",
                    RoadCrossingKind.DirectSand => "Напрямую через песчаную дорогу",
                    _ => throw new ArgumentOutOfRangeException(nameof(route))
                };
                int count = crossings.Key == RoadCrossingKind.PedestrianUnderpass
                    ? route.UnderpassPassages?.Count ?? crossings.Count() : crossings.Count();
                lines.Add($"{name}: {count}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string DenseLength(double metres) => metres < 1 ? "<1 м" : $"{metres:N0} м";

    internal static string ChoiceForest(RouteMetrics metrics) =>
        metrics.DenseForestMetres > 0
            ? $"Лес {DenseLength(metrics.ForestMetres)}, в т. ч. густой {DenseLength(metrics.DenseForestMetres)}"
            : metrics.ForestMetres > 0 ? $"Лес {DenseLength(metrics.ForestMetres)}" : "";

    internal static string ChoiceTitle(RouteAlternative route, bool hasAlternatives)
    {
        if (!route.IsConceptual)
        {
            return hasAlternatives ? route.Name : "Маршрут";
        }
        if (!hasAlternatives || route.ProjectComparison is null)
        {
            return ConceptualCrossingLabel;
        }
        return "Вариант · " + (route.ProjectComparison.Goal switch
        {
            ProjectGoal.LessForest => ProjectDetourPolicy.Forest.Name,
            ProjectGoal.LessBuiltUp => ProjectDetourPolicy.BuiltUp.Name,
            ProjectGoal.FewerCrossings => ProjectDetourPolicy.Crossings.Name,
            _ => "Базовый"
        });
    }

    internal static string ChoiceCrossings(RouteAlternative route)
    {
        if (route.RoadCrossingEvents is not { Count: > 0 } events)
        {
            return route.Metrics.RoadCrossings > 0 ? $"Пересечения дорог {route.Metrics.RoadCrossings}" : "";
        }
        return string.Join(" · ", events.GroupBy(contact => contact.Kind).Select(group =>
        {
            string name = group.Key switch
            {
                RoadCrossingKind.ConceptualOverhead => "Воздушные переходы",
                RoadCrossingKind.DirectDirt => "По грунту",
                RoadCrossingKind.DirectSand => "По песку",
                RoadCrossingKind.Bridge => "По мосту",
                RoadCrossingKind.OverheadGasPipeline => "По газопроводу",
                RoadCrossingKind.PedestrianUnderpass => "Подземные переходы",
                _ => throw new ArgumentOutOfRangeException(nameof(group), group.Key, "Неизвестный вид перехода.")
            };
            return $"{name} {group.Count()}";
        }));
    }

    internal static string FormatChoiceLength(RouteAlternative route, double reserveFraction, double? shortest)
    {
        double length = route.Metrics.CableLengthMetres(reserveFraction);
        string label = $"Кабель с запасом {reserveFraction:P0}: {length:N0} м";
        if (shortest is not { } minimum)
        {
            return label;
        }
        double difference = Math.Round(length) - Math.Round(minimum);
        string comparison = difference > 0 ? $"{label} (+{difference:N0} м)" : label + " · минимум";
        return route.ElevationProfile is { IsCableLengthApplicable: true, AscentMetres: { } up, DescentMetres: { } down }
            ? $"{comparison}\nПодъём {up:N1} м · спуск {down:N1} м"
            : comparison;
    }

    private static void AddLengthLines(List<string> lines, RouteAlternative route)
    {
        if (route.ElevationProfile is not { } profile)
        {
            lines.Add($"Горизонтальная длина: {route.Metrics.LengthMetres:N0} м");
            return;
        }

        double horizontal = profile.HorizontalLengthMetres;
        if (profile.SurfaceLengthMetres is { } surface)
        {
            double correction = surface - horizontal;
            double fraction = horizontal > 0 ? correction / horizontal : 0;
            string sign = correction > 0 ? "+" : "";
            lines.Add($"По поверхности: {surface:N1} м · {sign}{correction:N1} м ({sign}{fraction:P1})");
        }
        else
        {
            lines.Add("По поверхности: недоступно.");
        }

        if (!route.Metrics.SurfaceLengthMetres.HasValue)
        {
            lines.Add($"Длина для запаса: {route.Metrics.LengthMetres:N1} м");
        }

        if (!profile.IsCableLengthApplicable && profile.HasCompleteCoverage)
        {
            lines.Add("Высоты переходов оцениваются отдельно.");
        }
    }
}
