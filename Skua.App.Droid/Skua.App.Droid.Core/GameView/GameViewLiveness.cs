namespace Skua.App.Droid.Core.GameView;

/// <summary>
/// Is the game view's page still alive? Every <see cref="Interval"/> the view asks the page (<c>vgame.ping()</c>
/// through evaluateJavascript, answered on the page's main thread, where Ruffle runs). A ping not answered by the next
/// one is a miss; <see cref="MaxMisses"/> misses in a row (about 90 s) mean a stuck page (an ActionScript loop Ruffle
/// does not stop, a hung renderer that still holds its sockets), and the view closes back to headless. The memory
/// guard and the renderer-gone handler cover the other ways a view dies. Single-threaded (the view's main thread).
/// </summary>
public sealed class GameViewLiveness
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public const int MaxMisses = 3;

    private bool _outstanding;

    /// <summary>Unanswered pings in a row.</summary>
    public int Misses { get; private set; }

    /// <summary>Time for the next ping: counts a miss if the last one is unanswered. True when the view should close.</summary>
    public bool OnInterval()
    {
        if (_outstanding)
            Misses++;
        _outstanding = true;
        return Misses >= MaxMisses;
    }

    /// <summary>The page answered.</summary>
    public void OnAnswer()
    {
        _outstanding = false;
        Misses = 0;
    }
}
