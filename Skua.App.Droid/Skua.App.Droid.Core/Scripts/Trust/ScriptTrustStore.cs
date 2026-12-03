using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Skua.App.Droid.Core.Security;

namespace Skua.App.Droid.Core.Scripts;

/// <summary>The key that seals the trust files (<see cref="ScriptTrustStore"/>).</summary>
public interface IScriptTrustKey
{
    /// <summary>
    /// The 32-byte key, or null when it cannot be read now. <paramref name="create"/> makes one when none exists (only
    /// the main process writes the trust files; slot processes only read).
    /// </summary>
    byte[]? Get(bool create);
}

/// <summary>
/// The trust key kept as an entry of the Keystore-protected secret store (<see cref="ISecretStore"/>: AES-256-GCM with
/// a non-exportable Android Keystore key), so it never lies in a file a script could read or rewrite as plain bytes.
/// </summary>
/// <remarks>
/// Without a usable store (desktop preview) the key lives in memory only: what this process seals cannot be read by the
/// next one, so the official list and the "always trust" choices last until the process ends. A store that fails
/// transiently gives no key now (nothing verifies, so every unverified script asks or is refused) and never makes a new
/// one: that would orphan everything sealed with the existing key.
/// </remarks>
public sealed class SecretStoreTrustKey : IScriptTrustKey
{
    /// <summary>Entry name in the secret store.</summary>
    public const string EntryName = "script-trust-key";

    private readonly ISecretStore _store;
    private readonly object _lock = new();
    private byte[]? _key;

    public SecretStoreTrustKey(ISecretStore store)
    {
        _store = store;
    }

    public byte[]? Get(bool create)
    {
        lock (_lock)
        {
            if (_key is not null)
                return _key;
            if (!_store.IsAvailable)
                return _key = RandomNumberGenerator.GetBytes(32);
            SecretLookup lookup = _store.Load(EntryName);
            if (lookup.Status == SecretStatus.Found && lookup.Value is { Length: 32 } value)
                return _key = value;
            if (lookup.Status == SecretStatus.Unavailable || !create)
                return null;
            byte[] key = RandomNumberGenerator.GetBytes(32);
            try
            {
                _store.Save(EntryName, key);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or CryptographicException)
            {
                return null;
            }
            return _key = key;
        }
    }
}

/// <summary>
/// A file whose content is authenticated with HMAC-SHA256 under the trust key, bound to its purpose (so one sealed file
/// cannot be swapped for another). Layout: <c>VSSEAL1 &lt;mac hex&gt;\n&lt;payload&gt;</c>.
/// </summary>
internal static class SealedFile
{
    private const string Magic = "VSSEAL1 ";

    public enum Status
    {
        Missing,
        Ok,
        Invalid,
    }

