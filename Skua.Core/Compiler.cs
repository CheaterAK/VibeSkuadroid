using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Skua.Core.Models;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using Westwind.Scripting;

namespace Skua.Core;

/// <summary>
/// "Slightly" modified compiler based on Westwind.Scripting (https://github.com/RickStrahl/Westwind.Scripting)
/// </summary>
public class Compiler : CSharpScriptExecution
{
    private const int _maxCachedAssemblies = 1024;
    private static readonly string _cacheDirectory = Path.Combine(ClientFileSources.SkuaScriptsDIR, "Cached-Scripts");
    private static readonly TimeSpan _cacheExpiration = TimeSpan.FromDays(7);
    private static readonly TimeSpan _cleanupThrottle = TimeSpan.FromMinutes(5);
    private static DateTime _lastCleanupTime = DateTime.MinValue;
    private static readonly object _cleanupLock = new();
    private static readonly CSharpCompilationOptions _compilationOptions = new(
        OutputKind.DynamicallyLinkedLibrary,
        optimizationLevel: OptimizationLevel.Release,
        concurrentBuild: true,
        deterministic: true,
        reportSuppressedDiagnostics: false);
    private static readonly CSharpParseOptions _parseOptions = new(
        LanguageVersion.Latest,
        DocumentationMode.None);
    private readonly object _namespaceCacheLock = new();
    private string? _cachedNamespacePrefix = null;
    private int _lastNamespaceHash = 0;

    private static readonly ConcurrentDictionary<int, string> _compiledRegistry = new();
    private static readonly ConcurrentDictionary<string, Assembly> _loadedAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private static long _compilations;

    /// <summary>Roslyn compilations emitted by this process so far (a cache hit emits none).</summary>
    public static long Compilations => Interlocked.Read(ref _compilations);

    /// <summary>
    /// Rewrites each tree before it is emitted (null: compiled as written). Set from the host's registered
    /// <see cref="Scripts.IScriptCompileRewriter"/> (see AppStartup.Services.CreateCompiler).
    /// </summary>
    public Scripts.IScriptCompileRewriter? Rewriter { get; set; }

    private CSharpCompilation ApplyRewriter(CSharpCompilation compilation, SyntaxTree tree)
    {
        if (Rewriter is null)
            return compilation;
        SyntaxTree rewritten;
        try
        {
            rewritten = Rewriter.Rewrite(compilation, tree);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A rewriter bug must not stop scripts from compiling: compile the source as written.
            System.Diagnostics.Trace.WriteLine($"Script rewriter failed ({e.GetType().Name}: {e.Message}); compiling unchanged.");
            return compilation;
        }
        return ReferenceEquals(rewritten, tree) ? compilation : compilation.ReplaceSyntaxTree(tree, rewritten);
    }

