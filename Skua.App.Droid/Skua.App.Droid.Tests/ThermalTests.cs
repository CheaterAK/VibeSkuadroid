using Skua.App.Droid.Core.Diagnostics;
using Skua.App.Droid.Core.Engine;
using Skua.App.Droid.Core.Scheduler;
using Skua.App.Droid.Core.ViewModels;

namespace Skua.App.Droid.Tests;

internal sealed class FakeThermalSource : IThermalSource
{
    public ThermalSample Sample { get; set; } = new(ThermalLevel.None, 0.4f, 31.5, 80, false);

    public ThermalSample Read() => Sample;
}

/// <summary>Heat and battery: the heartbeat text, the Diagnostics rows, and the optional cool-down of the queue.</summary>
public class ThermalTests
{
    [Fact]
    public void SamplesDescribeThemselvesForTheHeartbeat()
    {
        Assert.Equal("thermal MODERATE, headroom 0.82, battery 38.5 C 72% charging", new ThermalSample(ThermalLevel.Moderate, 0.82f, 38.5, 72, true).Describe());
        Assert.Equal("thermal NONE, battery 30.0 C 50% on battery", new ThermalSample(ThermalLevel.None, float.NaN, 30, 50, false).Describe());
        Assert.Equal("thermal n/a", ThermalSample.Unknown.Describe());

        ProcessActivity a = ProcessActivity.Initial(DateTimeOffset.UnixEpoch) with { Event = "heartbeat", Thermal = "thermal SEVERE, battery 44.0 C" };
        Assert.Contains("thermal SEVERE, battery 44.0 C", a.Describe());

        IReadOnlyList<InfoRow> rows = DiagnosticsReport.DeviceRows(new ThermalSample(ThermalLevel.Severe, 1.02f, 44.1, 60, true), holding: true);
        Assert.Equal("SEVERE (Android throttles the CPU)", rows.Single(r => r.Label == "Thermal status").Value);
        Assert.Equal("44.1 C, 60%, charging", rows.Single(r => r.Label == "Battery").Value);
        Assert.StartsWith("holding", rows.Single(r => r.Label == "Cool-down").Value);
        Assert.Equal("n/a (Android 10+)", DiagnosticsReport.DeviceRows(ThermalSample.Unknown, false)[0].Value);
    }

    [Fact]
    public void ResumeIsAtModerateOrBelowThePauseLevel()
    {
        Assert.Equal(ThermalLevel.Moderate, ThermalGuard.ResumeLevel(ThermalLevel.Severe));
        Assert.Equal(ThermalLevel.Moderate, ThermalGuard.ResumeLevel(ThermalLevel.Critical));
        Assert.Equal(ThermalLevel.Light, ThermalGuard.ResumeLevel(ThermalLevel.Moderate));
    }

    [Fact]
    public async Task HotHoldsTheQueueBeforeItsNextRunAndCoolReleasesIt()
    {
        QueueScriptHost host = new();
        await using TestApp app = new(scripts: host);
        await app.Engine.LoginAsync(new LoginRequest("hero", FakeAqw.Password, null));
        using ScriptScheduler q = QueueTesting.Scheduler(app);
        app.Host.AttachScheduler(q);
        FakeThermalSource source = new();
        List<string> notices = new();
        ThermalGuard guard = new(source, app.Host, (title, text) => notices.Add($"{title}: {text}"));

        // Off (the default): nothing happens even at CRITICAL.
        source.Sample = new ThermalSample(ThermalLevel.Critical, 1.2f, 45, 50, false);
        guard.Poll();
        Assert.False(guard.Holding);
        Assert.Null(q.HoldReason);

        app.Settings.Update(s => s with { ThermalPause = true });
        source.Sample = new ThermalSample(ThermalLevel.Moderate, 0.8f, 40, 50, false);
        guard.Poll();
        Assert.False(guard.Holding);

        // SEVERE: held; the queue does not start its first run.
        source.Sample = new ThermalSample(ThermalLevel.Severe, 1.0f, 43, 50, false);
        guard.Poll();
        Assert.True(guard.Holding);
        Assert.Contains("the phone is hot", q.HoldReason);
        Assert.StartsWith("Cooling down: The phone is hot", Assert.Single(notices));
        q.Add(QueueTesting.Script(app, "Hot.cs"));
        q.Start();
        await Sandbox.Until(() => q.Status.Text.StartsWith("Holding before", StringComparison.Ordinal));
        await Task.Delay(200);
        Assert.Empty(host.StartNames);

        // Still SEVERE (or cooling to SEVERE again): no second notice. MODERATE: released, the run starts.
        guard.Poll();
        Assert.Single(notices);
        source.Sample = new ThermalSample(ThermalLevel.Moderate, 0.7f, 40, 50, false);
        guard.Poll();
        Assert.False(guard.Holding);
        Assert.Null(q.HoldReason);
        Assert.StartsWith("Cooled down: The phone cooled down", notices[1]);
        await Sandbox.Until(() => host.StartNames.Contains("Hot.cs"));
        await QueueTesting.UntilIdle(q);
    }

    [Fact]
    public async Task OptionallyTheRunningScriptIsPausedAndResumed()
    {
        QueueScriptHost host = new();
        host.Scripts["Long.cs"] = new FakeScript(Forever: true);
        await using TestApp app = new(scripts: host);
        await app.Engine.LoginAsync(new LoginRequest("hero", FakeAqw.Password, null));
        app.Settings.Update(s => s with { ThermalPause = true, ThermalPauseLevel = 4, ThermalPauseScript = true });
        await app.Engine.StartScriptAsync(QueueTesting.Script(app, "Long.cs"));
        await Sandbox.Until(() => app.Engine.Snapshot.Script.State == ScriptRunState.Running);
        FakeThermalSource source = new() { Sample = new ThermalSample(ThermalLevel.Severe, 1f, 43, 50, false) };
        ThermalGuard guard = new(source, app.Host);

        guard.Poll(); // below CRITICAL: nothing
        Assert.False(guard.Holding);
        source.Sample = new ThermalSample(ThermalLevel.Critical, 1.3f, 46, 50, false);
        guard.Poll();
        Assert.True(guard.Holding);
        await Sandbox.Until(() => app.Engine.Snapshot.Script.IsPaused);

        source.Sample = new ThermalSample(ThermalLevel.Moderate, 0.7f, 40, 50, false);
        guard.Poll();
        await Sandbox.Until(() => !app.Engine.Snapshot.Script.Paused);
        Assert.Equal(ScriptRunState.Running, app.Engine.Snapshot.Script.State);
        await app.Engine.StopScriptAsync();
    }
}
