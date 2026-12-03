using Skua.App.Droid.Core.Platform;

namespace Skua.App.Droid.Core.Army;

/// <summary>
/// The folders community army scripts coordinate their clients through, made one folder for the main engine and every
/// full slot (each slot's path is a symbolic link to the main process's folder), as they are for every client of a
/// desktop PC (all clients run as one Windows user and resolve the same <c>%AppData%</c>).
/// </summary>
/// <remarks>
/// <para>What the scripts use (auqw/Scripts):</para>
/// <list type="bullet">
/// <item><c>ClientFileSources.SkuaOptionsDIR</c> (<see cref="AppPaths.SkuaOptionsDir"/>): CoreArmyLite's army log
/// <c>&lt;name&gt;.log</c> (appended per member, polled by <c>isDone()</c>), CoreBots' and CoreArmyLite's Butler folder
/// <c>Butler/&lt;player&gt;.txt</c> and <c>&lt;follower&gt;~!&lt;master&gt;.txt</c>, DoomArenaPVP's
/// <c>PvPArmy-&lt;p1&gt;-&lt;p2&gt;.sync</c>. Their names are chosen at run time, directly in the options folder, so
/// only sharing the folder itself makes them visible; per-account files there are separate by name
/// (<c>CBO_Storage(&lt;account&gt;).txt</c>, the army's per-account profiles <c>Army_&lt;script&gt;_&lt;id&gt;.cfg</c>,
/// the queue's <c>Queue_&lt;script&gt;_&lt;guid&gt;.cfg</c>), exactly as on the desktop.</item>
/// <item><c>%AppData%\Skua</c> (<see cref="AppPaths.LegacySkuaDir"/>): CoreUltra's and Ultrasv3's <c>WaitForArmy</c>
/// files (<c>&lt;x&gt;.sync</c>), their <c>Options/&lt;x&gt;.sync</c> files (army progress, class assignment, item
/// checks) and <c>fbs_mute.sync</c>. Nothing else of the app lives in that folder on Android.</item>
/// </list>
/// <para>
/// Everything else of a slot stays its own: Skua's settings, quest data, skills, compiled scripts, the app's
/// <c>droid/</c> state and diagnostics.
/// </para>
/// </remarks>
public static class ArmySyncFolders
{
    /// <summary>What a slot's folder that existed before sharing is renamed to (merged into the shared one first).</summary>
    public const string BackupSuffix = ".before-sharing";

    /// <summary>Skua.Core's migration marker: without it Skua would copy <c>%AppData%\Skua</c> (the sync files) into the Skua dir.</summary>
    public const string MigrationMarker = ".migration_done";

    /// <summary>The shared folders of a slot: its path (a link) and the main process's folder (the real one).</summary>
    public static IReadOnlyList<(string Link, string Target)> Of(AppPaths main, AppPaths slot) =>
    [
        (slot.SkuaOptionsDir, main.SkuaOptionsDir),
        (slot.LegacySkuaDir, main.LegacySkuaDir),
    ];

    /// <summary>Whether <paramref name="link"/> is a link to <paramref name="target"/>.</summary>
    public static bool IsShared(string link, string target)
    {
        string? to = new DirectoryInfo(link).LinkTarget;
        return to is not null && SamePath(to, target) && Directory.Exists(link);
    }

    /// <summary>
    /// Makes <paramref name="link"/> a link to the folder <paramref name="target"/> (created when missing). A real
    /// folder at <paramref name="link"/> (a slot from before sharing) is merged into the target first, the newer copy
    /// of a file winning, and kept next to it as <c>&lt;link&gt;.before-sharing</c>. Idempotent. Problems are added to
    /// <paramref name="problems"/>; the link is made even when a file could not be merged (the backup keeps it).
    /// </summary>
    public static void Share(string link, string target, List<string> problems)
    {
        Directory.CreateDirectory(target);
        string? to = new DirectoryInfo(link).LinkTarget;
        if (to is not null)
        {
            if (SamePath(to, target))
                return;
            File.Delete(link); // a link somewhere else: replaced
        }
        else if (Directory.Exists(link))
        {
            Merge(link, target, problems);
            string backup = link + BackupSuffix;
            if (Directory.Exists(backup))
                Directory.Delete(backup, recursive: true);
            Directory.Move(link, backup);
        }
        else if (File.Exists(link))
        {
            File.Move(link, link + BackupSuffix, overwrite: true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateSymbolicLink(link, target);
    }

    /// <summary>Writes Skua's migration marker into <paramref name="skuaDir"/> when it is missing.</summary>
    public static void MarkMigrated(string skuaDir)
    {
        string marker = Path.Combine(skuaDir, MigrationMarker);
        if (File.Exists(marker))
            return;
        Directory.CreateDirectory(skuaDir);
        AtomicFile.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
    }

    /// <summary>Copies every file of <paramref name="from"/> into <paramref name="into"/> unless the copy there is as new or newer.</summary>
    internal static void Merge(string from, string into, List<string> problems)
    {
        Directory.CreateDirectory(into);
        foreach (string file in Directory.EnumerateFiles(from))
        {
            string name = Path.GetFileName(file);
            string dest = Path.Combine(into, name);
            try
            {
                if (name.EndsWith(".tmp", StringComparison.Ordinal) || new FileInfo(file).LinkTarget is not null)
                    continue;
                if (!File.Exists(dest) || File.GetLastWriteTimeUtc(file) > File.GetLastWriteTimeUtc(dest))
                    AtomicFile.Copy(file, dest);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name}: {e.Message}");
            }
        }
        foreach (string dir in Directory.EnumerateDirectories(from))
        {
            string name = Path.GetFileName(dir);
            try
            {
                if (new DirectoryInfo(dir).LinkTarget is null)
                    Merge(dir, Path.Combine(into, name), problems);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name}/: {e.Message}");
            }
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/'), Path.GetFullPath(b).TrimEnd('/'), StringComparison.Ordinal);
}
