using Skua.App.Droid.Core.Engine;
using Skua.App.Droid.Core.Scripts;
using Skua.App.Droid.Scripting;
using Skua.Core.Models;

namespace Skua.App.Droid.Tests;

public partial class SessionIntegrationTests
{
    private const string TrustScript = """
        using Skua.Core.Interfaces;

        public class DroidTrustRun
        {
            public void ScriptMain(IScriptInterface bot)
            {
                bot.Log("trusted run");
                while (!bot.ShouldExit)
                    bot.Sleep(50);
            }
        }
        """;

    /// <summary>
    /// The script check on the real Skua host: an unattended start of an unverified script never reaches Skua; an attended
    /// one asks; "Run once" covers Skua's own restart of that run (ScriptManager.StartGate, the relogin path) but not an
    /// edited file; "Always trust" lets the queue run it.
    /// </summary>
    [Fact]
    public async Task EveryStartPathOfTheSkuaHostGoesThroughTheScriptCheck()
    {
        await using FakeAqw aqw = new();
        string root = Sandbox.NewDir();
        ScriptTrustStore store = new(Path.Combine(root, "droid"), new SecretStoreTrustKey(new MemorySecretStore()));
        FakeTrustPrompt prompt = new();
        ScriptTrustGate trust = new(store, ClientFileSources.SkuaScriptsDIR) { Prompt = prompt };
        List<ScriptTrustRefusal> refused = new();
        trust.Refused += (_, r) =>
        {
            lock (refused)
                refused.Add(r);
        };
        (HeadlessBotEngine engine, SkuaScriptHostAdapter host) = NewSkuaEngine(aqw, trust: trust);
        List<LogEntry> log = new();
        engine.LogAdded += (_, e) =>
        {
            lock (log)
                log.Add(e);
        };
        int Runs()
        {
            lock (log)
                return log.Count(l => l.Source == "script" && l.Message.Contains("trusted run", StringComparison.Ordinal));
        }

        try
        {
            await engine.LoginAsync(new LoginRequest("hero", FakeAqw.Password, null));
            string folder = Path.Combine(ClientFileSources.SkuaScriptsDIR, "DroidTrust");
            Directory.CreateDirectory(folder);
            string script = Path.Combine(folder, "DroidTrustRun.cs");
            await File.WriteAllTextAsync(script, TrustScript);

            // The queue's start: refused before anything compiles; the status says why.
            ScriptNotTrustedException refusal = await Assert.ThrowsAsync<ScriptNotTrustedException>(() =>
                engine.StartScriptAsync(script, new ScriptStartOptions(Silent: true, Unattended: true)));
            Assert.Empty(prompt.Asked);
            Assert.Equal(ScriptRunState.Faulted, engine.Snapshot.Script.State);
            Assert.StartsWith(ScriptNotTrustedException.Prefix, engine.Snapshot.Script.Message);
            Assert.Single(refused);
            Assert.Equal(0, Runs());

            // By hand, Cancel: not started, no failure.
            await Assert.ThrowsAsync<ScriptNotTrustedException>(() => engine.StartScriptAsync(script));
            Assert.Equal(ScriptRunState.Idle, engine.Snapshot.Script.State);
            Assert.Equal("Not started.", engine.Snapshot.Script.Message);

            // Run once: it runs.
            prompt.Answer = ScriptTrustAnswer.RunOnce;
            await engine.StartScriptAsync(script);
            await Sandbox.Until(() => Runs() == 1, 120000);
            await engine.StopScriptAsync();
            await Sandbox.Until(() => !engine.Snapshot.Script.IsBusy, 30000);

            // Skua restarting the same run by itself (what its relogin does): allowed by "Run once".
            Assert.Null(await host.Skua!.Scripts.StartScript());
            await Sandbox.Until(() => Runs() == 2, 60000);
            await host.Skua.Scripts.StopScript();
            await Sandbox.Until(() => !host.Skua.ScriptRunning && !engine.Snapshot.Script.IsBusy, 30000);

            // The file edited meanwhile: Skua's restart is refused before it reads the file, and the status says so.
            await File.WriteAllTextAsync(script, TrustScript + "\n// edited\n");
            Exception? restart = await host.Skua.Scripts.StartScript();
            Assert.IsType<ScriptNotTrustedException>(restart);
            await Sandbox.Until(() => engine.Snapshot.Script.State == ScriptRunState.Faulted);
            Assert.Contains("not a verified community version", engine.Snapshot.Script.Message);
            Assert.Equal(2, Runs());

            // Options compile the script (its constructor runs): asked too.
            prompt.Answer = ScriptTrustAnswer.Cancel;
            int asked = prompt.Asked.Count;
            await Assert.ThrowsAsync<ScriptNotTrustedException>(() => engine.GetScriptOptionsAsync(script));
            Assert.Equal(asked + 1, prompt.Asked.Count);

            // Always trust: the queue may run it from now on.
            prompt.Answer = ScriptTrustAnswer.AlwaysTrust;
            await engine.StartScriptAsync(script);
            await Sandbox.Until(() => Runs() == 3, 120000);
            await engine.StopScriptAsync();
            await Sandbox.Until(() => !engine.Snapshot.Script.IsBusy, 30000);
            await engine.StartScriptAsync(script, new ScriptStartOptions(Silent: true, Unattended: true));
            await Sandbox.Until(() => Runs() == 4, 60000);
            await engine.StopScriptAsync();
            await Sandbox.Until(() => !engine.Snapshot.Script.IsBusy, 30000);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
