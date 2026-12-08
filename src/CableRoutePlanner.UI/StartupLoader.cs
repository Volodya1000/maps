using System.Diagnostics;
using CableRoutePlanner.Application;
using CableRoutePlanner.ViewModels;

namespace CableRoutePlanner.UI;

internal sealed class StartupLoader(
    Func<IProgress<string>, CancellationToken, Task>? prepareData,
    Func<IGeodataRepository> repositoryFactory)
{
    public async Task<ShellViewModel> LoadAsync(
        IProgress<string> progress,
        Func<ShellViewModel> shellFactory,
        CancellationToken cancellationToken)
    {
        if (prepareData is not null)
        {
            await prepareData(progress, cancellationToken);
        }

        progress.Report("Проверка геоданных…");
        Stopwatch stopwatch = Stopwatch.StartNew();
        await Task.Run(repositoryFactory, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Console.WriteLine($"CRP_STARTUP stage=repository elapsedMs={stopwatch.ElapsedMilliseconds}");
        stopwatch.Restart();
        ShellViewModel shell = shellFactory();
        Console.WriteLine($"CRP_STARTUP stage=shell elapsedMs={stopwatch.ElapsedMilliseconds}");
        return shell;
    }
}
