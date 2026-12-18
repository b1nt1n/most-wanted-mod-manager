using System.Diagnostics;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal sealed record ReadOnlyAnalysisResult(
    string Pipeline,
    int EntryCount,
    int BinaryScriptCount,
    int VltScriptCount,
    int QuestionCount,
    IReadOnlyList<InstallQuestionInfo> Questions,
    int WarningCount,
    int PlannedFileCount,
    int PlannedDatabaseFileCount,
    bool Blocked,
    bool RequiresExplicitUpgrade,
    bool ReplaceConflictingFiles,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> PlanSteps)
{
    public bool RequiresEdRegistration { get; init; }
    public bool HasHudConflict { get; init; }
    public bool LoaderChoiceAvailable { get; init; }
    public bool ReplaceLoader { get; init; }
    public string RegisteredCarName { get; init; } = "";
    public bool MatchesVersion13 { get; init; }
    public string SourceFingerprint { get; init; } = "";
    public string ReplacingTransaction { get; init; } = "";
    public string ReplacingSource { get; init; } = "";
    public int NewFileCount { get; init; }
    public IReadOnlyList<string> NewFiles { get; init; } = [];
    public IReadOnlyList<string> Replacements { get; init; } = [];
}

internal sealed record InstallQuestionInfo(
    string Id,
    string Source,
    string Kind,
    string Prompt,
    IReadOnlyList<string> Options,
    bool Required);

internal sealed record ComponentStatus(bool Binary, bool VltEd);

