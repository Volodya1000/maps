using System.Reactive.Threading.Tasks;
using CableRoutePlanner.Application;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SavedRouteRenameTests : ReactiveTestScope
{
    [Fact]
    public async Task StaleNameDraftKeepsTheOtherWindowNameAndRequiresExplicitRetry()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute saved = SavedRouteDirectory.Snapshot();
        directory.Store.Add(saved);
        using MapViewModel mapA = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
        using MapViewModel mapB = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
        using SavedRoutesViewModel windowA = new(new NavigationHost(), mapA, directory.Store);
        using SavedRoutesViewModel windowB = new(new NavigationHost(), mapB, directory.Store);
        windowA.Reload();
        windowB.Reload();
        await windowA.RequestRename.Execute(saved.Id).ToTask();
        windowA.RenameName = "Черновик окна A";
        await windowB.RequestRename.Execute(saved.Id).ToTask();
        windowB.RenameName = "Сохранено в окне B";
        await windowB.ConfirmRename.Execute().ToTask();
        string savedByB = File.ReadAllText(directory.Path);

        await windowA.ConfirmRename.Execute().ToTask();

        Assert.Equal(savedByB, File.ReadAllText(directory.Path));
        Assert.True(windowA.HasPendingRename);
        Assert.Equal("Черновик окна A", windowA.RenameName);
        Assert.Equal("Сохранено в окне B", Assert.Single(windowA.Routes).Title);
        Assert.Contains("другом окне", windowA.Status, StringComparison.Ordinal);
        await windowA.ConfirmRename.Execute().ToTask();
        Assert.False(windowA.HasPendingRename);
        Assert.Equal("Черновик окна A", Assert.Single(directory.Store.List()).Name);
        Assert.Equal(saved.Id, Assert.Single(directory.Store.List()).Id);
    }

    [Fact]
    public async Task OpeningUsesTheCurrentNameAndCancellingAConflictKeepsIt()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute saved = SavedRouteDirectory.Snapshot();
        directory.Store.Add(saved);
        using MapViewModel map = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
        using SavedRoutesViewModel list = new(new NavigationHost(), map, directory.Store);
        list.Reload();
        SavedRouteRenameResult first = directory.Store.Rename(saved.Id, "До открытия редактора", directory.Store.Read(saved.Id).NameRevision);
        await list.RequestRename.Execute(saved.Id).ToTask();
        Assert.Equal(first.Current.Name, list.RenameName);
        Assert.Equal(first.Current.Name, Assert.Single(list.Routes).Title);
        Assert.Equal(first.Current.NameRevision, list.PendingRename!.NameRevision);
        list.RenameName = "Мой черновик";
        directory.Store.Rename(saved.Id, "После открытия редактора", first.Current.NameRevision);
        string before = File.ReadAllText(directory.Path);
        await list.ConfirmRename.Execute().ToTask();
        Assert.Equal("Мой черновик", list.RenameName);
        await list.CancelRename.Execute().ToTask();
        Assert.Equal(before, File.ReadAllText(directory.Path));
        Assert.False(list.HasPendingRename);
        Assert.Empty(list.Status);
        Assert.Equal("После открытия редактора", Assert.Single(list.Routes).Title);

        await list.RequestRename.Execute(saved.Id).ToTask();
        list.RenameName = "Не восстанавливать удалённую запись";
        directory.Store.Delete(saved.Id);
        string deleted = File.ReadAllText(directory.Path);
        await list.ConfirmRename.Execute().ToTask();
        Assert.True(list.HasPendingRename);
        Assert.Equal("Не восстанавливать удалённую запись", list.RenameName);
        Assert.NotEmpty(list.Status);
        Assert.Equal(deleted, File.ReadAllText(directory.Path));
        Assert.Empty(directory.Store.List());
        await list.CancelRename.Execute().ToTask();
        await list.RequestRename.Execute(saved.Id).ToTask();
        Assert.False(list.HasPendingRename);
        Assert.NotEmpty(list.Status);
    }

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
        string valid = File.ReadAllText(directory.Path);
        const string broken = "{broken";
        File.WriteAllText(directory.Path, broken);

        await list.ConfirmRename.Execute().ToTask();

        Assert.NotEmpty(list.Status);
        Assert.Equal(broken, File.ReadAllText(directory.Path));
        Assert.Equal(saved.Name, Assert.Single(list.Routes).Title);
        Assert.True(list.HasPendingRename);
        Assert.Equal(saved.Id, list.PendingRename!.Id);
        Assert.Equal("Повторить сохранение", list.RenameName);
        File.WriteAllText(directory.Path, valid);
        await list.ConfirmRename.Execute().ToTask();
        Assert.False(list.HasPendingRename);
        Assert.Empty(list.Status);
        Assert.Equal("Повторить сохранение", Assert.Single(list.Routes).Title);
        Assert.Equal(saved.Id, Assert.Single(directory.Store.List()).Id);
    }
}
