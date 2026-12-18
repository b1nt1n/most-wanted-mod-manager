using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;

// Real backend + real external executables. No game launch, VM, production
// settings change, tool replacement or synthetic external-process result.
internal static class Program
{
    private static string _sourceGame = "";
    private const BindingFlags PublicOrPrivate = BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Assembly Gui = Assembly.Load("NfsMwModTool.NewGui");
    private static readonly List<CaseResult> Results = [];
    private static readonly HashSet<string> Transactions = new(StringComparer.OrdinalIgnoreCase);
    private static string _root = "";
    private static string _game = "";
    private static string _cli = "";
    private static string _repo = "";
    private static string _report = "";
    private static Dictionary<string, string> _baseline = [];
    private static Dictionary<string, string> _sourceHashes = [];
    private static readonly Dictionary<string, string> ToolHashes = [];
    private static bool _safeToDelete;

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 2 && args[0] == "--view")
        {
            ViewResults(Path.GetFullPath(args[1]));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--game-data")
            _sourceGame = Path.GetFullPath(args[1]);
        else
        {
            Console.Error.WriteLine("Usage: ExternalStageRuntimeQa --game-data <installation> | --view <report>");
            return 2;
        }
        try { return RunAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static async Task<int> RunAsync()
    {
        _repo = FindRepo();
        _root = Path.Combine(Path.GetTempPath(), "mwmm-external-runtime-" + Guid.NewGuid().ToString("N"));
        _game = Path.Combine(_root, "game-data-copy");
        _report = Path.Combine(_repo, "output", "external-stage-runtime-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff"), "report.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
        Console.WriteLine("FIXTURE_ROOT " + _root);
        Console.WriteLine("REPORT " + _report);
        try
        {
            Prepare();
            var binary = CreatePackage("Binary control", binary: true);
            var wheelBackups = CreatePackage("Binary wheel backups", binary: true);
            const string wheelScript = "move_file override absolute absolute \"CARS\\WHEELS\\GEOMETRY.BIN\" \"CARS\\WHEELS\\GEOMETRY.BIN.BACC\"\n"
                + "move_file override relative absolute \"CARS\\WHEELS\\GEOMETRY.BIN\" \"CARS\\WHEELS\\GEOMETRY.BIN\"\n"
                + "move_file override absolute absolute \"CARS\\WHEELS\\TEXTURES.BIN\" \"CARS\\WHEELS\\TEXTURES.BIN.BACC\"\n"
                + "move_file override relative absolute \"CARS\\WHEELS\\TEXTURES.BIN\" \"CARS\\WHEELS\\TEXTURES.BIN\"\n";
            WriteFixture(wheelBackups, @"Binary\CARS\WHEELS\GEOMETRY.BIN", "replacement geometry");
            WriteFixture(wheelBackups, @"Binary\CARS\WHEELS\TEXTURES.BIN", "replacement textures");
            File.AppendAllText(Path.Combine(wheelBackups, "Binary", "Run.end"), wheelScript);
            var warning = CreatePackage("Binary optional warning", binary: true, warning: true);
            var fatal = CreatePackage("Binary fatal error", binary: true, fatal: true);
            var vlt = CreatePackage("Binary then VLT control", binary: true, vlt: true);
            var vltFatal = CreatePackage("Binary then VLT fatal error", binary: true, vlt: true, fatal: true);

            await VerifyPausedSourceAsync();
            await VerifyDatabaseLayersAsync(binary);
            await RunCaseAsync("binary-wheel-backups", wheelBackups, "Binary", "Completed", success: true);
            await RunCaseAsync("binary-control", binary, "Binary", "Completed", success: true);
            await RunCaseAsync("binary-warning", warning, "Binary", "CompletedWithWarnings", success: true, service: true);
            await RunCaseAsync("binary-failure", fatal, "Binary", "Failed");
            await RunCaseAsync("vlt-control", vlt, "VLT", "Completed", success: true);
            await RunCaseAsync("vlt-failure-after-binary", vltFatal, "VLT", "Failed", service: true);
            await RunCaseAsync("binary-timeout", binary, "Binary", "TimedOut", stall: true);
            await RunCaseAsync("vlt-timeout-after-binary", vlt, "VLT", "TimedOut", stall: true);
            await RunCaseAsync("binary-service-cancel", binary, "Binary", "Cancelled", stall: true, service: true);
            await RunCaseAsync("vlt-service-cancel-after-binary", vlt, "VLT", "Cancelled", stall: true, service: true);

            Require(EqualHashes(HashTree(_sourceGame, _sourceHashes.Keys), _sourceHashes), "source game data hashes are unchanged");
            await CleanupTransactionsAsync();
            Require(EqualHashes(HashTree(_game), _baseline), "all disposable game file hashes match the baseline");
            _safeToDelete = true;
            SaveReport(true);
            Console.WriteLine($"ALL REAL EXTERNAL STAGE CHECKS PASSED ({Results.Count} cases)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("REAL_EXTERNAL_QA_FAILED " + ex);
            try
            {
                await CleanupTransactionsAsync();
                _safeToDelete = _baseline.Count > 0 && EqualHashes(HashTree(_game), _baseline);
            }
            catch (Exception cleanup) { Console.Error.WriteLine("CLEANUP_REQUIRES_ATTENTION " + cleanup); }
            SaveReport(false, ex.ToString());
            return 1;
        }
        finally
        {
            if (_safeToDelete)
            {
                Require(IsUnder(Path.GetTempPath(), _root) && Path.GetFileName(_root).StartsWith("mwmm-external-runtime-"), "cleanup root is the owned temporary fixture");
                Directory.Delete(_root, recursive: true);
                Console.WriteLine("OWNED_FIXTURE_CLEANED " + _root);
            }
            else Console.Error.WriteLine("PRESERVED_FOR_RECOVERY " + _root);
        }
    }

    private static void Prepare()
    {
        Directory.CreateDirectory(_game);
        _cli = Path.Combine(_root, "app", "NfsMwModTool.exe");
        CopyTree(Path.Combine(_repo, "NfsMwModTool", "bin", "Release", "net10.0"), Path.GetDirectoryName(_cli)!);
        var tools = Path.Combine(Path.GetDirectoryName(_cli)!, "tools");
        CopyTree(Path.Combine(_repo, "_deps", "SpeedReflectBinary", "Binary", "bin", "Release", "netcoreapp3.1"), Path.Combine(tools, "binary"));
        CopyTree(Path.Combine(_repo, "dist", "MostWantedModManager", "tools", "vlt"), Path.Combine(tools, "vlt"));
        foreach (var file in Directory.GetFiles(Path.Combine(_repo, "NfsMwVltHost.Net48", "bin", "Release", "net48")))
            File.Copy(file, Path.Combine(tools, "vlt", Path.GetFileName(file)), overwrite: true);

        var relatives = new[] { @"GLOBAL\attributes.bin", @"GLOBAL\fe_attrib.bin", @"GLOBAL\gameplay.bin", @"GLOBAL\gameplay.lzc",
            @"GLOBAL\GLOBALA.BUN", @"GLOBAL\GlobalB.lzc", @"LANGUAGES\English.bin", @"LANGUAGES\Russian.bin", @"LANGUAGES\Labels.bin" };
        _sourceHashes = HashTree(_sourceGame, relatives);
        foreach (var relative in relatives)
        {
            var destination = Path.Combine(_game, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(_sourceGame, relative), destination);
        }
        // A valid non-language resource lacks the Spanish GLOBAL STRBlock. This is an
        // intentional optional-resource mismatch, not an invented error log.
        File.Copy(Path.Combine(_game, "GLOBAL", "GLOBALA.BUN"), Path.Combine(_game, "LANGUAGES", "Spanish.bin"));
        WriteFixture(_game, "speed.exe", "QA marker only. This is not an executable game.");
        WriteFixture(_game, @"scripts\mwmm-runtime-qa.ini", "baseline asset");
        WriteFixture(_game, @"CARS\WHEELS\GEOMETRY.BIN", "original geometry");
        WriteFixture(_game, @"CARS\WHEELS\TEXTURES.BIN", "original textures");
        WriteFixture(_game, @"CARS\WHEELS\TEXTURES.BIN.BACC", "previous wheel texture backup");
        _baseline = HashTree(_game);
        var settings = Gui.GetType("NfsMwModTool.NewGui.GuiSettings", throwOnError: true)!;
        settings.GetMethod("UseQaFile", BindingFlags.Static | PublicOrPrivate)!.Invoke(null, [Path.Combine(_root, "settings.json")]);
        foreach (var executable in new[] { _cli, Path.ChangeExtension(_cli, ".dll"), Path.Combine(tools, "binary", "Binary.exe"),
            Path.Combine(tools, "binary", "Binary.dll"), Path.Combine(tools, "vlt", "NfsMwVltHost.Net48.exe"), Path.Combine(tools, "vlt", "1NFS-VltEd.exe") })
        {
            Require(File.Exists(executable), "real executable exists: " + Path.GetFileName(executable));
            ToolHashes[Path.GetRelativePath(Path.GetDirectoryName(_cli)!, executable)] = HashFile(executable);
            Console.WriteLine("TOOL_SHA256 " + HashFile(executable) + " " + executable);
        }
    }

    private static string CreatePackage(string name, bool binary, bool vlt = false, bool fatal = false, bool warning = false)
    {
        var mod = Path.Combine(_root, "packages", name);
        WriteFixture(mod, @"scripts\mwmm-runtime-qa.ini", "asset changed by " + name);
        if (binary)
        {
            WriteFixture(mod, "Install.end", "[VERSN1]\n" + JsonSerializer.Serialize(new
            {
                Usage = "User", Game = "MostWanted", Directory = "", Endscript = @"Binary\Run.end",
                Files = Array.Empty<string>(),
                Links = new[] { new { LoadType = "Labels", PathType = "Absolute", File = @"LANGUAGES\Labels.bin" } }
            }, JsonOptions));
            var script = "[VERSN2]\nnew negate LANGUAGES\\English.bin\nadd_or_update_string LANGUAGES\\English.bin STRBlocks GLOBAL AUTO MWMM_RUNTIME_QA \"Runtime QA changed this copy\"\n";
            if (fatal && !vlt) script += "add_or_update_string LANGUAGES\\English.bin STRBlocks MWMM_MISSING_COLLECTION AUTO MWMM_RUNTIME_BAD \"Error fixture\"\n";
            if (warning)
            {
                script += "append Strings\\Spanish.end\n";
                WriteFixture(mod, @"Binary\Strings\Spanish.end", "[VERSN2]\nnew negate LANGUAGES\\Spanish.bin\nadd_or_update_string LANGUAGES\\Spanish.bin STRBlocks GLOBAL AUTO MWMM_RUNTIME_OPTIONAL \"Optional fixture\"\n");
            }
            WriteFixture(mod, @"Binary\Run.end", script);
        }
        if (vlt)
            WriteFixture(mod, "Install.nfsms", fatal
                ? "update_field gameplay mwmm_runtime_missing_node TrafficLevel 49\n"
                : "update_field gameplay race_bin_challenge_tollbooth/challenge_burgerking TrafficLevel 49\n");
        return mod;
    }

    private static async Task<string> InstallLayerAsync(string mod, int expectedExit = 0)
    {
        var result = await RunCliAsync(["install", "--game", _game, "--mod", mod, "--apply", "--guided", "--replace", "--json"]);
        Require(result.ExitCode == expectedExit, $"install {Path.GetFileName(mod)} exits with {expectedExit}: {result.Error}");
        using var json = JsonDocument.Parse(result.Output);
        var transaction = json.RootElement.GetProperty("TransactionPath").GetString()!;
        ValidateTransaction(transaction);
        Transactions.Add(transaction);
        return transaction;
    }

    private static async Task RollBackLayerAsync(string transaction)
    {
        await RequireCliSuccessAsync(["rollback", "--game", _game, "--transaction", transaction, "--json"]);
        await RequireCliSuccessAsync(["forget", "--game", _game, "--transaction", transaction, "--json"]);
        Transactions.Remove(transaction);
    }

    private static async Task VerifyPausedSourceAsync()
    {
        var mod = CreatePackage("Unlimiter pause test", binary: true, vlt: true);
        var paused = await InstallLayerAsync(mod, expectedExit: 10);
        var firstPhase = HashTree(_game);
        var script = Path.Combine(mod, "Install.nfsms");
        var original = File.ReadAllBytes(script);
        File.Delete(script);
        var resume = await RunCliAsync(["resume", "--game", _game, "--transaction", paused, "--json"]);
        using var response = JsonDocument.Parse(resume.Output);
        Require(resume.ExitCode == 10 && response.RootElement.GetProperty("AwaitingProfileSave").GetBoolean()
            && !response.RootElement.GetProperty("Success").GetBoolean() && EqualHashes(HashTree(_game), firstPhase),
            "changed source leaves the paused install and game files untouched");
        File.WriteAllBytes(script, original);
        await RequireCliSuccessAsync(["resume", "--game", _game, "--transaction", paused, "--json"]);
        Require(HashFile(Path.Combine(_game, "GLOBAL", "gameplay.bin")) != _baseline[@"GLOBAL\gameplay.bin"],
            "restoring the original source allows the VLT phase to finish");
        await RollBackLayerAsync(paused);
        Require(EqualHashes(HashTree(_game), _baseline), "paused mod cleanup restores stock files");
    }

    private static async Task VerifyDatabaseLayersAsync(string first)
    {
        var second = CreatePackage("Second language change", binary: true);
        var script = Path.Combine(second, "Binary", "Run.end");
        File.WriteAllText(script, File.ReadAllText(script).Replace("MWMM_RUNTIME_QA", "MWMM_SECOND_EDIT"));
        var bottom = await InstallLayerAsync(first);
        var single = HashTree(_game);
        var top = await InstallLayerAsync(second);
        var both = HashTree(_game);
        Require(single[@"LANGUAGES\English.bin"] != both[@"LANGUAGES\English.bin"], "second mod changed the same database");
        var removal = await RunCliAsync(["remove", "--game", _game, "--transaction", bottom, "--json"]);
        Require(removal.ExitCode == 2 && EqualHashes(HashTree(_game), both),
            "removing a lower database layer is blocked before any file changes");
        var list = await RunCliAsync(["mods", "--game", _game, "--json"]);
        using var rows = JsonDocument.Parse(list.Output);
        var row = rows.RootElement.EnumerateArray().Single(item => item.GetProperty("TransactionPath").GetString() == bottom);
        Require(!row.GetProperty("SupportedActions").EnumerateArray().Any(action => action.GetString() is "remove" or "disable")
            && row.GetProperty("StateChangeIssue").GetString()!.Contains("Second language change"),
            "mod list identifies the layer to remove first");
        await RollBackLayerAsync(top);
        Require(EqualHashes(HashTree(_game), single), "removing the top layer restores the exact first installation");
        await RollBackLayerAsync(bottom);
        Require(EqualHashes(HashTree(_game), _baseline), "removing both layers restores stock files");
    }

    private static async Task RunCaseAsync(string name, string mod, string stage, string expectedStatus,
        bool success = false, bool stall = false, bool service = false)
    {
        Console.WriteLine("RUN " + name);
        Require(EqualHashes(HashTree(_game), _baseline), name + ": clean baseline before install");
        var modHashes = HashTree(mod);
        var started = DateTime.UtcNow;
        var timer = Stopwatch.StartNew();
        using var cancel = new CancellationTokenSource();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task<object> operation;
        if (service) operation = InstallThroughServiceAsync(mod, cancel.Token);
        else operation = InstallThroughCliAsync(mod, stall ? 4 : 120);
        Process? writer = null;
        try
        {
            if (stall)
            {
                writer = await FindOwnedWriterAsync(stage, started, operation, watchdog.Token);
                var status = NtSuspendProcess(writer.Handle);
                Require(status == 0, name + ": stalled only the owned real external process");
                Console.WriteLine($"STALL stage={stage} pid={writer.Id} executable={writer.MainModule!.FileName}");
                Require(File.ReadAllText(Path.Combine(_game, "scripts", "mwmm-runtime-qa.ini")) != "baseline asset", name + ": direct asset already committed before fault injection");
                if (stage == "VLT")
                    Require(HashFile(Path.Combine(_game, "LANGUAGES", "English.bin")) != _baseline[@"LANGUAGES\English.bin"], name + ": Binary really changed the database before the VLT fault");
                if (service) cancel.Cancel();
            }
            var outcome = await operation.WaitAsync(watchdog.Token);
            var raw = JsonSerializer.SerializeToElement(outcome, outcome.GetType(), JsonOptions);
            var transaction = raw.GetProperty("TransactionPath").GetString() ?? "";
            if (transaction.Length > 0) Transactions.Add(transaction);
            var stages = raw.GetProperty("Stages").EnumerateArray().ToArray();
            Console.WriteLine("OUTCOME " + JsonSerializer.Serialize(new { Name = name, Success = raw.GetProperty("Success").GetBoolean(), State = raw.GetProperty("TransactionState").GetString(), Stages = stages, Errors = raw.GetProperty("Errors") }));
            var external = stages.Single(item => item.GetProperty("Stage").GetString() == stage);
            Require(external.GetProperty("Status").GetString() == expectedStatus, name + ": real " + stage + " stage reports " + expectedStatus);
            Require(external.GetProperty("TerminationConfirmed").GetBoolean(), name + ": external writer termination confirmed");
            Require(raw.GetProperty("Success").GetBoolean() == success, name + ": GUI accepted-success matches actual outcome");
            Require(!raw.GetProperty("RecoveryRequired").GetBoolean(), name + ": confirmed rollback/success does not claim recovery-required");
            Require(raw.GetProperty("TransactionState").GetString() == (success ? "installed" : "rolledback"), name + ": CLI transaction state is explicit");
            if (writer is not null) Require(writer.HasExited, name + ": stalled real external process has exited");
            if (service && stall) Require(raw.GetProperty("CancellationRequested").GetBoolean(), name + ": GUI service records cooperative cancellation");
            if (service)
            {
                var log = raw.GetProperty("OperationLogPath").GetString()!;
                Require(File.Exists(log), name + ": real service persists its operation log");
                File.Copy(log, Path.Combine(Path.GetDirectoryName(_report)!, name + "-operation-log.json"));
            }
            ValidateTransaction(transaction);
            using (var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(transaction, "transaction.json"))))
                Require(record.RootElement.GetProperty("State").GetString() == (success ? "installed" : "rolledback"), name + ": journal agrees with CLI/GUI result");
            if (stage == "VLT")
            {
                Require(stages.Single(item => item.GetProperty("Stage").GetString() == "Binary").GetProperty("Status").GetString() == "Completed", name + ": prior Binary stage completed");
                using var snapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(transaction, "guided-database.json")));
                var english = snapshot.RootElement.GetProperty("Files").EnumerateArray().Single(file => file.GetProperty("Target").GetString()!.Equals(@"LANGUAGES\English.bin", StringComparison.OrdinalIgnoreCase));
                Require(english.GetProperty("AfterSha256").GetString() != english.GetProperty("BeforeSha256").GetString(), name + ": snapshot proves actual Binary database changes before rollback");
            }
            if (success)
            {
                Require(HashFile(Path.Combine(_game, "LANGUAGES", "English.bin")) != _baseline[@"LANGUAGES\English.bin"], name + ": successful Binary actually wrote the copied database");
                if (stage == "VLT") Require(HashFile(Path.Combine(_game, "GLOBAL", "gameplay.bin")) != _baseline[@"GLOBAL\gameplay.bin"], name + ": VltEd staged output actually changed gameplay data");
                if (name == "binary-wheel-backups")
                {
                    Require(File.Exists(Path.Combine(_game, @"CARS\WHEELS\GEOMETRY.BIN.BACC")), "Binary created the missing geometry backup");
                    const string textureBackup = @"CARS\WHEELS\TEXTURES.BIN.BACC";
                    Require(HashFile(Path.Combine(_game, textureBackup)) != _baseline[textureBackup], "Binary replaced the existing texture backup");
                }
                await RequireCliSuccessAsync(["rollback", "--game", _game, "--transaction", transaction, "--json"]);
            }
            Require(EqualHashes(HashTree(_game), _baseline), name + ": every game file restored byte-for-byte, no extra files");
            Require(EqualHashes(HashTree(mod), modHashes), name + ": package source unchanged");
            var doctor = await RunCliAsync(["doctor", "--game", _game, "--json"]);
            using var health = JsonDocument.Parse(doctor.Output);
            Require(doctor.ExitCode == 0 && !health.RootElement.GetProperty("HasErrors").GetBoolean(), name + ": doctor has no errors after rollback");
            Results.Add(new(name, timer.Elapsed.TotalSeconds, service, stall, writer?.Id,
                writer is null ? null : stage == "Binary" ? @"tools\binary\Binary.exe" : @"tools\vlt\NfsMwVltHost.Net48.exe", raw, _baseline.Count));
            SaveReport(false);
            await RequireCliSuccessAsync(["forget", "--game", _game, "--transaction", transaction, "--json"]);
            Require(!Directory.Exists(transaction), name + ": only the owned terminal transaction cleaned");
            Transactions.Remove(transaction);
        }
        finally
        {
            // Never abandon a suspended test writer. Normal tests let the real
            // backend terminate it and roll back; this is failure-only recovery.
            if (writer is not null)
            {
                if (!writer.HasExited)
                {
                    cancel.Cancel();
                    if (!writer.WaitForExit(5000)) { writer.Kill(entireProcessTree: true); writer.WaitForExit(5000); }
                }
                writer.Dispose();
            }
            if (!operation.IsCompleted)
            {
                // The backend must release its game lock before cleanup/recovery.
                // A failed QA assertion is not permission to abandon its writer.
                var terminal = await operation.WaitAsync(TimeSpan.FromSeconds(20));
                var transaction = (string?)terminal.GetType().GetProperty("TransactionPath")!.GetValue(terminal);
                if (!string.IsNullOrWhiteSpace(transaction)) Transactions.Add(transaction);
            }
        }
    }

    private static async Task<object> InstallThroughServiceAsync(string mod, CancellationToken cancellation)
    {
        var type = Gui.GetType("NfsMwModTool.NewGui.InstallOperationService", true)!;
        var service = Activator.CreateInstance(type, BindingFlags.Instance | PublicOrPrivate, null, [_cli], null)!;
        var task = (Task)type.GetMethod("InstallAsync", BindingFlags.Instance | PublicOrPrivate)!.Invoke(service,
            [_game, mod, true, false, true, new Dictionary<string, string>(), cancellation, null])!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static async Task<object> InstallThroughCliAsync(string mod, int timeout)
    {
        var raw = await RunCliAsync(["install", "--game", _game, "--mod", mod, "--apply", "--replace", "--guided", "--json", "--timeout-seconds", timeout.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var type = Gui.GetType("NfsMwModTool.NewGui.InstallOperationService", true)!;
        var rawType = type.GetNestedType("MutatingCommandResult", BindingFlags.NonPublic)!;
        var result = Activator.CreateInstance(rawType, BindingFlags.Instance | PublicOrPrivate, null,
            [raw.ExitCode, raw.Output, raw.Error, false, false, false, true], null)!;
        return type.GetMethod("ParseOutcome", BindingFlags.Static | PublicOrPrivate)!.Invoke(null, ["install", result])!;
    }

    private static async Task<Process> FindOwnedWriterAsync(string stage, DateTime started, Task operation, CancellationToken cancellation)
    {
        var executable = Path.Combine(Path.GetDirectoryName(_cli)!, "tools", stage == "Binary" ? "binary" : "vlt", stage == "Binary" ? "Binary.exe" : "NfsMwVltHost.Net48.exe");
        while (!cancellation.IsCancellationRequested && !operation.IsCompleted)
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
            {
                var owned = false;
                // A just-created native process can briefly expose no MainModule.
                // It is not owned/ready until its exact executable path is visible.
                try { owned = !process.HasExited && process.StartTime.ToUniversalTime() >= started.AddSeconds(-1)
                    && process.MainModule?.FileName is string path && SamePath(path, executable); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                if (owned) return process;
                process.Dispose();
            }
            await Task.Delay(5, cancellation);
        }
        throw new InvalidOperationException("Did not observe the owned real " + stage + " process before the operation completed.");
    }

    private static async Task<CliResult> RunCliAsync(string[] arguments)
    {
        var start = new ProcessStartInfo(_cli) { WorkingDirectory = Path.GetDirectoryName(_cli)!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["MWMM_QA_SAVES_ROOT"] = Path.Combine(_root, "qa-saves");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(150));
        return new(process.ExitCode, await output, await error);
    }

    private static async Task RequireCliSuccessAsync(string[] arguments)
    {
        var raw = await RunCliAsync(arguments);
        if (raw.ExitCode != 0 || string.IsNullOrWhiteSpace(raw.Output))
            throw new InvalidOperationException("Owned " + arguments[0] + " failed: " + raw.Output + "\n" + raw.Error);
        using var json = JsonDocument.Parse(raw.Output);
        Require(raw.ExitCode == 0 && json.RootElement.GetProperty("Success").GetBoolean(), "owned " + arguments[0] + " succeeds: " + raw.Output);
    }

    private static async Task CleanupTransactionsAsync()
    {
        var transactionRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NfsMwModTool", "transactions");
        if (Directory.Exists(transactionRoot))
        {
            foreach (var path in Directory.GetDirectories(transactionRoot))
            {
                var record = Path.Combine(path, "transaction.json");
                if (!File.Exists(record)) continue;
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(record));
                    if (SamePath(json.RootElement.GetProperty("GamePath").GetString() ?? "", _game)) Transactions.Add(path);
                }
                catch (JsonException) { }
            }
        }
        foreach (var transaction in Transactions.OrderDescending(StringComparer.OrdinalIgnoreCase).ToArray())
        {
            ValidateTransaction(transaction);
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(transaction, "transaction.json")));
            var state = json.RootElement.GetProperty("State").GetString();
            if (state != "rolledback")
                await RequireCliSuccessAsync([state is "installed" or "disabled" ? "rollback" : "recover", "--game", _game, "--transaction", transaction, "--json"]);
            await RequireCliSuccessAsync(["forget", "--game", _game, "--transaction", transaction, "--json"]);
            Transactions.Remove(transaction);
        }
    }

    private static void ValidateTransaction(string path)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NfsMwModTool", "transactions");
        Require(IsUnder(root, path), "transaction is inside the backend transaction root");
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "transaction.json")));
        Require(SamePath(json.RootElement.GetProperty("GamePath").GetString() ?? "", _game), "transaction belongs only to this disposable data copy");
    }

    private static void SaveReport(bool passed, string? error = null)
    {
        if (_report.Length == 0) return;
        File.WriteAllText(_report, JsonSerializer.Serialize(new
        {
            TimestampUtc = DateTimeOffset.UtcNow, Passed = passed, Error = error, SourceGame = _sourceGame, FixtureRoot = _root,
            FaultInjection = "NtSuspendProcess on the exact real external executable copied inside the owned fixture; no mocked stage result",
            SourceHashes = _sourceHashes, BaselineHashes = _baseline, ToolHashes, Cases = Results
        }, JsonOptions));
    }

    private static void ViewResults(string reportPath)
    {
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var qaSettings = Path.Combine(Path.GetTempPath(), "mwmm-runtime-result-view-" + Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(qaSettings)!);
        Gui.GetType("NfsMwModTool.NewGui.GuiSettings", true)!.GetMethod("UseQaFile", BindingFlags.Static | PublicOrPrivate)!.Invoke(null, [qaSettings]);
        try
        {
            foreach (var item in report.RootElement.GetProperty("Cases").EnumerateArray().Where(item => item.GetProperty("Name").GetString() is "binary-warning" or "vlt-failure-after-binary" or "binary-timeout" or "vlt-service-cancel-after-binary"))
            {
                var formType = Gui.GetType("NfsMwModTool.NewGui.MainForm", true)!;
                using var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
                var outcome = JsonSerializer.Deserialize(item.GetProperty("Outcome"), Gui.GetType("NfsMwModTool.NewGui.InstallOperationOutcome", true)!)!;
                SetField(form, "_currentPage", "install");
                SetField(form, "_installWizardStep", Enum.Parse(formType.GetNestedType("InstallWizardStep", BindingFlags.NonPublic)!, "Result"));
                SetField(form, "_wizardModPath", item.GetProperty("Name").GetString()!);
                SetField(form, "_wizardGamePath", "");
                SetField(form, "_lastOperation", outcome);
                SetField(form, "_showWarnings", true);
                form.Text = "MWMM — REAL external result QA: " + item.GetProperty("Name").GetString();
                formType.GetMethod("RenderPage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, [false]);
                Application.Run(form);
            }
        }
        finally
        {
            var directory = Path.GetDirectoryName(qaSettings)!;
            if (IsUnder(Path.GetTempPath(), directory) && Path.GetFileName(directory).StartsWith("mwmm-runtime-result-view-")) Directory.Delete(directory, true);
        }
    }

    private static string FindRepo()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "plan.md")) && Directory.Exists(Path.Combine(current.FullName, "NfsMwModTool"))) return current.FullName;
        throw new DirectoryNotFoundException("QA must run from this repository build.");
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse source not supported in QA copy: " + file);
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static void WriteFixture(string root, string relative, string value)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        Require(IsUnder(_root, path), "fixture write stays within the owned temporary root");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    private static Dictionary<string, string> HashTree(string root, IEnumerable<string>? relatives = null) =>
        (relatives ?? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(root, path)))
        .ToDictionary(relative => relative, relative => HashFile(Path.Combine(root, relative)), StringComparer.OrdinalIgnoreCase);
    private static string HashFile(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static bool EqualHashes(Dictionary<string, string> left, Dictionary<string, string> right) => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
    private static bool SamePath(string left, string right) => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    private static bool IsUnder(string root, string path) => Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static void SetField(object instance, string field, object value) => instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("FAIL " + message); Console.WriteLine("PASS " + message.Split('\n')[0]); }
    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr process);
    private sealed record CliResult(int ExitCode, string Output, string Error);
    private sealed record CaseResult(string Name, double ElapsedSeconds, bool ThroughGuiService, bool RealProcessStallInjected,
        int? ExternalProcessId, string? ExternalExecutable, JsonElement Outcome, int RestoredFileCount);
}
