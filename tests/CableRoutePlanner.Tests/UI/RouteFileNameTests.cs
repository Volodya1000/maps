using CableRoutePlanner.UI;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RouteFileNameTests
{
    [Theory]
    [InlineData("Минск Дрозды", "Минск_Дрозды")]
    [InlineData("  Минск · лес / склон:  √  2  ", "Минск_лес_склон_2")]
    [InlineData("Путь_1.JSON", "Путь_1")]
    [InlineData("  ../  ", "route")]
    [InlineData("CON", "_CON")]
    [InlineData(null, "route")]
    public void SuggestsPortableNameForSingleRoute(string? name, string expected)
    {
        Assert.Equal(expected, RouteFileName.Suggest(name));
    }
}
