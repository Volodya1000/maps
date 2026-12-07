using System.Diagnostics;
using System.Reactive.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Android.App;
using Bitmap = Android.Graphics.Bitmap;
using Activity = Android.App.Activity;
using Android.OS;
using Avalonia.Controls;
using Button = Avalonia.Controls.Button;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CableRoutePlanner.UI;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Android.Fixture;

// Included only through Fixture.targets, never in an ordinary/production build.
[Instrumentation(Name = ProbeName, TargetPackage = AppId, FunctionalTest = true)]
public sealed class SearchInstrumentation : Instrumentation
{
    private const string AppId = "by.cablerouteplanner.fixture.search79";
    private const string ProbeName = "by.cablerouteplanner.fixture.search79.SearchProbe";
    private const string SourceSha = "a6072d6e9e7e43b3c2d53463195e53643eb3ec49";
    private const int MaximumScreenshotBytes = 512 * 1024;
    private string _checkpoint = "fixture_contract";

    public override void OnCreate(Bundle? arguments)
    {
        base.OnCreate(arguments);
        Start();
    }

    public override void OnStart()
    {
        base.OnStart();
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        using Bundle result = new();
        try
        {
            using Stream fixtureStream = TargetContext!.Assets!.Open("Data/fixture-test.json");
            using JsonDocument fixture = await JsonDocument.ParseAsync(fixtureStream);
            JsonElement contract = fixture.RootElement;
            Require(contract.GetProperty("appSourceSha").GetString() == SourceSha, "Source pin mismatch");
            Require(TargetContext.PackageName == AppId, "Unexpected application identity");
            _checkpoint = "launch";
            using global::Android.Content.Intent launch = TargetContext.PackageManager!.GetLaunchIntentForPackage(AppId)
                ?? throw new InvalidOperationException("Real launcher unavailable");
            using Activity activity = StartActivitySync(launch)
                ?? throw new InvalidOperationException("Real launcher did not start");
            MapView? view = null;
            _checkpoint = "map_ready";
            await UntilAsync(() =>
            {
                view = FindMap();
                return view?.ViewModel is { } model && !model.IsBusy
                    && view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl") is { } map
                    && map.Map.Navigator.Viewport is { Width: > 0, Height: > 0 };
            });
            MapView mapView = view ?? throw new InvalidOperationException("Map not ready");
            MapViewModel vm = mapView.ViewModel!;
            _checkpoint = "runtime_database";
            PlannerApplication application = (PlannerApplication)Avalonia.Application.Current!;
            string database = Path.Combine(application.DataDirectory, "geodata.sqlite");
            await using FileStream installed = File.OpenRead(database);
            string installedSha = Convert.ToHexString(await SHA256.HashDataAsync(installed));
            Require(string.Equals(installedSha, contract.GetProperty("databaseSha256").GetString(), StringComparison.OrdinalIgnoreCase), "Installed database mismatch");
            _checkpoint = "runtime_index";
            Dictionary<string, string> metadata = ReadCapability(database);
            Require(metadata.GetValueOrDefault("version") == "1"
                && metadata.GetValueOrDefault("own_name_tokens") == "1"
                && metadata.GetValueOrDefault("house_number_tokens") == "1", "Installed index unavailable");

            _checkpoint = "waypoints";
            foreach (JsonElement point in contract.GetProperty("waypoints").EnumerateArray())
            {
                await Dispatcher.UIThread.InvokeAsync(() => vm.AddPoint.Execute(
                    new(point[0].GetDouble(), point[1].GetDouble())).ToTask());
            }
            _checkpoint = "route_build";
            await Dispatcher.UIThread.InvokeAsync(() => vm.BuildRoutes.Execute().ToTask());
            await UntilAsync(() => vm.HasRoute && vm.SelectedRoute is not null);
            string before = await Dispatcher.UIThread.InvokeAsync(() => Snapshot(vm));
            Viewport oldCamera = await Dispatcher.UIThread.InvokeAsync(() => MapControl(mapView).Map.Navigator.Viewport);
            string query = contract.GetProperty("query").GetString()!;
            string sourceId = contract.GetProperty("sourceId").GetString()!;
            Stopwatch searchTime = Stopwatch.StartNew();
            _checkpoint = "search_open";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Button open = mapView.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "OpenPlaceSearch");
                ExecuteButton(open);
            });
            _checkpoint = "search_input";
            await UntilAsync(() => mapView.GetVisualDescendants().OfType<TextBox>()
                .Any(box => box.Name == "PlaceQuery" && box.IsVisible));
            await Dispatcher.UIThread.InvokeAsync(() => mapView.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "PlaceQuery").Text = query);
            _checkpoint = "search_results";
            await UntilAsync(() => vm.Search.Query == query && !vm.Search.IsBusy
                && vm.Search.Results.Any(row => row.Result.SourceId == sourceId));
            long queryMilliseconds = searchTime.ElapsedMilliseconds;
            _checkpoint = "result_button";
            await UntilAsync(() => mapView.GetVisualDescendants().OfType<Button>()
                .Any(button => button.DataContext is PlaceSearchRow row && row.Result.SourceId == sourceId));
            await Dispatcher.UIThread.InvokeAsync(() => ExecuteButton(mapView.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is PlaceSearchRow row && row.Result.SourceId == sourceId)));
            _checkpoint = "selection";
            await UntilAsync(() => vm.Search.SelectedResult?.SourceId == sourceId && !vm.Search.IsOpen
                && Selection(mapView)?.Features.OfType<GeometryFeature>().Any() == true);
            _checkpoint = "route_preservation";
            string after = await Dispatcher.UIThread.InvokeAsync(() => Snapshot(vm));
            Require(before == after, "Search changed waypoints or route");
            _checkpoint = "focus_geometry";
            var focus = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Viewport camera = MapControl(mapView).Map.Navigator.Viewport;
                Require(camera.Width < camera.Height, "Expected tall Android viewport");
                Coordinate[] coordinates = Selection(mapView)!.Features.OfType<GeometryFeature>()
                    .SelectMany(feature => feature.Geometry!.Coordinates).ToArray();
                Require(coordinates.Length > 1, "Missing geometry and marker highlight");
                foreach (Coordinate coordinate in coordinates)
                {
                    MPoint screen = camera.WorldToScreen(coordinate.X, coordinate.Y);
                    Require(screen.X >= 0 && screen.X <= camera.Width && screen.Y >= 0 && screen.Y <= camera.Height,
                        "Selected geometry clipped by final camera");
                }
                Require(camera.CenterX != oldCamera.CenterX || camera.CenterY != oldCamera.CenterY
                    || camera.Resolution != oldCamera.Resolution, "Search did not focus the map");
                Require(vm.Search.Results.All(row => row.DistanceText.Length == 0), "Distance shown without permitted GPS");
                return new
                {
                    camera.Width,
                    camera.Height,
                    camera.CenterX,
                    camera.CenterY,
                    camera.Resolution,
                    camera.Rotation,
                    highlightedCoordinates = coordinates.Length
                };
            });
            _checkpoint = "screenshot";
            using Bitmap screenshot = UiAutomation!.TakeScreenshot()
                ?? throw new InvalidOperationException("Screenshot unavailable");
            using MemoryStream png = new();
            Require(screenshot.Compress(Bitmap.CompressFormat.Png!, 100, png), "Screenshot compression failed");
            Require(png.Length <= MaximumScreenshotBytes, "Screenshot exceeds evidence transport budget");
            result.PutString("screenshotPngBase64", Convert.ToBase64String(png.ToArray()));
            result.PutString("proof", JsonSerializer.Serialize(new
            {
                success = true,
                appSourceSha = SourceSha,
                appId = AppId,
                installedDatabaseSha256 = installedSha,
                searchMetadata = metadata,
                query,
                sourceId,
                queryMilliseconds,
                focus,
                beforeStateSha256 = Hash(before),
                afterStateSha256 = Hash(after),
                waypointCount = vm.Points.Count,
                routeCount = vm.Alternatives.Count,
                interaction = "real MainActivity, bound TextBox and Button commands on emulator",
                productionAcceptance = false
            }));
            Finish(Result.Ok, result);
        }
        catch (Exception error)
        {
            result.PutString("proof", JsonSerializer.Serialize(new
            {
                success = false,
                checkpoint = _checkpoint,
                failureCategory = error switch
                {
                    System.OperationCanceledException => "cancelled",
                    InvalidOperationException => "invalid_operation",
                    SqliteException => "sqlite",
                    IOException => "io",
                    UnauthorizedAccessException => "access_denied",
                    _ => "unexpected"
                }
            }));
            Finish(Result.Canceled, result);
        }
    }

    private static MapView? FindMap() =>
        (Avalonia.Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime)?.MainView?
            .GetVisualDescendants().OfType<MapView>().SingleOrDefault();

    private static Mapsui.UI.Avalonia.MapControl MapControl(MapView view) =>
        view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;

    private static MemoryLayer? Selection(MapView view) => MapControl(view).Map.Layers.OfType<MemoryLayer>()
        .SingleOrDefault(layer => layer.Name == "Результат поиска");

    private static void ExecuteButton(Button button)
    {
        Require(button.IsVisible && button.IsEnabled && button.Command?.CanExecute(button.CommandParameter) == true,
            "Bound button is not actionable");
        button.Command!.Execute(button.CommandParameter);
    }

    private static string Snapshot(MapViewModel vm) => JsonSerializer.Serialize(new
    {
        points = vm.Points.ToArray(),
        alternatives = vm.Alternatives.ToArray(),
        selected = vm.SelectedRoute?.Id
    });

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static Dictionary<string, string> ReadCapability(string database)
    {
        using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        { DataSource = database, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT key,value FROM search_metadata";
        using SqliteDataReader reader = command.ExecuteReader();
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            values.Add(reader.GetString(0), reader.GetString(1));
        }
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name='search_tokens_by_place' AND type='index'";
        reader.Close();
        Require(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1,
            "Installed reverse B-tree missing");
        return values;
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (!await Dispatcher.UIThread.InvokeAsync(ready))
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
