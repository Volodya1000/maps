using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CableRoutePlanner.Persistence;

namespace CableRoutePlanner.Verify;

internal static class StartupBenchmark
{
    public static async Task RunAsync(string assets, string installed, string output)
    {
        Directory.CreateDirectory(installed);
        string manifest = await File.ReadAllTextAsync(Path.Combine(assets, "manifest.json"));
        Stopwatch stopwatch = Stopwatch.StartNew();
        double? demMs = null;
        string elevation = Path.Combine(assets, "elevation");
        string catalogPath = Path.Combine(elevation, "index.json");
        string singleElevation = Path.Combine(assets, "elevation.sqlite");
        if (File.Exists(catalogPath))
        {
            string catalog = await File.ReadAllTextAsync(catalogPath);
            await TiledElevationPackageInstaller.InstallAsync(installed, catalog,
                name => File.OpenRead(Path.Combine(elevation, name)), default);
            demMs = stopwatch.Elapsed.TotalMilliseconds;
        }
        else if (File.Exists(singleElevation))
        {
            string identity = await File.ReadAllTextAsync(singleElevation + ".sha256");
            await ElevationPackageInstaller.InstallAsync(installed, identity,
                () => File.OpenRead(singleElevation), default);
            demMs = stopwatch.Elapsed.TotalMilliseconds;
        }
        stopwatch.Restart();
        await BundledGeodataInstaller.InstallAsync(installed, manifest,
            Directory.GetFiles(assets).Select(Path.GetFileName).ToArray()!,
            name => File.OpenRead(Path.Combine(assets, name)), new ConsoleProgress(stopwatch), default);
        double preparationMs = stopwatch.Elapsed.TotalMilliseconds;
        stopwatch.Restart();
        SqliteGeodataRepository repository = new(installed, new CableRoutePlanner.Infrastructure.Forests.CanopyForestGeometry());
        double repositoryMs = stopwatch.Elapsed.TotalMilliseconds;
        // DEM is measured when supplied, using the same installers and order as
        // Android. UI/rendering are excluded. Each invocation is a new process.
        var report = new
        {
            framework = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            region = repository.Info.RegionId,
            databaseBytes = new FileInfo(Path.Combine(installed, "geodata.sqlite")).Length,
            preparationMs,
            repositoryMs,
            totalMs = preparationMs + repositoryMs,
            demMs,
            dataTotalMs = (demMs ?? 0) + preparationMs + repositoryMs,
            peakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
        };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, VerifyJson.Options));
    }

    private sealed class ConsoleProgress(Stopwatch stopwatch) : IProgress<string>
    {
        public void Report(string value) => Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"CRP_STARTUP_PROGRESS elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F3} {value}"));
    }
}
