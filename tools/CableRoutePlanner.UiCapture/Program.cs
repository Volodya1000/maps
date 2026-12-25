using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.ReactiveUI;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace CableRoutePlanner.UiCapture;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: UiCapture <data-directory> <output-directory>");
            return 2;
        }

        string data = Path.GetFullPath(args[0]);
        string output = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(output);
        string settings = Path.Combine(output, "state", "settings.json");
        AppBuilder builder = AppBuilder.Configure(() =>
        {
            ServiceCollection services = new();
            services.AddLogging();
            services.AddInfrastructure();
            services.AddPersistence(data, settings);
            services.AddSingleton<IPlanningSession, PlanningSession>();
            services.AddPresentation();
            ServiceProvider provider = services.BuildServiceProvider();
            PlannerApplication app = new() { ServiceLifetime = provider };
            app.ContentFactory = () =>
            {
                ShellView shell = provider.GetRequiredService<ShellView>();
                shell.AttachedToVisualTree += CaptureWhenAttached;
                return shell;

                async void CaptureWhenAttached(object? sender, VisualTreeAttachmentEventArgs eventArgs)
                {
                    shell.AttachedToVisualTree -= CaptureWhenAttached;
                    try
                    {
                        await Task.Yield();
                        await CaptureAsync(shell, provider, output);
                        ((IClassicDesktopStyleApplicationLifetime)app.ApplicationLifetime!).Shutdown();
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine(error);
                        ((IClassicDesktopStyleApplicationLifetime)app.ApplicationLifetime!).Shutdown(1);
                    }
                }
            };
            return app;
        }).UsePlatformDetect().UseReactiveUI();
        if (OperatingSystem.IsLinux())
        {
            // The Cloud desktop defaults to WOFF2 fonts unsupported by Skia.
            builder.With(new FontManagerOptions { DefaultFamilyName = "DejaVu Sans" });
        }
        return builder.StartWithClassicDesktopLifetime([]);
    }

    private static async Task CaptureAsync(ShellView shell, ServiceProvider services, string output)
    {
        Window window = (Window)TopLevel.GetTopLevel(shell)!;
        window.Title = "Автоматическая проверка интерфейса · окно закроется само";
        shell.IsHitTestVisible = false;
        window.MinWidth = 0;
        window.MinHeight = 0;
        window.Width = 1280;
        window.Height = 850;
        MapViewModel map = services.GetRequiredService<MapViewModel>();
        ShellViewModel navigation = services.GetRequiredService<ShellViewModel>();
        await Task.Delay(3000);
        MapView view = shell.GetVisualDescendants().OfType<MapView>().Single();
        Mapsui.UI.Avalonia.MapControl control = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        await SaveAsync("desktop-map");
        control.Map.Navigator.RotateTo(35, 0);
        await SaveAsync("desktop-map-rotated");
        control.Map.Navigator.RotateTo(0, 0);
        await map.Search.Open.Execute().ToTask();
        await SaveAsync("desktop-search");
        await map.Search.Close.Execute().ToTask();
        view.FindControl<Expander>("ManualCoordinates")!.IsExpanded = true;
        await SaveAsync("desktop-manual-coordinates");
        await map.AddPoint.Execute(new GeoCoordinate(53.9490, 27.5180)).ToTask();
        await map.AddPoint.Execute(new GeoCoordinate(53.9500, 27.5190)).ToTask();
        await SaveAsync("desktop-points");
        await map.BuildRoutes.Execute().ToTask().WaitAsync(TimeSpan.FromSeconds(60));
        if (!map.HasRoute)
        {
            throw new InvalidOperationException("The documented sample route did not build: " + map.Status);
        }
        await SaveAsync("desktop-route");
        // CI runs this driver against both revisions, including versions without file exchange.
        Button? export = view.GetVisualDescendants().OfType<Button>().SingleOrDefault(button => button.Name == "BeginExportButton");
        if (export is not null)
        {
            export.Command!.Execute(null);
            await SaveAsync("desktop-export");
            view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CancelExportButton").Command!.Execute(null);
        }
        await map.BeginSaveRoute.Execute().ToTask();
        map.RouteName = "Проверка интерфейса";
        await SaveAsync("desktop-save-route");
        await map.SaveRoute.Execute().ToTask();
        await navigation.ShowSaved.Execute().ToTask();
        await SaveAsync("desktop-saved");
        SavedRoutesViewModel saved = services.GetRequiredService<SavedRoutesViewModel>();
        await saved.RequestRename.Execute(saved.Routes.Single().Id).ToTask();
        await SaveAsync("desktop-rename");
        await saved.CancelRename.Execute().ToTask();
        await navigation.ShowSettings.Execute().ToTask();
        await SaveAsync("desktop-settings");
        ScrollViewer scroll = shell.GetVisualDescendants().OfType<SettingsView>().Single()
            .GetVisualDescendants().OfType<ScrollViewer>().First();
        scroll.Offset = new Vector(0, scroll.Extent.Height);
        await SaveAsync("desktop-settings-bottom");
        await navigation.ShowMap.Execute().ToTask();
        await map.ClearPoints.Execute().ToTask();
        foreach (int width in new[] { 320, 360, 393, 420 })
        {
            window.Width = width;
            window.Height = 800;
            await SaveAsync($"narrow-{width}");
        }
        TextBlock? modeLabel = shell.GetVisualDescendants().OfType<TextBlock>()
            .SingleOrDefault(text => text.Name == "AddModeLabel");
        if (modeLabel is not null)
        {
            window.Width = 393;
            await Task.Delay(200);
            Control mode = shell.GetVisualDescendants().OfType<Control>().Single(item => item.Name == "AddPointMode");
            mode.Width = 168;
            modeLabel.Text = "Точки касанием";
            await SaveAsync("variant-393-single-line");
            mode.ClearValue(Layoutable.WidthProperty);
            window.Width = 420;
            await Task.Delay(200);
            Button search = shell.GetVisualDescendants().OfType<Button>().Single(item => item.Name == "OpenPlaceSearch");
            search.Width = 84;
            shell.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "SearchLabel").IsVisible = true;
            shell.GetVisualDescendants().OfType<Grid>().Single(item => item.Name == "InformationSlot")
                .Margin = new Thickness(96, 0, 60, 0);
            await SaveAsync("variant-420-search-label");
            search.ClearValue(Layoutable.WidthProperty);
        }
        window.Width = 800;
        window.Height = 420;
        await SaveAsync("landscape-800");
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new
        {
            OperatingSystem = RuntimeInformation.OSDescription,
            Runtime = RuntimeInformation.FrameworkDescription,
            SourceRevision = Environment.GetEnvironmentVariable("UI_CAPTURE_REVISION") ?? "working-tree",
            UiAssemblySha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(typeof(MapView).Assembly.Location))),
            Region = services.GetRequiredService<IGeodataRepository>().Info.RegionId,
            Notes = "Native Avalonia window, exported client content. Narrow sizes are layout previews, not Android device captures."
        }, JsonOptions));

        async Task SaveAsync(string name)
        {
            await Task.Delay(700);
            Mapsui.UI.Avalonia.MapControl? visibleMap = shell.GetVisualDescendants()
                .OfType<Mapsui.UI.Avalonia.MapControl>().SingleOrDefault();
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (visibleMap?.Map.Layers.Any(layer => layer.Busy) == true && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
            if (visibleMap?.Map.Layers.Any(layer => layer.Busy) == true)
            {
                throw new TimeoutException("Map tiles did not finish loading before " + name);
            }
            await Task.Delay(250);
            using RenderTargetBitmap bitmap = new(new PixelSize((int)shell.Bounds.Width, (int)shell.Bounds.Height));
            bitmap.Render(shell);
            bitmap.Save(Path.Combine(output, name + ".png"));
            Console.WriteLine(name);
        }
    }
}
