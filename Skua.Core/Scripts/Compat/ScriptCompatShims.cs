using CommunityToolkit.Mvvm.DependencyInjection;
using Skua.Core.Interfaces;
using System.Diagnostics;
using System.Text;

namespace Skua.Core.Scripts.Compat;

/// <summary>
/// Run-time settings of the compatibility shims scripts are redirected to at compile time
/// (<see cref="ScriptMemberRedirector"/>). Process-wide; a host without redirects never reaches the shims.
/// </summary>
public static class ScriptCompatHost
{
    /// <summary>What <see cref="CompatEnvironment.MachineName"/> answers; null answers the real <see cref="Environment.MachineName"/>.</summary>
    public static Func<string>? MachineName { get; set; }

    /// <summary>Folders under which <see cref="CompatFile"/> writes whole files atomically (temporary file, then rename). Empty: never.</summary>
    public static IReadOnlyList<string> AtomicWriteRoots { get; set; } = Array.Empty<string>();

    /// <summary>Where the shims report what they did instead; null writes to Skua's script log.</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>How long a redirected append waits for another process's append (then it throws, as a sharing error would).</summary>
    public static TimeSpan AppendLockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Opens a web link; null uses Skua's <see cref="IProcessService.OpenLink"/>.</summary>
    public static Action<string>? OpenLink { get; set; }

    /// <summary>Whether a redirected whole-file write to <paramref name="path"/> is atomic (under one of <see cref="AtomicWriteRoots"/>).</summary>
    public static bool IsAtomicWrite(string path) => CompatFile.IsAtomic(path);

    internal static void Report(string message)
    {
        if (Log is { } log)
        {
            log(message);
            return;
        }
        try
        {
            Ioc.Default.GetService<ILogService>()?.ScriptLog(message);
        }
        catch (InvalidOperationException)
        {
            Trace.WriteLine(message);   // no service provider configured
        }
    }

    internal static void Open(string link)
    {
        if (OpenLink is { } open)
        {
            open(link);
            return;
        }
        try
        {
            if (Ioc.Default.GetService<IProcessService>() is { } processes)
            {
                processes.OpenLink(link);
                return;
            }
        }
        catch (InvalidOperationException)
        {
        }
        Report("Link not opened: " + link);
    }
}

/// <summary>Shim of <see cref="Environment"/> members scripts are redirected to.</summary>
public static class CompatEnvironment
{
    /// <summary>
    /// A stable name for this device (the host's <see cref="ScriptCompatHost.MachineName"/>): scripts derive shared
    /// values from it, such as the private room number an army on one machine meets in.
    /// </summary>
    public static string MachineName => ScriptCompatHost.MachineName?.Invoke() ?? Environment.MachineName;
}

/// <summary>
/// Shim of <see cref="Process"/>.Start for platforms that cannot start programs: a web link (given directly or to a
/// launcher such as <c>explorer</c>) is opened through the host; anything else is logged and skipped, returning null
/// (as Process.Start does when no new process was started).
/// </summary>
public static class CompatProcess
{
    private static readonly HashSet<string> s_launchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "explorer.exe", "xdg-open", "open", "start", "rundll32", "rundll32.exe",
    };

    public static Process Start(string fileName) => Handle(fileName, string.Empty)!;

    public static Process Start(string fileName, string arguments) => Handle(fileName, arguments)!;

    public static Process Start(string fileName, IEnumerable<string> arguments) => Handle(fileName, string.Join(' ', arguments))!;

    public static Process? Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        string arguments = startInfo.ArgumentList.Count > 0 ? string.Join(' ', startInfo.ArgumentList) : startInfo.Arguments;
        return Handle(startInfo.FileName, arguments);
    }

    private static Process? Handle(string? fileName, string? arguments)
    {
        string file = (fileName ?? string.Empty).Trim().Trim('"');
        string args = (arguments ?? string.Empty).Trim();
        if (IsWebLink(file))
        {
            ScriptCompatHost.Open(file);
            return null;
        }
        if (s_launchers.Contains(Path.GetFileName(file)) && IsWebLink(args.Trim('"')))
        {
            ScriptCompatHost.Open(args.Trim('"'));
            return null;
        }
        if (Path.GetFileName(file).Equals("Skua.Manager.exe", StringComparison.OrdinalIgnoreCase))
        {
            ScriptCompatHost.Report("The script wanted to open Skua Manager, a Windows program. Here, add army accounts in the app (Army page); nothing was started.");
            return null;
        }
        ScriptCompatHost.Report($"The script wanted to start a program ({Describe(file, args)}); programs cannot be started here, nothing was started.");
        return null;
    }

    private static bool IsWebLink(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static string Describe(string file, string args)
    {
        string text = args.Length == 0 ? file : file + " " + args;
        return text.Length > 160 ? text[..160] + "..." : text;
    }
}

