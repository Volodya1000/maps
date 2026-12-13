using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ProjectChoiceTests
{
    [AvaloniaFact]
    public async Task ProjectPreferencesAreOptionalAndSurviveSaveAndReload()
    {
        MemorySettings settings = new();
        using SettingsViewModel vm = new(new NavigationHost(), settings);
        SettingsView view = new() { ViewModel = vm };
        Window window = new() { Content = view, Width = 360, Height = 720 };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            ToggleSwitch forest = view.FindControl<ToggleSwitch>("ForestDetourToggle")!;
            ToggleSwitch buildings = view.FindControl<ToggleSwitch>("BuiltUpDetourToggle")!;
            ToggleSwitch roads = view.FindControl<ToggleSwitch>("CrossingDetourToggle")!;
            Assert.NotNull(forest);
            Assert.NotNull(buildings);
            Assert.NotNull(roads);
            Assert.False(forest.IsChecked);
            Assert.False(buildings.IsChecked);
            Assert.False(roads.IsChecked);

            forest.IsChecked = true;
            roads.IsChecked = true;
            Assert.True(vm.CanSave);
            await vm.Save.Execute();
            Assert.Equal(TestData.Options with { ExploreForestDetours = true, ExploreCrossingDetours = true }, settings.Load());
            buildings.IsChecked = true;
            Assert.True(vm.HasChanges);
            vm.Reload();
            Assert.False(buildings.IsChecked);
            Assert.True(forest.IsChecked);
            Assert.True(roads.IsChecked);
            Assert.False(vm.CanSave);
            buildings.IsChecked = true;
            await vm.Save.Execute();
            Assert.True(settings.Load().ExploreBuiltUpDetours);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CompareProjectMetricsAndSelectDetourOnNarrowScreen()
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (85, 0), (85, 700));
        MapFeature spur = TestData.Line(2, TerrainKind.Road, (197, 145), (197, 355));
        MapFeature north = TestData.Polygon(3, TerrainKind.Forest, 130, 210, 260, 520);
        MapFeature south = TestData.Polygon(4, TerrainKind.Forest, 130, 40, 260, 160);
        int[] rowOffsets = [230, 365, 130];
        MapFeature[] homes = rowOffsets.SelectMany((y, row) =>
            Enumerable.Range(0, 5).Select(i => TestData.Polygon(10 + row * 10 + i, TerrainKind.Building,
                141 + 25 * i, y - 3, 147 + 25 * i, y + 3))).ToArray();
        MapFeature[] features = [road, spur, north, south, .. homes];
        PlanningSession session = new(ConceptualCrossingTests.Planner(features), TestData.AllowAllValidator);
        MemorySettings settings = new();
        settings.Save(TestData.Options with { ExploreForestDetours = true, ExploreBuiltUpDetours = true, ExploreCrossingDetours = true });
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(), session,
            new MapAreaLoader(ConceptualCrossingTests.Repository(features)), settings, new MemoryClipboard());
        await session.AddAsync(TestData.P(30, 250), default);
        await session.AddAsync(TestData.P(360, 250), default);
        RouteChoicesView view = new() { ViewModel = vm };
        Window window = new() { Content = view, Width = 320, Height = 720 };
        window.Show();
        try
        {
            await vm.BuildRoutes.Execute();
            await HeadlessTouch.UntilAsync(() => vm.HasAlternatives, "Expected distinct proposals.");
            HeadlessTouch.Present();
            Button[] cards = view.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            Assert.Equal(4, cards.Length);
            Assert.Contains("Проект · Базовый вариант", VisibleLabels(cards[0]));
            Assert.Contains("Лес 130 м", VisibleLabels(cards[0]));
            Assert.Contains("Проект · Меньше леса", VisibleLabels(cards[1]));
            Assert.Contains("Лес 0 м", VisibleLabels(cards[1]));
            Assert.Contains(VisibleLabels(cards[1]), text => text.Contains("(+", StringComparison.Ordinal));
            Assert.Contains("Проект · Меньше застройки", VisibleLabels(cards[2]));
            Assert.Contains("Застройка 0 м", VisibleLabels(cards[2]));
            Assert.Contains("Проект · Меньше пересечений", VisibleLabels(cards[3]));
            Assert.Contains("Пересечения дорог 2 · воздушных 2", VisibleLabels(cards[0]));
            Assert.Contains("Пересечения дорог 1 · воздушных 1", VisibleLabels(cards[3]));
            foreach (Button card in cards)
            {
                Assert.InRange(card.Bounds.Width, 1, window.Bounds.Width);
            }

            Guid detour = vm.Alternatives[3].Id;
            cards[3].Command!.Execute(cards[3].CommandParameter);
            await HeadlessTouch.UntilAsync(() => vm.SelectedRoute?.Id == detour, "Detour selection did not reach the map.");
            Assert.Equal(detour, Assert.Single(vm.RouteChoices, item => item.IsSelected).Id);
            Assert.False(vm.ShowTrackingPanel);
        }
        finally
        {
            window.Close();
        }
    }

    private static string[] VisibleLabels(Button card) => card.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
}
