using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Skua.App.Droid.Scripting;
using Skua.Core.Headless;
using Skua.Core.Headless.Client;
using Skua.Core.Headless.Flash;
using Skua.Core.Headless.Net;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Scripts.Compat;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Skua.App.Droid.Tests;

/// <summary>
/// Opt-in audit of a checkout of github.com/auqw/Scripts against the app (network free; clone the repository yourself,
/// outside this repo). Runs only when SKUA_SCRIPT_AUDIT_REPO names the checkout and SKUA_SCRIPT_AUDIT_OUT a report
/// file (markdown; a .json with the raw results is written next to it). Run it alone, with TMPDIR somewhere disposable.
/// </summary>
/// <remarks>
/// <para><b>Compile</b>: every script of the repository's scripts.json, through <see cref="ScriptCompileWorker"/> (the
/// <c>:compiler</c> process's own code: the APK's reference images, the desktop usings, version 1.8.5.0, Skua.Core's
/// ScriptManager with its include handling and cache), failures grouped by cause.
/// SKUA_SCRIPT_AUDIT_REWRITE=0 compiles without the app's compile-time rewrites (the "before" numbers).
/// SKUA_SCRIPT_AUDIT_COMPILE=0 skips compiling (static scan only). SKUA_SCRIPT_AUDIT_LIMIT=N audits the first N.</para>
/// <para><b>Static scan</b> (Roslyn's semantic model of each file with its includes, against the same references):
/// Windows-only or unsupported APIs (Process, Environment.MachineName, OS checks, the registry, WinForms types,
/// P/Invoke, ...), what the app's rewriter redirects, and every Flash call (IFlashUtil Call, GetGameObject,
/// SetGameObject, CallGameFunction, ...) with its constant path, classified by asking a logged-in
/// <see cref="HeadlessFlashUtil"/> (on the fake server) and reading its <see cref="FlashGapLog"/>. Counts are per
/// script, through its includes: a gap in CoreBots counts for every script including CoreBots.</para>
/// <para>SKUA_SCRIPT_AUDIT_BASELINE: the .json of an earlier run, compared in the report.</para>
/// </remarks>
public class ScriptAuditTests
{
    [Fact]
    public async Task AuditTheCommunityRepository()
    {
        string? repo = Environment.GetEnvironmentVariable("SKUA_SCRIPT_AUDIT_REPO");
        string? output = Environment.GetEnvironmentVariable("SKUA_SCRIPT_AUDIT_OUT");
        if (string.IsNullOrEmpty(repo) || string.IsNullOrEmpty(output))
            return;
        ScriptAudit audit = new(repo)
        {
            Rewrite = Environment.GetEnvironmentVariable("SKUA_SCRIPT_AUDIT_REWRITE") != "0",
            CompileScripts = Environment.GetEnvironmentVariable("SKUA_SCRIPT_AUDIT_COMPILE") != "0",
            Limit = int.TryParse(Environment.GetEnvironmentVariable("SKUA_SCRIPT_AUDIT_LIMIT"), out int n) ? n : int.MaxValue,
            Baseline = Environment.GetEnvironmentVariable("SKUA_SCRIPT_AUDIT_BASELINE"),
        };
        await audit.RunAsync(output);
    }
}

internal sealed class ScriptAudit
{
    private readonly string _repo;
    private readonly ScriptReferenceSet _refs = ScriptReferenceSet.Load(new DirectoryScriptReferenceSource(ProcessCompileService.RefsDir));
    private readonly ConcurrentDictionary<string, SyntaxTree> _trees = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _includes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileScan> _scans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompileResult> _compiles = new(StringComparer.Ordinal);
    private string _root = string.Empty;
    private List<string> _scripts = new();

    public ScriptAudit(string repo)
    {
        _repo = Path.GetFullPath(repo);
    }

    public bool Rewrite { get; init; } = true;

    public bool CompileScripts { get; init; } = true;

    public int Limit { get; init; } = int.MaxValue;

    public string? Baseline { get; init; }

    private sealed record CompileResult(string Outcome, string? Message, double Seconds);

    /// <summary>What one file does itself (its includes are scanned as their own files).</summary>
    private sealed class FileScan
    {
        public List<(string Category, string Api, int Line)> Platform { get; } = new();

        public List<(string Kind, string Name, int Line)> Flash { get; } = new();

        public List<string> Rewritten { get; } = new();

        public string? Error { get; set; }
    }

