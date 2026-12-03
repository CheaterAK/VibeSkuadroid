using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Skua.Core.Scripts.Compat;

/// <summary>One redirect: static members of <paramref name="Source"/> to the same-signature members of <paramref name="Shim"/>.</summary>
/// <param name="Source">The type scripts call (metadata name, for example <c>System.IO.File</c>).</param>
/// <param name="Shim">A static class in an assembly scripts reference, mirroring the members to redirect.</param>
public sealed record ScriptRedirect(string Source, Type Shim);

/// <summary>
/// An <see cref="IScriptCompileRewriter"/> that redirects calls of static members to compatibility shims: a call of
/// <c>Source.Member(...)</c> (or a read of a static property) is compiled as <c>Shim.Member(...)</c> when the shim
/// declares a public static member of that name with exactly the same parameter types, ref kinds and return type.
/// </summary>
/// <remarks>
/// <para>Matching is semantic (Roslyn binds the call): <c>Process.Start</c>, <c>System.Diagnostics.Process.Start</c>, an
/// alias or a <c>using static</c> import are all found; a script's own type of the same name, an instance call, a
/// method group, a generic method or an overload the shim does not mirror is left alone. Only the callee expression is
/// replaced, on its own line with its trivia, so line numbers of compile errors stay those of the source.</para>
/// <para><see cref="Identity"/> covers the redirect list and every shim member's signature, so adding an overload to a
/// shim, or a redirect, changes the compiled-script cache keys.</para>
/// </remarks>
public sealed class ScriptMemberRedirector : IScriptCompileRewriter
{
    /// <summary>Bumped when the rewrite itself changes (not needed for shim or list changes: those are in the identity).</summary>
    public const int Version = 1;

    private readonly IReadOnlyList<ScriptRedirect> _redirects;
    private readonly HashSet<string> _memberNames = new(StringComparer.Ordinal);

    public ScriptMemberRedirector(IEnumerable<ScriptRedirect> redirects)
    {
        _redirects = redirects.ToList();
        StringBuilder id = new();
        id.Append("redirect/v").Append(Version);
        foreach (ScriptRedirect r in _redirects)
        {
            id.Append('\n').Append(r.Source).Append(" -> ").Append(r.Shim.FullName);
            foreach (MemberInfo m in ShimMembers(r.Shim).OrderBy(m => m.ToString(), StringComparer.Ordinal))
            {
                _memberNames.Add(m.Name);
                id.Append("\n  ").Append(m);
            }
        }
        Identity = "redirect/v" + Version + "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString())))[..16];
        Description = id.ToString();
    }

    public string Identity { get; }

    /// <summary>The redirects and shim members in readable form (what <see cref="Identity"/> is the hash of).</summary>
    public string Description { get; }

    public IReadOnlyList<ScriptRedirect> Redirects => _redirects;

    private static IEnumerable<MemberInfo> ShimMembers(Type shim) =>
        shim.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m is PropertyInfo || (m is MethodInfo mi && !mi.IsSpecialName));

    /// <summary>What the last <see cref="Rewrite"/> on this thread replaced ("Source.Member" per site); for tools and tests.</summary>
    [ThreadStatic]
    private static List<string>? t_lastSites;

    /// <summary>The call sites the last <see cref="Rewrite"/> on this thread redirected ("Source.Member", one per site).</summary>
    public static IReadOnlyList<string> LastRewrittenSites => t_lastSites ?? (IReadOnlyList<string>)Array.Empty<string>();

    public SyntaxTree Rewrite(CSharpCompilation compilation, SyntaxTree tree)
    {
        List<string> sites = new();
        t_lastSites = sites;
        SyntaxNode root = tree.GetRoot();
        List<IdentifierNameSyntax> candidates = root.DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Where(n => _memberNames.Contains(n.Identifier.ValueText))
            .ToList();
        if (candidates.Count == 0)
            return tree;

        List<(INamedTypeSymbol Source, INamedTypeSymbol Shim)> types = new();
        foreach (ScriptRedirect r in _redirects)
        {
            INamedTypeSymbol? source = compilation.GetTypeByMetadataName(r.Source);
            INamedTypeSymbol? shim = compilation.GetTypeByMetadataName(r.Shim.FullName!);
            if (source is not null && shim is not null)
                types.Add((source, shim));
        }
        if (types.Count == 0)
            return tree;

        SemanticModel model = compilation.GetSemanticModel(tree);
        Dictionary<ExpressionSyntax, ExpressionSyntax> replacements = new();
        foreach (IdentifierNameSyntax name in candidates)
        {
            // The expression naming the member: Type.Member (any qualification) or a bare Member (using static).
            ExpressionSyntax callee = name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name ? ma : name;
            if (callee is MemberAccessExpressionSyntax { Expression: not (NameSyntax or MemberAccessExpressionSyntax or AliasQualifiedNameSyntax or PredefinedTypeSyntax) })
                continue;   // obj.Member, this.Member, call().Member: not a static access through a type name
            ISymbol? symbol = model.GetSymbolInfo(callee).Symbol;
            if (symbol is null || !symbol.IsStatic)
                continue;
            INamedTypeSymbol? shim = null;
            foreach ((INamedTypeSymbol source, INamedTypeSymbol candidate) in types)
            {
                if (SymbolEqualityComparer.Default.Equals(symbol.ContainingType?.OriginalDefinition, source))
                {
                    shim = candidate;
                    break;
                }
            }
            if (shim is null || !HasMirror(shim, symbol, callee))
                continue;
            replacements[callee] = SyntaxFactory.ParseExpression("global::" + shim.ToDisplayString() + "." + symbol.Name)
                .WithTriviaFrom(callee);
            sites.Add(symbol.ContainingType!.ToDisplayString() + "." + symbol.Name);
        }
        if (replacements.Count == 0)
            return tree;
        SyntaxNode rewritten = root.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]);
        return tree.WithRootAndOptions(rewritten, tree.Options);
    }

    private static bool HasMirror(INamedTypeSymbol shim, ISymbol member, ExpressionSyntax callee)
    {
        switch (member)
        {
            case IMethodSymbol method:
                // Calls only (a method group could convert to another overload), non-generic.
                if (method.IsGenericMethod || callee.Parent is not InvocationExpressionSyntax inv || inv.Expression != callee)
                    return false;
                return shim.GetMembers(method.Name).OfType<IMethodSymbol>().Any(m =>
                    m.IsStatic && m.DeclaredAccessibility == Accessibility.Public && !m.IsGenericMethod
                    && SymbolEqualityComparer.Default.Equals(m.ReturnType, method.ReturnType)
                    && m.Parameters.Length == method.Parameters.Length
                    && m.Parameters.Zip(method.Parameters).All(p =>
                        p.First.RefKind == p.Second.RefKind
                        && p.First.IsParams == p.Second.IsParams
                        && SymbolEqualityComparer.Default.Equals(p.First.Type, p.Second.Type)));

            case IPropertySymbol property:
                // Reads only: a shim property is get-only.
                if (callee.Parent is AssignmentExpressionSyntax assign && assign.Left == callee)
                    return false;
                return shim.GetMembers(property.Name).OfType<IPropertySymbol>().Any(p =>
                    p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && p.GetMethod is not null
                    && SymbolEqualityComparer.Default.Equals(p.Type, property.Type));

            default:
                return false;
        }
    }
}