/// <summary>
/// Shim of <see cref="File"/>'s whole-file writes: under <see cref="ScriptCompatHost.AtomicWriteRoots"/> the content is
/// written to a temporary file next to the target and renamed over it, so another process (an army slot polling a
/// shared log) never reads a half-written file; elsewhere it is <see cref="File"/>'s own write. Appends (everywhere)
/// write their whole content in one write under a cross-process lock, so lines of several processes never overwrite
/// each other. Same signatures and parameter names as <see cref="File"/>.
/// </summary>
public static class CompatFile
{
    public static void WriteAllText(string path, string? contents) =>
        Write(path, p => File.WriteAllText(p, contents));

    public static void WriteAllText(string path, string? contents, Encoding encoding) =>
        Write(path, p => File.WriteAllText(p, contents, encoding));

    public static void WriteAllText(string path, ReadOnlySpan<char> contents) =>
        WriteAllText(path, contents.ToString());

    public static void WriteAllText(string path, ReadOnlySpan<char> contents, Encoding encoding) =>
        WriteAllText(path, contents.ToString(), encoding);

    public static void WriteAllLines(string path, string[] contents) =>
        Write(path, p => File.WriteAllLines(p, contents));

    public static void WriteAllLines(string path, IEnumerable<string> contents) =>
        Write(path, p => File.WriteAllLines(p, contents));

    public static void WriteAllLines(string path, string[] contents, Encoding encoding) =>
        Write(path, p => File.WriteAllLines(p, contents, encoding));

    public static void WriteAllLines(string path, IEnumerable<string> contents, Encoding encoding) =>
        Write(path, p => File.WriteAllLines(p, contents, encoding));

