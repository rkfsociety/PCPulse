using PCPulse.App.Services;
using Xunit;

namespace PCPulse.Tests;

public sealed class HostLayoutTests
{
    [Theory]
    [InlineData(620, false, true)]
    [InlineData(849, false, true)]
    [InlineData(850, false, false)]
    [InlineData(1160, false, false)]
    [InlineData(2560, true, true)]
    public void Navigation_UsesCompactRailForNarrowWindowOrUserChoice(double width, bool preference, bool compact)
    {
        Assert.Equal(compact, HostLayout.IsCompactNavigation(width, preference));
        Assert.True(HostLayout.CompactNavigationWidth < HostLayout.ExpandedNavigationWidth);
    }

    [Theory]
    [InlineData(420, 5, 320, 1)]
    [InlineData(664, 5, 320, 2)]
    [InlineData(900, 2, 320, 2)]
    [InlineData(996, 5, 320, 3)]
    [InlineData(2100, 8, 320, 4)]
    [InlineData(520, 3, 156, 3)]
    [InlineData(300, 3, 156, 1)]
    [InlineData(1300, 1, 320, 1)]
    public void Overview_CardsFitAvailableWidthWithoutHorizontalScroll(double width, int cards, double minWidth, int expected)
    {
        var columns = HostLayout.OverviewColumns(width, cards, minWidth);
        var cardWidth = HostLayout.OverviewCardWidth(width, cards, minWidth);
        Assert.Equal(expected, columns);
        Assert.True(cardWidth > 0);
        // WrapPanel includes the right margin for each card.
        Assert.True(columns * (cardWidth + HostLayout.CardGap) <= width + 0.000001);
    }

    [Theory]
    [InlineData(880, 3)]
    [InlineData(848, 3)]
    [InlineData(656, 2)]
    [InlineData(425, 1)]
    public void Overview_ThreeTypicalModulesFitDefaultWorkspaceAndReflow(double workspaceWidth, int expected)
    {
        Assert.Equal(expected, HostLayout.OverviewColumns(workspaceWidth, 3, HostLayout.OverviewModuleMinWidth));
        double cardWidth = HostLayout.OverviewCardWidth(workspaceWidth, 3, HostLayout.OverviewModuleMinWidth);
        Assert.Equal(Math.Floor(cardWidth), cardWidth);
        Assert.True(expected * (cardWidth + HostLayout.CardGap) <= workspaceWidth);
    }

    [Fact]
    public void Overview_InvalidMeasurementDoesNotCreateInvalidWidth()
    {
        Assert.Equal(1, HostLayout.OverviewColumns(0, 0, 320));
        Assert.Equal(1, HostLayout.OverviewColumns(double.NaN, 4, 320));
        Assert.Equal(1d, HostLayout.OverviewCardWidth(double.NaN, 4, 320));
    }
}
