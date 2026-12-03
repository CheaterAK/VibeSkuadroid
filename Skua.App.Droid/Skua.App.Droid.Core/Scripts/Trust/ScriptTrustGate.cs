using Skua.App.Droid.Core.Engine;

namespace Skua.App.Droid.Core.Scripts;

/// <summary>The user's answer to "this script is not the community version".</summary>
public enum ScriptTrustAnswer
{
    Cancel,

    /// <summary>Run it this time (and through Skua's relogin restarts of that run); ask again next time.</summary>
    RunOnce,

    /// <summary>Remember this exact version; any change to it asks again.</summary>
    AlwaysTrust,
}

/// <summary>Asks the user about a script version that is not verified (the app's dialog). Must not block the caller's thread.</summary>
public interface IScriptTrustPrompt
{
    /// <param name="report">What was found.</param>
    /// <param name="allowRunOnce">Offer "Run once" (an attended start). False for the queue and the army, which run only versions trusted for good.</param>
    /// <param name="cancellationToken">Closes the question (answer Cancel).</param>
    Task<ScriptTrustAnswer> AskAsync(ScriptTrustReport report, bool allowRunOnce, CancellationToken cancellationToken);
}

/// <summary>A start that was not allowed because the script version is not verified.</summary>
public sealed class ScriptNotTrustedException : EngineException
{
    public ScriptNotTrustedException(string message, ScriptTrustReport report, bool declined)
        : base(message)
    {
        Report = report;
        Declined = declined;
    }

    public ScriptTrustReport Report { get; }

    /// <summary>The user answered Cancel (nothing to report as a failure).</summary>
    public bool Declined { get; }

    /// <summary>Messages of refused starts begin with this (the stop triage recognises them).</summary>
    public const string Prefix = "Not started: ";
}

/// <summary>A start refused without anyone to ask (queue, army, Skua's relogin restart).</summary>
/// <param name="Report">What was found.</param>
/// <param name="Message">The sentence shown in the log, the queue and the notification.</param>
public sealed record ScriptTrustRefusal(ScriptTrustReport Report, string Message);

/// <summary>
/// The check before a script runs: every start path of an engine goes through it. Attended starts ask
/// (<see cref="EnsureAllowedAsync"/> with a prompt); unattended ones (queue, army, Skua's relogin restart through
/// <see cref="CheckAtStart"/>) run only versions trusted for good (or the run the user allowed once, for Skua's restart
/// of it) and are refused otherwise, with <see cref="Refused"/> raised so the host can log and notify.
/// </summary>
public sealed class ScriptTrustGate
{
    private readonly object _lock = new();

    // The version the user allowed once, and whether that answer was given for an options compile and not yet used by a
    // start (the start right after it does not ask again; any later attended start does).
    private string? _runOnce;
    private bool _runOnceFresh;

    public ScriptTrustGate(ScriptTrustStore store, string scriptsRoot)
    {
        Store = store;
        ScriptsRoot = scriptsRoot;
        Resolver = ScriptProvenance.SimpleResolver(scriptsRoot);
    }

    public ScriptTrustStore Store { get; }

    public string ScriptsRoot { get; }

    /// <summary>The dialog (main process with a UI); null asks nobody (every unverified start is refused).</summary>
    public IScriptTrustPrompt? Prompt { get; set; }

    /// <summary>How includes resolve (the Skua host sets Skua's own resolver).</summary>
    public ScriptProvenance.Resolver Resolver { get; set; }

    /// <summary>A start was refused without asking (raised on the caller's thread).</summary>
    public event EventHandler<ScriptTrustRefusal>? Refused;

    /// <summary>Where other problems go (a choice that could not be saved).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Checks a script now (reads and hashes its files; call it off the UI thread).</summary>
    public ScriptTrustReport Inspect(string scriptPath) => ScriptProvenance.Inspect(scriptPath, ScriptsRoot, Store, Resolver);

