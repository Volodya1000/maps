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
        await BundledGeodataInstaller.InstallAsync(installed, manifest,
            Directory.GetFiles(assets).Select(Path.GetFileName).ToArray()!,
            name => File.OpenRead(Path.Combine(assets, name)), new ConsoleProgress(), default);
        double preparationMs = stopwatch.Elapsed.TotalMilliseconds;
        stopwatch.Restart();
        SqliteGeodataRepository repository = new(installed);
        double repositoryMs = stopwatch.Elapsed.TotalMilliseconds;
        // Deliberately excludes UI, DEM and map rendering. Each invocation is one
        // process, so a second run cannot benefit from a process-local cache.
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
        };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, VerifyJson.Options));
    }

    private sealed class ConsoleProgress : IProgress<string>
    {
        public void Report(string value) => Console.WriteLine(value);
    }
}
