using System.Text;
using Skua.App.Droid.Core.Scripts;

namespace Skua.App.Droid.Core.Scheduler;

/// <summary>Whose side a script stop is on.</summary>
public enum StopBlame
{
    /// <summary>Nothing went wrong: it finished, or someone stopped it.</summary>
    None,

    /// <summary>The script: an exception in its own code, or it stopped itself (CoreBots' own failure messages).</summary>
    Script,

    /// <summary>This app: an exception in the headless client, the bridge or Skua's code running on it, or a game call the headless client cannot answer.</summary>
    App,

    /// <summary>Setup: not logged in, items or bank missing, the script does not compile, network or server trouble, an unverified script refused.</summary>
    Setup,
}

/// <summary>Where a stack frame's code comes from.</summary>
public enum FrameOrigin
{
    /// <summary>A compiled script or include (loaded by the script load context).</summary>
    Script,

    /// <summary>This app and the headless client (Skua.App.Droid*, Skua.Core.Headless*).</summary>
    App,

    /// <summary>Skua's own libraries (Skua.Core and its models), running on the headless bridge.</summary>
    Skua,

    /// <summary>.NET and other libraries.</summary>
    Framework,
}

/// <summary>What is known when a script stopped.</summary>
public sealed record ScriptStopFacts
{
    /// <summary>The message the engine shows (an error, "Compile error: ...", a refusal), if any.</summary>
    public string? Message { get; init; }

    /// <summary>The exception's type name (the script's own exception, unwrapped), if the run ended with one.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>The exception's frames, where they were thrown first.</summary>
    public IReadOnlyList<FrameOrigin> Frames { get; init; } = [];

    /// <summary>The exception's stack trace text (for the details).</summary>
    public string? StackTrace { get; init; }

    /// <summary>The last lines the script, Skua and the dialogs logged, oldest first.</summary>
    public IReadOnlyList<string> RecentLog { get; init; } = [];

    /// <summary>Someone pressed Stop (the app, the notification, the queue, a logout).</summary>
    public bool StoppedByUser { get; init; }

    /// <summary>The account was in game when it stopped.</summary>
    public bool InGame { get; init; } = true;

    /// <summary>Game calls the headless client could not answer during the run (Flash gap log), "name (kind)".</summary>
    public IReadOnlyList<string> FlashGaps { get; init; } = [];
}

/// <summary>Why a script stopped, for the user.</summary>
/// <param name="Blame">Whose side it is on.</param>
/// <param name="Summary">One sentence.</param>
/// <param name="Details">The exception and its stack, the last log lines, the gaps: what to paste into a report.</param>
public sealed record StopVerdict(StopBlame Blame, string Summary, string Details)
{
    /// <summary>"Script problem", "App problem", "Setup", or empty.</summary>
    public string BlameText => Blame switch
    {
        StopBlame.Script => "Script problem",
        StopBlame.App => "App problem",
        StopBlame.Setup => "Setup",
        _ => string.Empty,
    };

    /// <summary>"Script problem: The script crashed: ..." (the summary alone when nothing went wrong).</summary>
    public string Headline => Blame == StopBlame.None ? Summary : $"{BlameText}: {Summary}";

    /// <summary>Who to tell, one sentence.</summary>
    public string Advice => Blame switch
    {
        StopBlame.Script => "Report it to the script's author (for community scripts, the auqw/Scripts community), with the details.",
        StopBlame.App => "Report it to VibeSkua (Settings > Tools > Diagnostics > Share), with the details.",
        StopBlame.Setup => "Fix the setup and start again; no bug report needed.",
        _ => string.Empty,
    };
}

/// <summary>
/// Classifies why a script stopped: the script's fault, this app's, or the setup. Uses the message, the exception type,
/// where the exception was thrown (the first frame that is not .NET's own: a script assembly, this app, or Skua's code
/// on the headless bridge) and the script's last log lines (CoreBots' own stop messages).
/// </summary>
public static class StopTriage
{
    /// <summary>Lines of the log the details carry.</summary>
    public const int LogLines = 15;

    private static readonly string[] s_networkTypes =
        ["SocketException", "HttpRequestException", "WebException", "AuthenticationException", "EndOfStreamException"];

