using System.Windows;
using SanmiToys.Modules.SwiftVolume.Helpers;
using Xunit;

namespace SanmiToys.Tests;

public class SwiftVolumeClickPlacementTests
{
    [Theory]
    [InlineData(300, 200, 310, 210)]
    [InlineData(790, 200, 580, 210)]
    [InlineData(300, 530, 310, 370)]
    [InlineData(790, 595, 580, 402)]
    public void PopupUsesClickPositionAndFlipsAtWorkAreaEdges(double x, double y, double left, double top)
    {
        var workArea = new Rect(0, 0, 800, 560);
        Assert.Equal((left, top), WindowPlacementHelper.CalculateClickPosition(new Point(x, y), workArea, 200, 150));
    }

    [Fact]
    public void PopupClampsToSecondaryWorkAreaWhenNeitherSideHasRoom()
    {
        var workArea = new Rect(-840, -40, 800, 600);
        Assert.Equal((-832d, -32d),
            WindowPlacementHelper.CalculateClickPosition(new Point(-440, 200), workArea, 700, 500));
    }
}
