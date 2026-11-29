using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

public class ToastClockTests
{
    const long Life = 7000;

    [Fact]
    public void ACardIsNeverInvisibleWhileTheCursorIsOverIt()
    {
        // The reported bug: hovering restarted the fade-in, so the card vanished under the cursor and came back when it left.
        var c = new ToastClock(shownAt: 1000, Life);
        Assert.Equal(1.0, c.Update(1500, hovered: false)); // faded in
        for (var t = 1500L; t < 30000; t += 15) Assert.Equal(1.0, c.Update(t, hovered: true));
        Assert.False(c.Gone);
        Assert.Equal(1.0, c.Update(30015, hovered: false)); // moving away: still there, its life starts over
    }

    [Fact]
    public void ItRisesOnceThenFadesAfterItsLifeWithoutTheCursor()
    {
        var c = new ToastClock(0, Life);
        Assert.Equal(0.0, c.Update(0, false));
        Assert.InRange(c.Update(90, false), 0.4, 0.6);
        Assert.Equal(1.0, c.Update(Life, false));
        Assert.Equal(1.0, c.Update(Life + 1, false)); // the first look past the life starts the fade-out
        Assert.InRange(c.Update(Life + 1 + 90, false), 0.4, 0.6);
        Assert.False(c.Gone);
        Assert.Equal(0.0, c.Update(Life + 1 + ToastClock.FadeMs, false));
        Assert.True(c.Gone);
    }

    [Fact]
    public void TheCursorReturningMidFadeBringsTheCardBack()
    {
        var c = new ToastClock(0, Life);
        c.Update(Life + 1, false); // fade-out starts
        Assert.True(c.Update(Life + 100, false) < 1);
        Assert.Equal(1.0, c.Update(Life + 110, hovered: true));
        Assert.False(c.Gone);
        Assert.Equal(1.0, c.Update(Life + 110 + Life, false)); // a fresh life from the hover
    }

    [Fact]
    public void TheSameNoticeAgainStartsItsLifeOver()
    {
        var c = new ToastClock(0, Life);
        c.Update(Life - 1, false);
        c.Refresh(Life - 1);
        Assert.Equal(1.0, c.Update(Life + 5000, false));
        c.Update(Life - 1 + Life + 1, false);
        Assert.True(c.Update(Life - 1 + Life + 100, false) < 1);
    }
}
