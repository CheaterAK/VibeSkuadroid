using System.Diagnostics;
using Skua.App.Droid.Core.Army;
using Skua.App.Droid.Core.Platform;

namespace Skua.App.Droid.Tests;

/// <summary>
/// Community army scripts coordinate their clients through files (CoreArmyLite's army log and Butler, CoreBots' Butler
/// files, CoreUltra's <c>.sync</c> files). Every full slot runs in its own process with its own HOME, so those files
/// must resolve to one folder for the main engine and every slot, as they do for every client of a desktop PC.
/// </summary>
public class ArmySyncTests
{
    [Fact]
    public void EveryFullSlotAndTheMainEngineSeeOneArmySyncFolder()
    {
        AppPaths main = AppPaths.UnderRoot(Sandbox.NewDir());
        main.EnsureCreated();
        Directory.CreateDirectory(main.SkuaOptionsDir); // Skua's ClientFilesService creates it at startup
        SlotLayout two = SlotLayout.For(main, 2);
        SlotLayout three = SlotLayout.For(main, 3);
        Assert.Empty(two.Prepare());
        Assert.Empty(three.Prepare());

        // CoreArmyLite's ArmyLogging: SkuaOptionsDIR/<name>.log, appended by each member, polled by isDone().
        AppendLine(Path.Combine(two.Paths.SkuaOptionsDir, "Party.log"), "alpha:done:boss");
        AppendLine(Path.Combine(main.SkuaOptionsDir, "Party.log"), "hero:done:boss");
        Assert.Equal(["alpha:done:boss", "hero:done:boss"], File.ReadAllLines(Path.Combine(three.Paths.SkuaOptionsDir, "Party.log")));

        // CoreBots' Butler: SkuaOptionsDIR/Butler/<master>.txt (the locked map) and <follower>~!<master>.txt markers.
        Directory.CreateDirectory(Path.Combine(two.Paths.SkuaOptionsDir, "Butler"));
        File.WriteAllText(Path.Combine(two.Paths.SkuaOptionsDir, "Butler", "alpha.txt"), "tercessuinotlim-1234");
        File.Create(Path.Combine(three.Paths.SkuaOptionsDir, "Butler", "bravo~!alpha.txt")).Dispose();
        Assert.Equal("tercessuinotlim-1234", File.ReadLines(Path.Combine(three.Paths.SkuaOptionsDir, "Butler", "alpha.txt")).First());
        Assert.Contains(Directory.GetFiles(Path.Combine(two.Paths.SkuaOptionsDir, "Butler")), f => f.EndsWith("bravo~!alpha.txt", StringComparison.Ordinal));
        Assert.Contains(Directory.GetFiles(Path.Combine(main.SkuaOptionsDir, "Butler")), f => f.EndsWith("bravo~!alpha.txt", StringComparison.Ordinal));

        // CoreUltra / Ultrasv3: %AppData%\Skua\<x>.sync (WaitForArmy) and %AppData%\Skua\Options\<x>.sync (ResolveSyncPath).
        string legacyTwo = Path.Combine(two.Paths.ApplicationDataDir, "Skua");
        Directory.CreateDirectory(Path.Combine(legacyTwo, "Options"));
        File.WriteAllText(Path.Combine(legacyTwo, "ArmyWarMap.sync"), "alpha|Paladin:1:1735574400");
        File.WriteAllText(Path.Combine(legacyTwo, "Options", "class_assign.sync"), "alpha|Paladin:READY:1735574400");
        Assert.Equal("alpha|Paladin:1:1735574400", File.ReadAllText(Path.Combine(three.Paths.ApplicationDataDir, "Skua", "ArmyWarMap.sync")));
        Assert.Equal("alpha|Paladin:READY:1735574400", File.ReadAllText(Path.Combine(main.ApplicationDataDir, "Skua", "Options", "class_assign.sync")));
    }

