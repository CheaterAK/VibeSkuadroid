using Skua.App.Droid.Core.Engine;
using Skua.App.Droid.Core.Scheduler;
using Skua.App.Droid.Core.Scripts;
using Skua.App.Droid.Scripting;
using Skua.Core.Models;

namespace Skua.App.Droid.Tests;

/// <summary>Why a script stopped: the script's fault, the app's, or the setup.</summary>
public class StopTriageTests
{
    private static StopVerdict Classify(ScriptStopFacts f) => StopTriage.Classify(f);

    [Fact]
    public void AnExceptionThrownInScriptCodeIsTheScripts()
    {
        StopVerdict v = Classify(new ScriptStopFacts
        {
            Message = "NullReferenceException: Object reference not set to an instance of an object.",
            ExceptionType = "NullReferenceException",
            Frames = [FrameOrigin.Script, FrameOrigin.Skua, FrameOrigin.Framework],
            StackTrace = "   at Farm.ScriptMain(IScriptInterface bot)",
            RecentLog = ["[12:00:01] (Farm) going in"],
        });
        Assert.Equal(StopBlame.Script, v.Blame);
        Assert.StartsWith("Script problem: The script crashed: it used something that was not there", v.Headline);
        Assert.Contains("auqw/Scripts", v.Advice);
        Assert.Contains("at Farm.ScriptMain", v.Details);
        Assert.Contains("[12:00:01] (Farm) going in", v.Details);

        // Thrown by .NET (int.Parse) on the script's behalf: still the script's.
        Assert.Equal(StopBlame.Script, Classify(new ScriptStopFacts { ExceptionType = "FormatException", Frames = [FrameOrigin.Framework, FrameOrigin.Script] }).Blame);
    }

    [Fact]
    public void AnExceptionInTheAppOrInSkuaOnTheBridgeIsTheApps()
    {
        StopVerdict ours = Classify(new ScriptStopFacts
        {
            ExceptionType = "InvalidOperationException",
            Frames = [FrameOrigin.Framework, FrameOrigin.App, FrameOrigin.Skua, FrameOrigin.Script],
        });
        Assert.Equal(StopBlame.App, ours.Blame);
        Assert.Contains("headless client", ours.Summary);
        Assert.Contains("Diagnostics", ours.Advice);

        // Skua's own code failing (not on bad arguments) on the headless bridge, with game calls the bridge could not answer.
        StopVerdict skua = Classify(new ScriptStopFacts
        {
            ExceptionType = "NullReferenceException",
            Frames = [FrameOrigin.Skua, FrameOrigin.Script],
            FlashGaps = ["world.myAvatar.objData.intGold (Missing)"],
        });
        Assert.Equal(StopBlame.App, skua.Blame);
        Assert.Contains("cannot answer (world.myAvatar.objData.intGold (Missing))", skua.Summary);
        Assert.Contains("Game calls the headless client could not answer", skua.Details);

        // Skua rejecting the script's arguments: the script's.
        Assert.Equal(StopBlame.Script, Classify(new ScriptStopFacts { ExceptionType = "ArgumentException", Frames = [FrameOrigin.Skua, FrameOrigin.Script] }).Blame);
    }

    [Theory]
    [InlineData("Compile error: X.cs(1,1): error CS1002: ; expected", "The script does not compile")]
    [InlineData("Compile error: X.cs(1,1): error CS0246: The type or namespace name 'Form' could not be found", "may use something this app does not include")]
    [InlineData("No script at /x/y.cs.", "file is missing")]
    [InlineData("Wait for the login to finish.", "not logged in")]
    [InlineData("Not started: Mine.cs is not a verified community version and unattended starts ...", "Not started: Mine.cs")]
    public void SetupProblemsAreSetup(string message, string expected)
    {
        StopVerdict v = StopTriage.FromMessage(message);
        Assert.Equal(StopBlame.Setup, v.Blame);
        Assert.Contains(expected, v.Summary);
        Assert.StartsWith("Setup: ", v.Headline);
    }

    [Fact]
    public void NetworkMemoryAndDisconnectsAreSetup()
    {
        Assert.Equal(StopBlame.Setup, Classify(new ScriptStopFacts { ExceptionType = "SocketException", Frames = [FrameOrigin.Framework, FrameOrigin.App] }).Blame);
        Assert.Equal(StopBlame.Setup, Classify(new ScriptStopFacts { ExceptionType = "System.Net.Http.HttpRequestException" }).Blame);
        Assert.Equal(StopBlame.Setup, Classify(new ScriptStopFacts { ExceptionType = "TimeoutException", InGame = false, Frames = [FrameOrigin.Script] }).Blame);
        Assert.Equal(StopBlame.Setup, Classify(new ScriptStopFacts { ExceptionType = "OutOfMemoryException" }).Blame);
        StopVerdict dropped = Classify(new ScriptStopFacts { InGame = false, RecentLog = ["[10:00:00] (StopBot) Bot stopped due to player logout."] });
        Assert.Equal(StopBlame.Setup, dropped.Blame);
        Assert.Contains("disconnected", dropped.Summary);
    }

