using System.Text.Json;

if (args.Length == 0 || args[0] is not ("mods" or "resume"))
{
    Console.Error.WriteLine("QA-only fake CLI supports only mods and resume.");
    return 2;
}

var statePath = Environment.GetEnvironmentVariable("MWMM_MANAGER_CONTINUE_QA_STATE");
if (string.IsNullOrWhiteSpace(statePath))
{
    Console.Error.WriteLine("MWMM_MANAGER_CONTINUE_QA_STATE is required.");
    return 2;
}

var gamePath = GetOption("--game");
var transactionPath = GetOption("--transaction");
if (string.IsNullOrWhiteSpace(transactionPath))
    transactionPath = Environment.GetEnvironmentVariable("MWMM_MANAGER_CONTINUE_QA_TX") ?? "";
var sourcePath = Environment.GetEnvironmentVariable("MWMM_MANAGER_CONTINUE_QA_MOD") ?? "C:\\qa\\unlimiter";
var completed = File.Exists(statePath)
    && string.Equals(File.ReadAllText(statePath).Trim(), "completed", StringComparison.OrdinalIgnoreCase);

if (args[0] == "mods")
{
    var state = completed ? "installed" : "awaiting-profile-save";
    var status = completed ? "установлен" : "ожидает сохранения профилей";
    Console.WriteLine(JsonSerializer.Serialize(new[]
    {
        new
        {
            Id = "unlimiter-qa",
            Name = "Unlimiter QA",
            SourcePath = sourcePath,
            GamePath = gamePath,
            TransactionPath = transactionPath,
            InstalledUtc = DateTimeOffset.UtcNow,
            Status = status,
            DirectFiles = 1,
            DatabaseFiles = 4,
            RestorableFiles = 1,
            HasMetadata = true,
            State = state,
            CanRecover = false,
            RecoveryIssues = Array.Empty<string>()
        }
    }));
    return 0;
}

File.WriteAllText(statePath, "completed");
Console.WriteLine(JsonSerializer.Serialize(new
{
    Success = true,
    AwaitingProfileSave = false,
    RecoveryRequired = false,
    TransactionPath = transactionPath,
    TransactionState = "installed",
    Messages = new[] { "QA ONLY: Continue installation completed." },
    Errors = Array.Empty<string>(),
    CopiedFiles = Array.Empty<string>(),
    Stages = Array.Empty<object>(),
    CancellationRequested = false,
    TimedOut = false
}));
return 0;

string GetOption(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : "";
}