    public static void WriteAllBytes(string path, byte[] bytes) =>
        Write(path, p => File.WriteAllBytes(p, bytes));

    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes) =>
        WriteAllBytes(path, bytes.ToArray());

    public static Task WriteAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllTextAsync(p, contents, cancellationToken));

    public static Task WriteAllTextAsync(string path, string? contents, Encoding encoding, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllTextAsync(p, contents, encoding, cancellationToken));

    public static Task WriteAllTextAsync(string path, ReadOnlyMemory<char> contents, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllTextAsync(p, contents, cancellationToken));

    public static Task WriteAllTextAsync(string path, ReadOnlyMemory<char> contents, Encoding encoding, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllTextAsync(p, contents, encoding, cancellationToken));

    public static Task WriteAllLinesAsync(string path, IEnumerable<string> contents, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllLinesAsync(p, contents, cancellationToken));

    public static Task WriteAllLinesAsync(string path, IEnumerable<string> contents, Encoding encoding, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllLinesAsync(p, contents, encoding, cancellationToken));

    public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllBytesAsync(p, bytes, cancellationToken));

    public static Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        WriteAsync(path, p => File.WriteAllBytesAsync(p, bytes, cancellationToken));

    // ---------------------------------------------------------------- appends
    // .NET on Unix appends by seeking to the end and writing (no O_APPEND), so two processes appending to one file
    // overwrite each other's lines (on Windows the second writer gets a sharing error instead). Here each append
    // writes its whole content in one write at the end of the file while holding an advisory lock on the file
    // (fcntl, other processes) and a process-wide lock (fcntl locks do not exclude threads of one process). Readers
    // take no lock and are never refused.

    private static readonly Encoding s_utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly object s_appendGate = new();


    public static void AppendAllText(string path, string? contents) =>
        Append(path, s_utf8NoBom.GetBytes(contents ?? string.Empty), null);

    public static void AppendAllText(string path, string? contents, Encoding encoding) =>
        Append(path, encoding.GetBytes(contents ?? string.Empty), encoding.GetPreamble());

    public static void AppendAllText(string path, ReadOnlySpan<char> contents) =>
        AppendAllText(path, contents.ToString());

    public static void AppendAllText(string path, ReadOnlySpan<char> contents, Encoding encoding) =>
        AppendAllText(path, contents.ToString(), encoding);

    public static void AppendAllLines(string path, IEnumerable<string> contents) =>
        AppendAllText(path, Lines(contents));

    public static void AppendAllLines(string path, IEnumerable<string> contents, Encoding encoding) =>
        AppendAllText(path, Lines(contents), encoding);

    public static void AppendAllBytes(string path, byte[] bytes) =>
        Append(path, bytes, null);

    public static void AppendAllBytes(string path, ReadOnlySpan<byte> bytes) =>
        Append(path, bytes.ToArray(), null);

    public static Task AppendAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllText(path, contents), cancellationToken);

    public static Task AppendAllTextAsync(string path, string? contents, Encoding encoding, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllText(path, contents, encoding), cancellationToken);

    public static Task AppendAllTextAsync(string path, ReadOnlyMemory<char> contents, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllText(path, contents.ToString()), cancellationToken);

    public static Task AppendAllTextAsync(string path, ReadOnlyMemory<char> contents, Encoding encoding, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllText(path, contents.ToString(), encoding), cancellationToken);

    public static Task AppendAllLinesAsync(string path, IEnumerable<string> contents, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllLines(path, contents), cancellationToken);

    public static Task AppendAllLinesAsync(string path, IEnumerable<string> contents, Encoding encoding, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllLines(path, contents, encoding), cancellationToken);

    public static Task AppendAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllBytes(path, bytes), cancellationToken);

    public static Task AppendAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        AsTask(() => AppendAllBytes(path, bytes.ToArray()), cancellationToken);

    /// <summary>
    /// A UTF-8 writer appending to <paramref name="path"/>: what is written is kept until the writer is flushed or
    /// disposed, then appended in one locked write (so a <c>using</c> block's lines land together).
    /// </summary>
    public static StreamWriter AppendText(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string full = Path.GetFullPath(path);
        if (!Directory.Exists(Path.GetDirectoryName(full)))
            throw new DirectoryNotFoundException($"Could not find a part of the path '{full}'.");
        return new StreamWriter(new LockedAppendStream(full), s_utf8NoBom);
    }

    private static string Lines(IEnumerable<string> contents)
    {
        StringBuilder sb = new();
        foreach (string line in contents)
            sb.Append(line).Append(Environment.NewLine);
        return sb.ToString();
    }

    private static Task AsTask(Action append, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        try
        {
            append();
            return Task.CompletedTask;
        }
        catch (Exception e)
        {
            return Task.FromException(e);
        }
    }

    /// <summary>Appends <paramref name="bytes"/> (after <paramref name="preamble"/> if the file is empty) in one write, under the locks.</summary>
    internal static void Append(string path, byte[] bytes, byte[]? preamble)
    {
        lock (s_appendGate)
        {
            using FileStream fs = new(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            bool locked = LockWhole(fs);
            try
            {
                long end = fs.Seek(0, SeekOrigin.End);
                if (end == 0 && preamble is { Length: > 0 })
                    bytes = [.. preamble, .. bytes];
                if (bytes.Length > 0)
                    fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: false);
            }
            finally
            {
                if (locked)
                    fs.Unlock(0, long.MaxValue);
            }
        }
    }

    private static bool LockWhole(FileStream fs)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                fs.Lock(0, long.MaxValue);
                return true;
            }
            catch (PlatformNotSupportedException)
            {
                return false;   // macOS: no record locks in .NET; the process-wide lock still applies
            }
            catch (IOException) when (waited.Elapsed < ScriptCompatHost.AppendLockTimeout)
            {
                Thread.Sleep(2);
            }
        }
    }

    /// <summary>A write-only stream that keeps what is written and appends it in one locked write at each flush.</summary>
    private sealed class LockedAppendStream(string path) : Stream
    {
        private readonly MemoryStream _pending = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => _pending.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => _pending.Write(buffer);

        public override void Flush()
        {
            if (_pending.Length == 0)
                return;
            Append(path, _pending.ToArray(), null);
            _pending.SetLength(0);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Flush();
            base.Dispose(disposing);
        }
    }

    /// <summary>Whether a write to <paramref name="path"/> is atomic (under one of the roots).</summary>
    internal static bool IsAtomic(string path)
    {
        if (ScriptCompatHost.AtomicWriteRoots.Count == 0 || string.IsNullOrEmpty(path))
            return false;
        string full = Path.GetFullPath(path);
        foreach (string root in ScriptCompatHost.AtomicWriteRoots)
        {
            if (string.IsNullOrEmpty(root))
                continue;
            string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(r, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static void Write(string path, Action<string> write)
    {
        if (!IsAtomic(path))
        {
            write(path);
            return;
        }
        string target = Target(path);
        string temp = TempFor(target);
        try
        {
            write(temp);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static async Task WriteAsync(string path, Func<string, Task> write)
    {
        if (!IsAtomic(path))
        {
            await write(path).ConfigureAwait(false);
            return;
        }
        string target = Target(path);
        string temp = TempFor(target);
        try
        {
            await write(temp).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    // A symbolic link is written through (its target replaced), never replaced by a plain file.
    private static string Target(string path)
    {
        string full = Path.GetFullPath(path);
        try
        {
            FileSystemInfo? resolved = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true);
            return resolved?.FullName ?? full;
        }
        catch (IOException)
        {
            return full;
        }
    }

    // Hidden, next to the target (same file system, so the rename is atomic) and with an extension no script lists.
    private static string TempFor(string target) =>
        Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
