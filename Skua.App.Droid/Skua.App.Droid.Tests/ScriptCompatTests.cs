using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Skua.App.Droid.Scripting;
using Skua.Core.Models;
using Skua.Core.Scripts;
using Skua.Core.Scripts.Compat;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Compiler = Skua.Core.Compiler;

namespace Skua.App.Droid.Tests;

[CollectionDefinition(nameof(ScriptCompatStatics), DisableParallelization = true)]
public sealed class ScriptCompatStatics;

/// <summary>
/// Compile-time compatibility rewrites (<see cref="DroidScriptCompat"/>, Skua.Core's <see cref="ScriptMemberRedirector"/>
/// seam): what is redirected, what is left alone, what the shims do, and that the rules are part of the cache keys.
/// </summary>
[Collection(nameof(ScriptCompatStatics))] // the shims' run-time settings are process-wide
public sealed class ScriptCompatTests : IDisposable
{
    private readonly List<string> _logged = new();
    private readonly List<string> _opened = new();

    public ScriptCompatTests()
    {
        ScriptCompatHost.Log = m =>
        {
            lock (_logged)
                _logged.Add(m);
        };
        ScriptCompatHost.OpenLink = l =>
        {
            lock (_opened)
                _opened.Add(l);
        };
        ScriptCompatHost.MachineName = () => "VS-TESTDEVICE01";
        ScriptCompatHost.AtomicWriteRoots = [];
    }

    public void Dispose()
    {
        ScriptCompatHost.Log = null;
        ScriptCompatHost.OpenLink = null;
        ScriptCompatHost.MachineName = null;
        ScriptCompatHost.AtomicWriteRoots = [];
    }

    private static ScriptReferenceSet Refs() => ScriptReferenceSet.Load(new DirectoryScriptReferenceSource(ProcessCompileService.RefsDir));

    private static Compiler NewCompiler(IScriptCompileRewriter? rewriter)
    {
        ServiceCollection services = new();
        services.AddSingleton<IScriptReferenceProvider>(Refs().Provider);
        services.AddSingleton<IScriptNamespaceProvider>(ScriptReferenceSet.Namespaces);
        if (rewriter is not null)
            services.AddSingleton(rewriter);
        return Skua.Core.AppStartup.Services.CreateCompiler(services.BuildServiceProvider());
    }

    private static object CompileAndCreate(string source, IScriptCompileRewriter? rewriter = null)
    {
        Compiler compiler = NewCompiler(rewriter ?? DroidScriptCompat.Rewriter);
        string name = "Compat" + Guid.NewGuid().ToString("N")[..8];
        object? instance = compiler.CompileClass(source, HashCode.Combine(source, name), null, name);
        Assert.False(compiler.Error, compiler.ErrorMessage);
        return instance!;
    }

    private static object? Call(object script, string method, params object?[] args) =>
        script.GetType().GetMethod(method)!.Invoke(script, args);

