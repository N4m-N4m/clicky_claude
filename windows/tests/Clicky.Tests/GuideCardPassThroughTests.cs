using System.Windows;
using Clicky.App;
using Xunit;

namespace Clicky.Tests;

/// <summary>The guide card lets clicks through everywhere except its buttons, and moves off the step's target.</summary>
public class GuideCardPassThroughTests
{
    // A 356x150 card inside the window's shadow margin, with Stop and Skip bottom right.
    private static readonly Rect Card = new(24, 16, 356, 150);
    private static readonly Rect[] Buttons = { new(250, 130, 50, 28), new(306, 130, 64, 28) };

    [Theory]
    [InlineData(260, 140, false, false)] // on Stop: the click is the card's
    [InlineData(100, 60, true, true)]    // on the instruction text: through, and fade to show the app
    [InlineData(10, 10, true, false)]    // in the shadow margin: through, nothing to fade
    [InlineData(600, 600, true, false)]  // nowhere near
    public void Decide_CatchesClicksOnlyOnControls(double x, double y, bool passThrough, bool ghost) =>
        Assert.Equal((passThrough, ghost), GuideCardWindow.Decide(new Point(x, y), Card, Buttons, typing: false));

    [Fact]
    public void Decide_KeepsTheCardSolid_WhileTheUserTypesAComment() =>
        Assert.Equal((true, false), GuideCardWindow.Decide(new Point(100, 60), Card, Buttons, typing: true));

    [Theory]
    [InlineData(200, 80, true)]   // under the card
    [InlineData(-20, 80, true)]   // just left of it: the ring would touch the card
    [InlineData(-60, 80, false)]  // clear of it
    [InlineData(200, 400, false)]
    public void ShouldDodge_WhenTheTargetIsUnderOrNextToTheCard(double x, double y, bool dodge) =>
        Assert.Equal(dodge, GuideCardWindow.ShouldDodge(new Point(x, y), Card));

    [Fact]
    public void ANewCard_SitsTopMiddle_OfTheMonitorsWorkArea() =>
        // A second monitor right of a 1920-wide one: centred on it, just under its top edge.
        Assert.Equal(new Point(1920 + (2560 - 404) / 2, 8), GuideCardWindow.TopMiddle(new Rect(1920, 0, 2560, 1400), 404));
}
