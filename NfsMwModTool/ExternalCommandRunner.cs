using System.Diagnostics;

sealed record ExternalCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool Cancelled,
    bool OutputDrained,
    bool TerminationConfirmed);

static class ExternalCommandRunner
{
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromMinutes(10);

    public static ExternalCommandResult Run(
        ProcessStartInfo start,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {start.FileName}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var timedOut = false;
        var cancelled = false;
        var terminationConfirmed = true;
        try
        {
            process.WaitForExitAsync()
                .WaitAsync(timeout, cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        catch (TimeoutException)
        {
            timedOut = true;
            terminationConfirmed = Terminate(process);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            terminationConfirmed = Terminate(process);
        }

        try { Task.WaitAll(new Task[] { stdout, stderr }, KillWait); }
        catch { }
        return new ExternalCommandResult(
            process.HasExited ? process.ExitCode : -1,
            stdout.IsCompletedSuccessfully ? stdout.Result : "",
            stderr.IsCompletedSuccessfully ? stderr.Result : "",
            timedOut,
            cancelled,
            stdout.IsCompleted && stderr.IsCompleted,
            terminationConfirmed);
    }

    private static bool Terminate(Process process)
    {
        var confirmed = true;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { confirmed = false; }
        try
        {
            process.WaitForExit((int)KillWait.TotalMilliseconds);
            confirmed &= process.HasExited;
        }
        catch { confirmed = false; }
        return confirmed;
    }
}