    private static readonly string[] s_argumentTypes =
        ["ArgumentException", "ArgumentNullException", "ArgumentOutOfRangeException", "FormatException", "InvalidCastException", "KeyNotFoundException", "IndexOutOfRangeException"];

    // CoreBots' (and Skua's) own messages that mean the setup is not right: missing items, bank, login.
    private static readonly string[] s_setupPhrases =
    [
        "not logged in", "player logout", "Auto-Relogin failure", "relogin timed out", "logged out", "disconnected",
        "you do not have", "you don't have", "missing", "not found in your", "could not find", "not enough", "requires",
        "bank is not loaded", "load the bank", "inventory is full", "no space", "member", "level is too low",
    ];

    /// <summary>The verdict for a stop.</summary>
    public static StopVerdict Classify(ScriptStopFacts f)
    {
        string details = Details(f);
        string message = FirstLine(f.Message);

        // Refused by the script check: setup, not a failure of anyone's code.
        if (message.StartsWith(ScriptNotTrustedException.Prefix, StringComparison.Ordinal))
            return new(StopBlame.Setup, message, details);
        if (message.StartsWith("Compile error:", StringComparison.Ordinal))
        {
            string text = "The script does not compile: " + message["Compile error:".Length..].Trim();
            // A missing type or namespace may be a Windows-only API this app does not ship; still a setup question first.
            if (message.Contains("CS0246", StringComparison.Ordinal) || message.Contains("CS0234", StringComparison.Ordinal))
                text += " (it may use something this app does not include, or an include file is missing; sync community scripts)";
            return new(StopBlame.Setup, Sentence(text), details);
        }
        if (message.StartsWith("No script at", StringComparison.Ordinal) || message.Contains("script file does not exist", StringComparison.OrdinalIgnoreCase))
            return new(StopBlame.Setup, "The script file is missing (deleted or renamed?).", details);
        if (message.Contains("Wait for the login", StringComparison.Ordinal) || message.Contains("not logged in", StringComparison.OrdinalIgnoreCase))
            return new(StopBlame.Setup, "The account was not logged in.", details);
        if (message.Contains("compiler process", StringComparison.Ordinal) && message.Contains("could not be compiled", StringComparison.Ordinal))
            return new(StopBlame.App, Sentence(message), details);

        string? type = ShortType(f.ExceptionType);
        if (type is not null)
            return ClassifyException(f, type, message, details);

        if (f.StoppedByUser)
            return new(StopBlame.None, "Stopped.", details);

        // No exception: the script ended by itself. CoreBots says why in its last lines.
        string? reason = LastStopReason(f.RecentLog);
        if (!f.InGame)
            return new(StopBlame.Setup, "The account was disconnected when the script stopped" + (reason is null ? "." : $": {reason}"), details);
        if (reason is null)
            return new(StopBlame.None, "The script finished.", details);
        if (reason.Contains("stopped successfully", StringComparison.OrdinalIgnoreCase))
            return new(StopBlame.None, "The script finished.", details);
        if (s_setupPhrases.Any(p => reason.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return new(StopBlame.Setup, Sentence($"The script stopped itself: {reason}"), details);
        if (reason.Contains("crash", StringComparison.OrdinalIgnoreCase))
            return new(StopBlame.Script, Sentence($"The script stopped after an error: {reason}"), details);
        return new(StopBlame.Script, Sentence($"The script stopped itself: {reason}"), details);
    }

    /// <summary>A verdict from a message alone (the queue's results, which keep only the text).</summary>
    public static StopVerdict FromMessage(string? message)
    {
        string text = FirstLine(message);
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        string? type = colon > 0 && !text[..colon].Contains(' ', StringComparison.Ordinal) && text[..colon].EndsWith("Exception", StringComparison.Ordinal) ? text[..colon] : null;
        return Classify(new ScriptStopFacts { Message = message, ExceptionType = type });
    }

    private static StopVerdict ClassifyException(ScriptStopFacts f, string type, string message, string details)
    {
        string what = ErrorText.Summarize(message.Length > 0 ? (message.StartsWith(type, StringComparison.Ordinal) ? message : $"{type}: {message}") : type);
        if (type is "OutOfMemoryException")
            return new(StopBlame.Setup, "The device ran out of memory (close other apps, or run fewer accounts).", details);
        if (s_networkTypes.Contains(type) || (type is "TimeoutException" or "IOException" && !f.InGame))
            return new(StopBlame.Setup, "The network or the game server had a problem (" + type + ").", details);
        if (type is "OperationCanceledException" or "TaskCanceledException" or "ThreadInterruptedException")
            return f.StoppedByUser ? new(StopBlame.None, "Stopped.", details) : new(StopBlame.Script, "The script was cancelled while it waited.", details);

        // Where it was thrown: the first frame that is not .NET's own.
        FrameOrigin origin = f.Frames.FirstOrDefault(o => o != FrameOrigin.Framework, FrameOrigin.Framework);
        bool scriptInStack = f.Frames.Contains(FrameOrigin.Script);
        switch (origin)
        {
            case FrameOrigin.Script:
                return new(StopBlame.Script, what, details);
            case FrameOrigin.App:
                return new(StopBlame.App, Gap(f, $"The app's headless client failed under the script ({type})."), details);
            case FrameOrigin.Skua:
                // Skua's code refusing bad arguments is the script's doing; anything else broke on the headless bridge.
                if (s_argumentTypes.Contains(type) && scriptInStack && f.FlashGaps.Count == 0)
                    return new(StopBlame.Script, what, details);
                return new(StopBlame.App, Gap(f, $"Skua's code failed on the app's headless client ({type})."), details);
        }
        if (type is "PlatformNotSupportedException" or "NotSupportedException" or "NotImplementedException")
            return new(scriptInStack ? StopBlame.Script : StopBlame.App, what, details);
        // Thrown by .NET itself, called from the script: the script's.
        return new(scriptInStack || f.Frames.Count == 0 ? StopBlame.Script : StopBlame.App, what, details);
    }

    private static string Gap(ScriptStopFacts f, string text) =>
        f.FlashGaps.Count == 0 ? text : $"{text.TrimEnd('.')}: it asked the game for something the headless client cannot answer ({string.Join(", ", f.FlashGaps.Take(3))}).";

    // The last CoreBots-style "(Caller) message" line or a dialog shown just before the stop.
    private static string? LastStopReason(IReadOnlyList<string> log)
    {
        for (int i = log.Count - 1; i >= 0 && i >= log.Count - 8; i--)
        {
            string line = log[i].Trim();
            if (line.Length == 0)
                continue;
            int paren = line.IndexOf(") ", StringComparison.Ordinal);
            if (line.StartsWith('[') && paren > 0 && line.Contains(" (", StringComparison.Ordinal))
                return Trim(line[(paren + 2)..]);
            if (line.StartsWith("dialog", StringComparison.OrdinalIgnoreCase) || line.Contains("Bot stopped", StringComparison.Ordinal))
                return Trim(line);
        }
        return null;
    }

    private static string Details(ScriptStopFacts f)
    {
        StringBuilder sb = new();
        if (!string.IsNullOrWhiteSpace(f.Message))
            sb.AppendLine(f.Message.Trim());
        if (f.ExceptionType is not null && (f.Message is null || !f.Message.Contains(f.ExceptionType, StringComparison.Ordinal)))
            sb.AppendLine(f.ExceptionType);
        if (!string.IsNullOrWhiteSpace(f.StackTrace))
        {
            sb.AppendLine().AppendLine("Stack (where it was thrown first):");
            foreach (string line in f.StackTrace.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).Take(20))
                sb.AppendLine(line);
        }
        if (f.FlashGaps.Count > 0)
            sb.AppendLine().Append("Game calls the headless client could not answer: ").AppendLine(string.Join(", ", f.FlashGaps.Take(10)));
        if (f.RecentLog.Count > 0)
        {
            sb.AppendLine().AppendLine("Last log lines:");
            foreach (string line in f.RecentLog.TakeLast(LogLines))
                sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }

    private static string? ShortType(string? type) =>
        string.IsNullOrWhiteSpace(type) ? null : type[(type.LastIndexOf('.') + 1)..];

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        string t = text.Trim();
        int nl = t.IndexOf('\n');
        return nl < 0 ? t : t[..nl].TrimEnd('\r');
    }

    private static string Trim(string text) => text.Length > 200 ? text[..200] + "..." : text;

    private static string Sentence(string text) => text.TrimEnd().EndsWith('.') ? text.TrimEnd() : text.TrimEnd() + ".";
}