    public async Task RunAsync(string output)
    {
        Stopwatch total = Stopwatch.StartNew();
        CopyRepository();
        StringBuilder log = new();
        if (CompileScripts)
            Compile(log);
        Stopwatch scan = Stopwatch.StartNew();
        Scan();
        double scanSeconds = scan.Elapsed.TotalSeconds;
        Dictionary<(string Kind, string Name), string> verdicts = await ClassifyFlashAsync();
        string report = Report(verdicts, total.Elapsed, scanSeconds);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, report);
        await File.WriteAllTextAsync(Path.ChangeExtension(output, ".json"), Json(verdicts));
    }

    // ------------------------------------------------------------------ the scripts folder

    private void CopyRepository()
    {
        _root = Path.GetFullPath(ClientFileSources.SkuaScriptsDIR);
        foreach (string file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(_repo, file);
            if (rel.StartsWith(".git", StringComparison.Ordinal) || !(rel.EndsWith(".cs", StringComparison.Ordinal) || rel.EndsWith(".json", StringComparison.Ordinal)))
                continue;
            string target = Path.Combine(_root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        JsonArray index = JsonNode.Parse(File.ReadAllText(Path.Combine(_repo, "scripts.json")))!.AsArray();
        _scripts = index.Select(e => (string)e!["path"]!).Where(p => p.EndsWith(".cs", StringComparison.Ordinal))
            .OrderBy(p => p.Contains('/', StringComparison.Ordinal) ? 1 : 0)   // the root Core*.cs first: compiled once as includes
            .ThenBy(p => p, StringComparer.Ordinal)
            .Take(Limit)
            .ToList();
    }

    private string Full(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    private string Rel(string full) => Path.GetRelativePath(_root, full).Replace(Path.DirectorySeparatorChar, '/');

    // ------------------------------------------------------------------ compiling

    private void Compile(StringBuilder log)
    {
        ScriptCompileWorker worker = new(_refs, lockFile: null, o =>
        {
            if (!Rewrite)
                o.ScriptRewriter = null;
        });
        int i = 0;
        foreach (string rel in _scripts)
        {
            CompileResponse r = worker.Compile(new CompileRequest((++i).ToString(CultureInfo.InvariantCulture), Full(rel), _refs.Identity));
            _compiles[rel] = new CompileResult(r.Outcome.ToString(), r.Message, r.Seconds);
            if (i % 100 == 0)
                Console.Error.WriteLine($"audit: compiled {i}/{_scripts.Count}");
        }
        worker.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // ------------------------------------------------------------------ static scan

    private static readonly CSharpParseOptions s_parse = new(LanguageVersion.Latest, DocumentationMode.None);

    private SyntaxTree Tree(string full) => _trees.GetOrAdd(full, f =>
    {
        // As Skua compiles it: its default usings prepended to the source (the //cs_ lines are comments).
        string usings = string.Concat(ScriptReferenceSet.Namespaces.GetNamespaces().Select(n => $"using {n};\n"));
        return CSharpSyntaxTree.ParseText(usings + File.ReadAllText(f), s_parse, f);
    });

    private static readonly Regex s_include = new(@"^\s*//cs_include\s+(.+?)\s*$", RegexOptions.Multiline);

    /// <summary>The //cs_include targets of a file (as Skua resolves "Scripts/..." and relative paths).</summary>
    private IReadOnlyList<string> Includes(string full) => _includes.GetOrAdd(full, f =>
    {
        List<string> list = new();
        foreach (Match m in s_include.Matches(File.ReadAllText(f)))
        {
            string spec = m.Groups[1].Value.Trim().Replace('\\', '/');
            string? hit = null;
            if (spec.StartsWith("Scripts/", StringComparison.OrdinalIgnoreCase))
                hit = Path.Combine(_root, spec[8..]);
            else if (!Path.IsPathRooted(spec))
                hit = new[] { Path.Combine(Path.GetDirectoryName(f)!, spec), Path.Combine(_root, spec) }.FirstOrDefault(File.Exists);
            else
                hit = spec;
            if (hit is not null && File.Exists(hit))
                list.Add(Path.GetFullPath(hit));
        }
        return list;
    });

    private IReadOnlyCollection<string> Closure(string full)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        Stack<string> todo = new([full]);
        while (todo.Count > 0)
        {
            string f = todo.Pop();
            if (!seen.Add(f))
                continue;
            foreach (string inc in Includes(f))
                todo.Push(inc);
        }
        return seen;
    }

    private void Scan()
    {
        HashSet<string> files = new(StringComparer.Ordinal);
        foreach (string rel in _scripts)
            files.UnionWith(Closure(Full(rel)));
        ConcurrentDictionary<string, FileScan> scans = new();
        IReadOnlyList<MetadataReference> refs = _refs.Provider.GetReferences();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) }, full =>
        {
            FileScan result = new();
            try
            {
                List<SyntaxTree> trees = Closure(full).Select(Tree).ToList();
                CSharpCompilation compilation = CSharpCompilation.Create("audit", trees, refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false));
                SyntaxTree own = Tree(full);
                ScanFile(compilation, own, result);
                DroidScriptCompat.Rewriter.Rewrite(compilation, own);
                result.Rewritten.AddRange(ScriptMemberRedirector.LastRewrittenSites);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                result.Error = $"{e.GetType().Name}: {e.Message}";
            }
            scans[Rel(full)] = result;
        });
        foreach ((string k, FileScan v) in scans)
            _scans[k] = v;
    }

    private static readonly HashSet<string> s_flashMethods = new(StringComparer.Ordinal)
    {
        "Call", "GetGameObject", "GetGameObjectStatic", "SetGameObject", "CallGameFunction", "IsNull", "GetArrayObject", "SelectArrayObjects", "CreateFlashObject",
    };

    private static readonly HashSet<string> s_platformNames = new(StringComparer.Ordinal)
    {
        "Start", "GetProcesses", "GetProcessesByName", "Kill", "MachineName", "UserName", "OSVersion", "Is64BitOperatingSystem",
        "IsWindows", "IsWindowsVersionAtLeast", "IsLinux", "IsAndroid", "IsMacOS", "IsOSPlatform", "Registry", "RegistryKey", "GetValue", "OpenSubKey",
        "WriteAllText", "WriteAllLines", "WriteAllBytes", "WriteAllTextAsync", "WriteAllLinesAsync", "WriteAllBytesAsync", "AppendAllText", "AppendAllLines",
        "AppendAllTextAsync", "AppendAllLinesAsync", "AppendText", "AppendAllBytes", "Clipboard", "SendKeys", "MessageBox", "Form", "OpenFileDialog", "SaveFileDialog", "FolderBrowserDialog",
        "Application", "SetApartmentState", "Beep", "ReadLine", "ReadKey", "SoundPlayer", "SpeechSynthesizer", "ManagementObjectSearcher",
    };

    private void ScanFile(CSharpCompilation compilation, SyntaxTree tree, FileScan result)
    {
        SemanticModel model = compilation.GetSemanticModel(tree);
        SyntaxNode root = tree.GetRoot();
        int usingLines = ScriptReferenceSet.Namespaces.GetNamespaces().Count;
        int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1 - usingLines;

        foreach (InvocationExpressionSyntax inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            string? name = inv.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                IdentifierNameSyntax id => id.Identifier.ValueText,
                GenericNameSyntax g => g.Identifier.ValueText,
                _ => null,
            };
            if (name is null || !s_flashMethods.Contains(name))
                continue;
            if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m || m.ContainingType is null)
                continue;
            if (!IsFlashType(m.ContainingType))
                continue;
            string Arg(int i) => i < inv.ArgumentList.Arguments.Count ? ArgText(model, inv.ArgumentList.Arguments[i].Expression) : "<none>";
            // A conditional argument (a ? "x" : "y") gives both paths.
            void AddFlash(string kind, string name, int line)
            {
                foreach (string alternative in name.Split("||"))
                    result.Flash.Add((kind, alternative, line));
            }
            switch (m.Name)
            {
                case "Call":
                    AddFlash("call", Arg(0), Line(inv));
                    // The generic calls name a skua.swf callback; Call("callGameFunction", path) and friends are covered too.
                    if (Arg(0) is "callGameFunction" or "callGameFunction0")
                        AddFlash("gamefn", Arg(1), Line(inv));
                    else if (Arg(0) is "getGameObject" or "isNull")
                        AddFlash("get", Arg(1), Line(inv));
                    else if (Arg(0) is "setGameObject")
                        AddFlash("set", Arg(1), Line(inv));
                    break;
                case "GetGameObject":
                    AddFlash("get", Arg(0), Line(inv));
                    break;
                case "IsNull":
                    AddFlash("isnull", Arg(0), Line(inv));
                    break;
                case "GetGameObjectStatic":
                    AddFlash("getstatic", Arg(0), Line(inv));
                    break;
                case "SetGameObject":
                    AddFlash("set", Arg(0), Line(inv));
                    break;
                case "CallGameFunction":
                    AddFlash("gamefn", Arg(0), Line(inv));
                    break;
                case "GetArrayObject":
                    AddFlash("arrayobj", Arg(0), Line(inv));
                    break;
                case "SelectArrayObjects":
                    AddFlash("select", Arg(0) + "#" + Arg(1), Line(inv));
                    break;
                case "CreateFlashObject":
                    AddFlash("flashobj", Arg(0), Line(inv));
                    break;
            }
        }

        foreach (SimpleNameSyntax node in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            string text = node.Identifier.ValueText;
            if (!s_platformNames.Contains(text))
                continue;
            ExpressionSyntax target = node.Parent is MemberAccessExpressionSyntax ma && ma.Name == node ? ma : node;
            ISymbol? symbol = model.GetSymbolInfo(target).Symbol ?? model.GetSymbolInfo(target).CandidateSymbols.FirstOrDefault();
            if (symbol is null)
                continue;
            INamedTypeSymbol? type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
            string? ns = type?.ContainingNamespace?.ToDisplayString();
            string full = type?.ToDisplayString() ?? string.Empty;
            string api = symbol is INamedTypeSymbol ? full : full + "." + symbol.Name;
            string? category = (full, symbol.Name) switch
            {
                ("System.Diagnostics.Process", "Start") => "Process.Start",
                ("System.Diagnostics.Process", _) when symbol is IMethodSymbol => "Process (other)",
                ("System.Environment", "MachineName") => "Environment.MachineName",
                ("System.Environment", "UserName" or "OSVersion" or "Is64BitOperatingSystem") => "Environment (OS identity)",
                ("System.OperatingSystem", _) => "OperatingSystem check",
                ("System.Runtime.InteropServices.RuntimeInformation", _) => "RuntimeInformation check",
                ("System.IO.File", "WriteAllText" or "WriteAllLines" or "WriteAllBytes" or "WriteAllTextAsync" or "WriteAllLinesAsync" or "WriteAllBytesAsync") => "File.WriteAll*",
                ("System.IO.File", _) when text.StartsWith("Append", StringComparison.Ordinal) => "File.Append* (appends)",
                ("System.Threading.Thread", "SetApartmentState") => "Thread.SetApartmentState",
                ("System.Console", "Beep" or "ReadLine" or "ReadKey") => "Console (interactive)",
                _ when ns is not null && ns.StartsWith("Microsoft.Win32", StringComparison.Ordinal) => "Registry",
                _ when ns is not null && ns.StartsWith("System.Windows.Forms", StringComparison.Ordinal) => "WinForms (Skua.Compat.WinForms shim)",
                _ when ns is not null && (ns.StartsWith("System.Media", StringComparison.Ordinal) || ns.StartsWith("System.Speech", StringComparison.Ordinal) || ns.StartsWith("System.Management", StringComparison.Ordinal)) => "Windows-only library",
                _ => null,
            };
            if (category is not null)
                result.Platform.Add((category, api, Line(node)));
        }

        foreach (AttributeSyntax attr in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            string an = attr.Name.ToString();
            if (an.EndsWith("DllImport", StringComparison.Ordinal) || an.EndsWith("DllImportAttribute", StringComparison.Ordinal) || an.EndsWith("LibraryImport", StringComparison.Ordinal))
                result.Platform.Add(("P/Invoke", an, Line(attr)));
        }
        foreach (MethodDeclarationSyntax md in root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Modifiers.Any(SyntaxKind.ExternKeyword)))
            result.Platform.Add(("P/Invoke", "extern " + md.Identifier.ValueText, Line(md)));
        foreach (LiteralExpressionSyntax lit in root.DescendantNodes().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.StringLiteralExpression)))
        {
            string v = lit.Token.ValueText;
            if (v.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || v.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || v.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                result.Platform.Add(("Windows program name literal", v, Line(lit)));
            else if (Regex.IsMatch(v, @"^[A-Za-z]:\\") || v.StartsWith(@"HKEY_", StringComparison.Ordinal))
                result.Platform.Add(("Windows path literal", v.Length > 60 ? v[..60] : v, Line(lit)));
        }
    }

    private static bool IsFlashType(INamedTypeSymbol type)
    {
        if (type.ToDisplayString() == "Skua.Core.Interfaces.IFlashUtil")
            return true;
        return type.AllInterfaces.Any(i => i.ToDisplayString() == "Skua.Core.Interfaces.IFlashUtil");
    }

    /// <summary>A constant argument's value; an interpolated string with its holes as "{}"; else "&lt;dynamic&gt;".</summary>
    private static string ArgText(SemanticModel model, ExpressionSyntax e)
    {
        Optional<object?> c = model.GetConstantValue(e);
        if (c.HasValue)
            return c.Value?.ToString() ?? "null";
        if (e is InterpolatedStringExpressionSyntax interp)
        {
            StringBuilder sb = new();
            foreach (InterpolatedStringContentSyntax part in interp.Contents)
            {
                if (part is InterpolatedStringTextSyntax t)
                    sb.Append(t.TextToken.ValueText);
                else if (part is InterpolationSyntax hole && model.GetConstantValue(hole.Expression) is { HasValue: true } hv)
                    sb.Append(hv.Value);
                else
                    sb.Append("{}");
            }
            return sb.ToString();
        }
        if (e is ConditionalExpressionSyntax cond)
            return ArgText(model, cond.WhenTrue) + "||" + ArgText(model, cond.WhenFalse);
        if (e is IdentifierNameSyntax local && model.GetSymbolInfo(local).Symbol is ILocalSymbol { DeclaringSyntaxReferences: [var decl] }
            && decl.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } init } && !(init is IdentifierNameSyntax))
            return ArgText(model, init);   // string path = cond ? "a" : "b"; GetGameObject(path)
        if (e is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } add)
        {
            string l = ArgText(model, add.Left);
            string r = ArgText(model, add.Right);
            return (l == "<dynamic>" ? "{}" : l) + (r == "<dynamic>" ? "{}" : r);
        }
        return "<dynamic>";
    }

    // ------------------------------------------------------------------ Flash classification

    private static readonly string[] s_noOpRoots = ["litePreference.", "ui.", "stage.", "userPreference.", "uoPref.", "mcExtSWF.", "world.myAvatar.pMC.pname", "world.rootClass.ui.", "world.visible"];

    private async Task<Dictionary<(string Kind, string Name), string>> ClassifyFlashAsync()
    {
        HashSet<(string Kind, string Name)> distinct = new(_scans.Values.SelectMany(s => s.Flash.Select(f => (f.Kind, f.Name))));
        Dictionary<(string, string), string> verdicts = new();
        await using FakeAqw aqw = new();
        HeadlessGame game = new(new HeadlessGameOptions
        {
            Session = aqw.NewSession().Options,
            Client = new GameClientOptions { MapLoadTime = TimeSpan.FromMilliseconds(50) },
            DownloadMapCells = false,
        }, new AqwWebApi(new AqwWebApiOptions { BaseUri = FakeAqw.BaseUri }, aqw.Http));
        await using (game)
        {
            HeadlessFlashUtil flash = new(game);
            IFlashUtil f = flash;
            flash.Call("loadClient");
            await game.Login("Hero", FakeAqw.Password);
            Assert.True(game.ConnectTo(game.FindServer("Sandbox")!));
            await Sandbox.Until(() => game.IsInGame && !f.GetGameObject<bool>("world.mapLoadInProgress"), 20000);

            string Gaps(Action run)
            {
                flash.Gaps.Clear();
                try
                {
                    run();
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    return "Error";
                }
                IReadOnlyList<FlashGap> gaps = flash.Gaps.Snapshot();
                if (gaps.Any(g => g.Kind == FlashGapKind.Missing))
                    return "Missing";
                if (gaps.Any(g => g.Kind == FlashGapKind.Impossible))
                    return "Impossible";
                return gaps.Any(g => g.Kind == FlashGapKind.Approximated) ? "Approximated" : "Implemented";
            }

            // Writes last: they change the model the reads are probed on.
            foreach ((string kind, string name) in distinct.OrderBy(d => d.Kind == "set" ? 1 : 0).ThenBy(d => d.Kind, StringComparer.Ordinal).ThenBy(d => d.Name, StringComparer.Ordinal))
            {
                if (name.Contains("<dynamic>", StringComparison.Ordinal) || name.Contains("<none>", StringComparison.Ordinal) || name.StartsWith("{}", StringComparison.Ordinal))
                {
                    verdicts[(kind, name)] = "Dynamic";
                    continue;
                }
                string concrete = name.Replace("{}", "0", StringComparison.Ordinal);
                string path = kind == "select" ? concrete.Split('#')[0] : concrete;
                string verdict = kind switch
                {
                    "call" => flash.Callbacks.TryGetValue(name, out BridgeSupport s) ? s.ToString() : "Missing",
                    "gamefn" when name.Contains("{}", StringComparison.Ordinal) =>
                        flash.GameFunctions.Keys.Any(k => k.StartsWith(name[..name.IndexOf('{')], StringComparison.Ordinal)) ? "Implemented" : "Missing",
                    "gamefn" => flash.GameFunctions.TryGetValue(name, out BridgeSupport g) ? g.ToString() : "Missing",
                    "getstatic" => Gaps(() => f.GetGameObjectStatic(concrete)),
                    "set" when s_noOpRoots.Any(r => concrete.StartsWith(r, StringComparison.Ordinal)) => "NoOp",
                    "set" => Gaps(() =>
                    {
                        string? now = f.GetGameObject(concrete);
                        object value = 0;
                        try
                        {
                            if (now is not null && JsonNode.Parse(now) is JsonValue v)
                                value = v.TryGetValue(out int i) ? i : now.Trim('"');
                        }
                        catch (JsonException)
                        {
                        }
                        f.SetGameObject(concrete, value);
                    }),
                    "arrayobj" => Gaps(() => f.GetArrayObject(concrete, 0)),
                    "select" => Gaps(() => f.Call("selectArrayObjects", path, concrete.Split('#').ElementAtOrDefault(1) ?? string.Empty)),
                    _ when s_noOpRoots.Any(r => path.StartsWith(r, StringComparison.Ordinal)) => Gaps(() => f.GetGameObject(path)) == "Implemented" ? "NoOp" : "Missing",
                    _ => Gaps(() => f.GetGameObject(path)),
                };
                // A template probed with 0 for its holes: a miss may only mean 0 is not a real key (checked by hand).
                verdicts[(kind, name)] = verdict == "Missing" && name.Contains("{}", StringComparison.Ordinal) ? "Template (missing at {}=0)" : verdict;
            }
            flash.Dispose();
        }
        return verdicts;
    }

    // ------------------------------------------------------------------ the report

    private static readonly Regex s_diag = new(@"error (CS\d{4}): (.*)$", RegexOptions.Multiline);
    private static readonly Regex s_includeError = new(@"^Error compiling included file '([^']+)'", RegexOptions.Multiline);

    private string Cause(CompileResult r)
    {
        string message = r.Message ?? string.Empty;
        Match inc = s_includeError.Match(message);
        string prefix = inc.Success ? $"include {Rel(inc.Groups[1].Value)}: " : string.Empty;
        Match d = s_diag.Match(message);
        string first = d.Success ? $"{d.Groups[1].Value} {d.Groups[2].Value.Trim()}" : message.Split('\n')[0].Trim();
        return prefix + (first.Length > 180 ? first[..180] + "..." : first);
    }

    private Dictionary<string, HashSet<string>> PerScript(Func<FileScan, IEnumerable<string>> keys)
    {
        Dictionary<string, HashSet<string>> map = new(StringComparer.Ordinal);
        foreach (string rel in _scripts)
        {
            foreach (string file in Closure(Full(rel)))
            {
                if (!_scans.TryGetValue(Rel(file), out FileScan? s))
                    continue;
                foreach (string k in keys(s))
                {
                    if (!map.TryGetValue(k, out HashSet<string>? set))
                        map[k] = set = new(StringComparer.Ordinal);
                    set.Add(rel);
                }
            }
        }
        return map;
    }

    private Dictionary<string, List<string>> Sites(Func<FileScan, IEnumerable<(string Key, int Line)>> keys)
    {
        Dictionary<string, List<string>> map = new(StringComparer.Ordinal);
        foreach ((string file, FileScan s) in _scans.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            foreach ((string k, int line) in keys(s))
            {
                if (!map.TryGetValue(k, out List<string>? list))
                    map[k] = list = new();
                list.Add($"{file}:{line}");
            }
        }
        return map;
    }

    private static string Md(string s) => s.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string Examples(List<string>? sites, int n = 3) =>
        sites is null ? string.Empty : string.Join(", ", sites.Take(n)) + (sites.Count > n ? $" (+{sites.Count - n})" : string.Empty);

    private string Report(Dictionary<(string Kind, string Name), string> verdicts, TimeSpan elapsed, double scanSeconds)
    {
        StringBuilder sb = new();
        string commit = TryCommit();
        sb.AppendLine("# Community script compatibility audit");
        sb.AppendLine();
        sb.AppendLine($"Repository: auqw/Scripts (branch Skua) {commit}; {_scripts.Count} scripts from scripts.json; {_scans.Count} files scanned (scripts and their includes).");
        sb.AppendLine($"Compiled with the APK's script references ({_refs.Files.Count} images, identity {_refs.Identity[..12]}), "
            + $"Skua.Core's ScriptManager through ScriptCompileWorker (the :compiler process's code), compile-time rewrites {(Rewrite ? "ON (" + DroidScriptCompat.Rewriter.Identity + ")" : "OFF")}.");
        sb.AppendLine($"Wall time {elapsed.TotalMinutes:0.0} min (static scan {scanSeconds:0} s).");
        sb.AppendLine();

        if (_compiles.Count > 0)
        {
            int ok = _compiles.Values.Count(c => c.Outcome == nameof(CompileOutcome.Compiled));
            sb.AppendLine("## Compile results");
            sb.AppendLine();
            sb.AppendLine($"**{ok} of {_compiles.Count} scripts compile** ({_compiles.Count - ok} fail; compile time {_compiles.Values.Sum(c => c.Seconds) / 60:0.0} min).");
            sb.AppendLine();
            if (Baseline is not null && File.Exists(Baseline))
            {
                JsonObject old = JsonNode.Parse(File.ReadAllText(Baseline))!.AsObject();
                if (old["compiles"] is JsonObject oc)
                {
                    int oldOk = oc.Count(p => (string?)p.Value!["outcome"] == nameof(CompileOutcome.Compiled));
                    sb.AppendLine($"Baseline ({Path.GetFileName(Baseline)}): {oldOk} of {oc.Count} compiled.");
                    List<string> fixedNow = _compiles.Where(p => p.Value.Outcome == nameof(CompileOutcome.Compiled) && oc[p.Key] is JsonObject o && (string?)o["outcome"] != nameof(CompileOutcome.Compiled)).Select(p => p.Key).ToList();
                    List<string> broken = _compiles.Where(p => p.Value.Outcome != nameof(CompileOutcome.Compiled) && oc[p.Key] is JsonObject o && (string?)o["outcome"] == nameof(CompileOutcome.Compiled)).Select(p => p.Key).ToList();
                    sb.AppendLine($"Now compiling, failed in the baseline: {fixedNow.Count} {string.Join(", ", fixedNow.Take(10))}");
                    sb.AppendLine($"Now failing, compiled in the baseline: {broken.Count} {string.Join(", ", broken.Take(10))}");
                    sb.AppendLine();
                }
            }
            List<IGrouping<string, KeyValuePair<string, CompileResult>>> groups = _compiles.Where(p => p.Value.Outcome != nameof(CompileOutcome.Compiled))
                .GroupBy(p => Cause(p.Value)).OrderByDescending(g => g.Count()).ToList();
            if (groups.Count > 0)
            {
                sb.AppendLine("| Scripts | Cause (first error; failures in an include are attributed to it) | Examples |");
                sb.AppendLine("|---:|---|---|");
                foreach (IGrouping<string, KeyValuePair<string, CompileResult>> g in groups)
                    sb.AppendLine($"| {g.Count()} | {Md(g.Key)} | {Md(string.Join(", ", g.Select(p => p.Key).Take(3)))} |");
                sb.AppendLine();
                Dictionary<string, int> codes = new();
                foreach (CompileResult r in _compiles.Values.Where(c => c.Outcome != nameof(CompileOutcome.Compiled)))
                {
                    foreach (string code in s_diag.Matches(r.Message ?? string.Empty).Select(m => m.Groups[1].Value).Distinct())
                        codes[code] = codes.GetValueOrDefault(code) + 1;
                }
                sb.AppendLine("Error codes (scripts whose diagnostics contain each): " + string.Join(", ", codes.OrderByDescending(c => c.Value).Select(c => $"{c.Key} {c.Value}")));
                sb.AppendLine();
            }
        }

        sb.AppendLine("## Windows-only and unsupported APIs");
        sb.AppendLine();
        sb.AppendLine("Scripts = scripts of scripts.json reaching the API through themselves or an include; sites = call sites in the files.");
        sb.AppendLine();
        Dictionary<string, HashSet<string>> byCategory = PerScript(s => s.Platform.Select(p => p.Category));
        Dictionary<string, List<string>> catSites = Sites(s => s.Platform.Select(p => (p.Category, p.Line)));
        Dictionary<string, HashSet<string>> byApi = PerScript(s => s.Platform.Select(p => p.Category + " :: " + p.Api));
        Dictionary<string, List<string>> apiSites = Sites(s => s.Platform.Select(p => (p.Category + " :: " + p.Api, p.Line)));
        sb.AppendLine("| Category | Scripts | Sites | Examples |");
        sb.AppendLine("|---|---:|---:|---|");
        foreach (KeyValuePair<string, HashSet<string>> c in byCategory.OrderByDescending(c => c.Value.Count))
            sb.AppendLine($"| {Md(c.Key)} | {c.Value.Count} | {catSites[c.Key].Count} | {Md(Examples(catSites[c.Key]))} |");
        sb.AppendLine();
        sb.AppendLine("<details><summary>By member</summary>");
        sb.AppendLine();
        sb.AppendLine("| API | Scripts | Sites | Examples |");
        sb.AppendLine("|---|---:|---:|---|");
        foreach (KeyValuePair<string, HashSet<string>> c in byApi.OrderByDescending(c => c.Value.Count).ThenBy(c => c.Key, StringComparer.Ordinal))
            sb.AppendLine($"| {Md(c.Key)} | {c.Value.Count} | {apiSites[c.Key].Count} | {Md(Examples(apiSites[c.Key]))} |");
        sb.AppendLine();
        sb.AppendLine("</details>");
        sb.AppendLine();

        Dictionary<string, HashSet<string>> rewritten = PerScript(s => s.Rewritten);
        Dictionary<string, List<string>> rewriteSites = Sites(s => s.Rewritten.Select(r => (r, 0)));
        sb.AppendLine("## What the app's compile-time rewriter redirects");
        sb.AppendLine();
        sb.AppendLine("| Member | Scripts | Sites |");
        sb.AppendLine("|---|---:|---:|");
        foreach (KeyValuePair<string, HashSet<string>> r in rewritten.OrderByDescending(r => r.Value.Count))
            sb.AppendLine($"| {r.Key} | {r.Value.Count} | {rewriteSites[r.Key].Count} |");
        sb.AppendLine();

        sb.AppendLine("## Flash calls (static) against HeadlessFlashUtil");
        sb.AppendLine();
        string Key((string Kind, string Name) k) => k.Kind + " " + k.Name;
        Dictionary<string, HashSet<string>> flashScripts = PerScript(s => s.Flash.Select(x => Key((x.Kind, x.Name))));
        Dictionary<string, List<string>> flashSites = Sites(s => s.Flash.Select(x => (Key((x.Kind, x.Name)), x.Line)));
        int scriptsWithFlash = _scripts.Count(rel => Closure(Full(rel)).Any(f => _scans.TryGetValue(Rel(f), out FileScan? s) && s.Flash.Count > 0));
        Dictionary<string, (int Distinct, int Sites)> byVerdict = verdicts.GroupBy(v => v.Value)
            .ToDictionary(g => g.Key, g => (g.Count(), g.Sum(v => flashSites.GetValueOrDefault(Key(v.Key))?.Count ?? 0)));
        sb.AppendLine($"{verdicts.Count} distinct calls/paths in {flashSites.Values.Sum(v => v.Count)} call sites; {scriptsWithFlash} scripts reach at least one direct Flash call. "
            + "By verdict (distinct / sites): " + string.Join(", ", byVerdict.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key} {v.Value.Distinct}/{v.Value.Sites}")) + ".");
        sb.AppendLine();
        sb.AppendLine("Verdicts come from a logged-in HeadlessFlashUtil on the fake server: Missing = a FlashGapLog \"missing\" entry or an unknown callback/function; "
            + "Impossible / Approximated = the gap log's kinds; NoOp = display-only (stored, nothing drawn); Dynamic = the path is not a compile-time constant "
            + "(holes of interpolated strings are shown as {} and probed as 0).");
        sb.AppendLine();
        void Table(string title, Func<KeyValuePair<(string Kind, string Name), string>, bool> filter, int max)
        {
            List<KeyValuePair<(string Kind, string Name), string>> rows = verdicts.Where(filter)
                .OrderByDescending(v => flashScripts.GetValueOrDefault(Key(v.Key))?.Count ?? 0)
                .ThenByDescending(v => flashSites.GetValueOrDefault(Key(v.Key))?.Count ?? 0)
                .ThenBy(v => Key(v.Key), StringComparer.Ordinal)
                .Take(max).ToList();
            sb.AppendLine($"### {title} ({verdicts.Count(filter)})");
            sb.AppendLine();
            if (rows.Count == 0)
            {
                sb.AppendLine("None.");
                sb.AppendLine();
                return;
            }
            sb.AppendLine("| Verdict | Kind | Name / path | Scripts | Sites | Examples |");
            sb.AppendLine("|---|---|---|---:|---:|---|");
            foreach (KeyValuePair<(string Kind, string Name), string> v in rows)
                sb.AppendLine($"| {v.Value} | {v.Key.Kind} | `{Md(v.Key.Name)}` | {flashScripts.GetValueOrDefault(Key(v.Key))?.Count ?? 0} | {flashSites.GetValueOrDefault(Key(v.Key))?.Count ?? 0} | {Md(Examples(flashSites.GetValueOrDefault(Key(v.Key))))} |");
            sb.AppendLine();
        }
        Table("Gaps: Missing, Impossible, Error (ranked by scripts)", v => v.Value is "Missing" or "Impossible" or "Error", 200);
        Table("Approximated", v => v.Value == "Approximated", 100);
        Table("Dynamic paths and templates (not checkable statically)", v => v.Value is "Dynamic" || v.Value.StartsWith("Template", StringComparison.Ordinal), 60);
        Table("Answered (Implemented / NoOp), most used", v => v.Value is "Implemented" or "NoOp", 60);

        List<string> scanErrors = _scans.Where(s => s.Value.Error is not null).Select(s => $"{s.Key}: {s.Value.Error}").ToList();
        if (scanErrors.Count > 0)
        {
            sb.AppendLine("## Scan errors");
            sb.AppendLine();
            foreach (string e in scanErrors.Take(20))
                sb.AppendLine("- " + Md(e));
        }
        return sb.ToString();
    }

    private string TryCommit()
    {
        try
        {
            string head = File.ReadAllText(Path.Combine(_repo, ".git", "HEAD")).Trim();
            if (head.StartsWith("ref: ", StringComparison.Ordinal))
            {
                string refFile = Path.Combine(_repo, ".git", head[5..]);
                head = File.Exists(refFile) ? File.ReadAllText(refFile).Trim() : head;
            }
            return "@ " + head[..Math.Min(12, head.Length)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private string Json(Dictionary<(string Kind, string Name), string> verdicts)
    {
        JsonObject compiles = new();
        foreach ((string k, CompileResult r) in _compiles)
            compiles[k] = new JsonObject { ["outcome"] = r.Outcome, ["seconds"] = r.Seconds, ["cause"] = r.Outcome == nameof(CompileOutcome.Compiled) ? null : Cause(r) };
        JsonObject flash = new();
        foreach (((string kind, string name), string verdict) in verdicts)
            flash[kind + " " + name] = verdict;
        JsonObject files = new();
        foreach ((string k, FileScan s) in _scans)
        {
            files[k] = new JsonObject
            {
                ["platform"] = new JsonArray(s.Platform.Select(p => (JsonNode)$"{p.Line}: {p.Category} :: {p.Api}").ToArray()),
                ["flash"] = new JsonArray(s.Flash.Select(p => (JsonNode)$"{p.Line}: {p.Kind} {p.Name}").ToArray()),
                ["rewritten"] = new JsonArray(s.Rewritten.Select(r => (JsonNode)r).ToArray()),
                ["error"] = s.Error,
            };
        }
        return new JsonObject { ["rewrite"] = Rewrite, ["compiles"] = compiles, ["flash"] = flash, ["files"] = files }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
