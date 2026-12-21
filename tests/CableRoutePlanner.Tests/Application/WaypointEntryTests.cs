using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class WaypointEntryTests
{
    public enum DuplicateEdit { Add, Move, Reorder, Remove, Restore }

    [Theory]
    [InlineData(DuplicateEdit.Add)]
    [InlineData(DuplicateEdit.Move)]
    [InlineData(DuplicateEdit.Reorder)]
    [InlineData(DuplicateEdit.Remove)]
    [InlineData(DuplicateEdit.Restore)]
    public async Task CoincidentNeighbourChangesAreRejectedWithoutMutatingSession(DuplicateEdit edit)
    {
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        GeoCoordinate first = new(54.001, 27.001);
        await session.AddAsync(first, default);
        Waypoint middle = await session.AddAsync(new(54.002, 27.002), default);
        await session.AddAsync(first, default);
        Waypoint[] original = session.Points.ToArray();
        long revision = session.Revision;

        PlanningException error = await Assert.ThrowsAsync<PlanningException>(async () =>
        {
            switch (edit)
            {
                case DuplicateEdit.Add:
                    await session.AddAsync(first, default);
                    break;
                case DuplicateEdit.Move:
                    await session.MoveAsync(middle.Id, first, default);
                    break;
                case DuplicateEdit.Reorder:
                    session.Reorder(2, 1);
                    break;
                case DuplicateEdit.Remove:
                    session.Remove(middle.Id);
                    break;
                case DuplicateEdit.Restore:
                    session.Restore([new(Guid.NewGuid(), first), new(Guid.NewGuid(), first)]);
                    break;
                default:
                    throw new InvalidOperationException("Unknown test operation.");
            }
        });

        Assert.Equal(PlanningErrorReason.CoincidentWaypoints, error.Reason);
        Assert.Equal(original, session.Points);
        Assert.Equal(revision, session.Revision);
    }

    [Fact]
    public async Task DistinctNearbyPointsAndNonconsecutiveRevisitsRemainAllowed()
    {
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        GeoCoordinate first = new(54.001, 27.001);
        GeoCoordinate nearby = new(54.00100001, 27.001);
        await session.AddAsync(first, default);
        await session.AddAsync(nearby, default);
        await session.AddAsync(first, default);

        Assert.Equal(new[] { first, nearby, first }, session.Points.Select(point => point.Coordinate));
    }
}
