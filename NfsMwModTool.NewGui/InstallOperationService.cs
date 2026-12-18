using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal sealed record SaveBackupInfo(string Id, DateTimeOffset CreatedUtc, string Reason, string ModName,
    IReadOnlyList<string> Profiles, int FileCount, long Bytes, bool Valid, string[]? CompatibilityWarning = null);
internal sealed record RestoreWarning(string? BackupId, string[] Profiles);
internal sealed record SaveBackupResult(string SavePath, string BackupPath, IReadOnlyList<SaveBackupInfo> Backups,
    bool Changed, string? Error, RestoreWarning? InterruptedRestore = null);

internal sealed record InstallStageOutcome(
    string Stage,
    string Status,
    string Summary,
    IReadOnlyList<string> Diagnostics,
    bool TerminationConfirmed);

internal sealed record InstallOperationOutcome(
    bool Success,
    bool AwaitingProfileSave,
    bool RecoveryRequired,
    string TransactionPath,
    IReadOnlyList<string> Messages,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> CopiedFiles,
    IReadOnlyList<InstallStageOutcome> Stages,
    int ExitCode,
    bool CancellationRequested,
    bool TimedOut,
    string Details,
    string OperationLogPath,
    string TransactionState = "unknown",
    (string Previous, string Current)? SavePathChange = null);

/// <summary>
/// Executes the existing CLI transaction commands. Once a mutating command has
/// started, cancellation is cooperative and the process is never force-killed:
/// the UI waits for the backend to finish its rollback/transaction handling.
/// </summary>
internal sealed class InstallOperationService
{
    private const int AwaitingProfileSaveExitCode = 10;
    private const int ExternalStageTimeoutSeconds = 3600;
    private const int MaxStandardOutputChars = 32 * 1024 * 1024;
    private const int MaxStandardErrorChars = 2 * 1024 * 1024;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromHours(3);
    private readonly string? _configuredCliPath;

    public InstallOperationService(string? cliPath = null) => _configuredCliPath = cliPath;

