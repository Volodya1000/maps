// The driver builds this research-only executable in artifacts; application APIs stay unchanged.
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using BruTile;
using BruTile.Predefined;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Forests;
using CableRoutePlanner.Persistence;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Providers;

namespace CableRoutePlanner.Research;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static async Task Main(string[] args)
    {
        string package = args[0];
        string output = args[1];
        Directory.CreateDirectory(output);
        Assembly ui = Assembly.Load("CableRoutePlanner.UI");
        List<object> results = [];
        bool country = args.Contains("--country", StringComparer.Ordinal);
        foreach (bool legacy in country ? new[] { false } : new[] { true, false })
        {
            SqliteGeodataRepository repository = new(package, new CanopyForestGeometry());
            IGeodataRepository selected = legacy ? new LegacyDisplay(repository) : repository;
            IProvider provider = (IProvider)Create("GeodataFeatureProvider", [selected]);
            using Layer layer = new("benchmark") { DataSource = provider, Style = null };
            ITileSource source = (ITileSource)Create("OfflineRasterTileProvider", [layer, 2f]);
            GlobalSphericalMercator schema = new();
            (double x, double y) = Mapsui.Projections.SphericalMercator.FromLonLat(country ? 27.948 : 27.499, country ? 54.289 : 53.9445);
            foreach (int level in country ? new[] { 12, 13, 14, 15, 16 } : new[] { 14, 15, 16 })
            {
                TileInfo center = schema.GetTileInfos(new(x, y, x + 1, y + 1), level).Single();
                TileInfo adjacent = schema.GetTileInfos(new(center.Extent.MaxX + 1, y, center.Extent.MaxX + 2, y + 1), level).Single();
                List<double> elapsed = [];
                for (int pass = 0; pass < 4; pass++)
                {
                    foreach (TileInfo tile in new[] { center, adjacent })
                    {
                        Stopwatch watch = Stopwatch.StartNew();
                        byte[] png = await source.GetTileAsync(tile) ?? throw new InvalidDataException("Empty benchmark tile");
                        elapsed.Add(watch.Elapsed.TotalMilliseconds);
                        if (pass == 0 && ReferenceEquals(tile, center))
                        {
                            File.WriteAllBytes(Path.Combine(output, $"{(legacy ? "before" : "after")}-{level}.png"), png);
                        }
                    }
                }
                double[] repeats = elapsed.Skip(2).Order().ToArray();
                results.Add(new
                {
                    mode = legacy ? "vector-before" : "raster-after",
                    level,
                    first_ms = elapsed[0],
                    repeat_median_ms = (repeats[2] + repeats[3]) / 2,
                    repeat_max_ms = repeats[^1],
                    samples_ms = elapsed
                });
            }
        }
        File.WriteAllText(Path.Combine(output, "timings.json"), JsonSerializer.Serialize(results, JsonOptions));

        object Create(string name, object[] arguments) => Activator.CreateInstance(
            ui.GetType($"CableRoutePlanner.UI.MapAdapters.{name}", throwOnError: true)!, arguments)!;

    }
}

internal sealed class LegacyDisplay(IGeodataRepository repository) : IGeodataRepository
{
    private readonly CanopyForestGeometry _geometry = new();
    public DataPackageInfo Info => repository.Info;
    public Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
        repository.QueryAsync(bounds, cancellationToken);

    public async Task<IReadOnlyList<MapFeature>> QueryMapAsync(GeoBounds bounds, double metresPerPixel, CancellationToken cancellationToken)
    {
        IReadOnlyList<MapFeature> measured = await repository.QueryMapAsync(bounds, metresPerPixel, cancellationToken);
        CanopyBlock[] blocks = measured.SelectMany(feature => feature.CanopyBlocks).DistinctBy(block => (block.Column, block.Row)).ToArray();
        return _geometry.Apply(measured.Select(feature => feature with { CanopyBlocks = [] }).ToArray(), blocks, bounds,
            routing: false, cancellationToken);
    }
}