    [Fact]
    public void AStopWithoutAnExceptionReadsCoreBotsLastWords()
    {
        // Pressed Stop.
        Assert.Equal(StopBlame.None, Classify(new ScriptStopFacts { StoppedByUser = true }).Blame);
        Assert.Equal("Stopped.", Classify(new ScriptStopFacts { StoppedByUser = true }).Headline);
        // Finished.
        Assert.Equal("The script finished.", Classify(new ScriptStopFacts { RecentLog = ["[10:00:00] (StopBot) Bot stopped successfully."] }).Summary);
        Assert.Equal(StopBlame.None, Classify(new ScriptStopFacts()).Blame);

        // CoreBots stopped itself because an item is missing: setup.
        StopVerdict missing = Classify(new ScriptStopFacts
        {
            RecentLog = ["[10:00:00] (Farm) killing", "[dialog] Missing item", "[10:00:05] (CheckInventory) You do not have Doom Gem, stopping."],
        });
        Assert.Equal(StopBlame.Setup, missing.Blame);
        Assert.Equal("The script stopped itself: You do not have Doom Gem, stopping.", missing.Summary);

        // CoreBots stopped itself for its own reasons: the script's.
        StopVerdict own = Classify(new ScriptStopFacts { RecentLog = ["[10:00:05] (DoTheThing) This quest chain is broken, ask the dev."] });
        Assert.Equal(StopBlame.Script, own.Blame);
        Assert.Equal(StopBlame.Script, Classify(new ScriptStopFacts { RecentLog = ["[10:00:05] (StopBot) Bot stopped due to a crash."] }).Blame);
    }

    [Fact]
    public void FramesAreAttributedByAssembly()
    {
        Assert.Equal(FrameOrigin.App, SkuaScriptHostAdapter.OriginOf(typeof(HeadlessBotEngine).Assembly));
        Assert.Equal(FrameOrigin.App, SkuaScriptHostAdapter.OriginOf(typeof(Skua.Core.Headless.Flash.FlashGapLog).Assembly));
        Assert.Equal(FrameOrigin.Skua, SkuaScriptHostAdapter.OriginOf(typeof(Skua.Core.Scripts.ScriptManager).Assembly));
        Assert.Equal(FrameOrigin.Framework, SkuaScriptHostAdapter.OriginOf(typeof(object).Assembly));
        Assert.Equal(FrameOrigin.Framework, SkuaScriptHostAdapter.OriginOf(null));
    }
}

public partial class SessionIntegrationTests
{
    private const string CrashScript = """
        using Skua.Core.Interfaces;

        public class DroidTriageCrash
        {
            public void ScriptMain(IScriptInterface bot)
            {
                bot.Log("about to fail");
                string? nothing = bot.Player.Username == "nobody-has-this-name" ? "x" : null;
                bot.Log(nothing!.Length.ToString());
            }
        }
        """;

    private const string GiveUpScript = """
        using Skua.Core.Interfaces;

        public class DroidTriageGiveUp
        {
            public void ScriptMain(IScriptInterface bot)
            {
                bot.Log("[12:00:00] (CheckInventory) You do not have Doom Gem, stopping.");
                bot.Stop(true);
                while (!bot.ShouldExit)
                    bot.Sleep(50);
            }
        }
        """;

    /// <summary>The adapter classifies real stops: an exception in the script's code, CoreBots-style giving up, Stop pressed.</summary>
    [Fact]
    public async Task RealStopsAreClassified()
    {
        await using FakeAqw aqw = new();
        (HeadlessBotEngine engine, SkuaScriptHostAdapter _) = NewSkuaEngine(aqw);
        try
        {
            await engine.LoginAsync(new LoginRequest("hero", FakeAqw.Password, null));
            string folder = Path.Combine(ClientFileSources.SkuaScriptsDIR, "DroidTriage");
            Directory.CreateDirectory(folder);
            string crash = Path.Combine(folder, "DroidTriageCrash.cs");
            await File.WriteAllTextAsync(crash, CrashScript);
            string giveUp = Path.Combine(folder, "DroidTriageGiveUp.cs");
            await File.WriteAllTextAsync(giveUp, GiveUpScript);

            await engine.StartScriptAsync(crash);
            try
            {
                await Sandbox.Until(() => engine.Snapshot.Script.State == ScriptRunState.Faulted && engine.Snapshot.Script.Verdict is not null, 60000);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"state {engine.Snapshot.Script.State} msg {engine.Snapshot.Script.Message} verdict {engine.Snapshot.Script.Verdict}\n" + string.Join("\n", engine.GetRecentLog().TakeLast(30).Select(l => $"{l.Source}: {l.Message}")));
            }
            StopVerdict v = engine.Snapshot.Script.Verdict!;
            Assert.Equal(StopBlame.Script, v.Blame);
            Assert.Contains("NullReferenceException", v.Summary);
            Assert.Contains("DroidTriageCrash", v.Details);
            Assert.Contains("about to fail", v.Details);
            Assert.Contains(engine.GetRecentLog(), l => l.Message.StartsWith("Why it stopped: Script problem", StringComparison.Ordinal));

            await engine.StartScriptAsync(giveUp);
            await Sandbox.Until(() => !engine.Snapshot.Script.IsBusy && engine.Snapshot.Script.Verdict is not null && engine.Snapshot.Script.ScriptName == "DroidTriageGiveUp", 120000);
            v = engine.Snapshot.Script.Verdict!;
            Assert.Equal(StopBlame.Setup, v.Blame);
            Assert.Contains("You do not have Doom Gem", v.Summary);

            // Stop pressed: nothing went wrong.
            await File.WriteAllTextAsync(giveUp, GiveUpScript.Replace("bot.Stop(true);", string.Empty, StringComparison.Ordinal));
            await engine.StartScriptAsync(giveUp);
            await Sandbox.Until(() => engine.Snapshot.Script.State == ScriptRunState.Running, 120000);
            await engine.StopScriptAsync();
            await Sandbox.Until(() => !engine.Snapshot.Script.IsBusy, 30000);
            Assert.Equal(StopBlame.None, engine.Snapshot.Script.Verdict?.Blame);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
