using System.Security.Cryptography;
using System.Text;

namespace Skua.App.Droid.Core.Scripts;

/// <summary>Where one file a script compiles from comes from, as far as the app can tell.</summary>
public enum ScriptFileOrigin
{
    /// <summary>Byte for byte a version the community repository listed in a verified sync.</summary>
    Official,

    /// <summary>The repository has a script at this path, but this content is not one of its versions (edited, or out of date and edited).</summary>
    Changed,

    /// <summary>The repository has no script at this path: the user's own, imported, or from elsewhere.</summary>
    NotInRepository,

    /// <summary>A compiled library (<c>//cs_ref</c> to a .dll): its content is hashed but no official list covers it.</summary>
    Library,

    /// <summary>The file exists but could not be read (Skua cannot compile it either).</summary>
    Unreadable,
}

/// <summary>One file of a script's include closure.</summary>
/// <param name="Path">Full path.</param>
/// <param name="Display">Path relative to the script folder ('/' separated), or the full path when outside it.</param>
/// <param name="IsRoot">The script itself (not an include).</param>
/// <param name="Origin">What the app knows about it.</param>
/// <param name="Sha256">SHA-256 of its bytes (hex), null when unreadable.</param>
public sealed record ScriptFileCheck(string Path, string Display, bool IsRoot, ScriptFileOrigin Origin, string? Sha256)
{
    public bool Verified => Origin == ScriptFileOrigin.Official;

    /// <summary>"changed from the community version" and similar, for the dialog.</summary>
    public string OriginText => Origin switch
    {
        ScriptFileOrigin.Official => "community version",
        ScriptFileOrigin.Changed => "differs from the community version",
        ScriptFileOrigin.NotInRepository => "not from the community repository",
        ScriptFileOrigin.Library => "compiled library",
        _ => "could not be read",
    };
}

/// <summary>A script and every file it compiles from, checked against the official versions.</summary>
/// <param name="ScriptPath">The script.</param>
/// <param name="Files">The script, its includes (transitively) and referenced libraries, the script first.</param>
/// <param name="Digest">
/// SHA-256 over the contents of every file that is not an official version (sorted, so the order of includes does not
/// matter), or null when every file is official. This is what "always trust" stores: any edit to one of those files
/// changes it and asks again; an update of an official include (CoreBots) does not.
/// </param>
/// <param name="Official">What the app knew about the official versions when it checked.</param>
public sealed record ScriptTrustReport(string ScriptPath, IReadOnlyList<ScriptFileCheck> Files, string? Digest, OfficialListInfo Official)
{
    public string ScriptName => System.IO.Path.GetFileName(ScriptPath);

    /// <summary>Some file is not an official version.</summary>
    public bool NeedsApproval => Digest is not null;

    public IReadOnlyList<ScriptFileCheck> Unverified => Files.Where(f => !f.Verified).ToList();

    /// <summary>A neutral paragraph for the dialog (and the log).</summary>
    public string Explanation
    {
        get
        {
            int n = Unverified.Count;
            string files = n == 1 ? "1 file it uses is" : $"{n} files it uses are";
            string why = Official.Available
                ? $"{files} not the community version the app downloaded and checked"
                : $"the app has no checked list of community scripts yet (sync community scripts once to get one), so {files} unverified";
            return $"{ScriptName}: {why}. That is normal for your own scripts and for scripts you edited or imported. "
                + "Scripts run with the app's full access (including saved logins), so run only code you trust.";
        }
    }

    /// <summary>One line per unverified file ("Story/MyFarm.cs: not from the community repository").</summary>
    public string FileList => string.Join(Environment.NewLine, Unverified.Select(f => $"{f.Display}: {f.OriginText}"));
}

/// <summary>
/// Finds the files a script compiles from (the script, its <c>//cs_include</c> files transitively and its
/// <c>//cs_ref</c> libraries, resolved by the same resolver Skua uses) and checks each against the official versions.
/// </summary>
/// <remarks>
/// Every line of every file is scanned for directives, a superset of what Skua reads (it stops at the first
/// <c>using</c> line of an include): a file Skua compiles is never missed, at the price of maybe checking one it does not.
/// </remarks>
public static class ScriptProvenance
{
    /// <summary>Most files followed (a guard against pathological include graphs).</summary>
    public const int MaxFiles = 500;

    /// <summary>Resolves an include or reference the way Skua does: owner file, specifier, full path or null.</summary>
    public delegate string? Resolver(string? ownerFile, string specifier);

