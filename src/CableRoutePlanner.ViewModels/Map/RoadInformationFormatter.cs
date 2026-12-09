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
            return title == "Дорога" ? "" : title;
        }
        string? surface = road.Surface switch
        {
            RoadSurface.Dirt => "грунт",
            RoadSurface.Sand => "песок",
            RoadSurface.Asphalt => "асфальт",
            RoadSurface.Unknown => null,
            RoadSurface.Conflict => "противоречивые данные",
            RoadSurface.Other => road.SurfaceValue switch
            {
                null => null,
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
        List<string> lines = [title];
        if (!string.IsNullOrWhiteSpace(surface))
        {
            lines.Add("Покрытие: " + surface);
        }
        if (road.TotalLanes is { } totalLanes)
        {
            lines.Add("Всего полос: " + totalLanes.ToString(CultureInfo.CurrentCulture));
        }
        if (road.Conflicts.Count > 0)
        {
            lines.Add("Есть противоречия в атрибутах");
        }
        return lines.Count == 1 && title == "Дорога" ? "" : string.Join(Environment.NewLine, lines);
    }
}
