namespace Skua.App.Droid.Core.Platform;

/// <summary>
/// Whole-file replacement that a reader in any process sees either before or after, never half written: the content
/// goes to a temporary file next to the target (unique per process and call, so two writers never share it), then is
/// renamed over the target (one <c>rename(2)</c>). For files other processes read while this one writes, such as the
/// army's shared options folder.
/// </summary>
public static class AtomicFile
{
    /// <summary>A temporary name next to <paramref name="path"/> that no other writer uses.</summary>
    public static string TempFor(string path) => $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

    public static void WriteAllLines(string path, IEnumerable<string> lines) => Replace(path, temp => File.WriteAllLines(temp, lines));

    public static void WriteAllText(string path, string text) => Replace(path, temp => File.WriteAllText(temp, text));

    /// <summary>Copies <paramref name="source"/> over <paramref name="destination"/> atomically, keeping its last write time.</summary>
    public static void Copy(string source, string destination)
    {
        DateTime written = File.GetLastWriteTimeUtc(source);
        Replace(destination, temp =>
        {
            File.Copy(source, temp, overwrite: true);
            File.SetLastWriteTimeUtc(temp, written);
        });
    }

    private static void Replace(string path, Action<string> write)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string temp = TempFor(path);
        try
        {
            write(temp);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }
            throw;
        }
    }
}