    /// <summary>The rewrite of one source (the semantic model of a compilation against the APK's references).</summary>
    private static (string Text, IReadOnlyList<string> Sites) Rewrite(string source)
    {
        string usings = string.Concat(ScriptReferenceSet.Namespaces.GetNamespaces().Select(n => $"using {n};\n"));
        SyntaxTree tree = CSharpSyntaxTree.ParseText(usings + source, new CSharpParseOptions(LanguageVersion.Latest));
        CSharpCompilation compilation = CSharpCompilation.Create("probe", [tree], Refs().Provider.GetReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        SyntaxTree rewritten = DroidScriptCompat.Rewriter.Rewrite(compilation, tree);
        return (rewritten.ToString()[usings.Length..], ScriptMemberRedirector.LastRewrittenSites.ToList());
    }

    [Fact]
    public void ProcessStartOpensLinksAndSkipsProgramsInsteadOfThrowing()
    {
        object script = CompileAndCreate("""
            public class Starter
            {
                public string Run()
                {
                    Process.Start("explorer", "https://discord.gg/example");
                    System.Diagnostics.Process.Start(new ProcessStartInfo("https://example.org/readme") { UseShellExecute = true });
                    Process? manager = Process.Start(Path.Combine(AppContext.BaseDirectory, "Skua.Manager.exe"));
                    Process? notepad = Process.Start("notepad.exe", "/tmp/x.txt");
                    return (manager is null) + "," + (notepad is null);
                }
            }
            """);
        Assert.Equal("True,True", Call(script, "Run"));
        Assert.Equal(new[] { "https://discord.gg/example", "https://example.org/readme" }, _opened);
        Assert.Contains(_logged, m => m.Contains("Skua Manager", StringComparison.Ordinal) && m.Contains("Army page", StringComparison.Ordinal));
        Assert.Contains(_logged, m => m.Contains("notepad.exe /tmp/x.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void MachineNameIsTheDevicesNameInEveryForm()
    {
        object script = CompileAndCreate("""
            using static System.Environment;
            public class Names
            {
                public string Run() => Environment.MachineName + "|" + System.Environment.MachineName + "|" + MachineName + "|" + nameof(Environment.MachineName);
            }
            """);
        Assert.Equal("VS-TESTDEVICE01|VS-TESTDEVICE01|VS-TESTDEVICE01|MachineName", Call(script, "Run"));
        // CoreArmyLite's room number: the same input on every slot of the device.
        object again = CompileAndCreate("public class Room { public string Id() => $\"{Environment.MachineName}_{Environment.UserName}\"; }");
        Assert.StartsWith("VS-TESTDEVICE01_", (string)Call(again, "Id")!);
    }

    [Fact]
    public void WholeFileWritesAreAtomicUnderTheRootsOnly()
    {
        string root = Sandbox.NewDir();
        string outside = Sandbox.NewDir();
        ScriptCompatHost.AtomicWriteRoots = [root];
        object script = CompileAndCreate("""
            public class Writer
            {
                public void Text(string path, string text) => File.WriteAllText(path, text);
                public void Lines(string path) => File.WriteAllLines(path, new[] { "a", "b" });
                public void Bytes(string path) => File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                public void Async(string path) => File.WriteAllTextAsync(path, "async").GetAwaiter().GetResult();
                public void Append(string path) => File.AppendAllText(path, "+");
            }
            """);

        foreach ((string dir, bool atomic) in new[] { (root, true), (outside, false) })
        {
            string file = Path.Combine(dir, "army.log");
            File.WriteAllText(file, "old content");
            using FileStream before = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Call(script, "Text", file, "new");
            // An atomic write renames a new file over the old one: a reader that had the old file open still reads it
            // whole. An in-place write truncates the file under that reader.
            using StreamReader reader = new(before);
            Assert.Equal(atomic ? "old content" : "new", reader.ReadToEnd());
            Assert.Equal("new", File.ReadAllText(file));
            Assert.Equal(atomic, ScriptCompatHost.IsAtomicWrite(file));
        }

        string lines = Path.Combine(root, "Butler", "lines.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(lines)!);
        Call(script, "Lines", lines);
        Call(script, "Bytes", lines + ".bin");
        Call(script, "Async", lines + ".async");
        Call(script, "Append", lines);
        Assert.Equal("a\nb\n+", File.ReadAllText(lines).Replace("\r\n", "\n"));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(lines + ".bin"));
        Assert.Equal("async", File.ReadAllText(lines + ".async"));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));

        // A symbolic link is written through, never replaced by a plain file (slots share files this way).
        string shared = Path.Combine(outside, "shared.txt");
        File.WriteAllText(shared, "x");
        string link = Path.Combine(root, "link.txt");
        File.CreateSymbolicLink(link, shared);
        Call(script, "Text", link, "through");
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal("through", File.ReadAllText(shared));
    }

    [Fact]
    public void WhatIsLeftAlone()
    {
        (string text, IReadOnlyList<string> sites) = Rewrite("""
            public class Process { public static Process Start(string s) => new(); }
            public class Kept
            {
                public void Run(System.Diagnostics.Process p, string path)
                {
                    bool w = OperatingSystem.IsWindowsVersionAtLeast(10);   // CoreBots' updater gate: must stay "not Windows"
                    bool r = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);
                    p.Start();                                              // instance
                    Process.Start("own type");                              // the script's own Process
                    Action<string, string?> group = File.WriteAllText;      // method group
                    File.ReadAllText(path);                                 // not mirrored
                    File.WriteAllText(path, "y");                           // redirected
                    using StreamWriter s = File.AppendText(path);           // redirected
                }
            }
            """);
        Assert.Equal(new[] { "System.IO.File.WriteAllText", "System.IO.File.AppendText" }, sites);
        Assert.Contains("File.ReadAllText(path)", text);
        Assert.Contains("global::Skua.Core.Scripts.Compat.CompatFile.AppendText(path)", text);
        Assert.Contains("OperatingSystem.IsWindowsVersionAtLeast(10)", text);
        Assert.Contains("p.Start();", text);
        Assert.Contains("Process.Start(\"own type\")", text);
        Assert.Contains("= File.WriteAllText;", text);
        Assert.Contains("global::Skua.Core.Scripts.Compat.CompatFile.WriteAllText(path, \"y\")", text);
    }

    [Fact]
    public void RewritesKeepLineNumbersOfCompileErrors()
    {
        const string source = "public class Broken\n{\n    public void Run() { Process.Start(\"cmd\"); }\n    public void Bad() { int x = \"no\"; }\n}";
        string Error(IScriptCompileRewriter? rewriter)
        {
            Compiler compiler = NewCompiler(rewriter);
            compiler.CompileClass(source, HashCode.Combine(source, rewriter, Guid.NewGuid()), null, "Broken" + Guid.NewGuid().ToString("N")[..6]);
            Assert.True(compiler.Error);
            return compiler.ErrorMessage!;
        }
        string plain = Error(null);
        Assert.Contains("CS0029", plain);
        Assert.Equal(plain[..plain.IndexOf(':')], Error(DroidScriptCompat.Rewriter)[..plain.IndexOf(':')]);
    }

    [Fact]
    public void EveryShimMemberMirrorsTheFrameworkExactly()
    {
        foreach (ScriptRedirect r in DroidScriptCompat.Redirects)
        {
            Type source = typeof(object).Assembly.GetType(r.Source) ?? typeof(System.Diagnostics.Process).Assembly.GetType(r.Source, throwOnError: true)!;
            foreach (MethodInfo m in r.Shim.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName))
            {
                Type[] parameters = m.GetParameters().Select(p => p.ParameterType).ToArray();
                MethodInfo? original = source.GetMethod(m.Name, BindingFlags.Public | BindingFlags.Static, parameters);
                Assert.True(original is not null && original.ReturnType == m.ReturnType, $"{r.Shim.Name}.{m} has no counterpart in {r.Source}");
                Assert.Equal(original!.GetParameters().Select(p => p.Name), m.GetParameters().Select(p => p.Name));
            }
            foreach (PropertyInfo p in r.Shim.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Assert.Equal(source.GetProperty(p.Name, BindingFlags.Public | BindingFlags.Static)?.PropertyType, p.PropertyType);
        }
    }

    [Fact]
    public void TheRulesIdentifyThemselves()
    {
        ScriptMemberRedirector same = new(DroidScriptCompat.Redirects);
        ScriptMemberRedirector fewer = new(DroidScriptCompat.Redirects.Take(2));
        Assert.Equal(DroidScriptCompat.Rewriter.Identity, same.Identity);
        Assert.NotEqual(DroidScriptCompat.Rewriter.Identity, fewer.Identity);
        Assert.Contains("CompatFile", DroidScriptCompat.Rewriter.Description);
        Assert.Contains("WriteAllText", DroidScriptCompat.Rewriter.Description);
    }

    [Fact]
    public void TheDesktopRegistersNoRewriterAndKeepsItsCacheKeys()
    {
        Assert.Null(NewCompiler(null).Rewriter);
        Assert.Same(DroidScriptCompat.Rewriter, NewCompiler(DroidScriptCompat.Rewriter).Rewriter);

        // The key formula without a rewriter is the one Skua always used (SHA-256 of the source, then path + write
        // time of each include); a rewriter salts it, and other rules salt it differently.
        string include = Path.Combine(Sandbox.NewDir(), "Inc.cs");
        File.WriteAllText(include, "public class Inc { }");
        List<string> includes = [include];
        using MemoryStream ms = new();
        ms.Write(SHA256.HashData(Encoding.UTF8.GetBytes("public class A { }")));
        ms.Write(Encoding.UTF8.GetBytes(include));
        ms.Write(BitConverter.GetBytes(File.GetLastWriteTimeUtc(include).Ticks));
        int classic = BitConverter.ToInt32(SHA256.HashData(ms.ToArray()), 0);
        Assert.Null(ScriptManager.RewriterSalt(null));
        Assert.Equal(classic, ScriptManager.ComputeCacheHash("public class A { }", includes));
        int android = ScriptManager.ComputeCacheHash("public class A { }", includes, ScriptManager.RewriterSalt(DroidScriptCompat.Rewriter));
        int other = ScriptManager.ComputeCacheHash("public class A { }", includes, ScriptManager.RewriterSalt(new ScriptMemberRedirector(DroidScriptCompat.Redirects.Take(1))));
        Assert.NotEqual(classic, android);
        Assert.NotEqual(android, other);
    }

    /// <summary>The compiler process compiles with the rules: the script's and its include's cache files carry the salted keys.</summary>
    [Fact]
    public async Task TheCompilerProcessCachesUnderTheRewritersKeys()
    {
        string folder = Path.Combine(ClientFileSources.SkuaScriptsDIR, "DroidCompat", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        string tag = Guid.NewGuid().ToString("N")[..8];
        string include = Path.Combine(folder, $"CompatInc{tag}.cs");
        string includeSource = $"public class CompatInc{tag} {{ public static string Where() => Environment.MachineName; }}";
        await File.WriteAllTextAsync(include, includeSource);
        string script = Path.Combine(folder, $"CompatMain{tag}.cs");
        string scriptBody = $"public class CompatMain{tag} {{ public string Run() => CompatInc{tag}.Where(); }}";
        await File.WriteAllTextAsync(script, $"//cs_include {include}\n{scriptBody}");

        ScriptReferenceSet refs = Refs();
        CompileResponse answer = await new ProcessCompileService(Path.GetDirectoryName(ClientFileSources.SkuaDIR)!, ProcessCompileService.RefsDir)
            .CompileAsync(new CompileRequest("compat", script, refs.Identity), CancellationToken.None);
        Assert.True(answer.Outcome == CompileOutcome.Compiled, answer.Message);

        byte[] salt = ScriptManager.RewriterSalt(DroidScriptCompat.Rewriter)!;
        string cache = Path.Combine(ClientFileSources.SkuaScriptsDIR, "Cached-Scripts");
        int includeKey = BitConverter.ToInt32(SHA256.HashData([.. Encoding.UTF8.GetBytes(includeSource), .. salt]), 0);
        int includeKeyUnsalted = BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(includeSource)), 0);
        Assert.True(File.Exists(Path.Combine(cache, $"{includeKey}-CompatInc{tag}.dll")), string.Join(", ", Directory.EnumerateFiles(cache, $"*{tag}*")));
        Assert.False(File.Exists(Path.Combine(cache, $"{includeKeyUnsalted}-CompatInc{tag}.dll")));
        int scriptKey = ScriptManager.ComputeCacheHash(scriptBody, [include], salt);
        Assert.True(File.Exists(Path.Combine(cache, $"{scriptKey}-CompatMain{tag}.dll")), string.Join(", ", Directory.EnumerateFiles(cache, $"*{tag}*")));

        // The include's image calls the shim: a content-addressed store sees a different image than the unrewritten one.
        byte[] image = await File.ReadAllBytesAsync(Path.Combine(cache, $"{includeKey}-CompatInc{tag}.dll"));
        Assert.Contains("CompatEnvironment", Encoding.UTF8.GetString(image));
    }

    /// <summary>
    /// Six processes append 2000 lines each to one file through the append shim (AppendAllText, AppendAllLines and
    /// AppendText in turn, as CoreArmyLite's logs and CoreBots do): every line arrives whole, exactly once. With .NET's
    /// own appends on Unix (seek to the end, then write) processes overwrite each other's lines.
    /// </summary>
    [Fact]
    public async Task AppendsOfSeveralProcessesNeverOverwriteEachOther()
    {
        const int processes = 6;
        const int lines = 2000;
        string file = Path.Combine(Sandbox.NewDir(), "army-sync.log");
        await Task.WhenAll(Enumerable.Range(0, processes).Select(p => RunAppender(file, lines, $"p{p}", "shim")));
        string[] got = File.ReadAllLines(file);
        Assert.Equal(processes * lines, got.Length);
        Regex shape = new(@"^p\d \d{6} x{40}$");
        Assert.All(got, l => Assert.Matches(shape, l));
        Assert.Equal(processes * lines, got.Distinct(StringComparer.Ordinal).Count());

        // The same in-process (light army sessions share one process): threads too.
        string inProcess = Path.Combine(Sandbox.NewDir(), "threads.log");
        Parallel.For(0, 8, t =>
        {
            for (int i = 0; i < 500; i++)
                CompatFile.AppendAllText(inProcess, $"t{t} {i:D6}\n");
        });
        Assert.Equal(4000, File.ReadAllLines(inProcess).Distinct(StringComparer.Ordinal).Count());
    }

    private static async Task RunAppender(string file, int lines, string tag, string mode)
    {
        System.Diagnostics.ProcessStartInfo psi = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false, RedirectStandardError = true };
        foreach (string a in new[] { Path.Combine(AppContext.BaseDirectory, "Skua.App.Droid.CompilerHost.dll"), "--append", file, lines.ToString(System.Globalization.CultureInfo.InvariantCulture), tag, mode })
            psi.ArgumentList.Add(a);
        using System.Diagnostics.Process child = System.Diagnostics.Process.Start(psi)!;
        string errors = await child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.True(child.ExitCode == 0, errors);
    }

    [Fact]
    public async Task TheDevicesMachineNameIsCreatedOnceAndShared()
    {
        string file = Path.Combine(Sandbox.NewDir(), "droid", DroidScriptCompat.MachineNameFileName);
        string?[] names = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => DroidScriptCompat.LoadMachineName(file))));
        Assert.All(names, n => Assert.Equal(names[0], n));
        Assert.Matches("^VS-[0-9A-F]{12}$", names[0]!);
        Assert.Equal(names[0], DroidScriptCompat.LoadMachineName(file));
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(file)!));

        DroidScriptCompat.ConfigureRuntime(file, _logged.Add);
        Assert.Equal(names[0], CompatEnvironment.MachineName);
        Assert.Equal(new[] { ClientFileSources.SkuaOptionsDIR, DroidScriptCompat.LegacySkuaDir }, ScriptCompatHost.AtomicWriteRoots);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(ClientFileSources.SkuaDIR)!, "Skua"), DroidScriptCompat.LegacySkuaDir);
    }
}