    [Fact]
    public async Task ScriptsInSeparateSlotProcessesSeeEachOthersArmyFiles()
    {
        AppPaths main = AppPaths.UnderRoot(Sandbox.NewDir());
        main.EnsureCreated();
        SlotLayout one = SlotLayout.For(main, SlotIds.MainSlot);
        SlotLayout two = SlotLayout.For(main, 2);
        SlotLayout three = SlotLayout.For(main, 3);
        Assert.Empty(two.Prepare());
        Assert.Empty(three.Prepare());

        // Each process resolves Skua's folders from its own HOME, as on the phone.
        ProbeResult where = await Probe.RunAsync(two, "where");
        Assert.Equal([two.Paths.SkuaOptionsDir, Path.Combine(two.Paths.ApplicationDataDir, "Skua")], where.Lines);

        // CoreArmyLite: slot 3 waits for the party while slot 2 and the main engine report done.
        Task<ProbeResult> waiting = Probe.RunAsync(three, "wait", "Party", "boss", "20000", "alpha", "hero");
        Assert.Equal(0, (await Probe.RunAsync(two, "done", "Party", "alpha", "boss")).ExitCode);
        Assert.Equal(0, (await Probe.RunAsync(one, "done", "Party", "hero", "boss")).ExitCode);
        ProbeResult waited = await waiting;
        Assert.True(waited.ExitCode == 0, $"slot 3 never saw the party in its army log ({waited.ExitCode}): {waited.Error}");

        // CoreBots' Butler files.
        Assert.Equal(0, (await Probe.RunAsync(two, "write", "options", "Butler/alpha.txt", "tercessuinotlim-1234")).ExitCode);
        Assert.Equal(0, (await Probe.RunAsync(three, "write", "options", "Butler/bravo~!alpha.txt", "")).ExitCode);
        Assert.Equal(0, (await Probe.RunAsync(three, "wait-text", "options", "Butler/alpha.txt", "tercessuinotlim-1234", "3000")).ExitCode);
        Assert.Contains("bravo~!alpha.txt", (await Probe.RunAsync(two, "list", "options", "Butler")).Lines);

        // CoreUltra's sync files under %AppData%\Skua.
        Assert.Equal(0, (await Probe.RunAsync(three, "write", "legacy", "Options/UltraItemCheck.sync", "bravo|Paladin:1:1")).ExitCode);
        Assert.Equal(0, (await Probe.RunAsync(one, "wait-text", "legacy", "Options/UltraItemCheck.sync", "bravo|Paladin:1:1", "3000")).ExitCode);
        Assert.Equal(0, (await Probe.RunAsync(two, "write", "legacy", "ArmySpiritOrbs.sync", "alpha|Paladin:1:1")).ExitCode);
        Assert.Equal(0, (await Probe.RunAsync(three, "wait-text", "legacy", "ArmySpiritOrbs.sync", "alpha|Paladin:1:1", "3000")).ExitCode);
    }

    [Fact]
    public void PerAccountAndPerSlotFilesStaySeparate()
    {
        AppPaths main = AppPaths.UnderRoot(Sandbox.NewDir());
        main.EnsureCreated();
        Directory.CreateDirectory(main.SkuaOptionsDir);
        SlotLayout two = SlotLayout.For(main, 2);
        SlotLayout three = SlotLayout.For(main, 3);
        Assert.Empty(two.Prepare());
        Assert.Empty(three.Prepare());
        Assert.True(two.SharesOptions);
        Assert.True(ArmySyncFolders.IsShared(two.Paths.LegacySkuaDir, main.LegacySkuaDir));

        // Each slot's own state is still its own (Skua settings, quest data, skills, compile cache, app state).
        foreach (SlotLayout s in new[] { two, three })
        {
            File.WriteAllText(Path.Combine(s.Paths.SkuaDir, "Skua.settings.json"), $"slot {s.Slot}");
            File.WriteAllText(Path.Combine(s.Paths.SkuaDir, "QuestData.json"), $"quests {s.Slot}");
            Directory.CreateDirectory(s.Paths.AppDataDir);
            File.WriteAllText(s.Paths.SettingsFile, $"droid {s.Slot}");
        }
        Assert.Equal("slot 2", File.ReadAllText(Path.Combine(two.Paths.SkuaDir, "Skua.settings.json")));
        Assert.Equal("slot 3", File.ReadAllText(Path.Combine(three.Paths.SkuaDir, "Skua.settings.json")));
        Assert.Equal("quests 2", File.ReadAllText(Path.Combine(two.Paths.SkuaDir, "QuestData.json")));
        Assert.Equal("droid 3", File.ReadAllText(three.Paths.SettingsFile));
        Assert.False(File.Exists(Path.Combine(main.SkuaDir, "Skua.settings.json")));
        Assert.NotEqual(two.Paths.CompiledScriptCacheDir, three.Paths.CompiledScriptCacheDir);
        Assert.Empty(SlotLayout.Collisions(main, [1, 2, 3, 4, 5, 6]));

        // CoreBots' settings are one file per account (as on the desktop): one account's save leaves the other's alone.
        Skua.App.Droid.Core.Scripts.CoreBotsOptions.WriteLines(two.Paths.SkuaOptionsDir, "alpha", ["PrivateRooms: True"]);
        Skua.App.Droid.Core.Scripts.CoreBotsOptions.WriteLines(three.Paths.SkuaOptionsDir, "bravo", ["PrivateRooms: False"]);
        Assert.Equal(["PrivateRooms: True"], Skua.App.Droid.Core.Scripts.CoreBotsOptions.ReadLines(main.SkuaOptionsDir, "alpha"));
        Assert.Equal(["PrivateRooms: False"], Skua.App.Droid.Core.Scripts.CoreBotsOptions.ReadLines(two.Paths.SkuaOptionsDir, "bravo"));

        // An army command's option profile: the slot reads the main app's file; the copy onto itself must not empty it.
        File.WriteAllText(Path.Combine(main.SkuaOptionsDir, "Army_Farm_abc123.cfg"), "Options:player1=alpha");
        Assert.True(two.CopyOptionProfile("Army_Farm_abc123"));
        Assert.Equal("Options:player1=alpha", File.ReadAllText(Path.Combine(two.Paths.SkuaOptionsDir, "Army_Farm_abc123.cfg")));
        Assert.False(two.CopyOptionProfile("Army_Missing_1"));

        // Skua must not migrate %AppData%\Skua (sync files only) into a Skua dir.
        Assert.True(File.Exists(Path.Combine(two.Paths.SkuaDir, ArmySyncFolders.MigrationMarker)));
        Assert.True(File.Exists(Path.Combine(main.SkuaDir, ArmySyncFolders.MigrationMarker)));
    }

