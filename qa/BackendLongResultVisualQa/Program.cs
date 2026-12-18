using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;

internal static class Program
{
    private static readonly List<string> CreatedTransactions = [];
    private static string? _qaRoot;
    private static string? _gameRoot;
    private static string? _cliPath;
    private static bool _cleanupSucceeded;

    [STAThread]
    private static async Task<int> Main()
    {
        ApplicationConfiguration.Initialize();
        _qaRoot = Path.Combine(Path.GetTempPath(), $"mwmm-backend-long-result-qa-{Guid.NewGuid():N}");
        _gameRoot = Path.Combine(_qaRoot, "disposable-game");
        Directory.CreateDirectory(_gameRoot);
        var modRoot = Path.Combine(_qaRoot, "Long backend Result visual fixture");
        Directory.CreateDirectory(modRoot);

        try
        {
            _cliPath = FindCliPath();
            var guiAssembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "NfsMwModTool.NewGui.dll"));
            var settingsType = guiAssembly.GetType("NfsMwModTool.NewGui.GuiSettings", throwOnError: true)!;
            settingsType.GetMethod("UseQaFile", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .Invoke(null, [Path.Combine(_qaRoot, "settings.json")]);

            CreateFixture(_gameRoot, modRoot);
            var outcome = await InstallThroughGuiServiceAsync(_cliPath, _gameRoot, modRoot);
            var transactionPath = GetString(outcome, "TransactionPath");
            if (!string.IsNullOrWhiteSpace(transactionPath)) CreatedTransactions.Add(transactionPath);

            if (!GetBoolean(outcome, "Success"))
                throw new InvalidOperationException("The real backend did not complete the disposable install: "
                    + string.Join(Environment.NewLine, GetStringList(outcome, "Errors")));

            var copiedFiles = GetStringList(outcome, "CopiedFiles");
            if (copiedFiles.Count < 24)
                throw new InvalidOperationException($"Expected at least 24 backend-copied fixture files, got {copiedFiles.Count}.");
            var transactionState = GetString(outcome, "TransactionState");
            if (!transactionState.Equals("installed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Expected the backend to report transaction state 'installed', got '{transactionState}'.");

            ValidateTransaction(transactionPath, _gameRoot);
            Console.WriteLine($"BACKEND_INSTALL_OK copied_files={copiedFiles.Count}");
            Console.WriteLine($"TRANSACTION_PATH_LENGTH={transactionPath.Length}");

            var formType = guiAssembly.GetType("NfsMwModTool.NewGui.MainForm", throwOnError: true)!;
            var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
            SetPrivateField(form, "_currentPage", "install");
            SetPrivateField(form, "_installWizardStep", Enum.Parse(
                formType.GetNestedType("InstallWizardStep", BindingFlags.NonPublic)!, "Result"));
            SetPrivateField(form, "_wizardModPath", modRoot);
            SetPrivateField(form, "_wizardGamePath", _gameRoot);
            SetPrivateField(form, "_lastOperation", outcome);
            SetPrivateField(form, "_lastOperationLogPath", GetString(outcome, "OperationLogPath"));
            SetPrivateField(form, "_showWarnings", true);
            form.Text = "Most Wanted Mod Manager — real backend Result QA (disposable game only)";
            formType.GetMethod("RenderPage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, [false]);

            Application.Run(form);
            await CleanupTransactionsAsync();
            _cleanupSucceeded = true;
            Console.WriteLine("BACKEND_ROLLBACK_AND_FORGET_OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("BACKEND_LONG_RESULT_QA_FAILED");
            Console.Error.WriteLine(ex);
            try
            {
                await CleanupTransactionsAsync();
                _cleanupSucceeded = true;
            }
            catch (Exception cleanupError)
            {
                Console.Error.WriteLine("CLEANUP_REQUIRES_ATTENTION");
                Console.Error.WriteLine(cleanupError);
            }
            return 1;
        }
        finally
        {
            if (_cleanupSucceeded && _qaRoot is not null)
                DeleteQaRootIfSafe(_qaRoot);
            else if (_qaRoot is not null)
                Console.Error.WriteLine($"QA files were preserved for safe recovery: {_qaRoot}");
        }
    }

    private static void CreateFixture(string gameRoot, string modRoot)
    {
        File.WriteAllText(Path.Combine(gameRoot, "speed.exe"), "QA marker only; not an executable game binary.");
        for (var index = 1; index <= 32; index++)
        {
            var relative = Path.Combine("CARS", "QA_Long_Result", $"segment-{index:D2}-for-result-layout", $"asset-{index:D2}.BIN");
            var path = Path.Combine(modRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"QA-only content {index:D2}.");
        }
    }

    private static async Task<object> InstallThroughGuiServiceAsync(string cliPath, string gameRoot, string modRoot)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "NfsMwModTool.NewGui.dll"));
        var serviceType = assembly.GetType("NfsMwModTool.NewGui.InstallOperationService", throwOnError: true)!;
        var service = Activator.CreateInstance(serviceType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [cliPath], culture: null)!;
        var installMethod = serviceType.GetMethod("InstallAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(serviceType.FullName, "InstallAsync");
        var task = (Task)(installMethod.Invoke(service,
            [gameRoot, modRoot, false, false, false, new Dictionary<string, string>(), CancellationToken.None, null])
            ?? throw new InvalidOperationException("InstallAsync returned no task."));
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")?.GetValue(task)
            ?? throw new InvalidOperationException("InstallAsync returned no outcome.");
    }

