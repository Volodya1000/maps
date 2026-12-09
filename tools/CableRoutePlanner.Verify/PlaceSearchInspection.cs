using System.Diagnostics;
using System.Text.Json;
using CableRoutePlanner.Application;

namespace CableRoutePlanner.Verify;

internal static class PlaceSearchInspection
{
    public static async Task RunAsync(IPlaceSearch search, string queryPath, string outputPath)
    {
        string[] queries = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(queryPath))
            ?? throw new InvalidDataException("Expected a JSON array of search queries.");
        List<object> searches = [];
        List<double> timings = [];
        using Process process = Process.GetCurrentProcess();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        foreach (string query in queries)
        {
            long started = Stopwatch.GetTimestamp();
            PlaceSearchResponse response = await search.SearchAsync(query, CancellationToken.None);
            timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            searches.Add(new
            {
                availability = response.Availability.ToString(),
                results = response.Results.Select(result => new
                {
                    sourceId = result.SourceId,
                    kind = result.Kind.ToString(),
                    name = result.Name,
                    context = result.Context,
                    houseNumber = result.HouseNumber,
                    anchor = result.Anchor,
                    wkbBytes = result.Wkb.Length,
                    markerInBounds = result.Bounds.Contains(result.Coordinate)
                }).ToArray()
            });
        }

        long allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - before;
        process.Refresh();
        double[] warm = timings.Skip(1).Order().ToArray();
        var report = new
        {
            searches,
            measurements = new
            {
                firstSearchMilliseconds = timings.Count > 0 ? timings[0] : (double?)null,
                warmCount = warm.Length,
                warmP50Milliseconds = Percentile(warm, 0.50),
                warmP95Milliseconds = Percentile(warm, 0.95),
                allocatedBytes,
                peakWorkingSetBytes = process.PeakWorkingSet64
            }
        };
        await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(report, VerifyJson.Options));
    }

    private static double? Percentile(double[] sortedValues, double percentile) =>
        sortedValues.Length > 0 ? sortedValues[(int)Math.Ceiling(percentile * sortedValues.Length) - 1] : null;
}