    [Fact]
    public void ASlotFromBeforeSharingIsMergedIntoTheSharedFolders()
    {
        AppPaths main = AppPaths.UnderRoot(Sandbox.NewDir());
        main.EnsureCreated();
        Directory.CreateDirectory(main.SkuaOptionsDir);
        SlotLayout two = SlotLayout.For(main, 2);
        two.Paths.EnsureCreated();
        // The layout before sharing: the slot's own options folder and %AppData%\Skua.
        Directory.CreateDirectory(Path.Combine(two.Paths.SkuaOptionsDir, "Butler"));
        Directory.CreateDirectory(Path.Combine(two.Paths.LegacySkuaDir, "Options"));
        File.WriteAllText(Path.Combine(two.Paths.SkuaOptionsDir, "CBO_Storage(alpha).txt"), "slot copy");
        File.WriteAllText(Path.Combine(two.Paths.SkuaOptionsDir, "Queue_Farm_1.cfg"), "old slot profile");
        File.WriteAllText(Path.Combine(two.Paths.SkuaOptionsDir, "Butler", "alpha.txt"), "doomvault-5");
        File.WriteAllText(Path.Combine(two.Paths.LegacySkuaDir, "Options", "army_sync.sync"), "x");
        File.WriteAllText(Path.Combine(main.SkuaOptionsDir, "CBO_Storage(alpha).txt"), "older main copy");
        File.SetLastWriteTimeUtc(Path.Combine(main.SkuaOptionsDir, "CBO_Storage(alpha).txt"), DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(main.SkuaOptionsDir, "Queue_Farm_1.cfg"), "newer main profile");
        File.SetLastWriteTimeUtc(Path.Combine(two.Paths.SkuaOptionsDir, "Queue_Farm_1.cfg"), DateTime.UtcNow.AddDays(-1));

        Assert.Empty(two.Prepare());
        Assert.Empty(two.Prepare()); // idempotent

        Assert.True(two.SharesOptions);
        Assert.Equal("slot copy", File.ReadAllText(Path.Combine(main.SkuaOptionsDir, "CBO_Storage(alpha).txt"))); // newer wins
        Assert.Equal("newer main profile", File.ReadAllText(Path.Combine(main.SkuaOptionsDir, "Queue_Farm_1.cfg")));
        Assert.Equal("doomvault-5", File.ReadAllText(Path.Combine(main.SkuaOptionsDir, "Butler", "alpha.txt")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(main.LegacySkuaDir, "Options", "army_sync.sync")));
        // The slot's old folder is kept as it was.
        Assert.Equal("old slot profile", File.ReadAllText(Path.Combine(two.Paths.SkuaOptionsDir + ArmySyncFolders.BackupSuffix, "Queue_Farm_1.cfg")));
        Assert.Empty(Directory.GetFiles(main.SkuaOptionsDir, "*.tmp"));
    }

