using System.Globalization;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;

namespace CableRoutePlanner.ViewModels;

public static class RoadInformationFormatter
{
    public static string Format(MapFeature? feature)
    {
        if (feature is null)
        {
            return "";
        }
        string title = string.IsNullOrWhiteSpace(feature.Name) ? "Дорога" : feature.Name;
        if (feature.RoadAttributes is not { } road)
        {
            return title + Environment.NewLine + "Покрытие и полосы: нет данных";
        }
        string surface = road.Surface switch
        {
            RoadSurface.Dirt => "грунт",
            RoadSurface.Sand => "песок",
            RoadSurface.Asphalt => "асфальт",
            RoadSurface.Unknown => "нет данных",
            RoadSurface.Conflict => "противоречивые данные",
            RoadSurface.Other => road.SurfaceValue switch
            {
                null => "нет данных",
                "gravel" => "гравий",
                "fine_gravel" => "мелкий гравий",
                "unpaved" => "без твёрдого покрытия",
                "paved" => "твёрдое покрытие",
                "concrete" => "бетон",
                "compacted" => "уплотнённое покрытие",
                _ => road.SurfaceValue
            },
            _ => throw new ArgumentOutOfRangeException(nameof(feature))
        };
        string direction = road.Direction switch
        {
            RoadDirection.Forward => "→ по геометрии",
            RoadDirection.Backward => "← против геометрии",
            RoadDirection.Both => "↔ двустороннее",
            RoadDirection.Reversible => "реверсивное / переменное",
            RoadDirection.Conflict => "противоречивые данные",
            RoadDirection.Unknown => "нет данных",
            _ => throw new ArgumentOutOfRangeException(nameof(feature))
        };
        List<string> lines = [title, "Покрытие: " + surface, "Движение: " + direction,
            "→ по геометрии: " + Count(road.ForwardLanes),
            "← против геометрии: " + Count(road.BackwardLanes),
            "↔ общая центральная: " + Count(road.CentreLanes),
            "Всего полос: " + Count(road.TotalLanes)];
        if (road.Conflicts.Count > 0)
        {
            lines.Add("Есть противоречия в атрибутах");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string Count(int? count) => count?.ToString(CultureInfo.CurrentCulture) ?? "нет данных";
}
