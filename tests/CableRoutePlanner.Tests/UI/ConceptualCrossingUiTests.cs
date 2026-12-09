using Avalonia.Controls;
using System.Reactive.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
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
            Assert.Equal("Воздушный переход (две мачты по 9 м)", vm.Status);
            Assert.Contains("Воздушных переходов: 1", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Подтверждённых переходов", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("2D", Assert.Single(vm.RouteChoices).LengthText, StringComparison.Ordinal);
            Assert.DoesNotContain("Воздушный переход", vm.MetricsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Мачта 9 м", vm.MetricsText, StringComparison.Ordinal);
            TextBlock legend = view.FindControl<TextBlock>("ConceptualCrossingLegend")!;
            Assert.True(legend.IsVisible);
            Assert.Equal("Воздушный переход (две мачты по 9 м)", legend.Text);
            string[] cardText = Assert.IsType<StackPanel>(legend.Parent).GetVisualDescendants()
                .OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            Assert.DoesNotContain(cardText, text => text.Contains("проектный кандидат", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(cardText, text => text.Contains("Проектный воздушный кандидат", StringComparison.OrdinalIgnoreCase));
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

    public enum ClientAction
    {
        NewCalculation,
        ReopenSaved,
        SelectVariant
    }

    public enum ObsoleteCopy
    {
        CandidateName,
        DuplicateMetric,
        ApprovalNotice
    }

    [AvaloniaTheory]
    [InlineData(ClientAction.NewCalculation, ObsoleteCopy.CandidateName)]
    [InlineData(ClientAction.NewCalculation, ObsoleteCopy.DuplicateMetric)]
    [InlineData(ClientAction.NewCalculation, ObsoleteCopy.ApprovalNotice)]
    [InlineData(ClientAction.ReopenSaved, ObsoleteCopy.CandidateName)]
    [InlineData(ClientAction.ReopenSaved, ObsoleteCopy.DuplicateMetric)]
    [InlineData(ClientAction.ReopenSaved, ObsoleteCopy.ApprovalNotice)]
    [InlineData(ClientAction.SelectVariant, ObsoleteCopy.CandidateName)]
    [InlineData(ClientAction.SelectVariant, ObsoleteCopy.DuplicateMetric)]
    [InlineData(ClientAction.SelectVariant, ObsoleteCopy.ApprovalNotice)]
    public async Task ConceptualClientActionsExcludeEachObsoleteTextAndPreserveSavedModel(ClientAction action, ObsoleteCopy obsolete)
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.DirectoryPath, "routes.json");
        JsonSavedRouteStore store = new(path);
        MapFeature ring = ConceptualCrossingTests.Ring();
        PlanningSession session = new(ConceptualCrossingTests.Planner(ring), TestData.AllowAllValidator);
        MapAreaLoader loader = new(ConceptualCrossingTests.Repository(ring));
        using MapViewModel vm = new(new NavigationHost(), session, loader,
            new RouteCalculationService(session, new MemorySettings(), () => loader.Info.Bounds), new MemoryClipboard(), savedRoutes: store);
        await vm.AddPoint.Execute(TestData.P(140, 140));
        await vm.AddPoint.Execute(TestData.P(300, 140));
        await vm.BuildRoutes.Execute();
        RouteAlternative original = Assert.Single(vm.Alternatives);
        Assert.Contains("проектный кандидат", original.Name, StringComparison.Ordinal);
        await vm.SaveRoute.Execute();
        SavedRoute saved = Assert.Single(store.List());
        string persisted = File.ReadAllText(path);
        if (action == ClientAction.ReopenSaved)
        {
            await vm.ClearPoints.Execute();
            Assert.True(vm.OpenSavedRoute(saved.Id));
        }
        else if (action == ClientAction.SelectVariant)
        {
            vm.SelectedRoute = null;
            await vm.ChooseRoute.Execute(original.Id);
        }
        string forbidden = obsolete switch
        {
            ObsoleteCopy.CandidateName => "проектный кандидат",
            ObsoleteCopy.DuplicateMetric => "Проектный воздушный кандидат",
            ObsoleteCopy.ApprovalNotice => "Инженерная оценка и согласование не выполнены",
            _ => throw new ArgumentOutOfRangeException(nameof(obsolete))
        };
        string[] statusText = [vm.Status, vm.MetricsText, vm.Elevation!.RouteName];
        string clientText = string.Join(Environment.NewLine, statusText.Concat(vm.RouteChoices.Select(choice => choice.Name)));
        Assert.DoesNotContain(forbidden, clientText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Воздушный переход (две мачты по 9 м)", vm.Status);
        Assert.Equal("Воздушный переход (две мачты по 9 м)", Assert.Single(vm.RouteChoices).Name);
        Assert.Contains("Воздушных переходов: 1", vm.MetricsText, StringComparison.Ordinal);
        Assert.DoesNotContain("Подтверждённых переходов", vm.MetricsText, StringComparison.Ordinal);
        Assert.True(vm.SelectedRoute!.IsConceptual);
        Assert.Equal(original.Name, vm.SelectedRoute.Name);
        Assert.Equal(original.Metrics, vm.SelectedRoute.Metrics);
        Assert.Equal(original.Name, Assert.Single(store.Read(saved.Id).Alternatives).Name);
        Assert.Equal(persisted, File.ReadAllText(path));
    }
}