    internal async Task<SaveBackupResult> RunSaveCommandAsync(
        string gamePath, string command, string? id = null, string? profile = null)
    {
        if (command is not ("saves" or "backup-saves" or "restore-saves"))
            throw new ArgumentOutOfRangeException(nameof(command));
        var arguments = new List<string> { command, "--game", Path.GetFullPath(gamePath), "--json" };
        if (command == "restore-saves")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            arguments.AddRange(["--backup", id, "--apply"]);
            if (profile != null) arguments.AddRange(["--profile", profile]);
        }
        var directory = CreateOperationDirectory();
        try
        {
            var result = await RunMutatingCommandAsync(ResolveCliPath(), arguments, directory,
                Path.Combine(directory, "cancel.signal"), CancellationToken.None).ConfigureAwait(false);
            if (!result.OutputTruncated && result.ProcessExited
                && JsonSerializer.Deserialize<SaveBackupResult>(result.StandardOutput) is { Backups: not null } response
                && (result.ExitCode == 0 || response.Error != null))
                return response;
            throw new InvalidDataException("The save operation returned no status.");
        }
        finally { TryDeleteOperationDirectory(directory); }
    }

    public Task<InstallOperationOutcome> InstallAsync(
        string gamePath,
        string modPath,
        bool replaceConflicts,
        bool upgrade,
        bool guided,
        IReadOnlyDictionary<string, string> answers,
        CancellationToken cancellationToken,
        ReadOnlyAnalysisResult? review = null) =>
        RunInstallCommandAsync(gamePath, modPath, replaceConflicts, upgrade, guided, answers, cancellationToken, review);

    public Task<InstallOperationOutcome> ResumeAsync(
        string gamePath,
        string transactionPath,
        CancellationToken cancellationToken) =>
        RunResumeCommandAsync(gamePath, transactionPath, cancellationToken);

    internal static bool HasCarFiles(ModManagerEntry entry)
    {
        // The inventory only gives file counts. Check the selected mod's targets, not its display name.
        bool HasCarTarget(string journal)
        {
            using var stream = File.Open(Path.Combine(entry.TransactionPath, journal),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var data = JsonDocument.Parse(stream);
            return data.RootElement.TryGetProperty("Files", out var files) && files.EnumerateArray().Any(file =>
                GetString(file, "Target", "").Split('\\', '/') is [var root, var car, _, ..]
                && root.Equals("CARS", StringComparison.OrdinalIgnoreCase)
                && !car.Equals("WHEELS", StringComparison.OrdinalIgnoreCase));
        }

        try
        {
            return HasCarTarget("transaction.json") || entry.DatabaseFiles > 0 && HasCarTarget("guided-database.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal async Task<ManagedModActionOutcome> RunManagedModActionAsync(
        string command,
        string gamePath,
        string transactionPath)
    {
        if (command is not ("disable" or "enable" or "remove" or "rollback" or "recover" or "forget"))
            throw new ArgumentOutOfRangeException(nameof(command), "Unsupported managed-mod action.");

        var fullGamePath = Path.GetFullPath(gamePath);
        var fullTransactionPath = Path.GetFullPath(transactionPath);
        if (!Directory.Exists(fullGamePath) || !File.Exists(Path.Combine(fullGamePath, "speed.exe")))
            throw new InvalidOperationException("Папка игры со speed.exe недоступна.");
        if (!Directory.Exists(fullTransactionPath))
            throw new DirectoryNotFoundException("Папка транзакции не найдена.");

        var cliPath = ResolveCliPath();
        var operationDirectory = CreateOperationDirectory();
        var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
        var arguments = new[]
        {
            command, "--game", fullGamePath, "--transaction", fullTransactionPath, "--json"
        };
        var safeToDeleteOperationDirectory = false;
        try
        {
            // These legacy CLI actions do not accept a cancel-file. Do not expose
            // cancellation that could abandon a writer halfway through a state change.
            var raw = await RunMutatingCommandAsync(cliPath, arguments, operationDirectory,
                cancelFile, CancellationToken.None).ConfigureAwait(false);
            safeToDeleteOperationDirectory = raw.ProcessExited;
            var outcome = ParseManagedModAction(command, fullTransactionPath, raw);
            var logPath = SaveManagedModActionLog(command, fullGamePath, fullTransactionPath,
                arguments, raw, outcome);
            return outcome with { OperationLogPath = logPath };
        }
        finally
        {
            if (safeToDeleteOperationDirectory)
                TryDeleteOperationDirectory(operationDirectory);
        }
    }

    private async Task<InstallOperationOutcome> RunInstallCommandAsync(
        string gamePath,
        string modPath,
        bool replaceConflicts,
        bool upgrade,
        bool guided,
        IReadOnlyDictionary<string, string> answers,
        CancellationToken cancellationToken,
        ReadOnlyAnalysisResult? review)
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
        var command = upgrade ? "upgrade" : "install";
        var operationDirectory = CreateOperationDirectory();
        var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
        var arguments = new List<string>
        {
            command, "--game", fullGamePath, "--mod", fullModPath, "--apply", "--json"
        };
        if (replaceConflicts) arguments.Add("--replace");
        if (review is { LoaderChoiceAvailable: true, ReplaceLoader: true }) arguments.Add("--replace-loader");
        if (review is not null)
        {
            arguments.AddRange(["--expected-source", review.SourceFingerprint]);
            if (upgrade) arguments.AddRange(["--expected-transaction", review.ReplacingTransaction]);
        }
        if (guided)
        {
            var answersFile = Path.Combine(operationDirectory, "answers.json");
            try
            {
                await File.WriteAllTextAsync(answersFile,
                    JsonSerializer.Serialize(answers, new JsonSerializerOptions { WriteIndented = true }),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                TryDeleteOperationDirectory(operationDirectory);
                throw;
            }
            arguments.Add("--guided");
            arguments.AddRange(["--answers-file", answersFile]);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            TryDeleteOperationDirectory(operationDirectory);
            cancellationToken.ThrowIfCancellationRequested();
        }
        arguments.AddRange(["--timeout-seconds", ExternalStageTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--cancel-file", cancelFile]);

        return await RunAndRecordAsync(cliPath, command, arguments, fullGamePath, fullModPath,
            operationDirectory, cancelFile, cancellationToken).ConfigureAwait(false);
    }

    private async Task<InstallOperationOutcome> RunResumeCommandAsync(
        string gamePath,
        string transactionPath,
        CancellationToken cancellationToken)
    {
        var fullGamePath = Path.GetFullPath(gamePath);
        var fullTransactionPath = Path.GetFullPath(transactionPath);
        if (!Directory.Exists(fullGamePath) || !File.Exists(Path.Combine(fullGamePath, "speed.exe")))
            throw new InvalidOperationException("Корневая папка игры со speed.exe недоступна.");
        if (!Directory.Exists(fullTransactionPath))
            throw new DirectoryNotFoundException("Папка транзакции для продолжения не найдена.");

        var cliPath = ResolveCliPath();
        const string command = "resume";
        var operationDirectory = CreateOperationDirectory();
        var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
        var arguments = new List<string>
        {
            command, "--game", fullGamePath, "--transaction", fullTransactionPath, "--json",
            "--timeout-seconds", ExternalStageTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--cancel-file", cancelFile
        };

        if (cancellationToken.IsCancellationRequested)
        {
            TryDeleteOperationDirectory(operationDirectory);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return await RunAndRecordAsync(cliPath, command, arguments, fullGamePath, "",
            operationDirectory, cancelFile, cancellationToken).ConfigureAwait(false);
    }

    private async Task<InstallOperationOutcome> RunAndRecordAsync(
        string cliPath,
        string command,
        IReadOnlyList<string> arguments,
        string gamePath,
        string modPath,
        string operationDirectory,
        string cancelFile,
        CancellationToken cancellationToken)
    {
        var safeToDeleteOperationDirectory = true;
        try
        {
            var commandResult = await RunMutatingCommandAsync(cliPath, arguments, operationDirectory,
                cancelFile, cancellationToken).ConfigureAwait(false);
            safeToDeleteOperationDirectory = commandResult.ProcessExited;
            var outcome = ParseOutcome(command, commandResult);
            var logPath = SaveOperationLog(command, gamePath, modPath, arguments, commandResult, outcome);
            return outcome with { OperationLogPath = logPath };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !File.Exists(cancelFile))
        {
            safeToDeleteOperationDirectory = true;
            throw;
        }
        catch
        {
            safeToDeleteOperationDirectory = false;
            throw;
        }
        finally
        {
            // The directory contains only this operation's private answers and cancel signal.
            // Retain it if process completion was not confirmed, so cancellation evidence survives.
            if (safeToDeleteOperationDirectory)
            {
                TryDeleteOperationDirectory(operationDirectory);
            }
        }
    }

    private static void TryDeleteOperationDirectory(string operationDirectory)
    {
        try
        {
            if (Directory.Exists(operationDirectory))
                Directory.Delete(operationDirectory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<MutatingCommandResult> RunMutatingCommandAsync(
        string cliPath,
        IReadOnlyList<string> arguments,
        string operationDirectory,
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

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить backend NfsMwModTool.");

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxStandardOutputChars);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxStandardErrorChars);
        using var timeout = new CancellationTokenSource(OperationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var cancellationRequested = false;
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || timeout.IsCancellationRequested)
        {
            cancellationRequested = true;
            timedOut = timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            await WriteCancelSignalAsync(cancelFile).ConfigureAwait(false);

            // This is a writer. Keep draining and wait for the CLI to complete its
            // transaction/rollback instead of terminating it after an arbitrary delay.
            await process.WaitForExitAsync().ConfigureAwait(false);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new MutatingCommandResult(process.ExitCode, stdout.Text, stderr.Text,
            stdout.Truncated || stderr.Truncated, cancellationRequested, timedOut, process.HasExited);
    }

    private static async Task WriteCancelSignalAsync(string cancelFile)
    {
        try
        {
            await File.WriteAllTextAsync(cancelFile, "cancel").ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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

    internal static InstallOperationOutcome ParseOutcome(string command, MutatingCommandResult result)
    {
        if (result.OutputTruncated)
        {
            var details = "Backend returned an oversized operation result; final state is unconfirmed.\n" +
                result.StandardError;
            return Failure(command, result, details, recoveryRequired: true);
        }

        try
        {
            using var json = JsonDocument.Parse(result.StandardOutput);
            var root = json.RootElement;
            if (!root.TryGetProperty("Success", out var successElement)
                || successElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Failure(command, result,
                    "Backend JSON did not contain a typed Success field.\n" + result.StandardOutput,
                    recoveryRequired: false);
            }

            var success = successElement.GetBoolean();
            var reportedAwaitingProfileSave = TryGetBoolean(root, "AwaitingProfileSave");
            var awaitingProfileSave = reportedAwaitingProfileSave && result.ExitCode == AwaitingProfileSaveExitCode;
            var transactionPath = GetString(root, "TransactionPath", "");
            var transactionState = GetString(root, "TransactionState", "unknown");
            var messages = GetStringArray(root, "Messages");
            var errors = GetStringArray(root, "Errors");
            var copiedFiles = GetStringArray(root, "CopiedFiles");
            var stages = GetStages(root);
            var rolledBack = transactionState.Equals("rolledback", StringComparison.OrdinalIgnoreCase);
            // An upgrade can roll back the replacement but leave the previous version awaiting recovery.
            var restoreFailed = command == "upgrade" && errors.Any(error =>
                error.StartsWith("Previous installation could not be restored:", StringComparison.Ordinal)
                || error.StartsWith("upgrade failed and recovery also failed:", StringComparison.Ordinal));
            var recoveryRequired = stages.Any(stage => !stage.TerminationConfirmed)
                || TryGetBoolean(root, "RecoveryRequired") || restoreFailed
                || transactionState.Equals("recovery-required", StringComparison.OrdinalIgnoreCase)
                || (!rolledBack && stages.Any(stage =>
                    stage.Status.Equals("RecoveryRequired", StringComparison.OrdinalIgnoreCase)));

            var acceptedSuccess = success && result.ExitCode == 0;
            if (!acceptedSuccess && !awaitingProfileSave && errors.Count == 0)
                errors = [$"{command} exited with code {result.ExitCode} without a confirmed successful result."];

            var details = FormatDetails(command, result.StandardOutput, result.StandardError, result.ExitCode,
                result.CancellationRequested, result.TimedOut);
            return new InstallOperationOutcome(acceptedSuccess, awaitingProfileSave, recoveryRequired,
                transactionPath, messages, errors, copiedFiles, stages, result.ExitCode,
                result.CancellationRequested, result.TimedOut, details, "", transactionState,
                acceptedSuccess ? GetSavePathChange(root) : null);
        }
        catch (JsonException)
        {
            var details = string.Join(Environment.NewLine,
                string.IsNullOrWhiteSpace(result.StandardOutput) ? "Backend did not return JSON." : result.StandardOutput,
                result.StandardError);
            return Failure(command, result, details, recoveryRequired: false);
        }
    }

    private static InstallOperationOutcome Failure(
        string command,
        MutatingCommandResult result,
        string details,
        bool recoveryRequired)
    {
        IReadOnlyList<string> errors = string.IsNullOrWhiteSpace(details)
            ? new[] { $"{command} exited with code {result.ExitCode}." }
            : new[] { details.Trim() };
        return new InstallOperationOutcome(false, false, recoveryRequired, "", [], errors, [], [],
            result.ExitCode, result.CancellationRequested, result.TimedOut,
            FormatDetails(command, result.StandardOutput, result.StandardError, result.ExitCode,
                result.CancellationRequested, result.TimedOut), "");
    }

    private static string SaveOperationLog(
        string command,
        string gamePath,
        string modPath,
        IReadOnlyList<string> arguments,
        MutatingCommandResult raw,
        InstallOperationOutcome outcome)
    {
        try
        {
            var directory = GuiSettings.OperationLogsDirectory;
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.json");
            var temporary = file + ".tmp";
            var entry = new
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Command = command,
                GamePath = gamePath,
                ModPath = modPath,
                Arguments = arguments,
                raw.ExitCode,
                raw.CancellationRequested,
                raw.TimedOut,
                raw.OutputTruncated,
                StandardOutput = raw.StandardOutput,
                StandardError = raw.StandardError,
                Outcome = new
                {
                    outcome.Success,
                    outcome.AwaitingProfileSave,
                    outcome.RecoveryRequired,
                    outcome.TransactionPath,
                    outcome.TransactionState,
                    outcome.Messages,
                    outcome.Errors,
                    outcome.CopiedFiles,
                    outcome.Stages
                }
            };
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, file);
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
        }
    }

    private static (string Previous, string Current)? GetSavePathChange(JsonElement root)
    {
        if (!root.TryGetProperty("SavePathChange", out var change) || change.ValueKind != JsonValueKind.Object)
            return null;
        var previous = GetString(change, "Previous", "");
        var current = GetString(change, "Current", "");
        return previous.Length > 0 && current.Length > 0 && !previous.Equals(current, StringComparison.OrdinalIgnoreCase)
            ? (previous, current) : null;
    }

    private static ManagedModActionOutcome ParseManagedModAction(
        string command,
        string transactionPath,
        MutatingCommandResult result)
    {
        var details = FormatDetails(command, result.StandardOutput, result.StandardError, result.ExitCode,
            result.CancellationRequested, result.TimedOut);
        if (result.OutputTruncated)
            return new ManagedModActionOutcome(command, false, true, "unknown", transactionPath,
                [], ["Backend output was truncated; final mod state is unconfirmed."], result.ExitCode,
                result.TimedOut, details);

        try
        {
            using var json = JsonDocument.Parse(result.StandardOutput);
            var root = json.RootElement;
            var errors = new List<string>();
            var messages = new List<string>();
            var retained = new List<string>();
            var state = GetString(root, "State", "unknown");
            bool reportedSuccess;

            if (command.Equals("recover", StringComparison.OrdinalIgnoreCase))
            {
                if (!root.TryGetProperty("results", out var recoveryResults)
                    || recoveryResults.ValueKind != JsonValueKind.Array)
                {
                    return new ManagedModActionOutcome(command, false, true, "recovery-required",
                        transactionPath, [], ["Backend recovery JSON has no results array."], result.ExitCode,
                        result.TimedOut, details);
                }

                var results = recoveryResults.EnumerateArray().ToArray();
                reportedSuccess = results.Length > 0 && results.All(item =>
                    item.TryGetProperty("Success", out var success) && success.ValueKind == JsonValueKind.True);
                foreach (var item in results)
                {
                    errors.AddRange(GetStringArray(item, "Errors"));
                    errors.AddRange(GetStringArray(item, "Conflicts"));
                    messages.AddRange(GetStringArray(item, "RestoredFiles"));
                    retained.AddRange(GetStringArray(item, "RetainedFiles"));
                }
            }
            else
            {
                if (!root.TryGetProperty("Success", out var success)
                    || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return new ManagedModActionOutcome(command, false, true, state, transactionPath,
                        [], ["Backend JSON did not contain a typed Success field."], result.ExitCode,
                        result.TimedOut, details);
                }
                reportedSuccess = success.GetBoolean();
                errors.AddRange(GetStringArray(root, "Errors"));
                errors.AddRange(GetStringArray(root, "Conflicts"));
                messages.AddRange(GetStringArray(root, "ChangedFiles"));
                messages.AddRange(GetStringArray(root, "RestoredFiles"));
                retained.AddRange(GetStringArray(root, "RetainedFiles"));
            }

            var acceptedSuccess = reportedSuccess && result.ExitCode == 0;
            if (acceptedSuccess && (command is "remove" or "rollback" or "recover"))
                state = "rolledback";
            var recoveryRequired = state.Equals("recovery-required", StringComparison.OrdinalIgnoreCase)
                || command.Equals("recover", StringComparison.OrdinalIgnoreCase) && !acceptedSuccess;
            if (!acceptedSuccess && errors.Count == 0)
                errors.Add($"{command} exited with code {result.ExitCode} without a confirmed successful result.");
            var paths = acceptedSuccess ? GetSavePathChange(root) : null;
            return new ManagedModActionOutcome(command, acceptedSuccess, recoveryRequired, state,
                transactionPath, messages, errors, result.ExitCode, result.TimedOut, details, SavePathChange: paths,
                RetainedFiles: acceptedSuccess && retained.Count > 0 ? retained : null);
        }
        catch (JsonException)
        {
            return new ManagedModActionOutcome(command, false, true, "unknown", transactionPath,
                [], ["Backend did not return valid JSON; final mod state is unconfirmed."], result.ExitCode,
                result.TimedOut, details);
        }
    }

    private static string SaveManagedModActionLog(
        string command,
        string gamePath,
        string transactionPath,
        IReadOnlyList<string> arguments,
        MutatingCommandResult raw,
        ManagedModActionOutcome outcome)
    {
        try
        {
            var directory = GuiSettings.OperationLogsDirectory;
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.json");
            var temporary = file + ".tmp";
            var entry = new
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Command = command,
                GamePath = gamePath,
                TransactionPath = transactionPath,
                Arguments = arguments,
                raw.ExitCode,
                raw.CancellationRequested,
                raw.TimedOut,
                raw.OutputTruncated,
                StandardOutput = raw.StandardOutput,
                StandardError = raw.StandardError,
                Outcome = new
                {
                    outcome.Success,
                    outcome.RecoveryRequired,
                    outcome.State,
                    outcome.TransactionPath,
                    outcome.Messages,
                    outcome.Errors
                }
            };
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, file);
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
        }
    }

    private static string FormatDetails(string command, string stdout, string stderr, int exitCode,
        bool cancellationRequested, bool timedOut) =>
        string.Join(Environment.NewLine,
            $"Command: {command}",
            $"Exit code: {exitCode}",
            $"Cancellation requested: {cancellationRequested}",
            $"Timed out: {timedOut}",
            "",
            "--- stdout ---",
            stdout,
            "--- stderr ---",
            stderr);

    private string ResolveCliPath() => CliLocator.Resolve(_configuredCliPath);

    private static string CreateOperationDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "NfsMwModTool", "gui-install");
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static bool TryGetBoolean(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static string GetString(JsonElement element, string propertyName, string fallback) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? "").ToArray()
            : [];

    private static IReadOnlyList<InstallStageOutcome> GetStages(JsonElement element)
    {
        if (!element.TryGetProperty("Stages", out var stages) || stages.ValueKind != JsonValueKind.Array)
            return [];

        return stages.EnumerateArray().Where(stage => stage.ValueKind == JsonValueKind.Object)
            .Select(stage => new InstallStageOutcome(
                GetString(stage, "Stage", ""),
                GetString(stage, "Status", "Unknown"),
                GetString(stage, "Summary", ""),
                GetStringArray(stage, "Diagnostics"),
                !stage.TryGetProperty("TerminationConfirmed", out var confirmed)
                    || confirmed.ValueKind != JsonValueKind.False))
            .ToArray();
    }

    private sealed record BoundedText(string Text, bool Truncated);
    internal sealed record MutatingCommandResult(
        int ExitCode,
        string StandardOutput,
        string StandardError,
        bool OutputTruncated,
        bool CancellationRequested,
        bool TimedOut,
        bool ProcessExited);
}
