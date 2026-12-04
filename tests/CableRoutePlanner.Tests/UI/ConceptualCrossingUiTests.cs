using Avalonia.Controls;
using System.Reactive.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui.Layers;
using Mapsui.Extensions;
using Mapsui.Styles;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ConceptualCrossingUiTests
{
    [AvaloniaTheory]
    [InlineData(412, 860)]
    [InlineData(1100, 780)]
    public async Task SelectedSyntheticProposalShowsDistinctMarkerLegendAndSeparateStatistics(int width, int height)
    {
        MapFeature ring = ConceptualCrossingTests.Ring();
        MapFeature forest = TestData.Polygon(2, TerrainKind.Forest, 65, 65, 215, 215);
        PlanningSession session = new(ConceptualCrossingTests.Planner(ring, forest), TestData.AllowAllValidator);
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(), session,
            new MapAreaLoader(ConceptualCrossingTests.Repository(ring, forest)), new MemorySettings(), new MemoryClipboard());
        await session.AddAsync(TestData.P(140, 140), default);
        await session.AddAsync(TestData.P(300, 140), default);
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        try
        {
            await vm.BuildRoutes.Execute();
            await HeadlessTouch.UntilAsync(() => vm.HasRoute, "Proposal did not reach the shared map view.");
            Assert.True(vm.SelectedRoute!.IsConceptual);
            Assert.Equal("Воздушный переход (две мачты по 9 м)", Assert.Single(vm.RouteChoices).Name);
            Assert.Empty(vm.Elevation!.RouteName);
            Assert.Contains("обычный маршрут не найден", vm.Status, StringComparison.Ordinal);
            Assert.Contains("Предложенных воздушных пересечений: 1", vm.MetricsText, StringComparison.Ordinal);
            Assert.Contains("Подтверждённых переходов: 0", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Воздушный переход", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Мачта 9 м", vm.MetricsText, StringComparison.Ordinal);
            TextBlock legend = view.FindControl<TextBlock>("ConceptualCrossingLegend")!;
            Assert.True(legend.IsVisible);
            Assert.Equal("Воздушный переход (две мачты по 9 м)", legend.Text);
            string[] cardText = Assert.IsType<StackPanel>(legend.Parent).GetVisualDescendants()
                .OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            Assert.DoesNotContain(cardText, text => text.Contains("проектный кандидат", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cardText, text => text.Contains("Инженерная оценка и согласование", StringComparison.Ordinal));
            HeadlessTouch.Present();
            Layer annotations = Assert.Single(map.Map.Layers.OfType<Layer>());
            Mapsui.IFeature[] markers = annotations.GetFeatures(map.Map.Navigator.Viewport.ToExtent(), 1).ToArray();
            Assert.Contains(markers, feature => feature.Styles.OfType<SymbolStyle>().Any(style => style.SymbolType == SymbolType.Image));
            Assert.Equal("Воздушный переход (две мачты по 9 м)", Assert.Single(markers
                .SelectMany(feature => feature.Styles.OfType<LabelStyle>().Select(label => label.GetLabelText(feature))),
                text => text?.StartsWith("Воздушный переход", StringComparison.Ordinal) == true));
            vm.SelectedRoute = null;
            HeadlessTouch.Present();
            Assert.False(legend.IsVisible);
            Assert.DoesNotContain(annotations.GetFeatures(map.Map.Navigator.Viewport.ToExtent(), 1), feature =>
                feature.Styles.OfType<LabelStyle>().Any(label => label.GetLabelText(feature) == "Воздушный переход (две мачты по 9 м)"));
        }
        finally
        {
            window.Close();
        }
    }
}
