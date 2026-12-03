using Skua.App.Droid.Core.GameView;

namespace Skua.App.Droid.Tests.GameView;

/// <summary>The page liveness ping: three unanswered pings in a row close the view; any answer resets.</summary>
public class GameViewLivenessTests
{
    [Fact]
    public void ThreeUnansweredPingsInARowCloseTheView()
    {
        GameViewLiveness l = new();
        Assert.False(l.OnInterval()); // first ping sent
        Assert.False(l.OnInterval()); // 1 miss
        Assert.False(l.OnInterval()); // 2 misses
        Assert.True(l.OnInterval());  // 3 misses
        Assert.Equal(GameViewLiveness.MaxMisses, l.Misses);
    }

    [Fact]
    public void AnAnswerResetsTheMisses()
    {
        GameViewLiveness l = new();
        l.OnInterval();
        l.OnInterval();
        l.OnInterval();
        Assert.Equal(2, l.Misses);
        l.OnAnswer();
        Assert.Equal(0, l.Misses);
        for (int i = 0; i < 10; i++)
        {
            Assert.False(l.OnInterval());
            l.OnAnswer();
        }
    }
}
