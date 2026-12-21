using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class MapPointEntryUiTests
{
    [AvaloniaTheory]
    [InlineData(393)]
    [InlineData(1024)]
    public void MapEditorOmitsExperimentalForestRouteButtons(double width)
    {
        string[] names = ["Восток · обход густого леса", "Восток · через редкий лес",
            "Запад · обход густого леса", "Запад · через редкий лес"];
        GeoCoordinate start = new(54.001, 27.001);
        MemoryData data = new()
        {
            Info = new MemoryData().Info with
            {
                HasCanopySamples = true,
                Examples = names.Select(name => new RouteExample(name, start, new(54.002, 27.002))).ToArray()
            }
        };
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
            new MapAreaLoader(data), new MemorySettings(), new MemoryClipboard());
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl mapLifetime = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = 740 };
        try
        {
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (width < 600)
            {
                view.FindControl<Border>("SheetHandleButton")!.Focus();
                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }

            string[] captions = view.GetVisualDescendants().OfType<Button>()
                .Select(button => button.Content as string).OfType<string>().ToArray();
            Assert.Contains("Очистить", captions);
            Assert.DoesNotContain(captions, caption => names.Contains(caption, StringComparer.Ordinal));
        }
        finally
        {
            window.Close();
        }
    }
}