    public static ScriptTrustReport Inspect(string scriptPath, string scriptsRoot, ScriptTrustStore store, Resolver resolve)
    {
        string root = System.IO.Path.GetFullPath(scriptPath);
        string folder = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(scriptsRoot));
        List<ScriptFileCheck> files = new();
        HashSet<string> seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Queue<(string Path, bool IsLibrary)> queue = new();
        queue.Enqueue((root, false));
        seen.Add(root);
        while (queue.Count > 0 && files.Count < MaxFiles)
        {
            (string path, bool isLibrary) = queue.Dequeue();
            string display = Display(path, folder);
            byte[]? bytes = TryRead(path);
            if (bytes is null)
            {
                files.Add(new ScriptFileCheck(path, display, path == root, ScriptFileOrigin.Unreadable, null));
                continue;
            }
            string sha = Convert.ToHexString(SHA256.HashData(bytes));
            ScriptFileOrigin origin = isLibrary
                ? ScriptFileOrigin.Library
                : store.IsOfficial(sha) ? ScriptFileOrigin.Official
                : IsInside(path, folder) && store.IsRepositoryPath(display) ? ScriptFileOrigin.Changed
                : ScriptFileOrigin.NotInRepository;
            files.Add(new ScriptFileCheck(path, display, path == root, origin, sha));
            if (isLibrary)
                continue;
            foreach ((string kind, string spec) in Directives(Decode(bytes)))
            {
                string? resolved = resolve(path, spec);
                if (resolved is null)
                    continue;
                resolved = System.IO.Path.GetFullPath(resolved);
                if (seen.Add(resolved))
                    queue.Enqueue((resolved, kind == "ref"));
            }
        }
        if (queue.Count > 0)
            files.Add(new ScriptFileCheck(string.Empty, $"(more than {MaxFiles} files: not all checked)", false, ScriptFileOrigin.Unreadable, null));
        return new ScriptTrustReport(root, files, Digest(files), store.Official);
    }

    /// <summary>The <c>//cs_include</c> and <c>//cs_ref</c> directives of a source ("include"/"ref", specifier), as Skua parses a line.</summary>
    public static IEnumerable<(string Kind, string Specifier)> Directives(string source)
    {
        using StringReader reader = new(source);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("//cs_", StringComparison.Ordinal))
                continue;
            string[] parts = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;
            string cmd = parts[0][5..];
            if (cmd is "include" or "ref")
                yield return (cmd, parts[1]);
        }
    }

    /// <summary>The digest of the unverified files (null when there are none).</summary>
    public static string? Digest(IEnumerable<ScriptFileCheck> files)
    {
        List<string> parts = files.Where(f => !f.Verified)
            .Select(f => f.Sha256 is string sha ? $"{(f.Origin == ScriptFileOrigin.Library ? "lib" : "src")}:{sha}" : $"unreadable:{f.Display}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        if (parts.Count == 0)
            return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("vibeskua-trust-v1\n" + string.Join("\n", parts))));
    }

    /// <summary>
    /// A resolver for hosts without Skua's (tests): <c>Scripts/...</c> from the script folder, rooted paths as they are,
    /// anything else next to the owner file, then in the script folder. Case-sensitive.
    /// </summary>
    public static Resolver SimpleResolver(string scriptsRoot) => (owner, spec) =>
    {
        string s = spec.Trim().Replace('/', System.IO.Path.DirectorySeparatorChar).Replace('\\', System.IO.Path.DirectorySeparatorChar);
        List<string> candidates = new();
        if (System.IO.Path.IsPathRooted(s))
            candidates.Add(s);
        else if (s.StartsWith("Scripts" + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            candidates.Add(System.IO.Path.Combine(scriptsRoot, s["Scripts".Length..].TrimStart(System.IO.Path.DirectorySeparatorChar)));
        else
        {
            if (owner is not null)
                candidates.Add(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(owner)!, s));
            candidates.Add(System.IO.Path.Combine(scriptsRoot, s));
        }
        return candidates.Select(System.IO.Path.GetFullPath).FirstOrDefault(File.Exists);
    };

    private static string Decode(byte[] bytes)
    {
        using StreamReader reader = new(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static byte[]? TryRead(string path)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists || info.Length > ScriptLibrary.MaxFileBytes * 4)
                return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string Display(string path, string folder) =>
        IsInside(path, folder) ? path[(folder.Length + 1)..].Replace(System.IO.Path.DirectorySeparatorChar, '/') : path;
}
