using ReactiveUI;
using System.Reactive.Linq;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Routing;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SettingsTests : ReactiveTestScope
{
    [Fact]
    public async Task ForestDisplayDefaultsOnAndPersistsIndependentlyOfRouting()
    {
        using TemporaryDirectory fixture = new();
        string path = Path.Combine(fixture.DirectoryPath, "forest-display.json");
        MemorySettings routing = new();
        RoutingOptions original = routing.Load();
        using SettingsViewModel settings = new(new NavigationHost(), routing, forestDisplay: new JsonForestDisplaySettings(path));
        Assert.True(settings.ShowForestInformation);
        await settings.ToggleForestInformation.Execute();
        using SettingsViewModel reopened = new(new NavigationHost(), routing, forestDisplay: new JsonForestDisplaySettings(path));
        Assert.False(reopened.ShowForestInformation);
        await reopened.ToggleForestInformation.Execute();
        settings.Reload();
        Assert.True(settings.ShowForestInformation);
        Assert.Equal(original, routing.Load());
        Assert.False(settings.HasChanges);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10_000_000)]
    public async Task RouteLengthBoundsSaveAndReloadWithoutLosingOtherOptions(decimal length)
    {
        using var fixture = new TemporaryDirectory();
        JsonSettingsStore store = new(Path.Combine(fixture.DirectoryPath, "settings.json"));
        store.Save(TestData.Options with { MaxNodes = 12_345, PreferOverheadGasCrossings = true });
        using var vm = new SettingsViewModel(new NavigationHost(), store);
        Assert.False(vm.CanSave);

        vm.MaxRouteLengthMetres = length;

        Assert.True(vm.HasChanges);
        Assert.True(vm.CanSave);
        Assert.True(await vm.Save.CanExecute.FirstAsync());
        await vm.Save.Execute();
        Assert.False(vm.HasChanges);
        Assert.False(vm.CanSave);
        Assert.False(await vm.Save.CanExecute.FirstAsync());
        Assert.Equal((double)length, store.Load().MaxRouteLengthMetres);
        Assert.Equal(12_345, store.Load().MaxNodes);
        Assert.True(store.Load().PreferOverheadGasCrossings);
        vm.MaxRouteLengthMetres = 77;
        vm.Reload();
        Assert.Equal(length, vm.MaxRouteLengthMetres);
        Assert.False(vm.HasChanges);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(10_000_001)]
    public async Task EmptyAndOutOfRangeRouteLengthDisablesSave(int? length)
    {
        using var vm = new SettingsViewModel(new NavigationHost(), new MemorySettings());
        vm.MaxRouteLengthMetres = length;
        Assert.True(vm.HasChanges);
        Assert.False(vm.CanSave);
        Assert.False(await vm.Save.CanExecute.FirstAsync());

        vm.MaxRouteLengthMetres = 500;
        Assert.True(vm.CanSave);
        Assert.True(await vm.Save.CanExecute.FirstAsync());
    }

    [Fact]
    public async Task SaveTracksPersistedValuesAndReturningToOriginalClearsChanges()
    {
        var store = new MemorySettings();
        using var vm = new SettingsViewModel(new NavigationHost(), store);
        Assert.Equal(20m, vm.CellSize);
        Assert.Equal(10m, vm.ReservePercent);
        Assert.Equal(1_000_000m, vm.MaxRouteLengthMetres);
        Assert.False(vm.HasChanges);
        Assert.False(await vm.Save.CanExecute.FirstAsync());
        vm.CellSize = 35;
        Assert.True(vm.HasChanges);
        vm.CellSize = 20;
        Assert.False(vm.HasChanges);
        vm.ReservePercent = 15;
        await vm.Save.Execute();
        Assert.Equal(.15, store.Options.ReserveFraction);
        Assert.False(vm.HasChanges);
        Assert.False(await vm.Save.CanExecute.FirstAsync());
        vm.ReservePercent = 10;
        Assert.True(vm.HasChanges);
        vm.ReservePercent = 15;
        Assert.False(vm.HasChanges);
        vm.MaxRouteLengthMetres = 250_000;
        await vm.Save.Execute();
        Assert.Equal(250_000, store.Options.MaxRouteLengthMetres);
        Assert.False(vm.HasChanges);
        vm.CellSize = null;
        Assert.True(vm.HasChanges);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public async Task FailedSaveKeepsEditsAndPersistedBaseline()
    {
        var store = new FailingSettings();
        using var vm = new SettingsViewModel(new NavigationHost(), store);
        vm.CellSize = 42;
        await vm.Save.Execute();
        Assert.Equal(42m, vm.CellSize);
        Assert.True(vm.HasChanges);
        Assert.True(vm.CanSave);
        Assert.Contains("Ошибка сохранения", vm.Status);
        vm.CellSize = 25;
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public void CorruptedSettingsAreShownInsteadOfSilentlyReplaced()
    {
        using var fixture = new TemporaryDirectory();
        string path = Path.Combine(fixture.DirectoryPath, "settings.json");
        File.WriteAllText(path, "not-json");

        using var vm = new SettingsViewModel(new NavigationHost(), new JsonSettingsStore(path));

        Assert.Contains("Ошибка загрузки настроек", vm.Status);
        Assert.Contains("повреждён", vm.Status);
        Assert.True(vm.CanReset);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public async Task ExplicitResetRestoresSettingsAndAllowsRouting()
    {
        using var fixture = new TemporaryDirectory();
        string path = Path.Combine(fixture.DirectoryPath, "settings.json");
        File.WriteAllText(path, "null");
        var store = new JsonSettingsStore(path);
        using var vm = new SettingsViewModel(new NavigationHost(), store);

        await vm.ResetDefaults.Execute();

        Assert.False(vm.CanReset);
        Assert.Equal(new RoutingOptions().CellSizeMetres, store.Load().CellSizeMetres);
        Assert.Equal((decimal)new RoutingOptions().MaxRouteLengthMetres, vm.MaxRouteLengthMetres);
        Assert.Equal(new RoutingOptions().MaxRouteLengthMetres, store.Load().MaxRouteLengthMetres);
        Assert.False(vm.HasChanges);
        Assert.False(vm.CanSave);
        Assert.Contains("сброшены", vm.Status);

        vm.CellSize = 30;
        await vm.Save.Execute();
        Assert.Equal(30, store.Load().CellSizeMetres);
        Assert.NotEmpty(await TestData.Planner().PlanAsync(
            [TestData.P(50, 150), TestData.P(260, 150)],
            store.Load(),
            default));
    }

    [Theory]
    [InlineData(4, 10)]
    [InlineData(201, 10)]
    [InlineData(20, -1)]
    [InlineData(20, 101)]
    public void ValuesOutsideSupportedRangesCannotBeSaved(decimal cellSize, decimal reservePercent)
    {
        // Arrange
        using var vm = new SettingsViewModel(new NavigationHost(), new MemorySettings());
        vm.CellSize = cellSize;
        vm.ReservePercent = reservePercent;

        // Act
        bool canSave = vm.CanSave;

        // Assert
        Assert.False(canSave);
    }

    [Fact]
    public async Task NavigationWarnsAndOnlyDiscardsAfterExplicitChoice()
    {
        var screen = new NavigationHost();
        var store = new MemorySettings();
        using var settings = new SettingsViewModel(screen, store);
        using MapViewModel map = TestData.CreateMapViewModel(screen, new PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData()), store, new MemoryClipboard());
        using var shell = new ShellViewModel(screen, map, settings);
        // Opening reads the actual store, even though this VM is reused.
        store.Save(new RoutingOptions(30, 12345, .12));
        await shell.ShowSettings.Execute();
        Assert.Equal(30m, settings.CellSize);
        settings.CellSize = 40;
        await shell.ShowMap.Execute();
        Assert.Same(settings, screen.Router.GetCurrentViewModel());
        Assert.True(shell.ShowUnsavedWarning);
        await shell.StayOnSettings.Execute();
        Assert.Equal(40m, settings.CellSize);
        Assert.False(shell.ShowUnsavedWarning);
        await shell.Back.Execute();
        Assert.True(shell.ShowUnsavedWarning);
        await shell.DiscardAndLeave.Execute();
        Assert.Same(map, screen.Router.GetCurrentViewModel());
        Assert.Equal(30m, settings.CellSize);
        Assert.False(settings.HasChanges);
        await shell.ShowSettings.Execute();
        Assert.Equal(30m, settings.CellSize);
        Assert.False(settings.HasChanges);
        Assert.Equal(30m, settings.CellSize);
        Assert.False(settings.HasChanges);
        settings.ReservePercent = 20;
        await settings.Save.Execute();
        Assert.Equal(12345, store.Options.MaxNodes);
        await shell.ShowMap.Execute();
        Assert.Same(map, screen.Router.GetCurrentViewModel());
        Assert.False(shell.ShowUnsavedWarning);
    }

    private sealed class FailingSettings : ISettingsStore
    {
        public RoutingOptions Load() => new();
        public void Save(RoutingOptions options) => throw new IOException("disk full");
    }
}
