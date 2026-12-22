using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure;
using CableRoutePlanner.Infrastructure.Elevation;
using CableRoutePlanner.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ElevationDetourTests
{
    private static readonly GeoCoordinate Start = TestData.P(25, 250);
    private static readonly GeoCoordinate Finish = TestData.P(365, 250);
    private static readonly GeoCoordinate Centre = TestData.P(195, 250);
    private static readonly ElevationSource TestSource = new("Synthetic", "1", "EGM2008", 30,
        "Test data", new Uri("https://example.com/license"));

    [Theory]
    [InlineData(53.8383333, 27.075, 27.0816667, true)]
    [InlineData(53.835, 27.05375, 27.0604167, false)]
    public async Task RealDemOffersLessClimbingAcrossHillAndDepression(
        double latitude, double west, double east, bool hill)
    {
        // Isolate the real DSM from road and forest permissions on the country map.
        MemoryData data = new() { Info = new("summit", new(27.04, 53.83, 27.09, 53.86), "Test", true, "DEM only") };
        SqliteElevationProvider dem = new(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Elevation"));
        GeoCoordinate start = new(latitude, west);
        GeoCoordinate finish = new(latitude, east);
        using ServiceProvider services = CreateServices(dem, data);
        IPlanningSession session = services.GetRequiredService<IPlanningSession>();
        await session.AddAsync(start, default);
        await session.AddAsync(finish, default);

        IReadOnlyList<RouteAlternative> routes = await session.BuildAsync(new(), default);

        Assert.Equal(2, routes.Count);
        Assert.Equal(new[] { start, finish }, routes[0].Geometry);
        RouteElevationProfile direct = Assert.IsType<RouteElevationProfile>(routes[0].ElevationProfile);
        double middle = direct.Samples[direct.Samples.Count / 2].ElevationMetres!.Value;
        Assert.True(hill ? middle > 325 : middle < 295);
        RouteAlternative detour = routes[1];
        Assert.Equal("Меньше перепадов", detour.Name);
        Assert.Equal(start, detour.Geometry[0]);
        Assert.Equal(finish, detour.Geometry[^1]);
        Assert.True(detour.Metrics.LengthMetres > routes[0].Metrics.LengthMetres);
        RouteElevationProfile profile = Assert.IsType<RouteElevationProfile>(detour.ElevationProfile);
        Assert.True(profile.AscentMetres + profile.DescentMetres <= 0.8 * (direct.AscentMetres + direct.DescentMetres));
        Assert.True(Peak(profile) <= Peak(direct));
        Assert.True(profile.HorizontalLengthMetres <= direct.HorizontalLengthMetres * 1.15);
        RouteAlternative independent = await new RouteElevationAnalyzer(dem).AnalyzeAsync(detour, default);
        Assert.Equal(independent.ElevationProfile!.Samples, profile.Samples);
        Assert.Equal(independent.Metrics.CableLengthMetres(0.1), detour.Metrics.CableLengthMetres(0.1));
        IReadOnlyList<RouteAlternative> repeated = await session.BuildAsync(new(), default);
        Assert.Equal(detour.Geometry, repeated[1].Geometry);
    }

    [Theory]
    [InlineData(5, 4, 110, 5, true)]
    [InlineData(5, 4.01, 110, 5, false)]
    [InlineData(10, 8.1, 110, 5, false)]
    [InlineData(5, 2, 116, 5, false)]
    [InlineData(5, 2, 110, 5.1, false)]
    [InlineData(4, 3.1, 110, 3, false)]
    public void ImprovementRequiresEnoughSavingWithoutSteeperOrExcessiveDetour(
        double height, double reduced, double length, double grade, bool expected)
    {
        static RouteElevationProfile Profile(double peak, double distance, double slope) =>
            RouteElevationProfile.Create(TestSource,
                [new(Start, 0, 0, slope), new(Centre, distance / 2, peak, 0), new(Finish, distance, 0, -slope)],
                distance, isCableLengthApplicable: true);

        Assert.Equal(expected, ElevationDetourPolicy.Improves(Profile(height, 100, 5), Profile(reduced, length, grade)));
    }

    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(0, 1, 0, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(0, 0, 0, 1)]
    public void SmootherProfileCannotAddCrossingsOrDenseForest(int roads, int railways, int bridges, int denseForest)
    {
        RouteAlternative baseline = new(Guid.NewGuid(), "Short", [Start, Finish], new(340, 0, 0, 0, 0, 0, 340, null));
        RouteAlternative detour = new(Guid.NewGuid(), "Trial", [Start, TestData.P(195, 200), Finish],
            new(355, denseForest, 0, roads, 0, bridges, 355, null, RailwayCrossings: railways)
            { DenseForestMetres = denseForest });

        Assert.False(ElevationDetourPolicy.AllowsDetour(baseline, detour));
    }

    [Fact]
    public async Task BlockedSideIsRejectedAndLengthCapKeepsShortRoute()
    {
        MapFeature wall = TestData.Polygon(1, TerrainKind.Building, 50, 258, 330, 370);
        using ServiceProvider services = CreateServices(new Surface(Hill), new(wall));
        IRoutePlanner planner = services.GetRequiredService<IRoutePlanner>();

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync([Start, Finish], new(), default);

        Assert.Equal(2, routes.Count);
        Assert.Contains(routes[1].Geometry, point => point.Latitude < Centre.Latitude);
        Assert.All(routes[1].Geometry, point => Assert.True(point.Latitude <= Centre.Latitude));
        Assert.True(routes[1].ElevationProfile!.AscentMetres < routes[0].ElevationProfile!.AscentMetres);
        RouteAlternative only = Assert.Single(await planner.PlanAsync([Start, Finish], new(MaxRouteLengthMetres: 341), default));
        Assert.Equal(routes[0].Geometry, only.Geometry);
    }

    [Theory]
    [InlineData("flat")]
    [InlineData("missing")]
    [InlineData("gap-on-detour")]
    [InlineData("gap-on-short")]
    public async Task FlatOrIncompleteElevationDoesNotInventAnImprovement(string scenario)
    {
        Surface surface = scenario switch
        {
            "flat" => new(_ => 42),
            "missing" => new(Hill) { Source = null },
            "gap-on-detour" => new(p => p.Latitude != Centre.Latitude ? null : Hill(p)),
            "gap-on-short" => new(p => p.DistanceTo(Centre) < 10 ? null : Hill(p)),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        using ServiceProvider services = CreateServices(surface, new());
        IPlanningSession session = services.GetRequiredService<IPlanningSession>();
        await session.AddAsync(Start, default);
        await session.AddAsync(Finish, default);

        RouteAlternative route = Assert.Single(await session.BuildAsync(new(), default));

        Assert.Equal(new[] { Start, Finish }, route.Geometry);
        Assert.Equal(scenario is "flat" or "gap-on-detour", route.ElevationProfile!.HasCompleteCoverage);
    }

    [Fact]
    public async Task ExplicitWaypointOnSummitIsPreserved()
    {
        using ServiceProvider services = CreateServices(new Surface(Hill), new());
        IRoutePlanner planner = services.GetRequiredService<IRoutePlanner>();
        GeoCoordinate[] points = [Start, Centre, Finish];
        RouteAlternative route = Assert.Single(await planner.PlanAsync(points, new(), default));
        Assert.Equal(points, route.Geometry);
    }

    [Fact]
    public async Task CancellationDuringComparisonDoesNotPublishPartialRoutes()
    {
        using CancellationTokenSource cancellation = new();
        using ServiceProvider services = CreateServices(new Surface(p =>
        {
            cancellation.Cancel();
            return Hill(p);
        }), new());
        IRoutePlanner planner = services.GetRequiredService<IRoutePlanner>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            planner.PlanAsync([Start, Finish], new(), cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongRouteAvoidsOppositeReliefOnBothSidesOfMandatoryPoint(bool intermediate)
    {
        GeoCoordinate start = TestData.P(25, 250);
        GeoCoordinate middle = TestData.P(2425, 250);
        GeoCoordinate finish = TestData.P(4825, 250);
        GeoCoordinate peak = TestData.P(325, 250);
        GeoCoordinate dip = TestData.P(2725, 250);
        MemoryData data = new() { Info = new("long", new(27, 54, 27.08, 54.006), "Test", true, "Synthetic") };
        Surface dem = new(p => Math.Max(0, 35 - p.DistanceTo(peak) / 2)
            - Math.Max(0, 35 - p.DistanceTo(dip) / 2));
        using ServiceProvider services = CreateServices(dem, data);
        IRoutePlanner planner = services.GetRequiredService<IRoutePlanner>();
        GeoCoordinate[] points = intermediate ? [start, middle, finish] : [start, finish];
        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(points, new(), default);

        Assert.Equal(2, routes.Count);
        Assert.Equal(points, routes[0].Geometry);
        Assert.True(routes[0].Metrics.LengthMetres > 4700);
        Assert.True(routes[0].ElevationProfile!.AscentMetres > 60);
        Assert.Equal(start, routes[1].Geometry[0]);
        Assert.Equal(finish, routes[1].Geometry[^1]);
        if (intermediate)
        {
            Assert.Contains(middle, routes[1].Geometry);
        }
        Assert.True(routes[1].ElevationProfile!.AscentMetres < 15);
        Assert.True(routes[1].ElevationProfile!.DescentMetres < 15);
        RouteAlternative independent = await new RouteElevationAnalyzer(dem).AnalyzeAsync(routes[1], default);
        Assert.Equal(independent.ElevationProfile!.Samples, routes[1].ElevationProfile!.Samples);
    }

    private static double? Hill(GeoCoordinate point) => Math.Max(0, 20 - point.DistanceTo(Centre) / 3);

    private static double Peak(RouteElevationProfile profile) =>
        profile.Samples.Max(sample => Math.Abs(sample.GradePercent!.Value));

    private static ServiceProvider CreateServices(IElevationProvider provider, MemoryData data) =>
        new ServiceCollection().AddInfrastructure().AddSingleton<IGeodataRepository>(data)
            .AddSingleton(provider).AddSingleton<IPlanningSession, PlanningSession>().BuildServiceProvider();

    private sealed class Surface(Func<GeoCoordinate, double?> value) : IElevationProvider
    {
        public ElevationSource? Source { get; init; } = TestSource;

        public Task<IReadOnlyList<double?>> ReadAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<double?>>(points.Select(value).ToArray());
    }
}