    [Fact]
    public async Task WholeFileWritesIntoTheSharedFolderAreNeverSeenHalfWritten()
    {
        AppPaths main = AppPaths.UnderRoot(Sandbox.NewDir());
        main.EnsureCreated();
        Directory.CreateDirectory(main.SkuaOptionsDir);
        SlotLayout two = SlotLayout.For(main, 2);
        SlotLayout three = SlotLayout.For(main, 3);
        two.Prepare();
        three.Prepare();

        // Two writers (the main app's CoreBots page, a slot's queue) replace one account's CBO file, and Skua saves one
        // option profile from two slots, while a third slot keeps reading both: every read is one whole version.
        string[] a = Enumerable.Range(0, 3000).Select(i => $"KeyA{i}: {new string('a', 20)}").ToArray();
        string[] b = Enumerable.Range(0, 3000).Select(i => $"KeyB{i}: {new string('b', 20)}").ToArray();
        Skua.App.Droid.Core.Scripts.CoreBotsOptions.WriteLines(main.SkuaOptionsDir, "alpha", a);
        Skua.Core.Options.OptionContainer profileTwo = Profile(two, "Army_Farm", "a");
        Skua.Core.Options.OptionContainer profileThree = Profile(three, "Army_Farm", "b");
        profileTwo.Save();

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(3));
        int reads = 0;
        List<string> torn = new();
        Task Writer(Action write) => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                write();
        });
        Task reader = Task.Run(() =>
        {
            string cbo = Path.Combine(three.Paths.SkuaOptionsDir, "CBO_Storage(alpha).txt");
            string cfg = Path.Combine(three.Paths.SkuaOptionsDir, "Army_Farm.cfg");
            while (!stop.IsCancellationRequested)
            {
                string[] lines = File.ReadAllLines(cbo);
                if (!lines.SequenceEqual(a) && !lines.SequenceEqual(b))
                    lock (torn) torn.Add($"cbo: {lines.Length} lines");
                string[] profile = File.ReadAllLines(cfg);
                if (profile.Length != 400 || profile.Select(l => l[^1]).Distinct().Count() != 1)
                    lock (torn) torn.Add($"cfg: {profile.Length} lines");
                Interlocked.Increment(ref reads);
            }
        });
        await Task.WhenAll(
            Writer(() => Skua.App.Droid.Core.Scripts.CoreBotsOptions.WriteLines(main.SkuaOptionsDir, "alpha", a)),
            Writer(() => Skua.App.Droid.Core.Scripts.CoreBotsOptions.WriteLines(two.Paths.SkuaOptionsDir, "alpha", b)),
            Writer(profileTwo.Save),
            Writer(profileThree.Save),
            reader);
        Assert.True(reads > 20, $"only {reads} reads");
        Assert.Empty(torn);
        Assert.Empty(Directory.GetFiles(main.SkuaOptionsDir, "*.tmp"));
    }

    /// <summary>A Skua option profile of 400 options, all set to <paramref name="value"/>, saved through <paramref name="slot"/>'s path.</summary>
    private static Skua.Core.Options.OptionContainer Profile(SlotLayout slot, string storage, string value)
    {
        Skua.Core.Options.OptionContainer c = new(null!) { OptionsFile = Path.Combine(slot.Paths.SkuaOptionsDir, storage + ".cfg") };
        for (int i = 0; i < 400; i++)
        {
            Skua.Core.Options.Option<string> o = new($"player{i}", $"Player {i}", "", "");
            c.Options.Add(o);
            c.OptionValues[o] = value;
        }
        return c;
    }

    private static void AppendLine(string path, string line)
    {
        // CoreArmyLite's ArmyLogging.WriteLog.
        using StreamWriter w = File.AppendText(path);
        w.WriteLine(line);
    }
}

internal sealed record ProbeResult(int ExitCode, string[] Lines, string Error);

/// <summary>Runs <c>Skua.App.Droid.ArmySyncProbe</c> as a script client of a slot: its own process, HOME = the slot's.</summary>
internal static class Probe
{
    public static async Task<ProbeResult> RunAsync(SlotLayout slot, params string[] args)
    {
        ProcessStartInfo psi = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Skua.App.Droid.ArmySyncProbe.dll"));
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        // As on Android: ApplicationData = $HOME/.config (the tests' own XDG override must not reach the child).
        psi.Environment.Remove("XDG_CONFIG_HOME");
        psi.Environment["HOME"] = slot.Paths.FilesDir;
        using Process child = Process.Start(psi) ?? throw new InvalidOperationException("the probe did not start");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        Task<string> output = child.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }
        return new ProbeResult(child.ExitCode, (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries), await error);
    }
}