    /// <summary>
    /// Before a start or an options compile by the app: returns when the script may run, else throws.
    /// <paramref name="attended"/> asks through <see cref="Prompt"/> (Run once / Always trust / Cancel); otherwise only a
    /// version trusted for good runs.
    /// </summary>
    /// <param name="scriptPath">The script.</param>
    /// <param name="attended">Someone started it and can be asked.</param>
    /// <param name="cancellationToken">Cancels the check (and closes an open question).</param>
    /// <param name="forOptions">An options compile: a "Run once" then also covers the start that follows it.</param>
    /// <exception cref="ScriptNotTrustedException">Refused, or the user chose Cancel.</exception>
    public async Task EnsureAllowedAsync(string scriptPath, bool attended, CancellationToken cancellationToken, bool forOptions = false)
    {
        if (!Store.CheckEnabled)
            return;
        ScriptTrustReport report = await Task.Run(() => Inspect(scriptPath), cancellationToken).ConfigureAwait(false);
        if (attended)
        {
            lock (_lock)
            {
                // Allowed once for the options compile just before this start: no second question.
                if (_runOnceFresh && !forOptions && string.Equals(_runOnce, report.Digest, StringComparison.Ordinal))
                {
                    _runOnceFresh = false;
                    return;
                }
                // Any other attended check ends an earlier "once".
                _runOnce = null;
                _runOnceFresh = false;
            }
        }
        if (!report.NeedsApproval || Store.IsTrusted(report.Digest!))
            return;
        IScriptTrustPrompt? prompt = Prompt;
        if (attended && prompt is not null)
        {
            ScriptTrustAnswer answer;
            try
            {
                answer = await prompt.AskAsync(report, allowRunOnce: true, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                answer = ScriptTrustAnswer.Cancel;
            }
            switch (answer)
            {
                case ScriptTrustAnswer.RunOnce:
                    lock (_lock)
                    {
                        _runOnce = report.Digest;
                        _runOnceFresh = forOptions;
                    }
                    return;
                case ScriptTrustAnswer.AlwaysTrust:
                    Trust(report);
                    return;
                default:
                    throw new ScriptNotTrustedException($"{ScriptNotTrustedException.Prefix}you chose not to run {report.ScriptName}.", report, declined: true);
            }
        }
        throw Refuse(report, attended);
    }

    /// <summary>
    /// For the queue and the army before they start (someone is there): asks about every script that would be refused
    /// unattended, offering only "Always trust". False when the user cancelled one (nothing is trusted after that one).
    /// </summary>
    public async Task<bool> ApproveForUnattendedAsync(IEnumerable<string> scriptPaths, CancellationToken cancellationToken)
    {
        if (!Store.CheckEnabled)
            return true;
        foreach (string path in scriptPaths.Distinct(StringComparer.Ordinal))
        {
            if (!File.Exists(path))
                continue;
            ScriptTrustReport report = await Task.Run(() => Inspect(path), cancellationToken).ConfigureAwait(false);
            if (!report.NeedsApproval || Store.IsTrusted(report.Digest!))
                continue;
            if (Prompt is not IScriptTrustPrompt prompt)
                return false;
            ScriptTrustAnswer answer = await prompt.AskAsync(report, allowRunOnce: false, cancellationToken).ConfigureAwait(false);
            if (answer != ScriptTrustAnswer.AlwaysTrust)
                return false;
            Trust(report);
        }
        return true;
    }

    /// <summary>
    /// At the moment Skua starts a script (any caller: the app after <see cref="EnsureAllowedAsync"/>, Skua's relogin
    /// restart, a restart by Skua itself), right before it reads the files. Null allows the start; otherwise the exception
    /// Skua returns for it. Allowed: check off, every file official, a version trusted for good, or the version the user
    /// allowed once (so Skua's relogin restart of that run goes on). Never asks: there may be nobody to answer.
    /// </summary>
    public Exception? CheckAtStart(string scriptPath)
    {
        if (!Store.CheckEnabled)
            return null;
        ScriptTrustReport report;
        try
        {
            report = Inspect(scriptPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new EngineException($"{ScriptNotTrustedException.Prefix}{Path.GetFileName(scriptPath)} could not be checked ({e.GetType().Name}).");
        }
        if (!report.NeedsApproval || Store.IsTrusted(report.Digest!))
            return null;
        lock (_lock)
        {
            if (string.Equals(_runOnce, report.Digest, StringComparison.Ordinal))
                return null;
        }
        return Refuse(report, attended: false);
    }

    /// <summary>Remembers the version for good. A store that cannot be written is reported, and the start goes on this once.</summary>
    private void Trust(ScriptTrustReport report)
    {
        try
        {
            Store.Trust(report.Digest!, report.ScriptName);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            lock (_lock)
                _runOnce = report.Digest;
            Log?.Invoke($"{report.ScriptName} could not be remembered as trusted ({e.Message}); it runs this time only.");
        }
    }

    private ScriptNotTrustedException Refuse(ScriptTrustReport report, bool attended)
    {
        string who = attended ? "nobody could be asked" : "unattended starts (queue, army, relogin restarts) run only versions you chose to always trust";
        string message = $"{ScriptNotTrustedException.Prefix}{report.ScriptName} is not a verified community version and {who}. "
            + "Start it from the Scripts page once and choose \"Always trust\", or sync community scripts. Unverified: "
            + string.Join(", ", report.Unverified.Take(5).Select(f => f.Display)) + (report.Unverified.Count > 5 ? ", ..." : ".");
        try
        {
            Refused?.Invoke(this, new ScriptTrustRefusal(report, message));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Logging or notifying must not change the outcome.
        }
        return new ScriptNotTrustedException(message, report, declined: false);
    }
}
