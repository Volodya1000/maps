using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Routing;
using CableRoutePlanner.Infrastructure.Geography;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using CableRoutePlanner.Persistence;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ConceptualCrossingTests
{
    [Fact]
    public async Task OpenGravelTrackOffersLocalProposalWithoutInventingLanesAndSurvivesReload()
    {
        MapFeature road = OpenTrack();
        RouteAlternative route = Assert.Single(await Planner(road).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        Assert.True(route.IsConceptual);
        ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
        Assert.Equal("LocalRoadAfterConventionalSearch", crossing.Witness.Reason.ToString());
        Assert.Null(crossing.Witness.Attributes.TotalLanes);
        Assert.Equal(RoadDirection.Unknown, crossing.Witness.Attributes.Direction);
        Assert.Equal(road.RoadAttributes, crossing.Witness.Attributes);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(0, route.Metrics.PotentialBridgeCrossings);
        Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
        Assert.Equal(RoadCrossingKind.ConceptualOverhead, Assert.Single(route.RoadCrossingEvents!).Kind);
        using TemporaryDirectory folder = new();
        JsonSavedRouteStore store = new(Path.Combine(folder.DirectoryPath, "routes.json"));
        SavedRoute saved = new(Guid.NewGuid(), "Local gravel track", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), route.Geometry[0]), new(Guid.NewGuid(), route.Geometry[^1])], [route], route.Id, TestData.Options);
        store.Add(saved);
        RouteAlternative restored = Assert.Single(store.Read(saved.Id).Alternatives);
        Assert.True(restored.IsConceptual);
        Assert.Equal(route.Metrics, restored.Metrics);
        Assert.Null(Assert.Single(restored.ConceptualCrossings!).Witness.Attributes.TotalLanes);
    }

    [Fact]
    public async Task OpenTrackWithConventionalBridgeKeepsOrdinaryRoute()
    {
        IReadOnlyList<RouteAlternative> routes = await Planner(OpenTrack(),
            TestData.Line(3, TerrainKind.BridgeCandidate, (200, 200), (240, 200))).PlanAsync(
                [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);
        Assert.All(routes, route => Assert.False(route.IsConceptual));
    }

    [Theory]
    [InlineData("oblique")]
    [InlineData("water")]
    [InlineData("second-road")]
    [InlineData("unknown-surface")]
    [InlineData("oneway")]
    [InlineData("conditional")]
    public async Task RoadRestrictionsUseGeneralFallbackWhileWaterRemainsBlocked(string condition)
    {
        MapFeature road = OpenTrack();
        List<MapFeature> features = [road];
        if (condition is "water" or "second-road")
        {
            features.Add(condition == "water" ? TestData.Polygon(4, TerrainKind.Lake, 250, 0, 270, 700)
                : TestData.Line(4, TerrainKind.Road, (260, 0), (260, 400)));
        }
        if (condition == "unknown-surface")
        { features[0] = road with { RoadAttributes = road.RoadAttributes! with { Surface = RoadSurface.Unknown } }; }
        if (condition == "oneway")
        { features[0] = road with { RoadAttributes = road.RoadAttributes! with { Direction = RoadDirection.Forward } }; }
        if (condition == "conditional")
        { features[0] = road with { RoadAttributes = road.RoadAttributes! with { SourceTags = "{\"highway\":\"track\",\"surface\":\"gravel\",\"access:conditional\":\"no @ (wet)\"}" } }; }
        GeoCoordinate end = condition == "oblique" ? TestData.P(300, 220) : TestData.P(300, 140);
        if (condition == "water")
        {
            await Assert.ThrowsAsync<PlanningException>(() => Planner(features.ToArray()).PlanAsync(
                [TestData.P(140, 140), end], TestData.Options, default));
        }
        else
        {
            RouteAlternative route = Assert.Single(await Planner(features.ToArray()).PlanAsync(
                [TestData.P(140, 140), end], TestData.Options, default));
            Assert.True(route.IsConceptual);
            Assert.Equal(condition == "second-road" ? 2 : 1, route.Metrics.ProposedOverheadCrossings);
            Assert.All(route.ConceptualCrossings!, crossing =>
                Assert.Equal(EnclosureReason.RoadAfterConventionalSearch, crossing.Witness.Reason));
        }
    }

    private static MapFeature OpenTrack() => TestData.Line(1, TerrainKind.Road, (220, 0), (220, 700)) with
    {
        RoadAttributes = new("way/local-track", RoadSurface.Other, "gravel", RoadDirection.Unknown,
            null, null, null, null, [], "{\"highway\":\"track\",\"surface\":\"gravel\"}")
    };

    [Theory]
    [InlineData("negative-total")]
    [InlineData("zero-total")]
    [InlineData("negative-forward")]
    [InlineData("hidden-lanes")]
    [InlineData("contradictory-direction")]
    [InlineData("null-conflicts")]
    [InlineData("null-source-tags")]
    [InlineData("lane-sum")]
    public void LocalRoadEvidenceCannotReplaceContradictionsWithUnknowns(string condition)
    {
        RoadAttributes original = OpenTrack().RoadAttributes!;
        RoadAttributes attributes = condition switch
        {
            "negative-total" => original with { TotalLanes = -1 },
            "zero-total" => original with { TotalLanes = 0 },
            "negative-forward" => original with { ForwardLanes = -1 },
            "hidden-lanes" => original with { SourceTags = "{\"highway\":\"track\",\"surface\":\"gravel\",\"lanes\":\"4\"}" },
            "contradictory-direction" => original with { Direction = RoadDirection.Both },
            "null-conflicts" => original with { Conflicts = null! },
            "null-source-tags" => original with { SourceTags = null! },
            "lane-sum" => original with
            {
                TotalLanes = 1,
                ForwardLanes = 1,
                BackwardLanes = 1,
                SourceTags = "{\"highway\":\"track\",\"surface\":\"gravel\",\"lanes\":\"1\",\"lanes:forward\":\"1\",\"lanes:backward\":\"1\"}"
            },
            _ => throw new ArgumentOutOfRangeException(nameof(condition))
        };
        Assert.False(ConceptualCrossingPolicy.IsEligibleLocalRoad(attributes));
    }

    [Theory]
    [InlineData("backtracking")]
    [InlineData("road-endpoint")]
    public void SavedLocalContactCannotAcceptGeometryRejectedByFreshPlanning(string condition)
    {
        GeoCoordinate[] boundary = condition == "backtracking"
            ? [TestData.P(220, 0), TestData.P(220, 700), TestData.P(220, 500)]
            : [TestData.P(220, 140), TestData.P(220, 700)];
        ConceptualRoadCrossing crossing = new(new(1, "way/local-track", boundary,
            EnclosureReason.LocalRoadAfterConventionalSearch, OpenTrack().RoadAttributes!), TestData.P(220, 140));
        Assert.False(ConceptualCrossingPolicy.MatchesSavedGeometry(crossing,
            [TestData.P(140, 140), TestData.P(300, 140)]));
    }

    [Fact]
    public async Task FullyCoveredCivilianForestRingWithExplicitTwoWaySingleLanesGivesASeparateProposal()
    {
        IReadOnlyList<RouteAlternative> routes = await Planner(
            Ring(), TestData.Polygon(2, TerrainKind.Forest, 65, 65, 215, 215)).PlanAsync(
                [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);

        RouteAlternative route = Assert.Single(routes);
        Assert.Contains("проектный кандидат", route.Name, StringComparison.Ordinal);
        Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
        Assert.Equal(0, route.Metrics.PotentialBridgeCrossings);
        Assert.True(route.Metrics.ForestMetres > 70);
        ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
        Assert.Equal(EnclosureReason.ClosedRoadBoundaryWithoutPermittedExits, crossing.Witness.Reason);
        Assert.Equal(1, crossing.Witness.RoadId);
        Assert.Equal("way/synthetic-ring", crossing.Witness.SourceId);
        Assert.Equal(crossing.Witness.Boundary[0], crossing.Witness.Boundary[^1]);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(RoadCrossingKind.ConceptualOverhead, Assert.Single(route.RoadCrossingEvents!).Kind);
        LocalProjection projection = new(TestData.P(0, 0));
        Assert.Null(new TerrainEvaluator([Ring()], projection).Evaluate(
            projection.Forward(route.Geometry[0]), projection.Forward(route.Geometry[^1])));
        string report = ViewModels.RouteMetricsFormatter.Format(route, TestData.Options);
        Assert.Contains("Воздушный переход (две мачты по 9 м) × 1", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Подтверждённых переходов", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RoadSurface.Dirt)]
    [InlineData(RoadSurface.Sand)]
    public async Task ConventionalDirectSurfaceAlwaysPreventsAConceptualResult(RoadSurface surface)
    {
        MapFeature road = Ring() with { RoadAttributes = Ring().RoadAttributes! with { Surface = surface } };
        IReadOnlyList<RouteAlternative> routes = await Planner(road).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);
        Assert.All(routes, route =>
        {
            Assert.False(route.IsConceptual);
            Assert.Equal(0, route.Metrics.ProposedOverheadCrossings);
            Assert.Contains(route.RoadCrossingEvents!, crossing => crossing.Kind is RoadCrossingKind.DirectDirt or RoadCrossingKind.DirectSand);
        });
    }

    [Fact]
    public async Task LongerConventionalBridgeDetourAlwaysPreventsAConceptualResult()
    {
        IReadOnlyList<RouteAlternative> routes = await Planner(Ring(),
            TestData.Line(3, TerrainKind.BridgeCandidate, (140, 200), (140, 240))).PlanAsync(
                [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);
        Assert.All(routes, route =>
        {
            Assert.False(route.IsConceptual);
            Assert.True(route.Metrics.LengthMetres > 170);
            Assert.Equal(1, route.Metrics.PotentialBridgeCrossings);
        });
    }

    [Theory]
    [InlineData("direction")]
    [InlineData("oneway")]
    [InlineData("forward")]
    [InlineData("backward")]
    [InlineData("total")]
    [InlineData("total-only")]
    [InlineData("centre-unknown")]
    [InlineData("centre")]
    [InlineData("two-plus-one")]
    [InlineData("conflict")]
    [InlineData("source-gap")]
    [InlineData("dual-carriageway")]
    [InlineData("unknown-highway")]
    [InlineData("surface-unknown")]
    [InlineData("surface-ambiguous")]
    public async Task IncompleteRoadEvidenceAllowsOverheadWithoutClaimingEnclosure(string evidence)
    {
        RoadAttributes original = Ring().RoadAttributes!;
        RoadAttributes attributes = evidence switch
        {
            "direction" => original with { Direction = RoadDirection.Unknown },
            "oneway" => original with { Direction = RoadDirection.Forward },
            "forward" => original with { ForwardLanes = null },
            "backward" => original with { BackwardLanes = null },
            "total" => original with { TotalLanes = null },
            "total-only" => original with { ForwardLanes = null, BackwardLanes = null },
            "centre-unknown" => original with { CentreLanes = null },
            "centre" => original with { CentreLanes = 1, TotalLanes = 3 },
            "two-plus-one" => original with { ForwardLanes = 2, TotalLanes = 3 },
            "conflict" => original with { Conflicts = ["lanes:sum"] },
            "source-gap" => original with { SourceTags = "{}" },
            "dual-carriageway" => original with { SourceTags = original.SourceTags.Replace("\"oneway\"", "\"dual_carriageway\":\"yes\",\"oneway\"", StringComparison.Ordinal) },
            "unknown-highway" => original with { SourceTags = original.SourceTags.Replace("residential", "unknown", StringComparison.Ordinal) },
            "surface-unknown" => original with { Surface = RoadSurface.Unknown, SurfaceValue = null },
            "surface-ambiguous" => original with { Surface = RoadSurface.Other, SurfaceValue = "unpaved" },
            _ => throw new ArgumentOutOfRangeException(nameof(evidence))
        };
        Assert.False(ConceptualCrossingPolicy.IsEligibleRoad(attributes));
        RouteAlternative route = Assert.Single(await Planner(Ring() with { RoadAttributes = attributes }).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
        Assert.Equal(EnclosureReason.RoadAfterConventionalSearch, crossing.Witness.Reason);
        Assert.Equal(attributes, crossing.Witness.Attributes);
        Assert.Equal(2, crossing.Witness.Boundary.Count);
    }

    [Theory]
    [InlineData(TerrainKind.Lake)]
    [InlineData(TerrainKind.River)]
    [InlineData(TerrainKind.Marsh)]
    [InlineData(TerrainKind.Building)]
    public async Task IndependentProhibitionIsBypassedOnGround(TerrainKind kind)
    {
        MapFeature obstacle = kind == TerrainKind.Road
            ? TestData.Line(4, kind, (260, 20), (260, 300))
            : TestData.Polygon(4, kind, 250, 130, 270, 150);
        RouteAlternative route = Assert.Single(await Planner(Ring(), obstacle).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        LineString geometry = new(route.Geometry.Select(point => new Coordinate(point.Longitude, point.Latitude)).ToArray());
        Assert.False(new NetTopologySuite.IO.WKBReader().Read(obstacle.Wkb).Intersects(geometry));
        Assert.True(route.IsConceptual);
        route.ValidateConceptualCrossings();
    }

    [Theory]
    [InlineData("loaded-boundary")]
    [InlineData("coverage-gap")]
    [InlineData("unchecked-bridge")]
    [InlineData("unchecked-underpass")]
    [InlineData("unchecked-gas")]
    [InlineData("missing-coverage")]
    public async Task UnreviewedEnclosureStillAllowsAContactInsideLoadedCoverage(string condition)
    {
        MapFeature ring = Ring();
        List<MapFeature> features = [ring];
        if (condition.StartsWith("unchecked-", StringComparison.Ordinal))
        {
            TerrainKind kind = condition switch
            {
                "unchecked-bridge" => TerrainKind.BridgeCandidate,
                "unchecked-underpass" => TerrainKind.PedestrianUnderpassCandidate,
                _ => TerrainKind.GasPipelineCrossingCandidate
            };
            features.Add(TestData.Line(3, kind, (140, 200), (140, 240)));
        }
        MemoryData repository = Repository(features.ToArray());
        if (condition == "missing-coverage")
        {
            repository = new(features.ToArray());
        }
        if (condition == "loaded-boundary")
        {
            repository = new(features.ToArray())
            {
                Info = repository.Info with
                {
                    Bounds = new(
                TestData.P(60, 0).Longitude, TestData.P(0, 0).Latitude,
                TestData.P(350, 0).Longitude, TestData.P(0, 350).Latitude)
                }
            };
        }
        if (condition == "coverage-gap")
        {
            repository = new(features.ToArray())
            {
                Info = repository.Info with
                {
                    Coverage = new GeoCoverage([TestData.P(0, 0), TestData.P(350, 0), TestData.P(350, 350),
                    TestData.P(180, 350), TestData.P(180, 200), TestData.P(160, 200), TestData.P(160, 350),
                    TestData.P(0, 350), TestData.P(0, 0)])
                }
            };
        }
        GridRoutePlanner planner = new(repository, new GridGenerator(), new ExhaustedPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        RouteAlternative route = Assert.Single(await planner.PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
        Assert.Equal(EnclosureReason.RoadAfterConventionalSearch, crossing.Witness.Reason);
        Assert.Equal(2, crossing.Witness.Boundary.Count);
        Assert.Equal(0, route.Metrics.PotentialBridgeCrossings);
        Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
    }

    [Fact]
    public async Task CancellationAndResourceLimitsCannotPublishAProposal()
    {
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Planner(Ring()).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, cancelled.Token));
        GridRoutePlanner planner = new(Repository(Ring()), new GridGenerator(), new LimitedPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        Assert.Equal(PlanningErrorReason.ResourceLimit, error.Reason);
        GridRoutePlanner timedOut = new(Repository(Ring()), new GridGenerator(), new TimedOutPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        await Assert.ThrowsAsync<TimeoutException>(() => timedOut.PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
    }

    [Fact]
    public async Task IncompleteSurfaceExplorationCannotPublishAProposal()
    {
        (double X, double Y)[] vertices = Enumerable.Range(0, 4500)
            .Select(index => (100d + index / 30d, 200d + index % 2)).ToArray();
        GridRoutePlanner planner = new(Repository(Ring(), TestData.Line(4, TerrainKind.Road, vertices)),
            new GridGenerator(), new ExhaustedPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options with { MaxNodes = 1000 }, default));
        Assert.Equal(PlanningErrorReason.NoRouteInSearchArea, error.Reason);
        Assert.True(error.SearchWasIncomplete);
    }

    [Fact]
    public async Task IncompleteSurfaceThenGridConnectionFailureCannotPublishAProposal()
    {
        MapFeature ring = TestData.Line(1, TerrainKind.Road,
            (143, 143), (143.5, 143), (143.5, 143.5), (143, 143.5), (143, 143)) with
        { RoadAttributes = Ring().RoadAttributes };
        (double X, double Y)[] vertices = Enumerable.Range(0, 4500)
            .Select(index => (100d + index / 30d, 200d + index % 2)).ToArray();
        GridRoutePlanner planner = new(Repository(ring, TestData.Line(4, TerrainKind.Road, vertices)),
            new GridGenerator(), new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(
            [TestData.P(143.25, 143.25), TestData.P(300, 143.25)], TestData.Options with { MaxNodes = 1000 }, default));
        Assert.Equal(PlanningErrorReason.GridConnectionUnavailable, error.Reason);
        Assert.True(error.SearchWasIncomplete);
    }

    [Theory]
    [InlineData("self-intersection")]
    [InlineData("touch")]
    [InlineData("oblique")]
    [InlineData("duplicate-coordinate")]
    [InlineData("source-complexity")]
    public async Task GeneralFallbackUsesLocalContactWithoutClaimingInvalidBoundaryProof(string condition)
    {
        MapFeature ring = Ring();
        GeoCoordinate[] points = [TestData.P(140, 140), TestData.P(300, 140)];
        if (condition == "self-intersection")
        {
            ring = TestData.Line(1, TerrainKind.Road, (60, 60), (220, 220), (220, 60), (60, 220), (60, 60)) with
            { RoadAttributes = ring.RoadAttributes };
        }
        if (condition == "touch")
        { points[1] = TestData.P(220, 140); }
        if (condition == "oblique")
        { points[1] = TestData.P(300, 220); }
        if (condition == "duplicate-coordinate")
        {
            ring = TestData.Line(1, TerrainKind.Road, (60, 60), (60, 60), (220, 60), (220, 220), (60, 220), (60, 60)) with
            { RoadAttributes = ring.RoadAttributes };
        }
        if (condition == "source-complexity")
        {
            (double X, double Y)[] boundary = Enumerable.Range(0, 260).Select(index => (60d + index * 160d / 259, 60d))
                .Concat(new[] { (220d, 220d), (60d, 220d), (60d, 60d) }).ToArray();
            ring = TestData.Line(1, TerrainKind.Road, boundary) with { RoadAttributes = ring.RoadAttributes };
        }
        GridRoutePlanner planner = new(Repository(ring), new GridGenerator(), new ExhaustedPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        if (condition is "touch" or "self-intersection")
        {
            PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(points, TestData.Options, default));
            Assert.Equal(condition == "touch" ? PlanningErrorReason.GridConnectionUnavailable
                : PlanningErrorReason.NoRouteInSearchArea, error.Reason);
        }
        else
        {
            RouteAlternative route = Assert.Single(await planner.PlanAsync(points, TestData.Options, default));
            ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
            Assert.Equal(EnclosureReason.RoadAfterConventionalSearch, crossing.Witness.Reason);
            Assert.Equal(2, crossing.Witness.Boundary.Count);
        }
    }

    [Fact]
    public async Task OpenRoadAfterFailedSearchCannotClaimClosedBoundaryProof()
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (60, 60), (220, 60), (220, 220), (60, 220)) with
        { RoadAttributes = Ring().RoadAttributes };
        GridRoutePlanner planner = new(Repository(road), new GridGenerator(), new ExhaustedPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        RouteAlternative route = Assert.Single(await planner.PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
        Assert.Equal(EnclosureReason.LocalRoadAfterConventionalSearch, crossing.Witness.Reason);
        Assert.NotEqual(crossing.Witness.Boundary[0], crossing.Witness.Boundary[^1]);
    }

    [Fact]
    public async Task ProposalRetainsTypedWitnessCountsAndStatusAfterSaveReload()
    {
        RouteAlternative proposal = Assert.Single(await Planner(Ring()).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        using TemporaryDirectory folder = new();
        JsonSavedRouteStore store = new(Path.Combine(folder.DirectoryPath, "routes.json"));
        SavedRoute saved = new(Guid.NewGuid(), "Условный лес", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), proposal.Geometry[0]), new(Guid.NewGuid(), proposal.Geometry[^1])], [proposal], proposal.Id, TestData.Options);
        store.Add(saved);
        RouteAlternative restored = Assert.Single(store.Read(saved.Id).Alternatives);
        Assert.True(restored.IsConceptual);
        Assert.Equal(1, restored.Metrics.ProposedOverheadCrossings);
        Assert.Equal(0, restored.Metrics.ApprovedWaterCrossings);
        Assert.Equal(RoadCrossingKind.ConceptualOverhead, Assert.Single(restored.RoadCrossingEvents!).Kind);
        Assert.Equal(proposal.Metrics, restored.Metrics);
        Assert.Equal(Assert.Single(proposal.ConceptualCrossings!).Witness.Reason,
            Assert.Single(restored.ConceptualCrossings!).Witness.Reason);
        Assert.Equal(ViewModels.RouteMetricsFormatter.Format(proposal, TestData.Options),
            ViewModels.RouteMetricsFormatter.Format(restored, TestData.Options));
    }

    [Fact]
    public async Task ObliqueFallbackCannotBeReloadedAsAStrictEnclosureProof()
    {
        GeoCoordinate start = TestData.P(140, 140);
        GeoCoordinate end = TestData.P(300, 220);
        GeoCoordinate contact = TestData.P(220, 180);
        RouteAlternative fresh = Assert.Single(await Planner(Ring()).PlanAsync(
            [start, end], TestData.Options, default));
        Assert.Equal(EnclosureReason.RoadAfterConventionalSearch, Assert.Single(fresh.ConceptualCrossings!).Witness.Reason);

        RouteAlternative proposal = Assert.Single(await Planner(Ring()).PlanAsync(
            [start, TestData.P(300, 140)], TestData.Options, default));
        using TemporaryDirectory folder = new();
        string path = Path.Combine(folder.DirectoryPath, "routes.json");
        JsonSavedRouteStore store = new(path);
        SavedRoute saved = new(Guid.NewGuid(), "Synthetic software eligibility", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), proposal.Geometry[0]), new(Guid.NewGuid(), proposal.Geometry[^1])], [proposal], proposal.Id, TestData.Options);
        store.Add(saved);
        System.Text.Json.Nodes.JsonNode file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        System.Text.Json.Nodes.JsonNode snapshot = file["Routes"]![0]!;
        System.Text.Json.Nodes.JsonNode alternative = snapshot["Alternatives"]![0]!;
        snapshot["Points"]![1]!["Coordinate"] = System.Text.Json.JsonSerializer.SerializeToNode(end);
        alternative["Geometry"]![1] = System.Text.Json.JsonSerializer.SerializeToNode(end);
        alternative["RoadCrossingEvents"]![0]!["Location"] = System.Text.Json.JsonSerializer.SerializeToNode(contact);
        alternative["ConceptualCrossings"]![0]!["Location"] = System.Text.Json.JsonSerializer.SerializeToNode(contact);
        alternative["Metrics"]!["LengthMetres"] = start.DistanceTo(end);
        alternative["Metrics"]!["WeightedCost"] = start.DistanceTo(end);
        string modified = file.ToJsonString();
        File.WriteAllText(path, modified);

        Assert.Throws<PlanningException>(() => store.Read(saved.Id));
        Assert.Equal(modified, File.ReadAllText(path));
        Assert.True(proposal.IsConceptual);
        Assert.Equal(0, proposal.Metrics.ApprovedWaterCrossings);
    }

    [Theory]
    [InlineData("missing-status")]
    [InlineData("count")]
    [InlineData("reason")]
    [InlineData("displaced-boundary")]
    [InlineData("displaced-route")]
    [InlineData("surface")]
    public async Task CorruptSavedProposalCannotBecomeAnOrdinaryRoute(string corruption)
    {
        RouteAlternative proposal = Assert.Single(await Planner(Ring()).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        using TemporaryDirectory folder = new();
        string path = Path.Combine(folder.DirectoryPath, "routes.json");
        JsonSavedRouteStore store = new(path);
        SavedRoute saved = new(Guid.NewGuid(), "Условный лес", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), proposal.Geometry[0]), new(Guid.NewGuid(), proposal.Geometry[^1])], [proposal], proposal.Id, TestData.Options);
        store.Add(saved);
        System.Text.Json.Nodes.JsonNode file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        System.Text.Json.Nodes.JsonNode alternative = file["Routes"]![0]!["Alternatives"]![0]!;
        switch (corruption)
        {
            case "missing-status":
                alternative.AsObject().Remove("ConceptualCrossings");
                break;
            case "count":
                alternative["Metrics"]!["ProposedOverheadCrossings"] = 0;
                break;
            case "reason":
                alternative["ConceptualCrossings"]![0]!["Witness"]!["Reason"] = 12345;
                break;
            case "displaced-boundary":
                foreach (System.Text.Json.Nodes.JsonNode? point in alternative["ConceptualCrossings"]![0]!["Witness"]!["Boundary"]!.AsArray())
                {
                    point!["Latitude"] = point["Latitude"]!.GetValue<double>() + 0.001;
                }
                break;
            case "displaced-route":
                alternative["Geometry"]![0]!["Latitude"] = TestData.P(0, 0).Latitude;
                break;
            case "surface":
                alternative["ConceptualCrossings"]![0]!["Witness"]!["Attributes"]!["Surface"] = (int)RoadSurface.Unknown;
                break;
        }
        File.WriteAllText(path, file.ToJsonString());
        Assert.Throws<PlanningException>(() => store.Read(saved.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("synthetic-approval")]
    public async Task IndependentApprovalContactCannotInflateAConceptualConfirmationCount(string? approval)
    {
        MapFeature contact = TestData.Polygon(4, TerrainKind.ApprovedCrossing, 250, 130, 270, 150, approval);
        await Assert.ThrowsAsync<PlanningException>(() => Planner(Ring(), contact).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
    }

    private sealed class ExhaustedPathfinder : IGridPathfinder
    {
        public IReadOnlyList<int>? FindPath(IRoutingGraph graph, CancellationToken cancellationToken) => null;
    }

    private sealed class LimitedPathfinder : IGridPathfinder
    {
        public IReadOnlyList<int>? FindPath(IRoutingGraph graph, CancellationToken cancellationToken) =>
            throw new PlanningException("Synthetic bounded operation exhausted.", PlanningErrorReason.ResourceLimit);
    }

    private sealed class TimedOutPathfinder : IGridPathfinder
    {
        public IReadOnlyList<int>? FindPath(IRoutingGraph graph, CancellationToken cancellationToken) =>
            throw new TimeoutException("Synthetic search deadline.");
    }

    internal static MapFeature Ring() => TestData.Line(1, TerrainKind.Road,
        (60, 60), (220, 60), (220, 220), (60, 220), (60, 60)) with
    {
        RoadAttributes = new("way/synthetic-ring", RoadSurface.Asphalt, "asphalt", RoadDirection.Both,
            2, 1, 1, 0, [], "{\"highway\":\"residential\",\"surface\":\"asphalt\",\"oneway\":\"no\",\"lanes\":\"2\",\"lanes:forward\":\"1\",\"lanes:backward\":\"1\",\"lanes:both_ways\":\"0\"}")
    };

    internal static MemoryData Repository(params MapFeature[] features) => new(features)
    {
        Info = new MemoryData().Info with
        {
            Coverage = new GeoCoverage([new(54, 27), new(54, 27.006), new(54.006, 27.006), new(54.006, 27), new(54, 27)])
        }
    };

    internal static IRoutePlanner Planner(params MapFeature[] features) => new GridRoutePlanner(Repository(features),
        new GridGenerator(), new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
}
