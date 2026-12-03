using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Skua.Core.Scripts;

/// <summary>
/// Rewrites a script's syntax tree at compile time, before Skua's compiler emits it (for example to redirect calls a
/// platform cannot honour to compatibility shims; see <see cref="Compat.ScriptMemberRedirector"/>).
/// </summary>
/// <remarks>
/// <para>Register one in the host's service collection. With none registered (the desktop) nothing is rewritten and the
/// compiled-script cache keys are exactly what they always were.</para>
/// <para>The rewriter's <see cref="Identity"/> is part of every compiled-script cache key (the script's and each
/// include's), so a change of rules compiles every script again instead of loading assemblies built under the old
/// rules. A rewrite should keep the tree's line structure (replace nodes on their own lines, keep trivia) so compile
/// errors still point at the user's lines.</para>
/// </remarks>
public interface IScriptCompileRewriter
{
    /// <summary>Identifies the rules (and anything else the output depends on). Changing it invalidates cached scripts.</summary>
    string Identity { get; }

    /// <summary>
    /// Returns <paramref name="tree"/> unchanged, or a rewritten tree to compile instead. <paramref name="compilation"/>
    /// contains <paramref name="tree"/> and the compile's references (for semantic lookups).
    /// </summary>
    SyntaxTree Rewrite(CSharpCompilation compilation, SyntaxTree tree);
}
