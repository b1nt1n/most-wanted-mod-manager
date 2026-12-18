using System.Diagnostics;

namespace NfsMwModTool.NewGui;

// Called on the UI thread. A cancelled CLI process must exit before the next check takes the game lock.
internal sealed class ModAnalysisQueue(
    Func<string, string, bool, CancellationToken, Task<ReadOnlyAnalysisResult>> analyze)
{
    private CancellationTokenSource? _current;

    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Cancel()
    {
        var previous = _current;
        _current = null;
        previous?.Cancel();
    }

    public void Start(string gamePath, string modPath, bool replace,
        Action<ReadOnlyAnalysisResult?, Exception?> completed)
    {
        Cancel();
        var request = new CancellationTokenSource();
        _current = request;
        Completion = RunAsync(Completion, request, gamePath, modPath, replace, completed);
    }

    private async Task RunAsync(Task previous, CancellationTokenSource request,
        string gamePath, string modPath, bool replace, Action<ReadOnlyAnalysisResult?, Exception?> completed)
    {
        try
        {
            try { await previous; }
            catch (Exception error) { Trace.WriteLine(error); }
            if (request.IsCancellationRequested) return;

            ReadOnlyAnalysisResult? result = null;
            Exception? failure = null;
            try { result = await analyze(gamePath, modPath, replace, request.Token); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
            catch (Exception error) { failure = error; }

            if (ReferenceEquals(_current, request) && !request.IsCancellationRequested)
                completed(result, failure);
        }
        finally
        {
            if (ReferenceEquals(_current, request)) _current = null;
            request.Dispose();
        }
    }
}
