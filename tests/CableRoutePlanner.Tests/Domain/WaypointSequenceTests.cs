using CableRoutePlanner.Domain;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class WaypointSequenceTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CoincidentPairReportsSecondIndex(int secondIndex)
    {
        Waypoint[] points = Enumerable.Range(0, 4)
            .Select(index => new Waypoint(Guid.NewGuid(), new(54 + index * 0.001, 27))).ToArray();
        points[secondIndex] = points[secondIndex] with { Coordinate = points[secondIndex - 1].Coordinate };

        Assert.Equal(secondIndex, WaypointSequence.FindCoincidentNeighbor(points));
    }

    [Fact]
    public void EmptySingletonNearbyAndNonconsecutiveRevisitsAreValid()
    {
        Waypoint first = new(Guid.NewGuid(), new(54.001, 27.001));
        Waypoint nearby = new(Guid.NewGuid(), new(54.00100001, 27.001));

        Assert.Null(WaypointSequence.FindCoincidentNeighbor([]));
        Assert.Null(WaypointSequence.FindCoincidentNeighbor([first]));
        Assert.Null(WaypointSequence.FindCoincidentNeighbor([first, nearby]));
        Assert.Null(WaypointSequence.FindCoincidentNeighbor([first, nearby, first]));
    }

    [Fact]
    public void NullSequenceIsRejected() =>
        Assert.Throws<ArgumentNullException>(() => WaypointSequence.FindCoincidentNeighbor(null!));
}