    public static void Write(string path, string purpose, byte[] payload, byte[] key)
    {
        byte[] mac = Mac(purpose, payload, key);
        byte[] header = Encoding.ASCII.GetBytes(Magic + Convert.ToHexString(mac) + "\n");
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream f = new(temp, FileMode.CreateNew, FileAccess.Write))
            {
                f.Write(header);
                f.Write(payload);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static byte[]? Read(string path, string purpose, byte[] key, out Status status)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(path))
            {
                status = Status.Missing;
                return null;
            }
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            status = Status.Invalid;
            return null;
        }
        int newline = Array.IndexOf(bytes, (byte)'\n');
        int headerLength = Magic.Length + 64;
        if (newline != headerLength || !Encoding.ASCII.GetString(bytes, 0, Magic.Length).Equals(Magic, StringComparison.Ordinal))
        {
            status = Status.Invalid;
            return null;
        }
        byte[] stored;
        try
        {
            stored = Convert.FromHexString(Encoding.ASCII.GetString(bytes, Magic.Length, 64));
        }
        catch (FormatException)
        {
            status = Status.Invalid;
            return null;
        }
        byte[] payload = bytes[(newline + 1)..];
        if (!CryptographicOperations.FixedTimeEquals(stored, Mac(purpose, payload, key)))
        {
            status = Status.Invalid;
            return null;
        }
        status = Status.Ok;
        return payload;
    }

    private static byte[] Mac(string purpose, byte[] payload, byte[] key)
    {
        using IncrementalHash h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        h.AppendData(Encoding.UTF8.GetBytes(purpose));
        h.AppendData([0]);
        h.AppendData(payload);
        return h.GetHashAndReset();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>What the app knows about the official scripts.</summary>
/// <param name="Scripts">Scripts in the last verified index.</param>
/// <param name="Versions">Distinct official contents known (this and earlier syncs).</param>
/// <param name="SyncedAt">When the last verified index was recorded; null when there is none.</param>
public sealed record OfficialListInfo(int Scripts, int Versions, DateTimeOffset? SyncedAt)
{
    public bool Available => SyncedAt is not null;
}

/// <summary>A version the user chose to always trust.</summary>
/// <param name="Digest">The SHA-256 over the contents of the script's unverified files (see <see cref="ScriptTrustReport.Digest"/>).</param>
/// <param name="Script">The script's file name when it was trusted (display only).</param>
/// <param name="At">When.</param>
public sealed record TrustedVersion(string Digest, string Script, DateTimeOffset At);

/// <summary>
/// The official script versions (SHA-256 of every file the community repository's index listed, recorded by each
/// verified sync) and the user's decisions (the check on or off, and the script versions always trusted), in two
/// sealed files in the main process's app folder. Any process reads them (army slots too); only the main process writes.
/// </summary>
/// <remarks>
/// <para>
/// Both files are authenticated with <see cref="IScriptTrustKey"/> (HMAC-SHA256), whose key is an entry of the
/// Keystore-protected secret store. A file that fails the check is ignored as if it did not exist: no official list
/// (every script asks again or is refused), no trusted versions, and the check on. So a script that writes into the app's
/// folders cannot add itself to either list, or turn the check off, by editing a file.
/// </para>
/// <para>
/// Not a sandbox. A script runs in the app's process with everything the app has; one that is allowed to run once can
/// call the secret store (or the Keystore) itself and seal what it likes. The seal raises the bar from "write a file" to
/// "write code against this app's internals", and the check stops unverified code before it first runs.
/// </para>
/// </remarks>
public sealed class ScriptTrustStore
{
    public const string ManifestFileName = "script-official.sealed";
    public const string DecisionsFileName = "script-trust.sealed";

    /// <summary>Most official contents kept (the index lists about 2,000; older versions are kept until this many).</summary>
    public const int MaxOfficialVersions = 30_000;

    /// <summary>Most "always trust" choices kept (oldest dropped first).</summary>
    public const int MaxTrusted = 500;

    private const string ManifestPurpose = "vibeskua-official-scripts-v1";
    private const string DecisionsPurpose = "vibeskua-script-trust-v1";

    private static readonly JsonSerializerOptions s_json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly IScriptTrustKey _key;
    private readonly TimeProvider _time;
    private readonly Action<string>? _warn;
    private readonly object _lock = new();
    private (DateTime Stamp, long Length) _manifestStamp = (DateTime.MinValue, -1);
    private (DateTime Stamp, long Length) _decisionsStamp = (DateTime.MinValue, -1);
    private Manifest _manifest = new();
    private Decisions _decisions = new();
    private Dictionary<string, int> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _trusted = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="directory">The main process's app folder (<c>files/droid</c>; army slots pass the main one too).</param>
    /// <param name="key">The sealing key.</param>
    /// <param name="time">Clock (tests).</param>
    /// <param name="warn">Where integrity problems are reported.</param>
    public ScriptTrustStore(string directory, IScriptTrustKey key, TimeProvider? time = null, Action<string>? warn = null)
    {
        Directory = directory;
        _key = key;
        _time = time ?? TimeProvider.System;
        _warn = warn;
    }

    public string Directory { get; }

    public string ManifestPath => Path.Combine(Directory, ManifestFileName);

    public string DecisionsPath => Path.Combine(Directory, DecisionsFileName);

    /// <summary>A trust file existed but failed its integrity check (it was ignored). Null when all is well.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                Refresh();
                string? problem = string.Join(" ", new[] { _manifestProblem, _decisionsProblem }.OfType<string>());
                return problem.Length == 0 ? null : problem;
            }
        }
    }

    private string? _manifestProblem;
    private string? _decisionsProblem;

    /// <summary>Check scripts before they run (default on; also on when the decisions file is missing or fails its check).</summary>
    public bool CheckEnabled
    {
        get
        {
            lock (_lock)
            {
                Refresh();
                return !_decisions.CheckDisabled;
            }
        }
    }

    public OfficialListInfo Official
    {
        get
        {
            lock (_lock)
            {
                Refresh();
                return new OfficialListInfo(_paths.Count, _hashes.Count, _manifest.SyncedAt);
            }
        }
    }

    public IReadOnlyList<TrustedVersion> Trusted
    {
        get
        {
            lock (_lock)
            {
                Refresh();
                return _decisions.Trusted.Select(t => new TrustedVersion(t.Digest, t.Script, t.At)).ToList();
            }
        }
    }

    /// <summary>This content (SHA-256, hex) is an official script version.</summary>
    public bool IsOfficial(string sha256)
    {
        lock (_lock)
        {
            Refresh();
            return _hashes.ContainsKey(sha256);
        }
    }

    /// <summary>The repository lists a script at this path (relative to the script folder, '/' separated).</summary>
    public bool IsRepositoryPath(string relativePath)
    {
        lock (_lock)
        {
            Refresh();
            return _paths.ContainsKey(Normalize(relativePath));
        }
    }

    /// <summary>The user chose to always trust this exact version.</summary>
    public bool IsTrusted(string digest)
    {
        lock (_lock)
        {
            Refresh();
            return _trusted.Contains(digest);
        }
    }

    /// <summary>Turns the check on or off (main process).</summary>
    /// <exception cref="InvalidOperationException">The trust key cannot be used now (nothing was changed).</exception>
    public void SetCheckEnabled(bool enabled)
    {
        lock (_lock)
        {
            Refresh();
            SaveDecisions(_decisions with { CheckDisabled = !enabled });
        }
    }

    /// <summary>Always trust this version (main process).</summary>
    /// <exception cref="InvalidOperationException">The trust key cannot be used now (nothing was saved).</exception>
    public void Trust(string digest, string script)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digest);
        lock (_lock)
        {
            Refresh();
            List<TrustEntry> trusted = _decisions.Trusted.Where(t => !t.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase)).ToList();
            trusted.Add(new TrustEntry(digest, script, _time.GetUtcNow()));
            if (trusted.Count > MaxTrusted)
                trusted = trusted.OrderByDescending(t => t.At).Take(MaxTrusted).OrderBy(t => t.At).ToList();
            SaveDecisions(_decisions with { Trusted = trusted });
        }
    }

    /// <summary>Forgets every "always trust" choice (main process). The check setting is kept.</summary>
    public void ForgetTrusted()
    {
        lock (_lock)
        {
            Refresh();
            SaveDecisions(_decisions with { Trusted = [] });
        }
    }

    /// <summary>
    /// Records a verified index (the sync calls it once the repository's script list passed its checks): every listed
    /// script's SHA-256 becomes an official version. Versions from earlier syncs are kept (a file the last sync could not
    /// update is still an official version) up to <see cref="MaxOfficialVersions"/>, the oldest dropped first.
    /// </summary>
    /// <exception cref="InvalidOperationException">The trust key cannot be used now (nothing was recorded).</exception>
    public void RecordOfficial(IEnumerable<(string Path, string Sha256)> entries)
    {
        lock (_lock)
        {
            Refresh();
            int generation = _manifest.Generation + 1;
            Dictionary<string, int> hashes = new(_hashes, StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string path, string sha) in entries)
            {
                if (sha is not { Length: 64 } || !sha.All(Uri.IsHexDigit))
                    continue;
                string hash = sha.ToUpperInvariant();
                hashes[hash] = generation;
                paths[Normalize(path)] = hash;
            }
            if (hashes.Count > MaxOfficialVersions)
                hashes = hashes.OrderByDescending(h => h.Value).Take(MaxOfficialVersions).ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);
            Manifest manifest = new()
            {
                Generation = generation,
                SyncedAt = _time.GetUtcNow(),
                Paths = paths,
                Hashes = hashes,
            };
            byte[] key = _key.Get(create: true) ?? throw new InvalidOperationException("The secure key store cannot be used right now.");
            SealedFile.Write(ManifestPath, ManifestPurpose, JsonSerializer.SerializeToUtf8Bytes(manifest, s_json), key);
            ForceReload();
        }
    }

    private void SaveDecisions(Decisions decisions)
    {
        byte[] key = _key.Get(create: true) ?? throw new InvalidOperationException("The secure key store cannot be used right now.");
        SealedFile.Write(DecisionsPath, DecisionsPurpose, JsonSerializer.SerializeToUtf8Bytes(decisions, s_json), key);
        ForceReload();
    }

    private void ForceReload()
    {
        _manifestStamp = (DateTime.MinValue, -1);
        _decisionsStamp = (DateTime.MinValue, -1);
        Refresh();
    }

    // Re-reads a file when it changed on disk (another process wrote it, or this one did).
    private void Refresh()
    {
        (DateTime, long) manifestStamp = Stamp(ManifestPath);
        (DateTime, long) decisionsStamp = Stamp(DecisionsPath);
        if (manifestStamp == _manifestStamp && decisionsStamp == _decisionsStamp)
            return;
        byte[]? key = manifestStamp.Item2 < 0 && decisionsStamp.Item2 < 0 ? null : _key.Get(create: false);
        if (manifestStamp != _manifestStamp)
        {
            List<string> problems = new();
            Manifest manifest = Load<Manifest>(ManifestPath, ManifestPurpose, key, "the list of official scripts", problems) ?? new Manifest();
            _manifestProblem = problems.Count == 0 ? null : string.Join(" ", problems);
            _manifest = manifest;
            _hashes = new Dictionary<string, int>(manifest.Hashes ?? new(), StringComparer.OrdinalIgnoreCase);
            _paths = new Dictionary<string, string>(manifest.Paths ?? new(), StringComparer.OrdinalIgnoreCase);
            // A key that could not be read now is retried at the next look (stamp not taken).
            _manifestStamp = key is null && manifestStamp.Item2 >= 0 ? (DateTime.MinValue, -2) : manifestStamp;
        }
        if (decisionsStamp != _decisionsStamp)
        {
            List<string> problems = new();
            Decisions decisions = Load<Decisions>(DecisionsPath, DecisionsPurpose, key, "your script trust choices", problems) ?? new Decisions();
            _decisionsProblem = problems.Count == 0 ? null : string.Join(" ", problems);
            _decisions = decisions with { Trusted = decisions.Trusted ?? [] };
            _trusted = new HashSet<string>(_decisions.Trusted.Select(t => t.Digest), StringComparer.OrdinalIgnoreCase);
            _decisionsStamp = key is null && decisionsStamp.Item2 >= 0 ? (DateTime.MinValue, -2) : decisionsStamp;
        }
    }

    private T? Load<T>(string path, string purpose, byte[]? key, string what, List<string> problems) where T : class
    {
        if (!File.Exists(path))
            return null;
        if (key is null)
        {
            problems.Add($"The secure key store could not be read, so {what} cannot be checked right now.");
            return null;
        }
        byte[]? payload = SealedFile.Read(path, purpose, key, out SealedFile.Status status);
        if (payload is null)
        {
            if (status == SealedFile.Status.Invalid)
            {
                string problem = $"The file holding {what} failed its integrity check and was ignored.";
                problems.Add(problem);
                Warn($"Script trust: {Path.GetFileName(path)} failed its integrity check; ignored.");
            }
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(payload, s_json);
        }
        catch (JsonException)
        {
            problems.Add($"The file holding {what} could not be read and was ignored.");
            return null;
        }
    }

    private void Warn(string message)
    {
        try
        {
            _warn?.Invoke(message);
        }
        catch (Exception)
        {
        }
    }

    private static (DateTime, long) Stamp(string path)
    {
        try
        {
            FileInfo f = new(path);
            return f.Exists ? (f.LastWriteTimeUtc, f.Length) : (DateTime.MinValue, -1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (DateTime.MinValue, -1);
        }
    }

    internal static string Normalize(string relativePath) => relativePath.Replace('\\', '/').TrimStart('/');

    private sealed record Manifest
    {
        [JsonPropertyName("generation")]
        public int Generation { get; init; }

        [JsonPropertyName("syncedAt")]
        public DateTimeOffset? SyncedAt { get; init; }

        /// <summary>Relative path (as the index lists it) to the SHA-256 the last index gave it.</summary>
        [JsonPropertyName("paths")]
        public Dictionary<string, string>? Paths { get; init; }

        /// <summary>Every official SHA-256 known, with the sync generation that last listed it.</summary>
        [JsonPropertyName("hashes")]
        public Dictionary<string, int>? Hashes { get; init; }
    }

    private sealed record Decisions
    {
        [JsonPropertyName("checkDisabled")]
        public bool CheckDisabled { get; init; }

        [JsonPropertyName("trusted")]
        public List<TrustEntry> Trusted { get; init; } = [];
    }

    private sealed record TrustEntry(
        [property: JsonPropertyName("digest")] string Digest,
        [property: JsonPropertyName("script")] string Script,
        [property: JsonPropertyName("at")] DateTimeOffset At);
}
