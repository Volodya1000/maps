using System.Reactive.Threading.Tasks;
using CableRoutePlanner.Application;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SavedRouteRenameTests : ReactiveTestScope
{
    [Fact]
    public async Task RenameAndDeletePromptsAreExclusiveAndCancelDiscardsDraft()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute saved = SavedRouteDirectory.Snapshot() with { Name = null };
        directory.Store.Add(saved);
        using MapViewModel map = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
        using SavedRoutesViewModel list = new(new NavigationHost(), map, directory.Store);
        list.Reload();
        string before = File.ReadAllText(directory.Path);
        await list.RequestDelete.Execute(saved.Id).ToTask();
        await list.RequestRename.Execute(saved.Id).ToTask();
        Assert.False(list.HasPendingDelete);
        Assert.True(list.HasPendingRename);
        Assert.Equal("", list.RenameName);
        list.RenameName = "Черновик";
        await list.CancelRename.Execute().ToTask();
        Assert.False(list.HasPendingRename);
        Assert.Equal("", list.RenameName);
        Assert.Equal(before, File.ReadAllText(directory.Path));

        await list.RequestRename.Execute(saved.Id).ToTask();
        await list.RequestDelete.Execute(saved.Id).ToTask();
        Assert.False(list.HasPendingRename);
        Assert.True(list.HasPendingDelete);
        await list.RequestRename.Execute(Guid.NewGuid()).ToTask();
        Assert.False(list.HasPendingRename);
        Assert.False(list.HasPendingDelete);
        Assert.Equal(before, File.ReadAllText(directory.Path));
    }

    [Fact]
    public async Task RenameStorageFailureKeepsTheFileListAndDraftAvailableForRetry()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute saved = SavedRouteDirectory.Snapshot();
        directory.Store.Add(saved);
        using MapViewModel map = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
        using SavedRoutesViewModel list = new(new NavigationHost(), map, directory.Store);
        list.Reload();
        await list.RequestRename.Execute(saved.Id).ToTask();
        list.RenameName = "Повторить сохранение";
        const string broken = "{broken";
        File.WriteAllText(directory.Path, broken);

        await list.ConfirmRename.Execute().ToTask();

        Assert.NotEmpty(list.Status);
        Assert.Equal(broken, File.ReadAllText(directory.Path));
        Assert.Equal(saved.Name, Assert.Single(list.Routes).Title);
        Assert.True(list.HasPendingRename);
        Assert.Equal(saved.Id, list.PendingRename!.Id);
        Assert.Equal("Повторить сохранение", list.RenameName);
        File.Delete(directory.Path);
        directory.Store.Add(saved);
        await list.ConfirmRename.Execute().ToTask();
        Assert.False(list.HasPendingRename);
        Assert.Empty(list.Status);
        Assert.Equal("Повторить сохранение", Assert.Single(list.Routes).Title);
        Assert.Equal(saved.Id, Assert.Single(directory.Store.List()).Id);
    }
}
