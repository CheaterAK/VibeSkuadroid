using Skua.App.Droid.Core.Engine;
using Skua.App.Droid.Core.Platform;
using Skua.App.Droid.Core.Scripts;
using Skua.App.Droid.Core.ViewModels;
using System.Security.Cryptography;
using System.Text;

namespace Skua.App.Droid.Tests;

/// <summary>Answers the trust question with a fixed answer and records what it was asked.</summary>
internal sealed class FakeTrustPrompt : IScriptTrustPrompt
{
    public ScriptTrustAnswer Answer { get; set; } = ScriptTrustAnswer.Cancel;

    public List<(ScriptTrustReport Report, bool AllowRunOnce)> Asked { get; } = new();

    public Task<ScriptTrustAnswer> AskAsync(ScriptTrustReport report, bool allowRunOnce, CancellationToken cancellationToken)
    {
        lock (Asked)
            Asked.Add((report, allowRunOnce));
        return Task.FromResult(Answer);
    }
}

/// <summary>
/// The check before scripts run: the sealed trust files (tampering, wrong key, swapped files), the include closure and
/// its digest, attended and unattended starts (Run once, Always trust, Cancel, refusal), the sync recording the official
/// versions, and the dialog.
/// </summary>
public class ScriptTrustTests
{
    private sealed record Setup(string Root, string Scripts, string AppData, MemorySecretStore Secrets, ScriptTrustStore Store, ScriptTrustGate Gate, FakeTrustPrompt Prompt)
    {
        public string Write(string relative, string content)
        {
            string path = Path.Combine(Scripts, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        public void Official(params string[] relative) =>
            Store.RecordOfficial(relative.Select(r => (r, Sha(File.ReadAllBytes(Path.Combine(Scripts, r.Replace('/', Path.DirectorySeparatorChar)))))));

        /// <summary>A second store over the same files and key (another process: an army slot).</summary>
        public ScriptTrustStore Reopen() => new(AppData, new SecretStoreTrustKey(Secrets));
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static Setup New()
    {
        string root = Sandbox.NewDir();
        string scripts = Path.Combine(root, "Scripts");
        string appData = Path.Combine(root, "droid");
        Directory.CreateDirectory(scripts);
        MemorySecretStore secrets = new();
        ScriptTrustStore store = new(appData, new SecretStoreTrustKey(secrets));
        FakeTrustPrompt prompt = new();
        ScriptTrustGate gate = new(store, scripts) { Prompt = prompt };
        return new Setup(root, scripts, appData, secrets, store, gate, prompt);
    }

    private const string CoreBots = "public class CoreBots { }\n";
    private const string Farm = "//cs_include Scripts/CoreBots.cs\nusing Skua.Core.Interfaces;\npublic class Farm { public void ScriptMain(IScriptInterface bot) { } }\n";

    [Fact]
    public void OfficialFilesNeedNoApprovalAndEditsAreNamed()
    {
        Setup s = New();
        s.Write("CoreBots.cs", CoreBots);
        string farm = s.Write("Farm/Farm.cs", Farm);
        s.Official("CoreBots.cs", "Farm/Farm.cs");

        ScriptTrustReport clean = s.Gate.Inspect(farm);
        Assert.False(clean.NeedsApproval);
        Assert.Null(clean.Digest);
        Assert.Equal(["Farm/Farm.cs", "CoreBots.cs"], clean.Files.Select(f => f.Display));
        Assert.All(clean.Files, f => Assert.Equal(ScriptFileOrigin.Official, f.Origin));

        // An edited include is named as changed; the official script that includes it is fine.
        s.Write("CoreBots.cs", CoreBots + "// tweak\n");
        ScriptTrustReport edited = s.Gate.Inspect(farm);
        Assert.True(edited.NeedsApproval);
        ScriptFileCheck changed = Assert.Single(edited.Unverified);
        Assert.Equal("CoreBots.cs", changed.Display);
        Assert.Equal(ScriptFileOrigin.Changed, changed.Origin);
        Assert.Contains("CoreBots.cs: differs from the community version", edited.FileList);
        Assert.Contains("normal for your own scripts", edited.Explanation);

        // The user's own script: not in the repository.
        string mine = s.Write("Mine/MyFarm.cs", "//cs_include Scripts/CoreBots.cs\npublic class MyFarm { }\n");
        s.Write("CoreBots.cs", CoreBots);
        ScriptTrustReport own = s.Gate.Inspect(mine);
        Assert.Equal(ScriptFileOrigin.NotInRepository, Assert.Single(own.Unverified).Origin);
        Assert.Equal(ScriptFileOrigin.Official, own.Files.Single(f => f.Display == "CoreBots.cs").Origin);
    }

    [Fact]
    public void TheDigestCoversOnlyUnverifiedContentAndChangesWithAnyEdit()
    {
        Setup s = New();
        s.Write("CoreBots.cs", CoreBots);
        s.Write("Mine/Helper.cs", "public class Helper { }\n");
        string mine = s.Write("Mine/MyFarm.cs", "//cs_include Scripts/CoreBots.cs\n//cs_include Scripts/Mine/Helper.cs\npublic class MyFarm { }\n");
        s.Official("CoreBots.cs");
        string? first = s.Gate.Inspect(mine).Digest;
        Assert.NotNull(first);

        // Same content again: same digest. The include order does not matter.
        Assert.Equal(first, s.Gate.Inspect(mine).Digest);
        string swapped = s.Write("Mine/MyFarm.cs", "//cs_include Scripts/Mine/Helper.cs\n//cs_include Scripts/CoreBots.cs\npublic class MyFarm { }\n");
        string? reordered = s.Gate.Inspect(swapped).Digest;
        Assert.NotEqual(first, reordered); // the script's own text changed

        // An edit of the user's include changes it.
        s.Write("Mine/Helper.cs", "public class Helper { int x; }\n");
        Assert.NotEqual(reordered, s.Gate.Inspect(swapped).Digest);

        // An update of the official include (a newer community version) does not.
        string? before = s.Gate.Inspect(swapped).Digest;
        s.Write("CoreBots.cs", CoreBots + "// v2\n");
        s.Official("CoreBots.cs");
        Assert.Equal(before, s.Gate.Inspect(swapped).Digest);
    }

    [Fact]
    public void ReferencesUnreadableFilesAndCyclesAreHandled()
    {
        Setup s = New();
        s.Write("Mine/lib.dll", "MZ not really a dll");
        s.Write("Mine/A.cs", "//cs_include Scripts/Mine/B.cs\npublic class A { }\n");
        s.Write("Mine/B.cs", "//cs_include Scripts/Mine/A.cs\n//cs_include Scripts/Mine/Missing.cs\npublic class B { }\n");
        string root = s.Write("Mine/Root.cs", "//cs_ref Scripts/Mine/lib.dll\n//cs_include Scripts/Mine/A.cs\npublic class Root { }\n");

        ScriptTrustReport r = s.Gate.Inspect(root);
        Assert.Equal(["Mine/Root.cs", "Mine/lib.dll", "Mine/A.cs", "Mine/B.cs"], r.Files.Select(f => f.Display));
        Assert.Equal(ScriptFileOrigin.Library, r.Files[1].Origin);
        Assert.Equal("compiled library", r.Files[1].OriginText);
        Assert.True(r.Files[0].IsRoot);

        // Directives anywhere in a file are followed (a superset of what Skua reads).
        Assert.Equal([("include", "Scripts/X.cs"), ("ref", "Y.dll")], ScriptProvenance.Directives("using A;\n  //cs_include   Scripts/X.cs\n//cs_ref Y.dll\n//cs_other z\n").ToList());
    }

    [Fact]
    public void TamperedWrongKeyOrSwappedFilesAreIgnored()
    {
        Setup s = New();
        s.Write("CoreBots.cs", CoreBots);
        s.Official("CoreBots.cs");
        s.Store.SetCheckEnabled(false);
        s.Store.Trust(new string('A', 64), "Mine.cs");
        Assert.False(s.Store.CheckEnabled);

        // Another process with the same key reads them.
        ScriptTrustStore slot = s.Reopen();
        Assert.False(slot.CheckEnabled);
        Assert.True(slot.IsOfficial(Sha(Encoding.UTF8.GetBytes(CoreBots))));
        Assert.True(slot.IsTrusted(new string('A', 64)));
        Assert.Null(slot.Problem);

        // A script rewriting the decisions file (to switch the check off or trust itself) breaks the seal: ignored, the check is on.
        string text = File.ReadAllText(s.Store.DecisionsPath);
        File.WriteAllText(s.Store.DecisionsPath, text.Replace(new string('A', 64), new string('B', 64)));
        ScriptTrustStore afterEdit = s.Reopen();
        Assert.True(afterEdit.CheckEnabled);
        Assert.False(afterEdit.IsTrusted(new string('B', 64)));
        Assert.False(afterEdit.IsTrusted(new string('A', 64)));
        Assert.Contains("integrity check", afterEdit.Problem);

        // A plain JSON file written in place of the sealed one is ignored too.
        File.WriteAllText(s.Store.DecisionsPath, "{\"checkDisabled\":true}");
        Assert.True(s.Reopen().CheckEnabled);

        // The manifest file copied over the decisions file (both sealed with the same key) fails: bound to its purpose.
        File.Copy(s.Store.ManifestPath, s.Store.DecisionsPath, overwrite: true);
        Assert.True(s.Reopen().CheckEnabled);
        Assert.Contains("integrity check", s.Reopen().Problem);

        // Another key (a reinstall, or a file planted from elsewhere): nothing verifies.
        ScriptTrustStore otherKey = new(s.AppData, new SecretStoreTrustKey(new MemorySecretStore()));
        Assert.False(otherKey.IsOfficial(Sha(Encoding.UTF8.GetBytes(CoreBots))));
        Assert.False(otherKey.Official.Available);

        // The key lives in the secret store only, never next to the files.
        Assert.True(s.Secrets.Entries.ContainsKey(SecretStoreTrustKey.EntryName));
        Assert.DoesNotContain(Directory.GetFiles(s.AppData), f => File.ReadAllBytes(f).AsSpan().IndexOf(s.Secrets.Entries[SecretStoreTrustKey.EntryName]) >= 0);
    }

    [Fact]
    public void ATransientKeystoreFailureVerifiesNothingAndMakesNoNewKey()
    {
        Setup s = New();
        s.Write("CoreBots.cs", CoreBots);
        s.Official("CoreBots.cs");
        byte[] key = s.Secrets.Entries[SecretStoreTrustKey.EntryName].ToArray();
        s.Secrets.Transient = true;
        ScriptTrustStore slot = s.Reopen();
        Assert.False(slot.IsOfficial(Sha(Encoding.UTF8.GetBytes(CoreBots))));
        Assert.Contains("could not be read", slot.Problem);
        Assert.Throws<InvalidOperationException>(() => slot.SetCheckEnabled(false));
        Assert.Equal(key, s.Secrets.Entries[SecretStoreTrustKey.EntryName]);
        Assert.True(slot.CheckEnabled);

        // Once the store answers again, the same files verify.
        s.Secrets.Transient = false;
        Assert.True(slot.IsOfficial(Sha(Encoding.UTF8.GetBytes(CoreBots))));
    }

    [Fact]
    public async Task AttendedStartsAskAndUnattendedOnesAreRefused()
    {
        Setup s = New();
        s.Write("CoreBots.cs", CoreBots);
        s.Official("CoreBots.cs");
        string mine = s.Write("Mine/MyFarm.cs", "//cs_include Scripts/CoreBots.cs\npublic class MyFarm { }\n");
        List<ScriptTrustRefusal> refused = new();
        s.Gate.Refused += (_, r) => refused.Add(r);

        // Unattended (queue, army): refused, said why, nobody asked.
        ScriptNotTrustedException e = await Assert.ThrowsAsync<ScriptNotTrustedException>(() => s.Gate.EnsureAllowedAsync(mine, attended: false, CancellationToken.None));
        Assert.False(e.Declined);
        Assert.StartsWith(ScriptNotTrustedException.Prefix, e.Message);
        Assert.Contains("Mine/MyFarm.cs", e.Message);
        Assert.Contains("Always trust", e.Message);
        Assert.Empty(s.Prompt.Asked);
        Assert.Single(refused);
        Assert.IsType<ScriptNotTrustedException>(s.Gate.CheckAtStart(mine));

        // Attended, Cancel: declined (no refusal reported).
        e = await Assert.ThrowsAsync<ScriptNotTrustedException>(() => s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None));
        Assert.True(e.Declined);
        Assert.True(Assert.Single(s.Prompt.Asked).AllowRunOnce);
        Assert.Equal(2, refused.Count);

        // Run once: this start and Skua's restarts of it (relogin) run; the next start by hand asks again; unattended still refused.
        s.Prompt.Answer = ScriptTrustAnswer.RunOnce;
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None);
        Assert.Null(s.Gate.CheckAtStart(mine));
        Assert.Null(s.Gate.CheckAtStart(mine));
        await Assert.ThrowsAsync<ScriptNotTrustedException>(() => s.Gate.EnsureAllowedAsync(mine, attended: false, CancellationToken.None));
        s.Prompt.Answer = ScriptTrustAnswer.Cancel;
        await Assert.ThrowsAsync<ScriptNotTrustedException>(() => s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None));
        Assert.Equal(3, s.Prompt.Asked.Count);
        Assert.NotNull(s.Gate.CheckAtStart(mine)); // the earlier "once" ended with that new attended start