    private static async Task CleanupTransactionsAsync()
    {
        if (_gameRoot is null || _cliPath is null) return;
        var transactionRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NfsMwModTool", "transactions");
        if (Directory.Exists(transactionRoot))
        {
            foreach (var candidate in Directory.EnumerateDirectories(transactionRoot))
            {
                var recordPath = Path.Combine(candidate, "transaction.json");
                if (!File.Exists(recordPath)) continue;
                using var record = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath));
                if (!TryGetProperty(record.RootElement, "GamePath", out var gamePathElement)
                    || gamePathElement.ValueKind != JsonValueKind.String
                    || !SamePath(gamePathElement.GetString() ?? "", _gameRoot))
                    continue;
                CreatedTransactions.Add(candidate);
            }
        }

        foreach (var transactionPath in CreatedTransactions.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ValidateTransaction(transactionPath, _gameRoot);
            var recordPath = Path.Combine(transactionPath, "transaction.json");
            using var record = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath));
            var state = TryGetProperty(record.RootElement, "State", out var stateElement)
                ? stateElement.GetString() ?? ""
                : "";
            if (state.Equals("installed", StringComparison.OrdinalIgnoreCase)
                || state.Equals("disabled", StringComparison.OrdinalIgnoreCase))
            {
                var rollback = await RunCliAsync(_cliPath!, "rollback", _gameRoot, transactionPath);
                EnsureCliSuccess(rollback, "rollback");
            }
            else if (!state.Equals("rolledback", StringComparison.OrdinalIgnoreCase)
                && !state.Equals("removed", StringComparison.OrdinalIgnoreCase))
            {
                var recovery = await RunCliAsync(_cliPath!, "recover", _gameRoot, transactionPath);
                EnsureCliSuccess(recovery, "recover");
            }

            var forget = await RunCliAsync(_cliPath!, "forget", _gameRoot, transactionPath);
            EnsureCliSuccess(forget, "forget");
            if (Directory.Exists(transactionPath))
                throw new IOException($"Backend reported cleanup but transaction remains: {transactionPath}");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunCliAsync(
        string cliPath, string command, string gameRoot, string transactionPath)
    {
        var start = new ProcessStartInfo(cliPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(command);
        start.ArgumentList.Add("--game");
        start.ArgumentList.Add(gameRoot);
        start.ArgumentList.Add("--transaction");
        start.ArgumentList.Add(transactionPath);
        start.ArgumentList.Add("--json");
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start backend command {command}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return (process.ExitCode, (await stdout.ConfigureAwait(false)) + Environment.NewLine + (await stderr.ConfigureAwait(false)));
    }

    private static void EnsureCliSuccess((int ExitCode, string Output) result, string command)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Backend {command} failed (exit {result.ExitCode}):{Environment.NewLine}{result.Output}");
    }

    private static string FindCliPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "NfsMwModTool", "bin", "Release", "net10.0", "NfsMwModTool.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Build the Release backend before running this QA harness.");
    }

    private static void ValidateTransaction(string transactionPath, string gameRoot)
    {
        var transactionRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NfsMwModTool", "transactions"));
        var fullTransaction = Path.GetFullPath(transactionPath);
        var prefix = transactionRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullTransaction.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to operate outside the backend transaction root: {fullTransaction}");

        var recordPath = Path.Combine(fullTransaction, "transaction.json");
        using var record = JsonDocument.Parse(File.ReadAllText(recordPath));
        if (!TryGetProperty(record.RootElement, "GamePath", out var gamePathElement)
            || gamePathElement.ValueKind != JsonValueKind.String
            || !SamePath(gamePathElement.GetString() ?? "", gameRoot))
            throw new InvalidOperationException($"Refusing to operate on a transaction not owned by this disposable game: {fullTransaction}");
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool SamePath(string first, string second) =>
        Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Equals(Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

    private static bool GetBoolean(object value, string name) =>
        (bool)(value.GetType().GetProperty(name)?.GetValue(value) ?? false);

    private static string GetString(object value, string name) =>
        (string?)value.GetType().GetProperty(name)?.GetValue(value) ?? "";

    private static IReadOnlyList<string> GetStringList(object value, string name) =>
        (IReadOnlyList<string>?)value.GetType().GetProperty(name)?.GetValue(value) ?? [];

    private static void SetPrivateField(object target, string name, object value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, name);
        field.SetValue(target, value);
    }

    private static void DeleteQaRootIfSafe(string path)
    {
        var fullRoot = Path.GetFullPath(path);
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var relative = Path.GetRelativePath(tempRoot, fullRoot);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to clean a QA directory outside the temporary folder.");

        if (Directory.Exists(fullRoot)) Directory.Delete(fullRoot, recursive: true);
    }
}
