using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Geography;
using CableRoutePlanner.Infrastructure.Routing;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.ViewModels;
using NetTopologySuite.Geometries;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RoadCrossingRegressionTests
{
    private static readonly LocalProjection Projection = new(TestData.P(0, 0));

    [Theory]
    [InlineData(RoadSurface.Dirt, TerrainKind.Forest)]
    [InlineData(RoadSurface.Sand, TerrainKind.Forest)]
    [InlineData(RoadSurface.Dirt, TerrainKind.Field)]
    [InlineData(RoadSurface.Sand, TerrainKind.Field)]
    public async Task VerifiedSurfaceOpensTheEnclosedRingWithoutRemovingTerrainCost(RoadSurface surface, TerrainKind terrain)
    {
        MapFeature ring = WithSurface(TestData.Line(1, TerrainKind.Road,
            (60, 60), (220, 60), (220, 220), (60, 220), (60, 60)), surface);
        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(ring,
            TestData.Polygon(2, terrain, 65, 65, 215, 215)).PlanAsync(
                [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);

        Assert.All(routes, route =>
        {
            Assert.Equal(1, route.Metrics.RoadCrossings);
            RoadCrossingEvent crossing = Assert.Single(route.RoadCrossingEvents!);
            Assert.Equal(surface == RoadSurface.Dirt ? RoadCrossingKind.DirectDirt : RoadCrossingKind.DirectSand, crossing.Kind);
            Assert.True((terrain == TerrainKind.Forest ? route.Metrics.ForestMetres : route.Metrics.FieldMetres) > 60);
            Assert.Equal(0, route.Metrics.PotentialBridgeCrossings);
            Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
            Assert.Equal(0, route.Metrics.PotentialGasPipelineCrossings);
        });
    }

    [Theory]
    [InlineData(RoadSurface.Dirt, true)]
    [InlineData(RoadSurface.Sand, true)]
    [InlineData(RoadSurface.Asphalt, false)]
    [InlineData(RoadSurface.Unknown, false)]
    [InlineData(RoadSurface.Other, false)]
    [InlineData(RoadSurface.Conflict, false)]
    public void SurfaceAllowanceIsIdenticalForSearchAndFinalSegments(RoadSurface surface, bool permitted)
    {
        TerrainEvaluator evaluator = new([WithSurface(TestData.Line(1, TerrainKind.Road,
            (100, -100), (100, 100)), surface)], Projection);
        Assert.Equal(permitted, evaluator.Evaluate(At(50, 0), At(150, 0)) is not null);
        Assert.Equal(permitted, evaluator.EvaluateForSearch(At(50, 0), At(150, 0)) is not null);
    }

    [Theory]
    [InlineData(TerrainKind.Lake)]
    [InlineData(TerrainKind.Building)]
    [InlineData(TerrainKind.River)]
    [InlineData(TerrainKind.Marsh)]
    [InlineData(TerrainKind.Road)]
    public void DirectSurfaceCannotRemoveAnIndependentBlocker(TerrainKind blocker)
    {
        MapFeature road = WithSurface(TestData.Line(1, TerrainKind.Road, (100, -100), (100, 100)), RoadSurface.Dirt);
        MapFeature other = blocker == TerrainKind.Road
            ? TestData.Line(2, blocker, (101, -100), (101, 100))
            : TestData.Polygon(2, blocker, 95, -10, 105, 10);
        TerrainEvaluator evaluator = new([road, other], Projection);

        Assert.Null(evaluator.Evaluate(At(50, 0), At(150, 0)));
        Assert.Null(evaluator.EvaluateForSearch(At(50, 0), At(150, 0)));
    }

    [Fact]
    public void DirectSurfaceCannotApproveTouchObliqueOrUncoveredPassage()
    {
        MapFeature road = WithSurface(TestData.Line(1, TerrainKind.Road, (100, -100), (100, 100)), RoadSurface.Sand);
        TerrainEvaluator evaluator = new([road], Projection);
        Assert.Null(evaluator.Evaluate(At(50, 0), At(100, 0)));
        Assert.Null(evaluator.Evaluate(At(50, -50), At(150, 50)));
        Assert.Null(evaluator.Evaluate(At(50, 100), At(150, 100)));
        Assert.NotNull(evaluator.Evaluate(At(100, -20), At(100, 20)));
        Geometry coverage = new GeometryFactory().ToGeometry(new Envelope(At(0, -100), At(120, 100)));
        TerrainEvaluator bounded = new([road], Projection, coverage: coverage);
        Assert.Null(bounded.Evaluate(At(50, 0), At(150, 0)));
    }

    private static MapFeature WithSurface(MapFeature feature, RoadSurface surface) => feature with
    {
        RoadAttributes = new("way/1", surface, surface.ToString(), RoadDirection.Unknown,
            null, null, null, null, [], "{}")
    };

    [Theory]
    [InlineData(RoadSurface.Dirt)]
    [InlineData(RoadSurface.Sand)]
    public void AdjacentEdgesCountOneActualSurfaceEventAndSaveReloadIt(RoadSurface surface)
    {
        MapFeature road = WithSurface(TestData.Line(1, TerrainKind.Road, (100, -100), (100, 100)), surface);
        TerrainEvaluator evaluator = new([road], Projection);
        RouteAlternativeBuilder builder = new(evaluator, new(evaluator, evaluator.Terrain), evaluator.Terrain, TestData.Options);
        Assert.Null(builder.Add([At(50, 0), At(100, 0), At(150, 0)], CostProfile.Defaults[0], default));
        RouteAlternative route = Assert.Single(builder.Complete());
        Assert.Single(route.RoadCrossingEvents!);
        Assert.Equal(1, route.Metrics.RoadCrossings);
        Assert.Equal(surface == RoadSurface.Dirt ? 1 : 0, route.Metrics.DirectDirtCrossings);
        Assert.Equal(surface == RoadSurface.Sand ? 1 : 0, route.Metrics.DirectSandCrossings);
        string label = surface == RoadSurface.Dirt ? "Напрямую через грунт: 1" : "Напрямую через песчаную дорогу: 1";
        Assert.Contains(label, RouteMetricsFormatter.Format(route, TestData.Options), StringComparison.Ordinal);

        using TemporaryDirectory folder = new();
        string path = Path.Combine(folder.DirectoryPath, "routes.json");
        SavedRoute saved = new(Guid.NewGuid(), "Кольцо", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), route.Geometry[0]), new(Guid.NewGuid(), route.Geometry[^1])],
            [route], route.Id, TestData.Options);
        new JsonSavedRouteStore(path).Add(saved);
        RouteAlternative restored = Assert.Single(new JsonSavedRouteStore(path).Read(saved.Id).Alternatives);
        Assert.Equal(route.Metrics, restored.Metrics);
        Assert.Equal(route.RoadCrossingEvents, restored.RoadCrossingEvents);
        Assert.Equal(RouteMetricsFormatter.Format(route, TestData.Options), RouteMetricsFormatter.Format(restored, TestData.Options));
    }

    [Fact]
    public void TwoCrossingsOfTheSameRoadAreTwoEventsButATouchIsRejected()
    {
        TerrainEvaluator evaluator = new([WithSurface(TestData.Line(1, TerrainKind.Road,
            (100, -100), (100, 100)), RoadSurface.Dirt)], Projection);
        RouteAlternativeBuilder builder = new(evaluator, new(evaluator, evaluator.Terrain), evaluator.Terrain, TestData.Options);
        Assert.Null(builder.Add([At(50, -20), At(150, -20), At(150, 20), At(50, 20)], CostProfile.Defaults[0], default));
        RouteAlternative route = Assert.Single(builder.Complete());
        Assert.Equal(2, route.Metrics.RoadCrossings);
        Assert.Equal(2, route.Metrics.DirectDirtCrossings);
        RouteAlternativeBuilder touching = new(evaluator, new(evaluator, evaluator.Terrain), evaluator.Terrain, TestData.Options);
        Assert.Throws<PlanningException>(() => touching.Add([At(50, 0), At(100, 0), At(50, 0)], CostProfile.Defaults[0], default));
    }

    [Fact]
    public void AReturnVisitToTheSameCrossingLocationIsANewEvent()
    {
        TerrainEvaluator evaluator = new([WithSurface(TestData.Line(1, TerrainKind.Road,
            (100, -100), (100, 100)), RoadSurface.Dirt)], Projection);
        RouteAlternativeBuilder builder = new(evaluator, new(evaluator, evaluator.Terrain), evaluator.Terrain, TestData.Options);
        Assert.Null(builder.Add([At(50, 0), At(150, 0), At(150, 50), At(50, 50), At(50, 0), At(150, 0)],
            CostProfile.Defaults[0], default));
        Assert.Equal(3, Assert.Single(builder.Complete()).Metrics.DirectDirtCrossings);
    }

    [Theory]
    [InlineData(RoadSurface.Asphalt)]
    [InlineData(RoadSurface.Unknown)]
    [InlineData(RoadSurface.Other)]
    [InlineData(RoadSurface.Conflict)]
    public async Task UnverifiedRingOffersOverheadWithOptionalFlagsDisabled(RoadSurface surface)
    {
        MapFeature ring = WithSurface(TestData.Line(1, TerrainKind.Road,
            (60, 60), (220, 60), (220, 220), (60, 220), (60, 60)), surface);
        RouteAlternative route = Assert.Single(await TestData.Planner(ring).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)],
            TestData.Options with { PreferOverheadGasCrossings = false, AllowExperimentalPedestrianUnderpasses = false }, default));
        Assert.True(route.IsConceptual);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
        Assert.Equal(RoadCrossingKind.ConceptualOverhead, Assert.Single(route.RoadCrossingEvents!).Kind);
    }

    [Theory]
    [InlineData(RoadSurface.Asphalt)]
    [InlineData(RoadSurface.Unknown)]
    public void OverlappingAndAdjacentRoadsKeepTheirIndependentProhibitions(RoadSurface otherSurface)
    {
        MapFeature dirt = WithSurface(TestData.Line(1, TerrainKind.Road, (100, -100), (100, 100)), RoadSurface.Dirt);
        foreach (double x in new[] { 100d, 101d })
        {
            MapFeature other = WithSurface(TestData.Line(2, TerrainKind.Road, (x, -100), (x, 100)), otherSurface);
            TerrainEvaluator evaluator = new([dirt, other], Projection);
            Assert.Null(evaluator.Evaluate(At(50, 0), At(150, 0)));
            Assert.Null(evaluator.EvaluateForSearch(At(50, 0), At(150, 0)));
        }
    }

    [Fact]
    public void SimplificationCannotCutAnObliqueShortcutThroughVerifiedDirt()
    {
        TerrainEvaluator evaluator = new([WithSurface(TestData.Line(1, TerrainKind.Road,
            (100, -100), (100, 100)), RoadSurface.Dirt)], Projection);
        RouteGeometryPostProcessor processor = new(evaluator, evaluator.Terrain);
        Coordinate[] path = [At(50, -50), At(50, 0), At(150, 0), At(150, 50)];
        IReadOnlyList<Coordinate> result = processor.SimplifyPath(path, CostProfile.Defaults[0]);
        Assert.True(result.Count > 2);
        for (int index = 1; index < result.Count; index++)
        {
            Assert.NotNull(evaluator.Evaluate(result[index - 1], result[index]));
        }
    }

    [Fact]
    public void MixedIntersectionCannotHideAnUnmappedPointCrossing()
    {
        TerrainEvaluator evaluator = new([MixedRoad()], Projection);

        Assert.Null(evaluator.Evaluate(At(50, 0), At(300, 0)));
        Assert.Null(evaluator.EvaluateForSearch(At(50, 0), At(300, 0)));
    }

    [Theory]
    [InlineData(TerrainKind.BridgeCandidate)]
    [InlineData(TerrainKind.GasPipelineCrossingCandidate)]
    public void MixedIntersectionCountsThePermittedPointCrossing(TerrainKind kind)
    {
        TerrainEvaluator evaluator = new([MixedRoad(), Candidate(2, kind, 100)], Projection);

        EdgeEvaluation edge = Assert.IsType<EdgeEvaluation>(evaluator.Evaluate(At(50, 0), At(300, 0)));

        Assert.Equal(new long[] { 1 }, edge.Roads);
        Assert.Equal(kind == TerrainKind.BridgeCandidate ? new long[] { 2 } : [], edge.BridgeCandidates);
        Assert.Equal(kind == TerrainKind.GasPipelineCrossingCandidate ? new long[] { 2 } : [], edge.GasCandidates);
    }

    [Theory]
    [InlineData(TerrainKind.BridgeCandidate, false)]
    [InlineData(TerrainKind.BridgeCandidate, true)]
    [InlineData(TerrainKind.GasPipelineCrossingCandidate, false)]
    [InlineData(TerrainKind.GasPipelineCrossingCandidate, true)]
    public void EveryPointCrossingRequiresItsOwnCandidate(TerrainKind kind, bool coverBoth)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road,
            (100, -50), (100, 50), (200, 50), (200, -50));
        List<MapFeature> features = [road, Candidate(2, kind, 100)];
        if (coverBoth)
        {
            features.Add(Candidate(3, kind, 200));
        }
        TerrainEvaluator evaluator = new(features, Projection);

        EdgeEvaluation? edge = evaluator.Evaluate(At(50, 0), At(300, 0));

        if (!coverBoth)
        {
            Assert.Null(edge);
            return;
        }
        Assert.NotNull(edge);
        Assert.Equal(new long[] { 1 }, edge.Roads);
        Assert.Equal(new long[] { 2, 3 }, kind == TerrainKind.BridgeCandidate ? edge.BridgeCandidates : edge.GasCandidates);
    }

    [Fact]
    public void NearbyGasCrossingsKeepIndependentReviewWindows()
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road,
            (100, -50), (100, 50), (105, 50), (105, -50));
        TerrainEvaluator evaluator = new(
            [road,
                TestData.Line(2, TerrainKind.GasPipelineCrossingCandidate, (96, 0), (104, 0)),
                TestData.Line(3, TerrainKind.GasPipelineCrossingCandidate, (101, 0), (109, 0))], Projection);

        Assert.NotNull(evaluator.Evaluate(At(50, 0), At(103, 0)));
        Assert.NotNull(evaluator.Evaluate(At(102, 0), At(150, 0)));
        EdgeEvaluation edge = Assert.IsType<EdgeEvaluation>(evaluator.Evaluate(At(50, 0), At(150, 0)));
        Assert.Equal(new long[] { 2, 3 }, edge.GasCandidates);
        Assert.Equal(new long[] { 1 }, edge.Roads);
    }

    [Fact]
    public void GasReviewWindowDoesNotIncludeAnAdjacentSharedRoadSection()
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road,
            (100, -50), (100, 50), (105, 50), (105, 0), (130, 0));
        TerrainEvaluator evaluator = new(
            [road, TestData.Line(2, TerrainKind.GasPipelineCrossingCandidate, (96, 0), (104, 0))], Projection);

        EdgeEvaluation edge = Assert.IsType<EdgeEvaluation>(evaluator.Evaluate(At(50, 0), At(150, 0)));

        Assert.Equal(new long[] { 2 }, edge.GasCandidates);
        Assert.Equal(new long[] { 1 }, edge.Roads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObliqueGasCrossingRequiresAlignmentAcrossTheFullRoadReviewWindow(bool aligned)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, -100), (100, 100));
        // At this angle a 3 m road buffer covers much more than 3 m of route.
        MapFeature gas = aligned
            ? TestData.Line(2, TerrainKind.GasPipelineCrossingCandidate, (90, -100), (110, 100))
            : TestData.Line(2, TerrainKind.GasPipelineCrossingCandidate, (90, -50), (110, 50));
        TerrainEvaluator evaluator = new([road, gas], Projection);

        EdgeEvaluation? edge = evaluator.Evaluate(At(95, -50), At(105, 50));

        if (aligned)
        {
            Assert.NotNull(edge);
            Assert.Equal(new long[] { 2 }, edge.GasCandidates);
        }
        else
        {
            Assert.Null(edge);
        }
    }

    [Fact]
    public void UnmappedPointIsBlockedWhileSharedRoadSectionRemainsTraversable()
    {
        TerrainEvaluator evaluator = new([TestData.Line(1, TerrainKind.Road, (100, -50), (100, 50))], Projection);
        Assert.Null(evaluator.Evaluate(At(50, 0), At(150, 0)));
        Assert.NotNull(evaluator.Evaluate(At(100, -20), At(100, 20)));
        // An isolated contact at an edge endpoint must remain checked: two such
        // edges must not cross a road by introducing a vertex on its axis.
        Assert.Null(evaluator.Evaluate(At(50, 0), At(100, 0)));
    }

    [Fact]
    public void SimplificationCannotIntroduceAnUnmappedMixedCrossing()
    {
        TerrainEvaluator evaluator = new([MixedRoad()], Projection);
        Coordinate[] detour = [At(50, 0), At(50, -80), At(300, -80), At(300, 0)];

        RouteGeometryPostProcessor postProcessor = new(evaluator, evaluator.Terrain);
        List<Coordinate> simplified = postProcessor.SimplifyPath(detour, CostProfile.Defaults[0]);

        Assert.True(simplified.Count > 2);
        for (int index = 1; index < simplified.Count; index++)
        {
            Assert.NotNull(evaluator.Evaluate(simplified[index - 1], simplified[index]));
        }
    }

    [Fact]
    public async Task ShortestDirectShortcutCannotIntroduceAnUnmappedMixedCrossing()
    {
        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(MixedRoad()).PlanAsync(
            [TestData.P(50, 0), TestData.P(300, 0)], TestData.Options, default);

        Assert.All(routes, route => Assert.True(route.Metrics.LengthMetres > 251));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BridgeUsedForWaterAndRoadIsChargedOncePerEdge(bool preferGas)
    {
        MapFeature[] features =
        [
            TestData.Polygon(10, TerrainKind.River, 130, -50, 170, 50),
            TestData.Line(1, TerrainKind.Road, (150, -100), (150, 100)),
            TestData.Line(2, TerrainKind.BridgeCandidate, (110, 0), (190, 0))
        ];
        TerrainEvaluator evaluator = new(features, Projection, preferGas: preferGas);
        EdgeEvaluation edge = Assert.IsType<EdgeEvaluation>(evaluator.Evaluate(At(100, 0), At(200, 0)));

        Assert.Equal(new long[] { 2 }, edge.BridgeCandidates);
        Assert.Empty(edge.GasCandidates);
        Assert.Equal(0, edge.GasRoadCrossings);
        foreach (CostProfile profile in CostProfile.Defaults)
        {
            Assert.Equal(edge.Length + 2 * profile.RoadCrossingMetres, edge.Cost(profile), 6);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GasPreferenceDiscountRequiresAnApplicableGasCandidate(bool withGas, bool preferGas)
    {
        List<MapFeature> features =
        [TestData.Line(1, TerrainKind.Road, (100, -50), (100, 50)), Candidate(2, TerrainKind.BridgeCandidate, 100)];
        if (withGas)
        {
            features.Add(Candidate(3, TerrainKind.GasPipelineCrossingCandidate, 100));
        }
        TerrainEvaluator evaluator = new(features, Projection, preferGas: preferGas);
        EdgeEvaluation edge = Assert.IsType<EdgeEvaluation>(evaluator.Evaluate(At(50, 0), At(150, 0)));

        Assert.Equal(withGas ? new long[] { 3 } : [], edge.GasCandidates);
        Assert.Equal(withGas ? 1 : 0, edge.GasRoadCrossings);
        foreach (CostProfile profile in CostProfile.Defaults)
        {
            Assert.Equal(edge.Length + (withGas && preferGas ? 1 : 2) * profile.RoadCrossingMetres, edge.Cost(profile), 6);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GasOnlyCrossingUsesTheSameCostRuleForEveryProfile(bool preferGas)
    {
        TerrainEvaluator evaluator = new(
            [TestData.Line(1, TerrainKind.Road, (100, -50), (100, 50)),
                Candidate(2, TerrainKind.GasPipelineCrossingCandidate, 100)], Projection, preferGas: preferGas);

        EdgeEvaluation edge = Assert.IsType<EdgeEvaluation>(evaluator.Evaluate(At(50, 0), At(150, 0)));

        Assert.Empty(edge.BridgeCandidates);
        Assert.Equal(new long[] { 2 }, edge.GasCandidates);
        Assert.Equal(1, edge.GasRoadCrossings);
        foreach (CostProfile profile in CostProfile.Defaults)
        {
            Assert.Equal(edge.Length + (preferGas ? 0 : 1) * profile.RoadCrossingMetres, edge.Cost(profile), 6);
        }
    }

    [Fact]
    public void CandidateIdentifiersAndCostsDoNotDependOnFeatureOrder()
    {
        MapFeature[] features =
        [
            TestData.Line(1, TerrainKind.Road, (100, -50), (100, 50), (200, 50), (200, -50)),
            Candidate(3, TerrainKind.BridgeCandidate, 200),
            Candidate(2, TerrainKind.GasPipelineCrossingCandidate, 100),
            Candidate(4, TerrainKind.BridgeCandidate, 100)
        ];
        TerrainEvaluator forward = new(features, Projection, preferGas: true);
        TerrainEvaluator reverse = new(features.Reverse().ToArray(), Projection, preferGas: true);

        EdgeEvaluation first = Assert.IsType<EdgeEvaluation>(forward.Evaluate(At(50, 0), At(300, 0)));
        EdgeEvaluation second = Assert.IsType<EdgeEvaluation>(reverse.Evaluate(At(50, 0), At(300, 0)));

        Assert.Equal(new long[] { 3, 4 }, first.BridgeCandidates);
        Assert.Equal(new long[] { 2 }, first.GasCandidates);
        Assert.Equal(first.BridgeCandidates, second.BridgeCandidates);
        Assert.Equal(first.GasCandidates, second.GasCandidates);
        foreach (CostProfile profile in CostProfile.Defaults)
        {
            Assert.Equal(first.Length + 2 * profile.RoadCrossingMetres, first.Cost(profile), 6);
            Assert.Equal(first.Cost(profile), second.Cost(profile));
        }
    }

    [Fact]
    public async Task BridgeOnlyRouteMetricsAndCostAreUnaffectedByGasPreference()
    {
        MapFeature[] features =
        [
            TestData.Polygon(10, TerrainKind.River, 130, -50, 170, 500),
            TestData.Line(1, TerrainKind.Road, (150, -5000), (150, 5000)),
            TestData.Line(2, TerrainKind.BridgeCandidate, (110, 150), (190, 150))
        ];
        GeoCoordinate[] points = [TestData.P(110, 150), TestData.P(190, 150)];
        IReadOnlyList<RouteAlternative> ordinary = await TestData.Planner(features).PlanAsync(points, TestData.Options, default);
        IReadOnlyList<RouteAlternative> preferred = await TestData.Planner(features).PlanAsync(
            points, TestData.Options with { PreferOverheadGasCrossings = true }, default);

        Assert.Equal(ordinary.Select(route => route.Metrics), preferred.Select(route => route.Metrics));
        Assert.All(preferred, route =>
        {
            Assert.Equal(1, route.Metrics.PotentialBridgeCrossings);
            Assert.Equal(1, route.Metrics.RoadCrossings);
            Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
            Assert.Equal(0, route.Metrics.PotentialGasPipelineCrossings);
            Assert.Empty(route.GasPipelineCandidateIds!);
        });
    }

    private static MapFeature MixedRoad() => TestData.Line(1, TerrainKind.Road,
        (100, -50), (100, 50), (200, 50), (200, 0), (250, 0));

    private static MapFeature Candidate(long id, TerrainKind kind, double x) =>
        TestData.Line(id, kind, (x - 10, 0), (x + 10, 0));

    private static Coordinate At(double x, double y) => Projection.Forward(TestData.P(x, y));
}
