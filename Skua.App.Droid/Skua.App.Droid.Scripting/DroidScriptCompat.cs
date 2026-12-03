using Skua.Core.Models;
using Skua.Core.Scripts;
using Skua.Core.Scripts.Compat;
using System.Security.Cryptography;

namespace Skua.App.Droid.Scripting;

/// <summary>
/// The compile-time compatibility rewrites of the app (the engine's and the <c>:compiler</c> process's Skua sessions use
/// the same <see cref="Rewriter"/>, so both compute the same cache keys) and the run-time settings of the shims.
/// </summary>
/// <remarks>
/// Redirected (only overloads the shim mirrors exactly; see <see cref="ScriptMemberRedirector"/>):
/// <list type="bullet">
/// <item><c>Process.Start</c>: web links open through the app, everything else (CoreArmyLite's <c>Skua.Manager.exe</c>,
/// <c>notepad</c>, <c>cmd</c>, <c>msiexec</c>) is logged and skipped (null), instead of a Win32Exception.</item>
/// <item><c>Environment.MachineName</c>: a stable random name per device ("localhost" on every Android phone otherwise, so
/// CoreArmyLite's room number would be shared by every phone's army in the same hour).</item>
/// <item><c>File.WriteAll*</c>: atomic (temporary file and rename) under the army sync folders (Skua's options folder
/// and <c>%AppData%\Skua</c>), where army scripts write the files other clients poll.</item>
/// <item><c>File.AppendAll*</c> / <c>File.AppendText</c>: the whole content in one write under a cross-process lock
/// (.NET for Unix appends at the end offset seen at open, so clients appending at once overwrite each other's lines;
/// CoreArmyLite's army log).</item>
/// </list>
/// Not covered (constructors are not redirected): <c>new FileStream(path, FileMode.Append)</c> and
/// <c>new StreamWriter(path, append: true)</c>.
/// Not redirected on purpose: <c>OperatingSystem.IsWindows*</c> / <c>RuntimeInformation</c>. The only script gate on
/// them (CoreBots' updater, auqw/Scripts) must stay "not Windows": answering Windows there would download and start an
/// .msi; CoreBots skips it for the reported version 1.8.5.0.
/// </remarks>
public static class DroidScriptCompat
{
    /// <summary>The redirect list (its shims' signatures are part of the rewriter's identity).</summary>
    public static IReadOnlyList<ScriptRedirect> Redirects { get; } =
    [
        new("System.Diagnostics.Process", typeof(CompatProcess)),
        new("System.Environment", typeof(CompatEnvironment)),
        new("System.IO.File", typeof(CompatFile)),
    ];

    /// <summary>The rewriter both script sessions of an engine register (HeadlessSkuaOptions.ScriptRewriter).</summary>
    public static ScriptMemberRedirector Rewriter { get; } = new(Redirects);

    /// <summary>The desktop's <c>%AppData%\Skua</c> (CoreUltra's <c>.sync</c> files): ApplicationData/Skua.</summary>
    public static string LegacySkuaDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Skua");

    /// <summary>File holding the device's machine name, in the main process's files (shared by every army slot).</summary>
    public const string MachineNameFileName = "machine-name.txt";

    /// <summary>
    /// Sets the shims' run-time behaviour for this process: the device's machine name (read from, or first written to,
    /// <paramref name="machineNameFile"/>), atomic writes under Skua's options folder, and where their messages go.
    /// </summary>
    public static void ConfigureRuntime(string? machineNameFile, Action<string>? log)
    {
        string? name = machineNameFile is null ? null : LoadMachineName(machineNameFile);
        ScriptCompatHost.MachineName = name is null ? null : () => name;
        // The army sync folders (shared by every full slot, see ArmySyncFolders): Skua's options and %AppData%\Skua.
        ScriptCompatHost.AtomicWriteRoots = [ClientFileSources.SkuaOptionsDIR, LegacySkuaDir];
        ScriptCompatHost.Log = log;
    }

    /// <summary>
    /// The device's machine name: "VS-" and 12 random hex digits, created once and kept (all processes of the app read the
    /// same file; the first to create it wins). Null if the file cannot be read or written.
    /// </summary>
    public static string? LoadMachineName(string file)
    {
        try
        {
            if (TryRead(file) is { } existing)
                return existing;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            string name = "VS-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, name);
            try
            {
                File.Move(temp, file, overwrite: false);   // another process may have created it meanwhile: keep theirs
            }
            catch (IOException)
            {
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            return TryRead(file) ?? name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryRead(string file)
    {
        if (!File.Exists(file))
            return null;
        string text = File.ReadAllText(file).Trim();
        return text.Length is > 0 and <= 64 ? text : null;
    }
}