/// <summary>
/// Calls inspection, dry-run planning, and component setup without writing to the game.
/// </summary>
internal sealed class ReadOnlyAnalysisService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(135);
    private static readonly TimeSpan CancelGracePeriod = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan KillGracePeriod = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan OrphanReadOnlyProcessWait = TimeSpan.FromMinutes(3);
    private const int MaxStandardOutputChars = 8 * 1024 * 1024;
    private const int MaxStandardErrorChars = 1024 * 1024;

    private readonly string? _configuredCliPath;

    public ReadOnlyAnalysisService(string? cliPath = null) => _configuredCliPath = cliPath;

    public async Task<ReadOnlyAnalysisResult> AnalyzeAsync(
        string gamePath,
        string modPath,
        bool replaceConflictingFiles,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullGamePath = Path.GetFullPath(gamePath);
        var fullModPath = Path.GetFullPath(modPath);

        if (!Directory.Exists(fullGamePath))
            throw new DirectoryNotFoundException("Папка игры не найдена.");
        if (!File.Exists(Path.Combine(fullGamePath, "speed.exe")))
            throw new InvalidOperationException("В выбранной папке игры не найден speed.exe.");
        if (!Directory.Exists(fullModPath) && !File.Exists(fullModPath))
            throw new FileNotFoundException("Папка или архив мода не найдены.", fullModPath);

        var cliPath = ResolveCliPath();
        var operationRoot = Path.Combine(Path.GetTempPath(), "NfsMwModTool", "gui-readonly");
        var operationDirectory = Path.Combine(operationRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(operationDirectory);
        var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
        var preserveOperationDirectory = false;

        try
        {
            var planArguments = new List<string> { "plan", "--game", fullGamePath, "--mod", fullModPath, "--json", "--include-inspection" };
            if (replaceConflictingFiles) planArguments.Add("--replace");
            planArguments.AddRange(["--timeout-seconds", "120", "--cancel-file", cancelFile]);
            var plan = await RunGameReadAsync(
                cliPath,
                planArguments,
                cancelFile,
                cancellationToken).ConfigureAwait(false);
            EnsureCommandSucceeded("plan", plan, allowBlockedPlan: true);

            using var planJson = JsonDocument.Parse(plan.StandardOutput);
            var planned = planJson.RootElement;
            var fingerprint = GetString(planned, "SourceFingerprint", "");
            if (fingerprint.Length != 64 || !planned.TryGetProperty("Inspection", out var inspected))
                throw new InvalidDataException("Повторно распакуйте комплект программы. Версии файлов не совпадают.");
            var files = planned.GetProperty("Files").EnumerateArray().ToArray();
            return new ReadOnlyAnalysisResult(
                GetString(inspected, "Pipeline", "unknown"),
                GetArrayLength(inspected, "Entries"),
                GetArrayLength(inspected, "BinaryScripts"),
                GetArrayLength(inspected, "VltScripts"),
                GetArrayLength(inspected, "Questions"),
                GetQuestions(inspected, "Questions"),
                GetArrayLength(inspected, "Warnings"),
                GetArrayLength(planned, "Files"),
                GetArrayLength(planned, "DatabaseFiles"),
                GetBoolean(planned, "Blocked"),
                GetBoolean(planned, "RequiresExplicitUpgrade"),
                replaceConflictingFiles,
                GetStringArray(planned, "Conflicts"),
                GetStringArray(inspected, "Warnings"),
                GetObjectStringArray(planned, "Steps", "Message"))
            {
                MatchesVersion13 = GetBoolean(planned, "MatchesVersion13"),
                LoaderChoiceAvailable = GetBoolean(planned, "LoaderChoiceAvailable"),
                HasHudConflict = GetString(planned, "HudConflictWarning", "").Length > 0,
                RegisteredCarName = GetString(planned, "RegisteredCarName", ""),
                SourceFingerprint = fingerprint,
                ReplacingTransaction = GetString(planned, "ReplacingTransaction", ""),
                ReplacingSource = GetString(planned, "ReplacingSource", ""),
                NewFileCount = files.Count(file => GetString(file, "Status", "") == "new"),
                NewFiles = files.Where(file => GetString(file, "Status", "") == "new")
                    .Select(file => GetString(file, "Target", "")).Where(path => path.Length > 0).ToArray(),
                Replacements = files.Where(file => GetString(file, "Status", "") == "replace")
                    .Select(file => GetString(file, "Target", "")).ToArray(),
                RequiresEdRegistration = GetStringArray(planned, "Dependencies")
                    .Contains("Ed The Car Dealer", StringComparer.OrdinalIgnoreCase)
            };
        }
        catch (ReadOnlyProcessTerminationNotConfirmedException)
        {
            preserveOperationDirectory = true;
            throw;
        }
        finally
        {
            if (!preserveOperationDirectory) TryDeleteOperationDirectory(operationDirectory);
        }
    }

    public async Task<IReadOnlyList<ModManagerEntry>> GetManagedModsAsync(
        string gamePath,
        CancellationToken cancellationToken)
    {
        using var json = await ReadGameReportAsync("mods", gamePath, cancellationToken).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Backend mods report was not a JSON array.");
        return json.RootElement.EnumerateArray().Select(ModManagerEntry.FromJson).ToArray();
    }

    public async Task<bool> MatchesVersion13Async(string gamePath, CancellationToken cancellationToken)
    {
        using var json = await ReadGameReportAsync("doctor", gamePath, cancellationToken).ConfigureAwait(false);
        return GetBoolean(json.RootElement, "MatchesVersion13");
    }

    private async Task<JsonDocument> ReadGameReportAsync(
        string command, string gamePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullGamePath = Path.GetFullPath(gamePath);
        if (!Directory.Exists(fullGamePath) || !File.Exists(Path.Combine(fullGamePath, "speed.exe")))
            throw new InvalidOperationException("Папка игры со speed.exe недоступна.");

        var cliPath = ResolveCliPath();
        var operationRoot = Path.Combine(Path.GetTempPath(), "NfsMwModTool", "gui-readonly");
        var operationDirectory = Path.Combine(operationRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(operationDirectory);
        var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
        var preserveOperationDirectory = false;
        try
        {
            var result = await RunGameReadAsync(
                cliPath,
                [command, "--game", fullGamePath, "--json", "--timeout-seconds", "120", "--cancel-file", cancelFile],
                cancelFile,
                cancellationToken).ConfigureAwait(false);
            EnsureCommandSucceeded(command, result, allowBlockedPlan: false);
            return JsonDocument.Parse(result.StandardOutput);
        }
        catch (ReadOnlyProcessTerminationNotConfirmedException)
        {
            preserveOperationDirectory = true;
            throw;
        }
        finally
        {
            if (!preserveOperationDirectory) TryDeleteOperationDirectory(operationDirectory);
        }
    }

    public async Task<ComponentStatus> GetComponentsAsync(
        string gamePath, string? kind = null, string? archivePath = null, CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { kind is null ? "components" : "import-component", "--json" };
        if (!string.IsNullOrWhiteSpace(gamePath)) arguments.AddRange(["--game", gamePath]);
        if (kind is not null) arguments.AddRange(["--kind", kind, "--archive", archivePath!]);
        var cliPath = ResolveCliPath();
        var operationDirectory = Path.Combine(Path.GetTempPath(), "NfsMwModTool", "gui-readonly", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(operationDirectory);
        var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
        arguments.AddRange(["--cancel-file", cancelFile]);
        var preserveOperationDirectory = false;
        try
        {
            var result = await RunCommandAsync(cliPath, arguments, cancelFile, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(result.StandardOutput);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(json.RootElement.GetProperty("Errors")[0].GetString());
            return json.RootElement.Deserialize<ComponentStatus>()
                ?? throw new InvalidDataException("The backend returned no component status.");
        }
        catch (ReadOnlyProcessTerminationNotConfirmedException)
        {
            preserveOperationDirectory = true;
            throw;
        }
        finally
        {
            if (!preserveOperationDirectory) TryDeleteOperationDirectory(operationDirectory);
        }
    }

    private static async Task<CommandResult> RunGameReadAsync(
        string cliPath, IReadOnlyList<string> arguments, string cancelFile, CancellationToken cancellationToken)
    {
        const int gameOperationBusy = 11;
        var result = await RunCommandAsync(cliPath, arguments, cancelFile, cancellationToken).ConfigureAwait(false);
        for (var delay = 150; result.ExitCode == gameOperationBusy && delay <= 2400; delay *= 2)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            result = await RunCommandAsync(cliPath, arguments, cancelFile, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private string ResolveCliPath() => CliLocator.Resolve(_configuredCliPath);

    private static async Task<CommandResult> RunCommandAsync(
        string cliPath,
        IReadOnlyList<string> arguments,
        string cancelFile,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo };
        var ownershipTransferred = false;
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Не удалось запустить backend NfsMwModTool.");

            var outputTask = ReadBoundedAsync(process.StandardOutput, MaxStandardOutputChars);
            var errorTask = ReadBoundedAsync(process.StandardError, MaxStandardErrorChars);
            using var timeout = new CancellationTokenSource(CommandTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || timeout.IsCancellationRequested)
            {
                var terminationConfirmed = await RequestCancellationAndWaitAsync(process, cancelFile).ConfigureAwait(false);
                if (!terminationConfirmed)
                {
                    ownershipTransferred = true;
                    ScheduleReadOnlyProcessCleanup(process, Path.GetDirectoryName(cancelFile)!, outputTask, errorTask);
                    throw new ReadOnlyProcessTerminationNotConfirmedException(
                        "Read-only backend could not be confirmed stopped; temporary files were left for safe cleanup.");
                }

                try { await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                throw new TimeoutException("Анализ превысил допустимое время ожидания.");
            }

            var standardOutput = await outputTask.ConfigureAwait(false);
            var standardError = await errorTask.ConfigureAwait(false);
            if (standardOutput.Truncated || standardError.Truncated)
                throw new InvalidDataException("Backend вернул слишком большой отчёт анализа; результат не был применён к интерфейсу.");

            return new CommandResult(process.ExitCode, standardOutput.Text, standardError.Text);
        }
        finally
        {
            if (!ownershipTransferred) process.Dispose();
        }
    }

    internal static async Task<bool> RequestCancellationAndWaitAsync(
        Process process,
        string cancelFile,
        Action<Process>? killProcess = null,
        TimeSpan? cancelGracePeriod = null,
        TimeSpan? killGracePeriod = null)
    {
        var cancelGrace = cancelGracePeriod ?? CancelGracePeriod;
        var killGrace = killGracePeriod ?? KillGracePeriod;
        if (process.HasExited) return true;
        try
        {
            await File.WriteAllTextAsync(cancelFile, "cancel").ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        try
        {
            await process.WaitForExitAsync().WaitAsync(cancelGrace).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { }

        if (!process.HasExited)
        {
            try
            {
                if (killProcess is null) process.Kill(entireProcessTree: true);
                else killProcess(process);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or ArgumentException)
            {
                if (process.HasExited) return true;
            }
        }
        try
        {
            await process.WaitForExitAsync().WaitAsync(killGrace).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return process.HasExited;
        }
    }

    internal static void ScheduleReadOnlyProcessCleanup(
        Process process,
        string operationDirectory,
        Task outputTask,
        Task errorTask)
    {
        ObserveFault(outputTask);
        ObserveFault(errorTask);
        _ = Task.Run(async () =>
        {
            try
            {
                await process.WaitForExitAsync().WaitAsync(OrphanReadOnlyProcessWait).ConfigureAwait(false);
                try { await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                TryDeleteOperationDirectory(operationDirectory);
            }
            catch (TimeoutException)
            {
                // Leave the request directory in place if the process may still use it.
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"Read-only process cleanup failed: {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        });
    }

    private static void ObserveFault(Task task) => _ = task.ContinueWith(
        completed => _ = completed.Exception,
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private static void TryDeleteOperationDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ReadOnlyProcessTerminationNotConfirmedException : IOException
    {
        public ReadOnlyProcessTerminationNotConfirmedException(string message) : base(message) { }
    }

    private static async Task<BoundedText> ReadBoundedAsync(StreamReader reader, int maxCharacters)
    {
        var buffer = new char[8192];
        var text = new StringBuilder(Math.Min(maxCharacters, 16 * 1024));
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false)) > 0)
        {
            var remaining = maxCharacters - text.Length;
            if (remaining > 0) text.Append(buffer, 0, Math.Min(read, remaining));
            if (read > remaining) truncated = true;
        }
        return new BoundedText(text.ToString(), truncated);
    }

    private static void EnsureCommandSucceeded(string command, CommandResult result, bool allowBlockedPlan)
    {
        if (result.ExitCode == 0 || (allowBlockedPlan && result.ExitCode == 2)) return;
        var details = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        details = details.Trim();
        if (details.Length > 1600) details = details[..1600] + "…";
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
            ? $"Команда {command} завершилась с кодом {result.ExitCode}."
            : $"Команда {command} завершилась с кодом {result.ExitCode}: {details}");
    }

    private static int GetArrayLength(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.GetArrayLength()
            : 0;

    private static string GetString(JsonElement element, string propertyName, string fallback) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static bool GetBoolean(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray()
            : [];

    private static IReadOnlyList<InstallQuestionInfo> GetQuestions(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];

        return value.EnumerateArray()
            .Where(question => question.ValueKind == JsonValueKind.Object)
            .Select((question, index) =>
            {
                var source = GetString(question, "Source", "");
                var kind = GetString(question, "Kind", "combobox");
                var prompt = GetString(question, "Prompt", "Параметр мода");
                var id = GetString(question, "Id", $"legacy:{source}:{kind}:{index}:{prompt}");
                var required = question.TryGetProperty("Required", out var requiredElement)
                    ? requiredElement.ValueKind == JsonValueKind.True
                    : kind.Equals("combobox", StringComparison.OrdinalIgnoreCase)
                        || kind.Equals("radiobutton", StringComparison.OrdinalIgnoreCase);
                return new InstallQuestionInfo(
                    id,
                    source,
                    kind,
                    prompt,
                    GetStringArray(question, "Options"),
                    required);
            })
            .ToArray();
    }

    private static IReadOnlyList<string> GetObjectStringArray(JsonElement element, string propertyName, string valuePropertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty(valuePropertyName, out var text) && text.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty(valuePropertyName).GetString() ?? "")
                .ToArray()
            : [];

    private sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);
    private sealed record BoundedText(string Text, bool Truncated);
}
