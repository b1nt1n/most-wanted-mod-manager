using System.Diagnostics;
using System.Text;

if (args.Length == 5 && string.Equals(args[0], "hold-file", StringComparison.Ordinal))
{
    using var lockedFile = new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.None);
    File.WriteAllText(args[2], "ready", new UTF8Encoding(false));
    var releaseDeadline = DateTime.UtcNow.AddMinutes(2);
    while (!File.Exists(args[3]) && DateTime.UtcNow < releaseDeadline)
        Thread.Sleep(25);
    File.WriteAllText(args[4], "released", new UTF8Encoding(false));
    return File.Exists(args[3]) ? 0 : 70;
}

if (args.Length != 5 || !string.Equals(args[0], "stage-save", StringComparison.Ordinal))
{
    Console.Error.WriteLine("QA VLT host accepts only stage-save <vlted> <game> <script> <staging>.");
    return 64;
}

if (Environment.GetEnvironmentVariable("MWMM_QA_LOCK_TARGET") == "1")
{
    var target = Path.Combine(args[2], "CARS", "QA", "GEOMETRY.BIN");
    var ready = Environment.GetEnvironmentVariable("MWMM_QA_LOCK_READY")
        ?? throw new InvalidOperationException("Missing lock-ready marker path.");
    var release = Environment.GetEnvironmentVariable("MWMM_QA_LOCK_RELEASE")
        ?? throw new InvalidOperationException("Missing lock-release marker path.");
    var done = Environment.GetEnvironmentVariable("MWMM_QA_LOCK_DONE")
        ?? throw new InvalidOperationException("Missing lock-done marker path.");

    var helperStart = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    helperStart.ArgumentList.Add("hold-file");
    helperStart.ArgumentList.Add(target);
    helperStart.ArgumentList.Add(ready);
    helperStart.ArgumentList.Add(release);
    helperStart.ArgumentList.Add(done);
    using var helper = Process.Start(helperStart)
        ?? throw new InvalidOperationException("Could not start QA file-lock helper.");

    var readyDeadline = DateTime.UtcNow.AddSeconds(15);
    while (!File.Exists(ready) && !helper.HasExited && DateTime.UtcNow < readyDeadline)
        Thread.Sleep(25);
    if (!File.Exists(ready))
    {
        if (!helper.HasExited) helper.Kill(true);
        Console.Error.WriteLine("QA file-lock helper did not acquire the game asset.");
        return 71;
    }
}

Console.WriteLine("MWMM-VLT-RESULT status=unverified save=unverified commands=0 staged=0 errors=1");
return 0;