        // An edit after "Run once": Skua's restart of the run is refused.
        s.Prompt.Answer = ScriptTrustAnswer.RunOnce;
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None);
        s.Write("Mine/MyFarm.cs", "//cs_include Scripts/CoreBots.cs\npublic class MyFarm { /* edited */ }\n");
        Assert.IsType<ScriptNotTrustedException>(s.Gate.CheckAtStart(mine));

        // Always trust: remembered for good, for every start path, until the content changes.
        s.Prompt.Answer = ScriptTrustAnswer.AlwaysTrust;
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None);
        int asked = s.Prompt.Asked.Count;
        await s.Gate.EnsureAllowedAsync(mine, attended: false, CancellationToken.None);
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None);
        Assert.Null(s.Gate.CheckAtStart(mine));
        Assert.Equal(asked, s.Prompt.Asked.Count);
        Assert.Single(s.Reopen().Trusted);
        s.Write("Mine/MyFarm.cs", "//cs_include Scripts/CoreBots.cs\npublic class MyFarm { /* edited again */ }\n");
        await Assert.ThrowsAsync<ScriptNotTrustedException>(() => s.Gate.EnsureAllowedAsync(mine, attended: false, CancellationToken.None));

        // The check off: everything runs, nothing is asked.
        s.Store.SetCheckEnabled(false);
        await s.Gate.EnsureAllowedAsync(mine, attended: false, CancellationToken.None);
        Assert.Null(s.Gate.CheckAtStart(mine));
        Assert.Equal(asked, s.Prompt.Asked.Count);
    }

    [Fact]
    public async Task RunOnceForTheOptionsCoversTheStartRightAfterIt()
    {
        Setup s = New();
        string mine = s.Write("Mine/Opt.cs", "public class Opt { }\n");
        s.Prompt.Answer = ScriptTrustAnswer.RunOnce;
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None, forOptions: true);
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None);
        Assert.Single(s.Prompt.Asked);
        await s.Gate.EnsureAllowedAsync(mine, attended: true, CancellationToken.None);
        Assert.Equal(2, s.Prompt.Asked.Count);
    }

    [Fact]
    public async Task WithoutAnOfficialListEveryScriptIsUnverifiedAndNobodyToAskRefuses()
    {
        Setup s = New();
        string core = s.Write("CoreBots.cs", CoreBots);
        ScriptTrustReport r = s.Gate.Inspect(core);
        Assert.True(r.NeedsApproval);
        Assert.False(r.Official.Available);
        Assert.Contains("sync community scripts once", r.Explanation);

        s.Gate.Prompt = null;
        ScriptNotTrustedException e = await Assert.ThrowsAsync<ScriptNotTrustedException>(() => s.Gate.EnsureAllowedAsync(core, attended: true, CancellationToken.None));
        Assert.False(e.Declined);
        Assert.Contains("nobody could be asked", e.Message);
    }

    [Fact]
    public async Task TheQueueAndTheArmyAskOnlyForAlwaysTrust()
    {
        Setup s = New();
        s.Write("CoreBots.cs", CoreBots);
        s.Official("CoreBots.cs");
        string official = Path.Combine(s.Scripts, "CoreBots.cs");
        string a = s.Write("Mine/A.cs", "public class A { }\n");
        string b = s.Write("Mine/B.cs", "public class B { }\n");

        s.Prompt.Answer = ScriptTrustAnswer.RunOnce; // not offered: treated as not approved
        Assert.False(await s.Gate.ApproveForUnattendedAsync([official, a, b], CancellationToken.None));
        Assert.False(Assert.Single(s.Prompt.Asked).AllowRunOnce);

        s.Prompt.Answer = ScriptTrustAnswer.AlwaysTrust;
        Assert.True(await s.Gate.ApproveForUnattendedAsync([official, a, b, a], CancellationToken.None));
        Assert.Equal(3, s.Prompt.Asked.Count); // a, then a and b; the official one never
        await s.Gate.EnsureAllowedAsync(a, attended: false, CancellationToken.None);
        await s.Gate.EnsureAllowedAsync(b, attended: false, CancellationToken.None);
    }

    [Fact]
    public async Task AVerifiedSyncRecordsTheOfficialVersions()
    {
        string root = Sandbox.NewDir();
        string skua = Path.Combine(root, "VibeSkua");
        ScriptLibrary library = new(Path.Combine(skua, "Scripts"));
        FakeRepository repo = new();
        repo.Add("CoreBots.cs", CoreBots);
        repo.Add("Farm/Farm.cs", Farm);
        ScriptTrustStore store = new(Path.Combine(root, "droid"), new SecretStoreTrustKey(new MemorySecretStore()));
        using ScriptRepositorySync sync = new(library, skua, repo, parallelism: 2, retryDelays: [TimeSpan.FromMilliseconds(10)]) { Trust = store };
        Assert.False(store.Official.Available);

        RepositorySyncResult result = await sync.SyncAsync(null, CancellationToken.None);
        Assert.True(result.Succeeded, result.Summary);
        Assert.Equal(2, store.Official.Scripts);
        Assert.True(store.Official.Available);
        ScriptTrustGate gate = new(store, library.Root);
        Assert.False(gate.Inspect(Path.Combine(library.Root, "Farm", "Farm.cs")).NeedsApproval);

        // A newer index: the new version is official, the old one stays known (a file the sync could not update yet).
        string oldSha = Sha(Encoding.UTF8.GetBytes(CoreBots));
        repo.Add("CoreBots.cs", CoreBots + "// newer\n");
        await sync.SyncAsync(null, CancellationToken.None);
        Assert.True(store.IsOfficial(oldSha));
        Assert.True(store.IsOfficial(Sha(Encoding.UTF8.GetBytes(CoreBots + "// newer\n"))));
        Assert.Equal(3, store.Official.Versions);
    }

    [Fact]
    public async Task TheDialogAsksOnTheUiThreadAndAnswers()
    {
        ScriptTrustPromptViewModel dialog = new(new InlineDispatcher());
        Setup s = New();
        string mine = s.Write("Mine/Dialog.cs", "public class Dialog { }\n");
        ScriptTrustReport report = s.Gate.Inspect(mine);

        Task<ScriptTrustAnswer> once = dialog.AskAsync(report, allowRunOnce: true, CancellationToken.None);
        Assert.True(dialog.IsOpen);
        Assert.True(dialog.AllowRunOnce);
        Assert.Equal("Script not verified yet", dialog.Title);
        Assert.Equal("Mine/Dialog.cs", Assert.Single(dialog.Files).Path);
        dialog.RunOnceCommand.Execute(null);
        Assert.Equal(ScriptTrustAnswer.RunOnce, await once);
        Assert.False(dialog.IsOpen);

        // Run once is not offered for the queue: pressing it anyway cancels.
        Task<ScriptTrustAnswer> queue = dialog.AskAsync(report, allowRunOnce: false, CancellationToken.None);
        Assert.False(dialog.AllowRunOnce);
        dialog.RunOnceCommand.Execute(null);
        Assert.Equal(ScriptTrustAnswer.Cancel, await queue);

        // A second question cancels the first; Back cancels; a cancelled token closes it.
        Task<ScriptTrustAnswer> first = dialog.AskAsync(report, true, CancellationToken.None);
        Task<ScriptTrustAnswer> second = dialog.AskAsync(report, true, CancellationToken.None);
        Assert.Equal(ScriptTrustAnswer.Cancel, await first);
        dialog.AlwaysTrustCommand.Execute(null);
        Assert.Equal(ScriptTrustAnswer.AlwaysTrust, await second);
        Task<ScriptTrustAnswer> back = dialog.AskAsync(report, true, CancellationToken.None);
        Assert.True(dialog.CancelIfOpen());
        Assert.Equal(ScriptTrustAnswer.Cancel, await back);
        using CancellationTokenSource cts = new();
        Task<ScriptTrustAnswer> closed = dialog.AskAsync(report, true, cts.Token);
        cts.Cancel();
        Assert.Equal(ScriptTrustAnswer.Cancel, await closed);
        Assert.False(dialog.IsOpen);
    }
}
