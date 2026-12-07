using System.Diagnostics;
using System.Xml.Linq;
using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SavedRouteProcessTests
{
    private const string WorkerStorageVariable = "CABLEROUTE_TEST_SAVED_ROUTE_WORKER_PATH";

    [Fact]
    public async Task IndependentProcessHonorsTheMutationGuardAndRejectsAStaleRename()
    {
        // Re-enter this single test in a fresh vstest process, without adding a
        // shipping CLI or a test-only production seam. The child asserts actual
        // OS sharing semantics; its fresh TRX must report exactly one passed case.
        string? workerPath = Environment.GetEnvironmentVariable(WorkerStorageVariable);
        if (workerPath is not null)
        {
            await RunWorkerAsync(workerPath);
            return;
        }
        using SavedRouteDirectory directory = new();
        SavedRoute original = SavedRouteDirectory.Snapshot();
        directory.Store.Add(original);
        original = directory.Store.Read(original.Id);
        string before = File.ReadAllText(directory.Path);
        string results = Path.Combine(directory.DirectoryPath, "worker-results");
        ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(SavedRouteProcessTests).Assembly.Location);
        start.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName=" + typeof(SavedRouteProcessTests).FullName + "." + nameof(IndependentProcessHonorsTheMutationGuardAndRejectsAStaleRename));
        start.ArgumentList.Add("/Logger:trx;LogFileName=worker.trx");
        start.ArgumentList.Add("/ResultsDirectory:" + results);
        start.Environment[WorkerStorageVariable] = directory.Path;
        using Process worker = new() { StartInfo = start };
        using FileStream ownership = new(directory.Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.True(worker.Start());
        Task<string> output = worker.StandardOutput.ReadToEndAsync();
        Task<string> error = worker.StandardError.ReadToEndAsync();
        try
        {
            bool ready = await WaitForSignalAsync(directory.Path + ".ready", worker);
            if (!ready)
            {
                if (!worker.HasExited)
                {
                    worker.Kill(entireProcessTree: true);
                }
                await worker.WaitForExitAsync();
                Assert.Fail("Storage worker did not reach the guarded phase. " + await output + await error);
            }
            Assert.Equal(before, File.ReadAllText(directory.Path));
            ownership.Dispose();
            File.WriteAllText(directory.Path + ".continue", "");
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            await worker.WaitForExitAsync(timeout.Token);
            Assert.True(worker.ExitCode == 0, await output + await error);
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            XDocument report = XDocument.Load(Assert.Single(Directory.GetFiles(results, "*.trx")));
            XElement counters = Assert.Single(report.Descendants(ns + "Counters"));
            Assert.Equal("1", counters.Attribute("total")!.Value);
            Assert.Equal("1", counters.Attribute("executed")!.Value);
            Assert.Equal("1", counters.Attribute("passed")!.Value);
            Assert.Equal("0", counters.Attribute("failed")!.Value);
            SavedRoute updated = directory.Store.Read(original.Id);
            Assert.Equal("Из другого процесса", updated.Name);
            Assert.NotEqual(original.NameRevision, updated.NameRevision);
            string committed = File.ReadAllText(directory.Path);
            SavedRouteRenameResult stale = directory.Store.Rename(original.Id, "Старый черновик", original.NameRevision);
            Assert.False(stale.IsSaved);
            Assert.Equal(committed, File.ReadAllText(directory.Path));
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync();
            }
        }
    }

    private static async Task RunWorkerAsync(string path)
    {
        JsonSavedRouteStore store = new(path);
        SavedRoute original = Assert.Single(store.List());
        Assert.Throws<IOException>(() => store.Add(original with { Id = Guid.NewGuid() }));
        Assert.Throws<IOException>(() => store.Rename(original.Id, "Заблокировано", original.NameRevision));
        Assert.Throws<IOException>(() => store.Delete(original.Id));
        Assert.Equal(original.Name, store.Read(original.Id).Name);
        File.WriteAllText(path + ".ready", "");
        Assert.True(await WaitForSignalAsync(path + ".continue"));
        SavedRouteRenameResult result = store.Rename(original.Id, "Из другого процесса", original.NameRevision);
        Assert.True(result.IsSaved);
        Assert.NotEqual(original.NameRevision, result.Current.NameRevision);
    }

    private static async Task<bool> WaitForSignalAsync(string marker, Process? worker = null)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!File.Exists(marker))
        {
            if (worker?.HasExited == true || elapsed.Elapsed > TimeSpan.FromSeconds(15))
            {
                return false;
            }
            await Task.Delay(25);
        }
        return true;
    }
}