    public static bool FastVerifyAssembly(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;

        try
        {
            AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsCompiled(int hash) => _compiledRegistry.ContainsKey(hash) || TryLoadFromDiskCache(hash, null) != null;

    public static bool IsLoaded(string assemblyPath) => _loadedAssemblies.ContainsKey(assemblyPath);

    public static void RegisterCompiled(int hash, string cachePath)
    {
        _compiledRegistry[hash] = cachePath;
    }

    public static void RegisterLoaded(string assemblyPath, Assembly assembly)
    {
        _loadedAssemblies[assemblyPath] = assembly;
    }

    public static void ClearSessionRegistries()
    {
        _loadedAssemblies.Clear();
    }

    /// <summary>
    /// This method compiles a class and hands back a
    /// dynamic reference to that class that you can
    /// call members on.
    ///
    /// Must have include parameterless ctor()
    /// </summary>
    /// <param name="code">Fully self-contained C# class</param>
    /// <param name="cacheHash">Optional hash for disk cache lookup</param>
    /// <param name="loadContext">Optional AssemblyLoadContext for loading the assembly</param>
    /// <param name="scriptName">Optional script name for cache file naming</param>
    /// <returns>Instance of that class or null</returns>
    [RequiresUnreferencedCode("This method may require code that cannot be statically analyzed for trimming. Use with caution.")]
    public new dynamic? CompileClass(string code, int? cacheHash = null, ScriptLoadContext? loadContext = null, string? scriptName = null)
    {
        Type? type = CompileClassToType(code, cacheHash, loadContext, scriptName);
        if (type == null)
            return null;

        GeneratedClassName = type.Name;
        GeneratedNamespace = type.Namespace;

        return CreateInstance();
    }

    /// <summary>
    /// This method compiles a class and hands back a
    /// dynamic reference to that class that you can
    /// call members on.
    /// </summary>
    /// <param name="code">Fully self-contained C# class</param>
    /// <param name="cacheHash">Optional hash for disk cache lookup</param>
    /// <param name="loadContext">Optional AssemblyLoadContext for loading the assembly</param>
    /// <param name="scriptName">Optional script name for cache file naming</param>
    /// <returns>Instance of that class or null</returns>
    [RequiresUnreferencedCode("This method may require code that cannot be statically analyzed for trimming. Use with caution.")]
    public new Type? CompileClassToType(string code, int? cacheHash = null, ScriptLoadContext? loadContext = null, string? scriptName = null)
    {
        int hash = cacheHash ?? code.GetHashCode();

        if (loadContext != null || !CachedAssemblies.ContainsKey(hash))
        {
            string? cachedAssemblyPath = TryLoadFromDiskCache(hash, scriptName);

            if (cachedAssemblyPath != null)
            {
                try
                {
                    if (loadContext != null)
                    {
                        Assembly = loadContext.LoadScriptAssembly(cachedAssemblyPath);
                    }
                    else
                    {
                        Assembly = Assembly.LoadFrom(cachedAssemblyPath);
                    }
                    RegisterCompiled(hash, cachedAssemblyPath);
                    RegisterLoaded(cachedAssemblyPath, Assembly);
                }
                catch
                {
                    try
                    {
                        File.Delete(cachedAssemblyPath);
                    }
                    catch
                    {
                    }
                    cachedAssemblyPath = null;
                }
            }

            if (cachedAssemblyPath == null)
            {
                code = PrependNamespaces(code);
                GeneratedClassCode = code;
                string diskCachePath = GetDiskCachePath(hash, scriptName);

                if (!CompileOrWaitForAssembly(code, diskCachePath, loadContext))
                    return null;

                RegisterCompiled(hash, diskCachePath);
                RegisterLoaded(diskCachePath, Assembly);
            }

            if (loadContext == null)
            {
                lock (CachedAssemblies)
                {
                    if (CachedAssemblies.Count >= _maxCachedAssemblies)
                    {
                        int oldestKey = CachedAssemblies.Keys.Min();
                        CachedAssemblies.TryRemove(oldestKey, out _);
                    }

                    CachedAssemblies[hash] = Assembly;
                }
            }
        }
        else
        {
            Assembly = CachedAssemblies[hash];
        }

        Type? firstType = Assembly.ExportedTypes.FirstOrDefault();
        if (firstType == null)
            throw new InvalidOperationException($"Assembly '{Assembly.FullName}' contains no exported types.");
        return firstType;
    }

    /// <summary>
    /// <para>
    /// Compiles a class and creates an assembly from the compiled class.</para>
    /// <para>
    /// Assembly is stored on the `.Assembly` property. Use `noLoad()`
    /// to bypass loading of the assembly
    /// </para>
    /// <para>Must include parameterless ctor()</para>
    /// </summary>
    /// <param name="source">Source code</param>
    /// <param name="noLoad">if set doesn't load the assembly (useful only when OutputAssembly is set)</param>
    /// <returns></returns>
    [RequiresUnreferencedCode("This method may require code that cannot be statically analyzed for trimming. Use with caution.")]
    public new bool CompileAssembly(string source, bool noLoad = false)
    {
        ClearErrors();
        string sourceWithNamespaces = PrependNamespaces(source);

        SyntaxTree tree = CSharpSyntaxTree.ParseText(sourceWithNamespaces.Trim(), _parseOptions);

        Interlocked.Increment(ref _compilations);
        CSharpCompilation compilation = CSharpCompilation.Create(GeneratedClassName + ".cs")
            .WithOptions(_compilationOptions)
            .WithReferences(References)
            .AddSyntaxTrees(tree);
        compilation = ApplyRewriter(compilation, tree);

        if (SaveGeneratedCode)
            GeneratedClassCode = sourceWithNamespaces;

        bool isFileAssembly = false;
        Stream? codeStream = null;
        if (string.IsNullOrEmpty(OutputAssembly))
        {
            codeStream = new MemoryStream();
        }
        else
        {
            codeStream = new FileStream(OutputAssembly, FileMode.Create, FileAccess.Write);
            isFileAssembly = true;
        }

        using (codeStream)
        {
            EmitResult? compilationResult = null;
            if (CompileWithDebug)
            {
                const DebugInformationFormat debugOptions = DebugInformationFormat.Embedded;
                compilationResult = compilation.Emit(codeStream, options: new EmitOptions(debugInformationFormat: debugOptions));
            }
            else
            {
                compilationResult = compilation.Emit(codeStream);
            }

            if (!compilationResult.Success)
            {
                StringBuilder sb = new();
                foreach (Diagnostic diag in
                    compilationResult.Diagnostics
                        .Where(diagnostic => diagnostic.IsWarningAsError || diagnostic.Severity == DiagnosticSeverity.Error))
                {
                    sb.AppendLine(diag.ToString());
                }

                ErrorType = ExecutionErrorTypes.Compilation;
                ErrorMessage = sb.ToString();
                SetErrors(new ApplicationException(ErrorMessage));
                return false;
            }

            if (!noLoad)
            {
                Assembly = !isFileAssembly ? Assembly.Load(((MemoryStream)codeStream).ToArray()) : Assembly.LoadFrom(OutputAssembly);
            }
        }

        return true;
    }

    private void ClearErrors()
    {
        LastException = null;
        Error = false;
        ErrorMessage = null;
        ErrorType = ExecutionErrorTypes.None;
    }

    private void SetErrors(Exception ex)
    {
        Error = true;
        LastException = ex.GetBaseException();
        ErrorMessage = LastException.Message;

        if (ThrowExceptions)
            throw LastException;
    }

    private string PrependNamespaces(string source)
    {
        if (Namespaces == null || Namespaces.Count == 0)
            return source;

        int currentHash = Namespaces.Count > 0 ? string.Join(";", Namespaces).GetHashCode() : 0;

        lock (_namespaceCacheLock)
        {
            if (_cachedNamespacePrefix == null || _lastNamespaceHash != currentHash)
            {
                StringBuilder sb = new(Namespaces.Count * 40);
                foreach (string ns in Namespaces)
                {
                    sb.Append("using ");
                    sb.Append(ns);
                    sb.AppendLine(";");
                }
                sb.AppendLine();
                _cachedNamespacePrefix = sb.ToString();
                _lastNamespaceHash = currentHash;
            }

            return _cachedNamespacePrefix + source;
        }
    }

    /// <summary>
    /// Clears the cached assemblies to free memory
    /// </summary>
    public static void ClearAssemblyCache()
    {
        CachedAssemblies?.Clear();
    }

    private static string? TryLoadFromDiskCache(int hash, string? scriptName = null)
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
                return null;

            TryRunCleanup();

            string fileName = string.IsNullOrEmpty(scriptName) ? $"{hash}.dll" : $"{hash}-{scriptName}.dll";
            string cachedPath = Path.Combine(_cacheDirectory, fileName);

            if (File.Exists(cachedPath))
            {
                if (FastVerifyAssembly(cachedPath))
                {
                    return cachedPath;
                }
                else
                {
                    try
                    {
                        File.Delete(cachedPath);
                    }
                    catch
                    {
                    }
                    return null;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string GetDiskCachePath(int hash, string? scriptName = null)
    {
        if (!Directory.Exists(_cacheDirectory))
            Directory.CreateDirectory(_cacheDirectory);

        if (!string.IsNullOrEmpty(scriptName))
        {
            DeleteOldVersions(scriptName, hash);
        }

        string fileName = string.IsNullOrEmpty(scriptName) ? $"{hash}.dll" : $"{hash}-{scriptName}.dll";
        return Path.Combine(_cacheDirectory, fileName);
    }

    private bool CompileOrWaitForAssembly(string source, string outputPath, ScriptLoadContext? loadContext)
    {
        string mutexName = $"Global\\Skua_Compile_{Path.GetFileName(outputPath).Replace(".dll", "").Replace("-", "_")}";
        Mutex? compilationMutex = null;

        try
        {
            compilationMutex = new Mutex(false, mutexName);

            if (!compilationMutex.WaitOne(TimeSpan.FromMinutes(2)))
            {
                ErrorType = ExecutionErrorTypes.Compilation;
                ErrorMessage = "Timeout waiting for script compilation to complete.";
                SetErrors(new ApplicationException(ErrorMessage));
                return false;
            }

            try
            {
                if (File.Exists(outputPath))
                {
                    if (FastVerifyAssembly(outputPath))
                    {
                        if (loadContext != null)
                        {
                            Assembly = loadContext.LoadScriptAssembly(outputPath);
                        }
                        else
                        {
                            Assembly = Assembly.LoadFrom(outputPath);
                        }
                        return true;
                    }
                    else
                    {
                        try
                        {
                            File.Delete(outputPath);
                        }
                        catch
                        {
                        }
                    }
                }

                if (!CompileAssemblyToDisk(source, outputPath))
                    return false;

                if (loadContext != null)
                {
                    Assembly = loadContext.LoadScriptAssembly(outputPath);
                }
                else
                {
                    Assembly = Assembly.LoadFrom(outputPath);
                }
                return true;
            }
            finally
            {
                compilationMutex.ReleaseMutex();
            }
        }
        catch (AbandonedMutexException)
        {
            if (File.Exists(outputPath))
            {
                if (FastVerifyAssembly(outputPath))
                {
                    if (loadContext != null)
                    {
                        Assembly = loadContext.LoadScriptAssembly(outputPath);
                    }
                    else
                    {
                        Assembly = Assembly.LoadFrom(outputPath);
                    }
                    return true;
                }
            }

            ErrorType = ExecutionErrorTypes.Compilation;
            ErrorMessage = "Compilation was abandoned by another process.";
            SetErrors(new ApplicationException(ErrorMessage));
            return false;
        }
        finally
        {
            compilationMutex?.Dispose();
        }
    }

    private bool CompileAssemblyToDisk(string source, string outputPath)
    {
        ClearErrors();

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source.Trim(), _parseOptions);

        string fileName = Path.GetFileNameWithoutExtension(outputPath);
        int lastDash = fileName.LastIndexOf('-');
        string assemblyName = lastDash > 0 ? fileName[(lastDash + 1)..] : fileName;

        CSharpCompilation compilation = CSharpCompilation.Create(assemblyName)
            .WithOptions(_compilationOptions)
            .WithReferences(References)
            .AddSyntaxTrees(tree);
        compilation = ApplyRewriter(compilation, tree);

        if (SaveGeneratedCode)
            GeneratedClassCode = source;

        Interlocked.Increment(ref _compilations);
        // Emitted next to the cache file and renamed over it when complete: a process that dies while emitting (or a
        // concurrent reader in another process) never sees a partial assembly under a cache name.
        string partialPath = $"{outputPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.partial";
        EmitResult? compilationResult = null;
        try
        {
            using (FileStream codeStream = new(partialPath, FileMode.CreateNew, FileAccess.Write))
            {
                if (CompileWithDebug)
                {
                    const DebugInformationFormat debugOptions = DebugInformationFormat.Embedded;
                    compilationResult = compilation.Emit(codeStream, options: new EmitOptions(debugInformationFormat: debugOptions));
                }
                else
                {
                    compilationResult = compilation.Emit(codeStream);
                }
            }
            if (compilationResult.Success)
                File.Move(partialPath, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(partialPath))
            {
                try
                {
                    File.Delete(partialPath);
                }
                catch
                {
                }
            }
        }

        if (!compilationResult.Success)
        {
            StringBuilder sb = new();
            foreach (Diagnostic diag in
                compilationResult.Diagnostics
                    .Where(diagnostic => diagnostic.IsWarningAsError || diagnostic.Severity == DiagnosticSeverity.Error))
            {
                sb.AppendLine(diag.ToString());
            }

            ErrorType = ExecutionErrorTypes.Compilation;
            ErrorMessage = sb.ToString();
            SetErrors(new ApplicationException(ErrorMessage));
            return false;
        }

        return true;
    }

    private static void TryRunCleanup()
    {
        lock (_cleanupLock)
        {
            if ((DateTime.Now - _lastCleanupTime) < _cleanupThrottle)
                return;

            Task.Run(() => CleanupOldCachedAssemblies());
            _lastCleanupTime = DateTime.Now;
        }
    }

    private static void CleanupOldCachedAssemblies()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
                return;

            // Emits interrupted by a process that died (see CompileAssemblyToDisk).
            foreach (string partial in Directory.GetFiles(_cacheDirectory, "*.partial"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(partial) > TimeSpan.FromHours(1))
                        File.Delete(partial);
                }
                catch
                {
                }
            }

            string[] filePaths = Directory.GetFiles(_cacheDirectory, "*.dll");
            FileInfo[] files = new FileInfo[filePaths.Length];

            for (int i = 0; i < filePaths.Length; i++)
            {
                files[i] = new FileInfo(filePaths[i]);
            }

            DateTime now = DateTime.Now;
            HashSet<FileInfo> filesToDelete = [];

            foreach (FileInfo file in files)
            {
                string scriptName = GetScriptNameFromCacheFile(file.Name);
                if (scriptName.Contains("Core", StringComparison.OrdinalIgnoreCase))
                    continue;

                TimeSpan age = now - file.LastWriteTimeUtc;
                if (age > _cacheExpiration)
                {
                    filesToDelete.Add(file);
                }
            }

            Dictionary<string, List<FileInfo>> scriptGroups = new();
            foreach (FileInfo file in files)
            {
                if (filesToDelete.Contains(file))
                    continue;

                string scriptName = GetScriptNameFromCacheFile(file.Name);
                if (!scriptGroups.ContainsKey(scriptName))
                {
                    scriptGroups[scriptName] = [];
                }
                scriptGroups[scriptName].Add(file);
            }

            foreach (KeyValuePair<string, List<FileInfo>> kvp in scriptGroups)
            {
                if (kvp.Value.Count > 1)
                {
                    FileInfo newest = kvp.Value.MaxBy(f => f.LastWriteTimeUtc)!;
                    foreach (FileInfo file in kvp.Value)
                    {
                        if (file != newest)
                            filesToDelete.Add(file);
                    }
                }
            }

            if (files.Length - filesToDelete.Count >= _maxCachedAssemblies)
            {
                List<FileInfo> remaining = [.. files.Except(filesToDelete)
                    .Where(f => !GetScriptNameFromCacheFile(f.Name).Contains("Core", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f.LastWriteTimeUtc)];
                int toRemove = remaining.Count - _maxCachedAssemblies + 1;

                for (int i = 0; i < toRemove && i < remaining.Count; i++)
                {
                    filesToDelete.Add(remaining[i]);
                }
            }

            foreach (FileInfo file in filesToDelete)
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                    /* ignored */
                }
            }
        }
        catch
        {
        }
    }

    private static string GetScriptNameFromCacheFile(string fileName)
    {
        ReadOnlySpan<char> nameWithoutExt = Path.GetFileNameWithoutExtension(fileName.AsSpan());
        int lastDashIndex = nameWithoutExt.LastIndexOf('-');

        return lastDashIndex <= 0 ? string.Empty : new string(nameWithoutExt[(lastDashIndex + 1)..]);
    }

    private static void DeleteOldVersions(string scriptName, int currentHash)
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
                return;

            foreach (string file in Directory.GetFiles(_cacheDirectory, $"*-{scriptName}.dll"))
            {
                string fileName = Path.GetFileName(file);
                string cachedScriptName = GetScriptNameFromCacheFile(fileName);

                if (cachedScriptName != scriptName)
                    continue;

                ReadOnlySpan<char> fileNameWithoutExt = Path.GetFileNameWithoutExtension(fileName.AsSpan());
                int dashIndex = fileNameWithoutExt.LastIndexOf('-');

                if (dashIndex > 0 && int.TryParse(fileNameWithoutExt[..dashIndex], out int fileHash) && fileHash != currentHash)
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // Locked files will be cleaned up by background throttle cleanup
                    }
                }
            }
        }
        catch
        {
        }
    }
}
