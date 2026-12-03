using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skua.App.Droid.Core.Platform;
using Skua.App.Droid.Core.Scripts;

namespace Skua.App.Droid.Core.ViewModels;

/// <summary>One unverified file in the dialog.</summary>
public sealed record ScriptTrustFileRow(string Path, string Origin);

/// <summary>
/// The "not the community version" dialog (an overlay over the whole app, see MainView): which files are not verified,
/// with Run once / Always trust this exact version / Cancel. The question is asked from any thread and waits without
/// blocking it; the properties change on the UI thread only. One question at a time: a new one cancels the open one.
/// </summary>
public sealed partial class ScriptTrustPromptViewModel : ObservableObject, IScriptTrustPrompt
{
    private readonly IUiDispatcher _dispatcher;
    private TaskCompletionSource<ScriptTrustAnswer>? _answer;

    public ScriptTrustPromptViewModel(IUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<ScriptTrustFileRow> _files = [];

    /// <summary>"Run once" is offered (a start by hand; the queue and the army run only versions trusted for good).</summary>
    [ObservableProperty]
    private bool _allowRunOnce;

    [ObservableProperty]
    private string _note = string.Empty;

    public Task<ScriptTrustAnswer> AskAsync(ScriptTrustReport report, bool allowRunOnce, CancellationToken cancellationToken)
    {
        TaskCompletionSource<ScriptTrustAnswer> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = cancellationToken.Register(() => _dispatcher.Post(() => Close(answer, ScriptTrustAnswer.Cancel)));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        _dispatcher.Post(() =>
        {
            if (answer.Task.IsCompleted)
                return;
            _answer?.TrySetResult(ScriptTrustAnswer.Cancel);
            _answer = answer;
            Title = report.Official.Available ? "Not the community version" : "Script not verified yet";
            Text = report.Explanation;
            Files = report.Unverified.Select(f => new ScriptTrustFileRow(f.Display, f.OriginText)).ToList();
            AllowRunOnce = allowRunOnce;
            Note = allowRunOnce
                ? "\"Always trust\" remembers this exact version: if any of these files changes, you are asked again. Unattended runs (queue, army, relogin restarts) need it."
                : "The queue and the army run unattended, so they only run versions you chose to always trust. If any of these files changes, you are asked again.";
            IsOpen = true;
        });
        return answer.Task;
    }

    [RelayCommand]
    private void RunOnce() => Answer(ScriptTrustAnswer.RunOnce);

    [RelayCommand]
    private void AlwaysTrust() => Answer(ScriptTrustAnswer.AlwaysTrust);

    [RelayCommand]
    private void Cancel() => Answer(ScriptTrustAnswer.Cancel);

    /// <summary>System back: cancels an open question. False when none was open.</summary>
    public bool CancelIfOpen()
    {
        if (!IsOpen)
            return false;
        Cancel();
        return true;
    }

    private void Answer(ScriptTrustAnswer value)
    {
        if (_answer is { } answer)
            Close(answer, value);
    }

    private void Close(TaskCompletionSource<ScriptTrustAnswer> answer, ScriptTrustAnswer value)
    {
        if (value == ScriptTrustAnswer.RunOnce && !AllowRunOnce && ReferenceEquals(answer, _answer))
            value = ScriptTrustAnswer.Cancel;
        if (ReferenceEquals(answer, _answer))
        {
            _answer = null;
            IsOpen = false;
        }
        answer.TrySetResult(value);
    }
}
