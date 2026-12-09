using CableRoutePlanner.Application;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class PlaceSearchDistanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly LocationServiceState Fresh = LocationServiceState.Enabled with
    {
        IsSearching = false,
        FixState = LocationFixState.Fresh
    };

    [Theory]
    [InlineData(LocationPermissionState.Fine)]
    [InlineData(LocationPermissionState.Approximate)]
    public void FreshPermittedAndroidFixLabelsApproximateStraightLineAndAnchor(LocationPermissionState permission)
    {
        string distance = PlaceSearchDistance.Format(true, Fresh with { Permission = permission },
            new(TestData.P(0, 0), 10, Now), PlaceSearchViewModelTests.Result("way/1", "Город"), Now);
        Assert.Contains("≈", distance);
        Assert.Contains("по прямой", distance);
        Assert.Contains("Точка на улице", distance);
        Assert.Contains("50", distance);
    }

    [Theory]
    [InlineData(LocationPermissionState.Denied)]
    [InlineData(LocationPermissionState.PermanentlyDenied)]
    [InlineData(LocationPermissionState.NotRequested)]
    public void UnpermittedFixNeverDisplaysDistance(LocationPermissionState permission) =>
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh with { Permission = permission },
            new(TestData.P(0, 0), 10, Now), PlaceSearchViewModelTests.Result("way/1", "Город"), Now));

    [Theory]
    [InlineData(-1)]
    [InlineData(30.001)]
    [InlineData(1000)]
    public void FutureOrStaleTimestampNeverDisplaysDistance(double ageSeconds) =>
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh,
            new(TestData.P(0, 0), 10, Now.AddSeconds(-ageSeconds)), PlaceSearchViewModelTests.Result("way/1", "Город"), Now));

    [Fact]
    public void LastFreshBoundaryIsAllowed() =>
        Assert.NotEmpty(PlaceSearchDistance.Format(true, Fresh,
            new(TestData.P(0, 0), 10, Now.AddSeconds(-30)), PlaceSearchViewModelTests.Result("way/1", "Город"), Now));

    [Fact]
    public void DesktopNullDisabledAndStaleStatesHideDistance()
    {
        PlaceSearchResult result = PlaceSearchViewModelTests.Result("way/1", "Город");
        LocationMeasurement measurement = new(TestData.P(0, 0), 10, Now);
        Assert.Empty(PlaceSearchDistance.Format(false, Fresh, measurement, result, Now));
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh, null, result, Now));
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh with { IsEnabled = false }, measurement, result, Now));
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh with { SystemLocation = SystemLocationState.Disabled }, measurement, result, Now));
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh with { FixState = LocationFixState.Stale }, measurement, result, Now));
        Assert.Empty(PlaceSearchDistance.Format(true, Fresh with { FixState = LocationFixState.None }, measurement, result, Now));
    }
}
