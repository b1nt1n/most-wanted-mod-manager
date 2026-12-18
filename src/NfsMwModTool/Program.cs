using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

return args.Length == 0 ? Usage() : Run(args);

static int Run(string[] args)
{
    var command = args[0].ToLowerInvariant();
    var replace = new ReplacementPolicy(args.Contains("--replace", StringComparer.OrdinalIgnoreCase),
        args.Contains("--replace-loader", StringComparer.OrdinalIgnoreCase));
    var json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
    using var consoleCancellation = new ConsoleCancellation();

    try
    {
        return command switch
        {
            "doctor" => Doctor(GetOption(args, "--game"), json),
            "components" => Components(GetOption(args, "--game"), null, null, null, consoleCancellation.Token),
            "import-component" => Components(GetOption(args, "--game"), GetOption(args, "--kind") ?? "",
                GetOption(args, "--archive"), GetOption(args, "--cancel-file"), consoleCancellation.Token),
            "inspect" => Inspect(GetOption(args, "--mod"), json,
                GetOption(args, "--cancel-file"), GetOption(args, "--timeout-seconds"), consoleCancellation.Token),
            "plan" => Plan(GetOption(args, "--game"), GetOption(args, "--mod"), json,
                replace,
                args.Contains("--include-inspection", StringComparer.OrdinalIgnoreCase),
                ReadAnswers(GetOption(args, "--answers-file")),
                GetOption(args, "--cancel-file"), GetOption(args, "--timeout-seconds"), consoleCancellation.Token),
            "manifest" => Manifest(GetOption(args, "--mod"), GetOption(args, "--out"), json,
                GetOption(args, "--cancel-file"), GetOption(args, "--timeout-seconds"), consoleCancellation.Token),
            "mods" => Mods(GetOption(args, "--game"), json),
            "saves" or "backup-saves" or "restore-saves" => ManageSaves(command, args),
            "recover" => Recover(GetOption(args, "--game"), GetOption(args, "--transaction"), json),
            "quarantine" => Quarantine(GetOption(args, "--game"), GetOption(args, "--transaction"), GetOption(args, "--reason"), json),
            "disable" => ChangeModState(GetOption(args, "--game"), GetOption(args, "--transaction"), false, json),
            "enable" => ChangeModState(GetOption(args, "--game"), GetOption(args, "--transaction"), true, json),
            "remove" => RemoveMod(GetOption(args, "--game"), GetOption(args, "--transaction"), json),
            "forget" => ForgetMod(GetOption(args, "--game"), GetOption(args, "--transaction"), json),
            "install" => Install(GetOption(args, "--game"), GetOption(args, "--mod"), json,
                GetOption(args, "--expected-source"),
                args.Contains("--apply", StringComparer.OrdinalIgnoreCase),
                replace,
                args.Contains("--guided", StringComparer.OrdinalIgnoreCase),
                ReadAnswers(GetOption(args, "--answers-file")),
                GetOption(args, "--cancel-file"),
                GetOption(args, "--timeout-seconds"),
                consoleCancellation.Token),
            "upgrade" => Upgrade(GetOption(args, "--game"), GetOption(args, "--mod"), json,
                GetOption(args, "--expected-source"),
                GetOption(args, "--expected-transaction"),
                args.Contains("--apply", StringComparer.OrdinalIgnoreCase),
                replace,
                args.Contains("--guided", StringComparer.OrdinalIgnoreCase),
                ReadAnswers(GetOption(args, "--answers-file")),
                GetOption(args, "--cancel-file"),
                GetOption(args, "--timeout-seconds"),
                consoleCancellation.Token),
            "resume" or "continue" => ResumeGuided(GetOption(args, "--game"), GetOption(args, "--transaction"), json,
                GetOption(args, "--cancel-file"), GetOption(args, "--timeout-seconds"), consoleCancellation.Token),
            "rollback" => Rollback(GetOption(args, "--game"), GetOption(args, "--transaction"), json),
            "help" or "--help" or "-h" => Usage(),
            _ => Fail($"Unknown command: {command}")
        };
    }
    catch (Exception ex)
    {
        if (json)
        {
            PrintJson(new { Success = false, Errors = new[] { ex.Message } });
            return ex is GameOperationBusyException ? CliExitCodes.GameOperationBusy : 1;
        }
        return Fail(ex.Message);
    }
}

static int ManageSaves(string command, string[] args)
{
    // A misspelled or incomplete profile option must never mean "restore all".
    var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    for (var i = 1; i < args.Length; i++)
    {
        var key = args[i].ToLowerInvariant();
        if (!options.TryAdd(key, null)) return InvalidOptions();
        if (key == "--json" || key == "--apply" && command == "restore-saves") continue;
        if (key != "--game" && (command != "restore-saves" || key is not ("--backup" or "--profile")))
            return InvalidOptions();
        if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
            return InvalidOptions();
        options[key] = args[i];
    }
    var result = SaveBackups.Run(options.GetValueOrDefault("--game"), command, options.GetValueOrDefault("--backup"),
        options.GetValueOrDefault("--profile"), options.ContainsKey("--apply"));
    PrintJson(result);
    return result.Error == null ? 0 : result.Error == "busy" ? CliExitCodes.GameOperationBusy : 2;

    static int InvalidOptions()
    {
        PrintJson(new SaveBackupResult("", "", [], false, "unsafe"));
        return 2;
    }
}

static int Components(string? gamePath, string? kind, string? archive, string? cancelFile, CancellationToken token)
{
    if (kind is not null)
    {
        using var cancellation = CancellationFileMonitor.Start(cancelFile, token);
        ExternalComponents.Import(kind, archive ?? "", cancellation.Token);
    }
    PrintJson(ExternalComponents.Status(gamePath ?? AppContext.BaseDirectory));
    return 0;
}

static int Doctor(string? gamePath, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath))
        return Fail("doctor requires --game <path>");

    var report = GameScanner.Scan(gamePath);
    if (json)
    {
        PrintJson(report);
        return report.HasErrors ? 2 : 0;
    }

    Console.WriteLine($"Game: {report.GamePath}");
    Console.WriteLine("Need for Speed: Most Wanted (2005) preflight");
    Console.WriteLine();
    foreach (var check in report.Checks)
        Console.WriteLine($"{check.Icon} {check.Name}: {check.Message}");

    Console.WriteLine();
    Console.WriteLine($"Active ASI files: {report.ActiveAsiFiles.Count}");
    foreach (var asi in report.ActiveAsiFiles)
        Console.WriteLine($"  - {asi}");

    Console.WriteLine();
    Console.WriteLine(report.HasErrors
        ? "Result: BLOCKED — fix the errors before applying a mod."
        : "Result: READY for a dry-run plan.");
    return report.HasErrors ? 2 : 0;
}

static int Inspect(string? modPath, bool json, string? cancelFile, string? timeoutSeconds, CancellationToken inheritedCancellation)
{
    if (string.IsNullOrWhiteSpace(modPath))
        return Fail("inspect requires --mod <directory-or-archive>");

    using var cancellation = CancellationFileMonitor.Start(cancelFile, inheritedCancellation);
    var report = ModInspector.Inspect(modPath, cancellation.Token, ParseExternalTimeout(timeoutSeconds));
    if (json)
    {
        PrintJson(report);
        return 0;
    }

    Console.WriteLine($"Mod: {report.InputPath}");
    Console.WriteLine($"Source type: {report.SourceType}");
    Console.WriteLine($"Entries: {report.Entries.Count}");
    Console.WriteLine();
    Console.WriteLine($"Binary .end scripts: {report.BinaryScripts.Count}");
    foreach (var item in report.BinaryScripts.Take(20))
        Console.WriteLine($"  - {item}");
    Console.WriteLine($"VLT .nfsms scripts: {report.VltScripts.Count}");
    foreach (var item in report.VltScripts.Take(20))
        Console.WriteLine($"  - {item}");
    Console.WriteLine($"Car assets: {report.CarAssetPaths.Count}");
    foreach (var item in report.CarAssetPaths.Take(20))
        Console.WriteLine($"  - {item}");
    Console.WriteLine($"Detected types: {string.Join(", ", report.Types)}");
    Console.WriteLine($"Russian resources mentioned: {(report.HasRussianResources ? "yes" : "no")}");
    Console.WriteLine($"Installer questions detected: {report.Questions.Count}");
    Console.WriteLine($"Detected pipeline: {report.Pipeline}");

    if (report.Warnings.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("Warnings:");
        foreach (var warning in report.Warnings)
            Console.WriteLine($"  ! {warning}");
    }
    return 0;
}

static int Plan(string? gamePath, string? modPath, bool json, ReplacementPolicy replace, bool includeInspection,
    IReadOnlyDictionary<string, string>? answers, string? cancelFile, string? timeoutSeconds, CancellationToken inheritedCancellation)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(modPath))
        return Fail("plan requires --game <path> --mod <path>");

    using var cancellation = CancellationFileMonitor.Start(cancelFile, inheritedCancellation);
    var externalTimeout = ParseExternalTimeout(timeoutSeconds);
    using var sourceSnapshot = InstallEngine.CreateSourceSnapshot(modPath, cancellation.Token, externalTimeout);
    var manifest = InstallEngine.BuildManifestFromSourceRoot(
        sourceSnapshot.RootPath,
        InstallEngine.PackageDisplayName(modPath),
        cancellation.Token, answers);
    var inspection = includeInspection
        ? ModInspector.InspectSnapshot(modPath, sourceSnapshot.RootPath, cancellation.Token) : null;
    if (inspection != null && manifest.Registration != null) EdCarRegistration.Annotate(inspection);
    using var gameLock = GameOperationLock.Acquire(gamePath);
    var game = GameScanner.Scan(gamePath);
    using var backupReads = new BackupReadScope();
    // Choose the preview before building the plan. Preflight still validates the
    // selected transaction and its ownership under the same game lock.
    var candidates = InstallEngine.GetManagedMods(game.GamePath)
        .Where(mod => mod.Matches(manifest) && mod.State is "installed" or "disabled")
        .Take(2).ToArray();
    var replacing = candidates.Length == 1 ? candidates[0].TransactionPath : null;
    var plan = ToolRunner.BuildInstallPreflight(
        game, manifest, replace, sourceSnapshot.RootPath,
        allowExistingInstallation: !string.IsNullOrWhiteSpace(replacing), replacingTransactionPath: replacing, answers: answers);
    plan.RequiresExplicitUpgrade = plan.ReplacingTransaction is not null;
    plan.SourceFingerprint = sourceSnapshot.Fingerprint;
    plan.Inspection = inspection;
    if (json)
    {
        PrintJson(plan);
        return plan.Blocked ? 2 : 0;
    }

    Console.WriteLine($"Game: {game.GamePath}");
    Console.WriteLine($"Mod:  {manifest.Name}");
    Console.WriteLine();
    foreach (var step in plan.Steps)
        Console.WriteLine($"{step.Icon} {step.Message}");
    if (plan.HudConflictWarning is { } warning)
        Console.WriteLine($"[!] {warning}");
    if (plan.Files.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("File preview:");
        foreach (var file in plan.Files)
            Console.WriteLine($"  [{file.Status}] {file.Target}");
    }
    if (plan.Conflicts.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("Conflicts:");
        foreach (var conflict in plan.Conflicts)
            Console.WriteLine($"  ! {conflict}");
    }
    Console.WriteLine();
    Console.WriteLine(plan.Blocked
        ? "Plan: BLOCKED — no files were changed."
        : "Plan: DRY RUN ONLY — no files were changed.");
    return plan.Blocked ? 2 : 0;
}

static int Manifest(string? modPath, string? outputPath, bool json, string? cancelFile, string? timeoutSeconds, CancellationToken inheritedCancellation)
{
    if (string.IsNullOrWhiteSpace(modPath))
        return Fail("manifest requires --mod <directory-or-archive>");

    using var cancellation = CancellationFileMonitor.Start(cancelFile, inheritedCancellation);
    var externalTimeout = ParseExternalTimeout(timeoutSeconds);
    using var sourceSnapshot = InstallEngine.CreateSourceSnapshot(modPath, cancellation.Token, externalTimeout);
    var manifest = InstallEngine.BuildManifestFromSourceRoot(
        sourceSnapshot.RootPath,
        InstallEngine.PackageDisplayName(modPath),
        cancellation.Token);
    var destination = outputPath is null
        ? Path.Combine(Environment.CurrentDirectory, $"{manifest.Id}.nfsmw-manifest.json")
        : Path.GetFullPath(outputPath);
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    File.WriteAllText(destination, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

    if (json)
    {
        PrintJson(new { manifest, output = destination });
        return 0;
    }

    Console.WriteLine($"Manifest: {destination}");
    Console.WriteLine($"Mod: {manifest.Name}");
    Console.WriteLine($"Assets: {manifest.Assets.Count}");
    Console.WriteLine($"Binary stages: {manifest.BinaryStages.Count}");
    Console.WriteLine($"VLT stages: {manifest.VltStages.Count}");
    return 0;
}

static int Install(
    string? gamePath,
    string? modPath,
    bool json,
    string? expectedSource,
    bool apply,
    ReplacementPolicy replace,
    bool guided,
    IReadOnlyDictionary<string, string>? answers,
    string? cancelFile,
    string? timeoutSeconds,
    CancellationToken inheritedCancellation)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(modPath))
        return Fail("install requires --game <path> --mod <path>");
    var externalTimeout = ParseExternalTimeout(timeoutSeconds);
    using var cancellation = CancellationFileMonitor.Start(cancelFile, inheritedCancellation);

    using var gameLock = GameOperationLock.Acquire(gamePath);
    using var backupReads = new BackupReadScope();
    var transactionGateIssues = InstallEngine.GetInstallTransactionGateIssues(gamePath);
    if (transactionGateIssues.Count > 0)
        return InstallPreflightBlocked(json, transactionGateIssues);

    if (guided && !apply)
        return Fail("guided install requires --apply; without it use the normal dry-run first");
    using var sourceSnapshot = InstallEngine.CreateSourceSnapshot(modPath, cancellation.Token, externalTimeout);
    if (!sourceSnapshot.Matches(expectedSource))
        return InstallPreflightBlocked(json, [InstallSourceSnapshot.ChangedMessage]);
    if (guided)
    {
        backupReads.Dispose();
        var guidedResult = ToolRunner.Run(gamePath, modPath, sourceSnapshot, replace, answers,
            cancellationToken: cancellation.Token,
            externalStageTimeout: externalTimeout);
        guidedResult.TransactionState = InstallEngine.ReadTransactionStateForResult(guidedResult.TransactionPath, gamePath);
        if (json)
        {
            PrintJson(guidedResult);
            return guidedResult.AwaitingProfileSave
                ? CliExitCodes.AwaitingProfileSave
                : guidedResult.Success ? 0 : 2;
        }
        var warning = guidedResult.Messages.Any(x => x.Contains("warning", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine(guidedResult.AwaitingProfileSave
            ? "Guided install paused; save profiles before continuing."
            : guidedResult.Success
            ? (warning ? "Guided install completed with warnings." : "Guided install completed.")
            : "Guided install did not complete.");
        if (guidedResult.SavePathChange != null) Console.WriteLine(guidedResult.SavePathChange);
        foreach (var line in guidedResult.Messages)
            Console.WriteLine(line);
        foreach (var error in guidedResult.Errors)
            Console.WriteLine($"[X] {error}");
        Console.WriteLine($"Transaction: {guidedResult.TransactionPath}");
        return guidedResult.AwaitingProfileSave
            ? CliExitCodes.AwaitingProfileSave
            : guidedResult.Success ? 0 : 2;
    }

    var game = GameScanner.Scan(gamePath);
    var manifest = InstallEngine.BuildManifestFromSourceRoot(
        sourceSnapshot.RootPath,
        InstallEngine.PackageDisplayName(modPath),
        cancellation.Token, answers);
    var plan = ToolRunner.BuildInstallPreflight(game, manifest, replace, sourceSnapshot.RootPath, answers: answers);
    backupReads.Dispose();
    if (!apply)
    {
        if (json)
        {
            PrintJson(plan);
            return plan.Blocked ? 2 : 0;
        }
        Console.WriteLine($"Game: {game.GamePath}");
        Console.WriteLine($"Mod:  {manifest.Name}");
        foreach (var step in plan.Steps)
            Console.WriteLine($"{step.Icon} {step.Message}");
        Console.WriteLine();
        Console.WriteLine(plan.Blocked
            ? "Install: BLOCKED — no files were changed."
            : "Install: DRY RUN — add --apply to copy safe game assets.");
        return plan.Blocked ? 2 : 0;
    }

    if (plan.Blocked)
        return InstallPreflightBlocked(json, plan.Conflicts);

    if (manifest.BinaryStages.Count > 0 || manifest.VltStages.Count > 0)
        return Fail("this mod contains Binary/VLT stages; use install --apply --guided so every required stage is verified");

    var previousSavePath = SaveBackups.BeforeInstall(game.GamePath, modPath, "install", cancellation.Token);
    var result = InstallEngine.Apply(game.GamePath, modPath, sourceSnapshot, manifest, replace,
        cancellationToken: cancellation.Token);
    result.TransactionState = InstallEngine.ReadTransactionStateForResult(result.TransactionPath, game.GamePath);
    if (result.Success) result.SavePathChange = SavePathChange.Detect(game.GamePath, previousSavePath);
    if (json)
    {
        PrintJson(result);
        return result.Success ? 0 : 2;
    }
    Console.WriteLine(result.Success
        ? $"Installed {result.CopiedFiles.Count} safe asset(s)."
        : "Install failed; the transaction was rolled back where possible.");
    if (result.SavePathChange != null) Console.WriteLine(result.SavePathChange);
    foreach (var file in result.CopiedFiles)
        Console.WriteLine($"  + {file}");
    if (manifest.BinaryStages.Count > 0 || manifest.VltStages.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("Manual stages were not executed:");
        Console.WriteLine($"  Binary .end: {manifest.BinaryStages.Count}");
        Console.WriteLine($"  VLT .nfsms: {manifest.VltStages.Count}");
        Console.WriteLine("The transaction only copied safe CARS/scripts/LANGUAGES assets.");
    }
    Console.WriteLine($"Transaction: {result.TransactionPath}");
    return result.Success ? 0 : 2;
}

static int ResumeGuided(
    string? gamePath,
    string? transactionPath,
    bool json,
    string? cancelFile,
    string? timeoutSeconds,
    CancellationToken inheritedCancellation)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(transactionPath))
        return Fail("resume requires --game <path> --transaction <dir>");

    using var gameLock = GameOperationLock.Acquire(gamePath);
    using var cancellation = CancellationFileMonitor.Start(cancelFile, inheritedCancellation);
    var result = ToolRunner.Resume(gamePath, transactionPath,
        cancellation.Token,
        ParseExternalTimeout(timeoutSeconds));
    result.TransactionState = InstallEngine.ReadTransactionStateForResult(result.TransactionPath, gamePath);
    if (json)
    {
        PrintJson(result);
        return result.AwaitingProfileSave
            ? CliExitCodes.AwaitingProfileSave
            : result.Success ? 0 : 2;
    }

    Console.WriteLine(result.Success
        ? "Guided continuation completed."
        : result.AwaitingProfileSave
            ? result.Errors.Any(error => error.Contains("speed.exe", StringComparison.OrdinalIgnoreCase))
                ? "Guided continuation is still pending; close the game and retry."
                : "Guided continuation paused; save profiles before continuing."
            : "Guided continuation did not complete.");
    foreach (var line in result.Messages)
        Console.WriteLine(line);
    foreach (var error in result.Errors)
        Console.WriteLine($"[X] {error}");
    Console.WriteLine($"Transaction: {result.TransactionPath}");
    return result.AwaitingProfileSave
        ? CliExitCodes.AwaitingProfileSave
        : result.Success ? 0 : 2;
}

static int Upgrade(
    string? gamePath,
    string? modPath,
    bool json,
    string? expectedSource,
    string? expectedTransaction,
    bool apply,
    ReplacementPolicy replace,
    bool guided,
    IReadOnlyDictionary<string, string>? answers,
    string? cancelFile,
    string? timeoutSeconds,
    CancellationToken inheritedCancellation)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(modPath))
        return UpgradePreflightBlocked(json, "upgrade requires --game <path> --mod <path>");
    if (!apply) return UpgradePreflightBlocked(json, "upgrade requires --apply; it is an explicit mutating action");
    var externalTimeout = ParseExternalTimeout(timeoutSeconds);
    using var cancellation = CancellationFileMonitor.Start(cancelFile, inheritedCancellation);
    cancellation.Token.ThrowIfCancellationRequested();

    using var gameLock = GameOperationLock.Acquire(gamePath);
    var transactionGateIssues = InstallEngine.GetInstallTransactionGateIssues(gamePath);
    if (transactionGateIssues.Count > 0)
        return UpgradePreflightBlockedMany(json, transactionGateIssues);

    using var sourceSnapshot = InstallEngine.CreateSourceSnapshot(modPath, cancellation.Token, externalTimeout);
    if (!sourceSnapshot.Matches(expectedSource))
        return UpgradePreflightBlocked(json, InstallSourceSnapshot.ChangedMessage);
    var manifest = InstallEngine.BuildManifestFromSourceRoot(
        sourceSnapshot.RootPath,
        InstallEngine.PackageDisplayName(modPath),
        cancellation.Token, answers);
    if (!guided && (manifest.BinaryStages.Count > 0 || manifest.VltStages.Count > 0))
        return UpgradePreflightBlocked(json, "this mod contains Binary/VLT stages; use upgrade --apply --guided so every required stage is verified");
    var existing = InstallEngine.GetManagedMods(gamePath)
        .Where(x => x.Matches(manifest))
        .OrderByDescending(x => x.InstalledUtc)
        .ToList();
    if (existing.Count == 0)
        return UpgradePreflightBlocked(json, "upgrade found no active installation of this mod; use install instead");
    if (existing.Count > 1)
        return UpgradePreflightBlocked(json, "upgrade found multiple active installations of this mod; resolve them from Installed Mods first");
    if (string.Equals(existing[0].State, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase))
        return UpgradePreflightBlocked(json,
            "upgrade is blocked because this mod is awaiting profile save; continue the installation or roll it back first",
            existing[0].TransactionPath,
            existing[0].State);

    var oldTransaction = existing[0].TransactionPath;
    if (expectedTransaction is not null
        && !string.Equals(oldTransaction, expectedTransaction, StringComparison.OrdinalIgnoreCase))
        return UpgradePreflightBlocked(json, "The installed version changed after review. Check the mod again.");
    var upgradePlan = ToolRunner.BuildInstallPreflight(
        GameScanner.Scan(gamePath),
        manifest,
        replace,
        sourceSnapshot.RootPath,
        allowExistingInstallation: true,
        replacingTransactionPath: oldTransaction,
        answers: answers);
    if (!upgradePlan.Blocked && existing[0].State == "installed")
    {
        // Removing the only active copy is unsafe if recovery cannot put it back.
        var previous = JsonSerializer.Deserialize<TransactionRecord>(
            TransactionStorage.Read(Path.Combine(oldTransaction, "transaction.json")))
            ?? throw new InvalidDataException("The previous installation could not be read.");
        upgradePlan.Conflicts.AddRange(InstallEngine.GetEnableStateIssues(oldTransaction, previous, gamePath));
    }
    if (upgradePlan.Blocked)
    {
        var errors = upgradePlan.Conflicts.ToArray();
        if (json)
        {
            PrintJson(new
            {
                Success = false,
                AwaitingProfileSave = false,
                TransactionPath = oldTransaction,
                TransactionState = InstallEngine.ReadTransactionStateForResult(oldTransaction, gamePath),
                Messages = new[] { "Upgrade preflight blocked; the current installation was not changed." },
                Errors = errors,
                CopiedFiles = Array.Empty<string>(),
                Stages = Array.Empty<ExternalStageResult>()
            });
            return 2;
        }

        Console.WriteLine("Upgrade preflight blocked; the current installation was not changed.");
        foreach (var error in errors) Console.WriteLine($"[X] {error}");
        return 2;
    }

    // Preserve the profiles in use before removing the old mod, which can change the save directory.
    var previousSavePath = SaveBackups.BeforeInstall(gamePath, modPath, "upgrade", cancellation.Token);
    using var upgrade = UpgradeJournal.Begin(existing[0], sourceSnapshot.Fingerprint);
    RollbackResult removal;
    try { removal = InstallEngine.RemoveManagedMod(gamePath, oldTransaction); }
    catch (Exception ex)
    {
        if (!InstallEngine.HasInterruptedStateChange(oldTransaction)) upgrade.Complete();
        return UpgradePreflightBlocked(json,
            "could not roll back the existing installation before upgrade: " + ex.Message,
            oldTransaction,
            InstallEngine.ReadTransactionStateForResult(oldTransaction, gamePath));
    }
    if (!removal.Success)
    {
        if (!InstallEngine.HasInterruptedStateChange(oldTransaction)) upgrade.Complete();
        return UpgradePreflightBlocked(json,
            "could not roll back the existing installation before upgrade: " + string.Join("; ", removal.Errors.Concat(removal.Conflicts)),
            oldTransaction,
            InstallEngine.ReadTransactionStateForResult(oldTransaction, gamePath));
    }

    try
    {
        if (guided)
        {
            var guidedResult = ToolRunner.Run(gamePath, modPath, sourceSnapshot, replace, answers,
                cancellationToken: cancellation.Token,
                externalStageTimeout: externalTimeout, previousSavePath: previousSavePath);
            if (guidedResult.Success || guidedResult.AwaitingProfileSave)
                upgrade.Complete();
            else
                guidedResult.RecoveryRequired = !TryRestoreOldAfterUpgradeFailure(gamePath, oldTransaction, guidedResult.Errors, guidedResult.Messages);
            guidedResult.TransactionState = InstallEngine.ReadTransactionStateForResult(guidedResult.TransactionPath, gamePath);
            if (json)
            {
                PrintJson(guidedResult);
                return guidedResult.AwaitingProfileSave ? CliExitCodes.AwaitingProfileSave : guidedResult.Success ? 0 : 2;
            }
            Console.WriteLine(guidedResult.AwaitingProfileSave
                ? "Upgrade paused; save profiles before continuing."
                : guidedResult.Success ? "Upgrade completed." : "Upgrade did not complete.");
            if (guidedResult.SavePathChange != null) Console.WriteLine(guidedResult.SavePathChange);
            foreach (var line in guidedResult.Messages) Console.WriteLine(line);
            foreach (var error in guidedResult.Errors) Console.WriteLine($"[X] {error}");
            Console.WriteLine($"Transaction: {guidedResult.TransactionPath}");
            return guidedResult.AwaitingProfileSave ? CliExitCodes.AwaitingProfileSave : guidedResult.Success ? 0 : 2;
        }

        var result = InstallEngine.Apply(gamePath, modPath, sourceSnapshot, manifest, replace,
            cancellationToken: cancellation.Token);
        if (result.Success)
            upgrade.Complete();
        else
            result.RecoveryRequired = !TryRestoreOldAfterUpgradeFailure(gamePath, oldTransaction, result.Errors, null);
        result.TransactionState = InstallEngine.ReadTransactionStateForResult(result.TransactionPath, gamePath);
        if (result.Success) result.SavePathChange = SavePathChange.Detect(gamePath, previousSavePath);
        if (json) { PrintJson(result); return result.Success ? 0 : 2; }
        Console.WriteLine(result.Success ? "Upgrade completed." : result.RecoveryRequired
            ? "Upgrade failed. Recover the previous installation." : "Upgrade failed. The previous installation was restored.");
        if (result.SavePathChange != null) Console.WriteLine(result.SavePathChange);
        Console.WriteLine($"Transaction: {result.TransactionPath}");
        return result.Success ? 0 : 2;
    }
    catch (Exception ex)
    {
        var restore = UpgradeJournal.Recover(gamePath, oldTransaction);
        return UpgradePreflightBlocked(json, restore.Success
            ? "upgrade interrupted and recovery completed: " + ex.Message
            : "upgrade failed and recovery also failed: " + ex.Message + "; " + string.Join("; ", restore.Errors),
            oldTransaction,
            InstallEngine.ReadTransactionStateForResult(oldTransaction, gamePath), recoveryRequired: !restore.Success);
    }
}

static bool TryRestoreOldAfterUpgradeFailure(string gamePath, string oldTransaction, List<string> errors, List<string>? messages)
{
    var restore = UpgradeJournal.Recover(gamePath, oldTransaction);
    if (restore.Success)
    {
        messages?.Add("[!] Upgrade failed; previous installation was restored.");
        return true;
    }
    errors.Add("Previous installation could not be restored: " + string.Join("; ", restore.Errors));
    return false;
}


static int Rollback(string? gamePath, string? transactionPath, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath))
        return Fail("rollback requires --game <path>");
    using var gameLock = GameOperationLock.Acquire(gamePath);
    var result = InstallEngine.Rollback(gamePath, transactionPath);
    if (json)
    {
        PrintJson(result);
        return result.Success ? 0 : 2;
    }
    Console.WriteLine(result.Success ? "Rollback completed." : "Rollback completed with conflicts.");
    PrintCleanup(result.RemovedDirectories, result.RetainedFiles);
    foreach (var item in result.RestoredFiles)
        Console.WriteLine($"  < {item}");
    foreach (var item in result.Conflicts)
        Console.WriteLine($"  ! {item}");
    return result.Success ? 0 : 2;
}

static int Mods(string? gamePath, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath))
        return Fail("mods requires --game <path>");

    var fullGamePath = InstallEngine.NormalizeGamePath(gamePath);
    using var gameLock = GameOperationLock.Acquire(fullGamePath);
    using var backupReads = new BackupReadScope();
    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NfsMwModTool", "transactions");
    var ownership = InstallEngine.BuildOwnershipRegistry(fullGamePath).Targets
        .ToDictionary(x => x.Target, StringComparer.OrdinalIgnoreCase);
    var activePackages = InstallEngine.GetManagedMods(fullGamePath)
        .Select(mod => mod.Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var fullyCovered = ownership.Values
        .SelectMany(target => target.Owners, (target, owner) => (target, owner))
        .Where(file => file.owner.State == "rolledback")
        .GroupBy(file => file.owner.TransactionPath, StringComparer.OrdinalIgnoreCase)
        .Where(files => files.All(file => file.target.AfterChange(file.owner, enable: true) != file.owner))
        .Select(files => files.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var transitionIssues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var target in ownership.Values.Where(target => target.Owners.Count > 1))
    {
        foreach (var owner in target.Owners)
        {
            try
            {
                if (target.CheckTransition(owner, owner.State != "installed") is { } issue)
                    transitionIssues.TryAdd(owner.TransactionPath, issue);
            }
            catch (InvalidDataException error)
            {
                transitionIssues.TryAdd(owner.TransactionPath, error.Message);
            }
        }
    }
    var result = new List<ModSummary>();
    if (Directory.Exists(root))
    {
        foreach (var transactionPath in Directory.EnumerateDirectories(root).OrderDescending(StringComparer.OrdinalIgnoreCase))
        {
            var transactionFile = Path.Combine(transactionPath, "transaction.json");
            try
            {
                if (!File.Exists(transactionFile)) throw new InvalidOperationException("transaction.json is missing");
                var transaction = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(transactionFile));
                if (transaction is null || !string.Equals(InstallEngine.NormalizeGamePath(transaction.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase)) continue;
                // Active records get the same validation in GetActiveTransactionIssues below.
                var recoveryIssues = transaction.State is "installed" or "disabled" or "awaiting-profile-save"
                    ? new List<string>()
                    : InstallEngine.ValidateTransactionMetadata(transactionPath, transaction, fullGamePath);
                InstalledModRecord? mod = null;
                var modFile = Path.Combine(transactionPath, "mod.json");
                if (File.Exists(modFile))
                {
                    try { mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modFile)); }
                    catch (Exception ex) { recoveryIssues.Add($"mod.json is unreadable: {ex.Message}"); }
                }
                var integrityIssues = InstallEngine.GetActiveTransactionIssues(transactionPath, transaction, fullGamePath);
                recoveryIssues.AddRange(integrityIssues);
                var interruptedStateChange = InstallEngine.HasInterruptedStateChange(transactionPath);
                if (interruptedStateChange)
                    recoveryIssues.Add("Незавершённое изменение состояния мода требует восстановления.");
                var interruptedUpgrade = UpgradeJournal.IsPending(transactionPath);
                if (interruptedUpgrade)
                    recoveryIssues.Add("Обновление прервано. Выполните восстановление.");
                var snapshotFile = Path.Combine(transactionPath, "guided-database.json");
                GuidedDatabaseSnapshot? snapshot = null;
                if (File.Exists(snapshotFile))
                {
                    try
                    {
                        snapshot = JsonSerializer.Deserialize<GuidedDatabaseSnapshot>(TransactionStorage.Read(snapshotFile));
                        if (snapshot is not null)
                            recoveryIssues.AddRange(ToolRunner.ValidateSnapshotMetadata(transactionPath, snapshot, fullGamePath));
                    }
                    catch (Exception ex) { recoveryIssues.Add($"guided-database.json is unreadable: {ex.Message}"); }
                }
                var restorableFiles = transaction.Files.Count + (snapshot?.Files.Count ?? 0);
                var hasFileDrift = false;
                var healthReason = "";
                var effectiveState = mod?.State ?? transaction.State;
                var transactionStateNeedsRecovery = !(transaction.State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
                    || transaction.State.Equals("legacy", StringComparison.OrdinalIgnoreCase)
                    || transaction.State.Equals("installed", StringComparison.OrdinalIgnoreCase)
                    || transaction.State.Equals("rolledback", StringComparison.OrdinalIgnoreCase));
                var effectiveStateNeedsRecovery = mod is not null
                    && !(effectiveState.Equals("legacy", StringComparison.OrdinalIgnoreCase)
                    || effectiveState.Equals("installed", StringComparison.OrdinalIgnoreCase)
                    || effectiveState.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                    || effectiveState.Equals("rolledback", StringComparison.OrdinalIgnoreCase)
                    || effectiveState.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase));
                var stateNeedsRecovery = transactionStateNeedsRecovery || effectiveStateNeedsRecovery;
                var awaitingProfileSave = transaction.State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
                    || (mod is not null && mod.State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase));
                var status = integrityIssues.Count > 0
                    ? "требует восстановления"
                    : interruptedStateChange
                    ? "требует восстановления"
                    : recoveryIssues.Count > 0
                    ? "повреждена транзакция"
                    : awaitingProfileSave
                    ? GetTransactionStatus(fullGamePath, transactionPath, transaction, snapshot, ownership, "awaiting-profile-save",
                        out hasFileDrift, out healthReason)
                    : stateNeedsRecovery
                    ? "требует восстановления"
                    : mod is null && (transaction.State.Equals("installed", StringComparison.OrdinalIgnoreCase)
                        || transaction.State.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                        || transaction.State.Equals("rolledback", StringComparison.OrdinalIgnoreCase)
                        || transaction.State.Equals("legacy", StringComparison.OrdinalIgnoreCase))
                    ? GetTransactionStatus(fullGamePath, transactionPath, transaction, snapshot, ownership,
                        transaction.State.Equals("legacy", StringComparison.OrdinalIgnoreCase) ? "legacy" : transaction.State,
                        out hasFileDrift, out healthReason)
                    : mod is null
                    ? "старая запись"
                    : restorableFiles == 0
                        ? "нет изменений"
                    : mod.State.Equals("installed", StringComparison.OrdinalIgnoreCase)
                        || mod.State.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                        || mod.State.Equals("rolledback", StringComparison.OrdinalIgnoreCase)
                        ? GetTransactionStatus(fullGamePath, transactionPath, transaction, snapshot, ownership, mod.State,
                            out hasFileDrift, out healthReason)
                    : "требует восстановления";
                if (interruptedUpgrade)
                    status = "требует восстановления";
                else if (!hasFileDrift && awaitingProfileSave)
                    status = "ожидает сохранения профилей";
                else if (!hasFileDrift && mod is not null
                    && string.Equals(mod.State, "disabled", StringComparison.OrdinalIgnoreCase))
                    status = "отключен";
                else if (!hasFileDrift && mod is not null
                    && string.Equals(mod.State, "rolledback", StringComparison.OrdinalIgnoreCase))
                    status = "откачен";
                var enableIssues = mod is not null
                    && (string.Equals(mod.State, "disabled", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(mod.State, "rolledback", StringComparison.OrdinalIgnoreCase))
                    ? InstallEngine.GetEnableStateIssues(transactionPath, transaction, fullGamePath)
                    : [];
                if (mod?.State is "rolledback" or "disabled" && mod.NeedsCarSupport(fullGamePath))
                    enableIssues.Add(InstalledModRecord.MissingCarSupport);
                if (mod?.State == "rolledback" && activePackages.Contains(mod.Identity))
                    enableIssues.Add("Another version of this mod is already installed.");
                var transitionIssue = transitionIssues.GetValueOrDefault(transactionPath, "");
                if (effectiveState is "disabled" or "rolledback" && transitionIssue.Length > 0)
                    enableIssues.Add(transitionIssue);
                var canEnable = mod is not null
                    && (string.Equals(mod.State, "disabled", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(mod.State, "rolledback", StringComparison.OrdinalIgnoreCase))
                    && restorableFiles > 0
                    && !hasFileDrift
                    && recoveryIssues.Count == 0
                    && enableIssues.Count == 0;
                if (canEnable && mod?.State == "rolledback" && fullyCovered.Contains(transactionPath))
                {
                    enableIssues.Add("Restoring this mod would leave all its files overridden by other installed mods.");
                    canEnable = false;
                }
                if (!canEnable && enableIssues.Count > 0 && (status is "отключен" or "откачен"))
                    status = "включение недоступно";
                var legacyName = mod is null ? InferLegacyModName(transactionPath, transaction) : "";
                var canRecover = integrityIssues.Count > 0 || interruptedStateChange || interruptedUpgrade || stateNeedsRecovery
                    || (recoveryIssues.Count == 0
                        && !string.Equals(transaction.State, "legacy", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(transaction.State, "installed", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(transaction.State, "rolledback", StringComparison.OrdinalIgnoreCase));
                var afterStateUnavailable = healthReason == "after-state-unavailable";
                var trackedStateDamaged = healthReason == "transaction-integrity";
                var healthCode = integrityIssues.Count > 0 || interruptedStateChange
                    || recoveryIssues.Count > 0 || stateNeedsRecovery || trackedStateDamaged
                    ? "damaged"
                    : afterStateUnavailable
                        ? "unreadable"
                    : hasFileDrift
                        ? "drifted"
                        : mod is null || effectiveState.Equals("legacy", StringComparison.OrdinalIgnoreCase)
                            ? "legacy"
                            : restorableFiles == 0 ? "no-changes" : "healthy";
                var healthReasons = new List<string>();
                if (integrityIssues.Count > 0) healthReasons.Add("transaction-integrity");
                if (interruptedStateChange) healthReasons.Add("unfinished-state-change");
                if (interruptedUpgrade) healthReasons.Add("interrupted-upgrade");
                if (recoveryIssues.Count > 0) healthReasons.Add("transaction-metadata");
                if (stateNeedsRecovery) healthReasons.Add("unknown-state");
                if (afterStateUnavailable) healthReasons.Add("after-state-unavailable");
                if (trackedStateDamaged) healthReasons.Add("transaction-integrity");
                if (hasFileDrift) healthReasons.Add(string.IsNullOrWhiteSpace(healthReason) ? "file-changed" : healthReason);
                if (healthCode == "no-changes") healthReasons.Add("no-managed-files");
                var supportedActions = new List<string>();
                if (healthCode == "damaged")
                {
                    if (canRecover) supportedActions.Add("recover");
                }
                else if (healthCode is "healthy" or "legacy" or "no-changes")
                {
                    switch (effectiveState.ToLowerInvariant())
                    {
                        case "installed":
                            if (mod is not null)
                            {
                                if (restorableFiles > 0 && transitionIssue.Length == 0)
                                {
                                    supportedActions.Add("disable");
                                    supportedActions.Add("remove");
                                }
                                else if (transaction.IsEmptyAssetInstall(mod) && !File.Exists(snapshotFile))
                                    supportedActions.Add("remove");
                            }
                            else if (restorableFiles > 0) supportedActions.Add("rollback");
                            break;
                        case "disabled":
                            if (mod is not null)
                            {
                                if (canEnable) supportedActions.Add("enable");
                                if (restorableFiles > 0) supportedActions.Add("remove");
                            }
                            else if (restorableFiles > 0) supportedActions.Add("rollback");
                            break;
                        case "awaiting-profile-save":
                            if (mod is not null) supportedActions.Add("continue");
                            if (restorableFiles > 0) supportedActions.Add("recover");
                            break;
                        case "rolledback":
                            if (canEnable) supportedActions.Add("enable");
                            supportedActions.Add("forget");
                            break;
                        case "legacy":
                            if (restorableFiles > 0) supportedActions.Add("rollback");
                            break;
                    }
                }
                result.Add(new ModSummary
                {
                    Id = mod?.Id ?? Path.GetFileName(transactionPath),
                    Name = mod?.Name ?? legacyName,
                    SourcePath = mod?.SourcePath ?? "",
                    GamePath = fullGamePath,
                    TransactionPath = transactionPath,
                    InstalledUtc = mod?.InstalledUtc ?? transaction.CreatedUtc,
                    Status = status,
                    DirectFiles = transaction.Files.Count,
                    DatabaseFiles = snapshot?.Files.Count ?? 0,
                    RestorableFiles = restorableFiles,
                    HasMetadata = mod is not null,
                    CanEnable = canEnable,
                    HasFileDrift = hasFileDrift,
                    EnableIssues = enableIssues,
                    StateChangeIssue = effectiveState == "installed" ? transitionIssue : "",
                    State = mod?.State ?? transaction.State,
                    CanRecover = canRecover,
                    RecoveryIssues = recoveryIssues.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    Health = healthCode,
                    HealthReasons = healthReasons.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    SupportedActions = supportedActions
                });
            }
            catch (Exception ex)
            {
                var fallback = BuildFallbackRecoverySummary(transactionPath, fullGamePath, ex);
                if (fallback is not null)
                    result.Add(fallback);
                else if (string.Equals(fullGamePath, InstallEngine.ReadGameMarker(transactionPath), StringComparison.OrdinalIgnoreCase))
                    result.Add(new ModSummary
                    {
                        Id = Path.GetFileName(transactionPath),
                        Name = $"Повреждённая транзакция: {Path.GetFileName(transactionPath)}",
                        SourcePath = "",
                        GamePath = fullGamePath,
                        TransactionPath = transactionPath,
                        InstalledUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(transactionPath)),
                        Status = "повреждена транзакция",
                        RestorableFiles = 0,
                        HasMetadata = false,
                        State = "recovery-required",
                        CanRecover = false,
                        RecoveryIssues = [$"Невозможно безопасно прочитать transaction.json: {ex.Message}"],
                        Health = "unreadable",
                        HealthReasons = ["transaction-data-unreadable"],
                        SupportedActions = []
                    });
            }
        }
    }

    // Several installations were created before mod.json existed.  Keep that
    // history useful by deriving a conservative display name from transaction
    // targets or the flattened VLT script.  The original transaction remains
    // the source of truth for rollback.
    result = result
        .OrderByDescending(x => x.InstalledUtc)
        .ToList();

    if (json)
    {
        PrintJson(result);
        return 0;
    }
    Console.WriteLine($"Installed mods for: {fullGamePath}");
    if (result.Count == 0) Console.WriteLine("  (none)");
    foreach (var mod in result)
        Console.WriteLine($"  [{mod.Status}] {mod.Name} — {mod.InstalledUtc.LocalDateTime:g}");
    return 0;
}

static ModSummary? BuildFallbackRecoverySummary(string transactionPath, string fullGamePath, Exception failure)
{
    try
    {
        var transactionFile = Path.Combine(transactionPath, "transaction.json");
        if (!File.Exists(transactionFile)) return null;
        var transaction = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(transactionFile));
        if (transaction is null || !string.Equals(InstallEngine.NormalizeGamePath(transaction.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase))
            return null;
        InstalledModRecord? mod = null;
        var modFile = Path.Combine(transactionPath, "mod.json");
        if (File.Exists(modFile))
            mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modFile));
        return new ModSummary
        {
            Id = mod?.Id ?? Path.GetFileName(transactionPath),
            Name = mod?.Name ?? $"Нужна проверка: {Path.GetFileName(transactionPath)}",
            SourcePath = mod?.SourcePath ?? "",
            GamePath = fullGamePath,
            TransactionPath = transactionPath,
            InstalledUtc = mod?.InstalledUtc ?? transaction.CreatedUtc,
            Status = "требует проверки",
            DirectFiles = transaction.Files.Count,
            RestorableFiles = transaction.Files.Count,
            HasMetadata = mod is not null,
            State = "recovery-required",
            CanRecover = false,
            RecoveryIssues = [$"Состояние установки нельзя безопасно проверить: {failure.Message}"],
            Health = "unreadable",
            HealthReasons = ["transaction-data-unreadable"],
            SupportedActions = []
        };
    }
    catch
    {
        return null;
    }
}

static void PrintCleanup(List<string> removed, List<string> retained)
{
    foreach (var directory in removed) Console.WriteLine($"Removed empty folder: {directory}");
    foreach (var file in retained) Console.WriteLine($"Kept settings: {file}");
}

static int ChangeModState(string? gamePath, string? transactionPath, bool enable, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(transactionPath))
        return Fail($"{(enable ? "enable" : "disable")} requires --game <path> --transaction <dir>");
    using var gameLock = GameOperationLock.Acquire(gamePath);
    var result = InstallEngine.ChangeModState(gamePath, transactionPath, enable);
    if (result.Success) result.SavePathChange = SavePathChange.Detect(gamePath, result.PreviousSavePath);
    if (json)
    {
        PrintJson(result);
        return result.Success ? 0 : 2;
    }
    Console.WriteLine(result.Success
        ? (enable ? "Mod enabled." : "Mod disabled.")
        : (enable ? "Mod was not enabled." : "Mod was not disabled."));
    if (result.SavePathChange != null) Console.WriteLine(result.SavePathChange);
    PrintCleanup(result.RemovedDirectories, result.RetainedFiles);
    foreach (var file in result.ChangedFiles) Console.WriteLine($"  * {file}");
    foreach (var error in result.Errors) Console.WriteLine($"  ! {error}");
    return result.Success ? 0 : 2;
}

static int RemoveMod(string? gamePath, string? transactionPath, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(transactionPath))
        return Fail("remove requires --game <path> --transaction <dir>");
    using var gameLock = GameOperationLock.Acquire(gamePath);
    var result = InstallEngine.RemoveManagedMod(gamePath, transactionPath);
    if (result.Success) result.SavePathChange = SavePathChange.Detect(gamePath, result.PreviousSavePath);
    if (json)
    {
        PrintJson(result);
        return result.Success ? 0 : 2;
    }
    Console.WriteLine(result.Success ? "Mod removed and files restored." : "Mod was not removed.");
    if (result.SavePathChange != null) Console.WriteLine(result.SavePathChange);
    PrintCleanup(result.RemovedDirectories, result.RetainedFiles);
    foreach (var file in result.RestoredFiles) Console.WriteLine($"  < {file}");
    foreach (var error in result.Errors.Concat(result.Conflicts)) Console.WriteLine($"  ! {error}");
    return result.Success ? 0 : 2;
}

static int ForgetMod(string? gamePath, string? transactionPath, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(transactionPath))
        return Fail("forget requires --game <path> --transaction <dir>");
    using var gameLock = GameOperationLock.Acquire(gamePath);
    var result = InstallEngine.ForgetManagedMod(gamePath, transactionPath);
    if (json)
    {
        PrintJson(result);
        return result.Success ? 0 : 2;
    }
    Console.WriteLine(result.Success ? "Mod history deleted." : "Mod history was not deleted.");
    foreach (var error in result.Errors) Console.WriteLine($"  ! {error}");
    return result.Success ? 0 : 2;
}

static int Recover(string? gamePath, string? transactionPath, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath))
        return Fail("recover requires --game <path>");
    using var gameLock = GameOperationLock.Acquire(gamePath);
    // Undo partial replacement writes before considering the old mod for restoration.
    var targets = transactionPath is null
        ? InstallEngine.GetPendingTransactions(gamePath).Select(x => x.TransactionPath)
            .OrderBy(UpgradeJournal.IsPending).ToList()
        : [Path.TrimEndingDirectorySeparator(Path.GetFullPath(transactionPath))];
    var results = targets.Select(x => UpgradeJournal.IsPending(x)
        ? UpgradeJournal.Recover(gamePath, x)
        : InstallEngine.Rollback(gamePath, x)).ToList();
    if (json)
    {
        PrintJson(new { recovered = targets, results });
        return results.All(x => x.Success) ? 0 : 2;
    }
    Console.WriteLine(targets.Count == 0 ? "No unfinished transaction was found." : $"Recovery processed {targets.Count} transaction(s).");
    foreach (var result in results)
    {
        PrintCleanup(result.RemovedDirectories, result.RetainedFiles);
        foreach (var error in result.Errors.Concat(result.Conflicts)) Console.WriteLine($"  ! {error}");
    }
    return results.All(x => x.Success) ? 0 : 2;
}

static int Quarantine(string? gamePath, string? transactionPath, string? reason, bool json)
{
    if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(transactionPath))
        return Fail("quarantine requires --game <path> --transaction <dir>");
    using var gameLock = GameOperationLock.Acquire(gamePath);
    var destination = InstallEngine.QuarantineCorruptTransaction(
        gamePath,
        transactionPath,
        string.IsNullOrWhiteSpace(reason) ? "manual quarantine requested" : reason);
    if (json)
    {
        PrintJson(new { quarantined = destination, game = InstallEngine.NormalizeGamePath(gamePath) });
        return 0;
    }
    Console.WriteLine($"Transaction moved to quarantine: {destination}");
    Console.WriteLine("The game remains blocked until this transaction is manually resolved.");
    return 0;
}

static string GetTransactionStatus(
    string gamePath,
    string transactionPath,
    TransactionRecord transaction,
    GuidedDatabaseSnapshot? snapshot,
    IReadOnlyDictionary<string, OwnershipTarget> ownership,
    string modState,
    out bool hasFileDrift,
    out string healthReason)
{
    hasFileDrift = false;
    healthReason = "";
    var files = (snapshot?.Files
            .Where(x => !string.Equals(x.BeforeSha256, x.AfterSha256, StringComparison.OrdinalIgnoreCase))
            .Select(x => (x.Target, x.BeforeSha256, x.AfterSha256, x.ExistedBefore)) ?? [])
        .Concat(transaction.Files.Select(x => (x.Target, x.BeforeSha256, x.AfterSha256, x.ExistedBefore)))
        .DistinctBy(x => x.Target, StringComparer.OrdinalIgnoreCase);
    var installedState = modState.Equals("installed", StringComparison.OrdinalIgnoreCase)
        || modState.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
        || modState.Equals("legacy", StringComparison.OrdinalIgnoreCase);
    var restoredState = modState.Equals("disabled", StringComparison.OrdinalIgnoreCase)
        || modState.Equals("rolledback", StringComparison.OrdinalIgnoreCase);
    // A copy rolled back before finalization has a journal but never became an owner.
    var rolledBackCopy = modState == "rolledback" && transaction.FormatVersion == "2"
        && transaction.InheritedBaselines is null && snapshot is null
        && !File.Exists(Path.Combine(transactionPath, "mod.json"));
    var coveredByOtherMod = false;
    foreach (var file in files)
    {
        if (installedState && string.IsNullOrWhiteSpace(file.AfterSha256))
        {
            healthReason = "after-state-unavailable";
            return "требует проверки";
        }
        if (restoredState && file.ExistedBefore && string.IsNullOrWhiteSpace(file.BeforeSha256))
        {
            hasFileDrift = true;
            healthReason = "transaction-integrity";
            return "повреждена транзакция";
        }

        var expectedExists = installedState || file.ExistedBefore;
        var expectedHash = installedState ? file.AfterSha256 : file.BeforeSha256;
        var managed = false;
        var sharedTarget = false;
        if (modState is "installed" or "disabled" or "rolledback"
            && ownership.TryGetValue(file.Target, out var tracked)
            && (tracked.Owners.Any(x => string.Equals(x.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase))
                || (rolledBackCopy && file.ExistedBefore && LowerOwnerRolledBack(tracked, transaction, file.BeforeSha256))))
        {
            managed = true;
            sharedTarget = tracked.Owners.Count > 1;
            var active = tracked.Active;
            var baseline = tracked.Baseline;
            expectedExists = active is not null || baseline.ExistedBefore;
            expectedHash = active?.AfterSha256 ?? baseline.BeforeSha256;
            coveredByOtherMod |= modState == "installed" && active is not null
                && !string.Equals(active.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase);
        }
        var target = Path.Combine(gamePath, file.Target.Replace('\\', Path.DirectorySeparatorChar));
        var exists = File.Exists(target);
        var actualHash = exists && (expectedExists || !managed) ? Sha256File(target, sharedTarget) : null;
        var matchesExpected = expectedExists
            ? exists && string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase)
            : !exists;
        if (matchesExpected) continue;
        var ownedLater = !managed && actualHash is not null
            && IsCurrentValueOwnedByLaterTransaction(gamePath, transactionPath, transaction.CreatedUtc, file.Target, actualHash);
        if (restoredState && ownedLater) continue;

        hasFileDrift = true;
        if (!exists)
        {
            healthReason = "file-missing";
            return "требует внимания";
        }
        if (ownedLater)
        {
            healthReason = "changed-by-other-mod";
            return "изменён другим модом";
        }
        healthReason = "file-changed";
        return "требует внимания";
    }
    if (rolledBackCopy) return "откачен";
    return coveredByOtherMod ? "перекрыт другим модом" : "установлен";
}

static bool LowerOwnerRolledBack(OwnershipTarget target, TransactionRecord copy, string beforeSha256)
{
    if (copy.UpdatedUtc < copy.CreatedUtc) return false;
    var lower = target.Owners.LastOrDefault(owner => owner.InstalledUtc < copy.CreatedUtc);
    var active = target.Active;
    return lower is { State: "rolledback" } && lower.InstalledUtc != default
        && lower.UpdatedUtc > copy.UpdatedUtc
        && string.Equals(lower.AfterSha256, beforeSha256, StringComparison.OrdinalIgnoreCase)
        && target.BaselineFor(lower) == target.Baseline
        && (active is null || (active.InstalledUtc != default && active.InstalledUtc < lower.InstalledUtc
            && !InstallEngine.HasInterruptedStateChange(active.TransactionPath)))
        && !InstallEngine.HasInterruptedStateChange(lower.TransactionPath);
}

static bool IsCurrentValueOwnedByLaterTransaction(string gamePath, string currentTransactionPath, DateTimeOffset currentCreatedUtc, string relative, string currentHash)
{
    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NfsMwModTool", "transactions");
    if (!Directory.Exists(root)) return false;
    foreach (var candidatePath in Directory.EnumerateDirectories(root))
    {
        if (string.Equals(candidatePath, currentTransactionPath, StringComparison.OrdinalIgnoreCase)) continue;
        var transactionFile = Path.Combine(candidatePath, "transaction.json");
        if (!File.Exists(transactionFile)) continue;
        try
        {
            var candidate = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(transactionFile));
            if (candidate is null || candidate.CreatedUtc <= currentCreatedUtc
                || !string.Equals(InstallEngine.NormalizeGamePath(candidate.GamePath), InstallEngine.NormalizeGamePath(gamePath), StringComparison.OrdinalIgnoreCase)) continue;
            var candidateState = candidate.State;
            var candidateModFile = Path.Combine(candidatePath, "mod.json");
            if (File.Exists(candidateModFile))
            {
                var candidateMod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(candidateModFile));
                if (candidateMod is null) continue;
                candidateState = candidateMod.State;
            }
            if (!candidateState.Equals("installed", StringComparison.OrdinalIgnoreCase)
                && !candidateState.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)) continue;
            var candidateFiles = candidate.Files.Select(x => (x.Target, x.AfterSha256)).ToList();
            var snapshotFile = Path.Combine(candidatePath, "guided-database.json");
            if (File.Exists(snapshotFile))
            {
                var snapshot = JsonSerializer.Deserialize<GuidedDatabaseSnapshot>(TransactionStorage.Read(snapshotFile));
                if (snapshot is not null)
                    candidateFiles.AddRange(snapshot.Files
                        .Where(x => !string.Equals(x.BeforeSha256, x.AfterSha256, StringComparison.OrdinalIgnoreCase))
                        .Select(x => (x.Target, x.AfterSha256)));
            }
            if (candidateFiles.Any(x => string.Equals(x.Target, relative, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.AfterSha256, currentHash, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        catch
        {
            // An unrelated damaged transaction must not affect status detection.
        }
    }
    return false;
}

static string InferLegacyModName(string transactionPath, TransactionRecord transaction)
{
    var carTarget = transaction.Files
        .Select(x => x.Target.Replace('/', '\\'))
        .FirstOrDefault(x => x.StartsWith("CARS\\", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(x, "CARS\\TEXTURES.BIN", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(x, "CARS\\VINYLS.BIN", StringComparison.OrdinalIgnoreCase));
    if (carTarget is not null)
    {
        var parts = carTarget.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1) return $"Старая установка: {parts[1]}";
    }

    var flattened = Path.Combine(transactionPath, "vlt-flattened.nfsms");
    if (File.Exists(flattened))
    {
        foreach (var line in File.ReadLines(flattened))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 5 && string.Equals(parts[0], "copy_node", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[1], "ecar", StringComparison.OrdinalIgnoreCase))
                return $"Старая установка: {parts[^1]}";
            if (parts.Length >= 3 && string.Equals(parts[0], "update_field", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[1], "ecar", StringComparison.OrdinalIgnoreCase))
                return $"Старая установка: {parts[2]}";
        }
    }
    return "Старая установка без описания";
}

static string Sha256File(string path, bool sharedTarget = false)
{
    if (sharedTarget && BackupReadScope.Current is { } reads)
        return reads.Sha256(path, sharedTarget: true);
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}

static string? GetOption(string[] args, string name)
{
    var index = Array.FindIndex(args, x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static TimeSpan? ParseExternalTimeout(string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return null;
    if (!int.TryParse(value, out var seconds) || seconds < 1 || seconds > 3600)
        throw new ArgumentException("--timeout-seconds must be an integer from 1 to 3600");
    return TimeSpan.FromSeconds(seconds);
}

static IReadOnlyDictionary<string, string>? ReadAnswers(string? path)
{
    if (string.IsNullOrWhiteSpace(path)) return null;
    if (!File.Exists(path)) throw new FileNotFoundException("answers file does not exist", path);
    return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
        ?? throw new InvalidOperationException("answers file is not a JSON object");
}

static int Usage()
{
    Console.WriteLine("NfsMwModTool MVP");
    Console.WriteLine("  doctor  --game <path>                 Scan an NFSMW installation");
    Console.WriteLine("  inspect --mod <directory-or-archive>  Classify mod files and scripts");
    Console.WriteLine("  plan    --game <path> --mod <path> [--answers-file <file>]  Produce a dry-run install plan");
    Console.WriteLine("  manifest --mod <path> [--out <file>]  Create a reviewable mod manifest");
    Console.WriteLine("  mods    --game <path>                 List installations for this game");
    Console.WriteLine("  saves   --game <path>                 List profile backups for the active save directory");
    Console.WriteLine("  backup-saves --game <path>            Back up profiles and presets if they changed");
    Console.WriteLine("  restore-saves --game <path> --backup <id> [--profile <name>] --apply");
    Console.WriteLine("  enable  --game <path> --transaction <dir>   Enable a managed mod");
    Console.WriteLine("  disable --game <path> --transaction <dir>   Disable a managed mod");
    Console.WriteLine("  remove  --game <path> --transaction <dir>   Remove a managed mod safely");
    Console.WriteLine("  forget  --game <path> --transaction <dir>   Delete rolled-back mod history");
    Console.WriteLine("  install --game <path> --mod <path>    Dry-run safe asset install; use --apply to write");
    Console.WriteLine("  --replace                            Replace conflicting files except dinput8.dll");
    Console.WriteLine("  --replace-loader                     Allow replacing dinput8.dll separately");
    Console.WriteLine("          add --guided to run Binary and VltEd in order with one transaction");
    Console.WriteLine("  upgrade --game <path> --mod <path>   Roll back the active instance, then install explicitly");
    Console.WriteLine("  resume  --game <path> --transaction <dir>  Continue a paused guided install");
    Console.WriteLine("  rollback --game <path> [--transaction <dir>]  Restore the latest transaction");
    Console.WriteLine("  recover  --game <path> [--transaction <dir>]  Roll back unfinished transactions");
    Console.WriteLine("  quarantine --game <path> --transaction <dir>    Preserve unreadable metadata for manual resolution");
    Console.WriteLine("  Archive/guided options: --cancel-file <path> and --timeout-seconds <1..3600>");
    Console.WriteLine("  Add --json to any command for machine-readable output.");
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine($"Error: {message}");
    return 1;
}

static int InstallPreflightBlocked(bool json, IEnumerable<string> issues)
{
    var errors = issues.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    if (json)
    {
        PrintJson(new InstallResult
        {
            Success = false,
            TransactionPath = "",
            Errors = errors
        });
    }
    else
    {
        Console.WriteLine("Install preflight blocked; no game files were changed.");
        foreach (var error in errors) Console.WriteLine($"[X] {error}");
    }
    return 2;
}

static int UpgradePreflightBlocked(
    bool json,
    string reason,
    string transactionPath = "",
    string transactionState = "unknown",
    bool recoveryRequired = false) =>
    UpgradePreflightBlockedMany(json, [reason], transactionPath, transactionState, recoveryRequired);

static int UpgradePreflightBlockedMany(
    bool json,
    IEnumerable<string> reasons,
    string transactionPath = "",
    string transactionState = "unknown",
    bool recoveryRequired = false)
{
    var errors = reasons.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    if (json)
    {
        PrintJson(new
        {
            Success = false,
            AwaitingProfileSave = false,
            TransactionPath = transactionPath,
            TransactionState = transactionState,
            RecoveryRequired = recoveryRequired,
            Messages = Array.Empty<string>(),
            Errors = errors,
            CopiedFiles = Array.Empty<string>(),
            Stages = Array.Empty<ExternalStageResult>()
        });
    }
    else
    {
        Console.Error.WriteLine(recoveryRequired ? "Upgrade failed. Recovery is required." : "Upgrade stopped.");
        foreach (var error in errors) Console.Error.WriteLine($"[X] {error}");
    }
    return 2;
}

static void PrintJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

sealed class CancellationFileMonitor : IDisposable
{
    private readonly string? _path;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _cancel;
    private readonly Task? _watcher;

    private CancellationFileMonitor(string? path, CancellationToken inheritedCancellation)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        _cancel = inheritedCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(inheritedCancellation)
            : new CancellationTokenSource();
        if (_path is not null)
        {
            if (File.Exists(_path)) _cancel.Cancel();
            else _watcher = Task.Run(WatchAsync);
        }
    }

    public CancellationToken Token => _cancel.Token;

    public static CancellationFileMonitor Start(string? path, CancellationToken inheritedCancellation = default) => new(path, inheritedCancellation);

    private async Task WatchAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (_path is not null && File.Exists(_path))
                {
                    _cancel.Cancel();
                    return;
                }
                await Task.Delay(200, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _watcher?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _cancel.Dispose();
        _stop.Dispose();
    }
}

sealed class ConsoleCancellation : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private readonly ConsoleCancelEventHandler _handler;

    public ConsoleCancellation()
    {
        _handler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            _source.Cancel();
        };
        Console.CancelKeyPress += _handler;
    }

    public CancellationToken Token => _source.Token;

    public void Dispose()
    {
        Console.CancelKeyPress -= _handler;
        _source.Dispose();
    }
}

static class CliExitCodes
{
    public const int AwaitingProfileSave = 10;
    public const int GameOperationBusy = 11;
}

sealed class ModSummary
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SourcePath { get; init; }
    public required string GamePath { get; init; }
    public required string TransactionPath { get; init; }
    public DateTimeOffset InstalledUtc { get; init; }
    public required string Status { get; init; }
    public int DirectFiles { get; init; }
    public int DatabaseFiles { get; init; }
    public int RestorableFiles { get; init; }
    public bool HasMetadata { get; init; }
    public bool CanEnable { get; init; }
    public bool HasFileDrift { get; init; }
    public List<string> EnableIssues { get; init; } = [];
    public string StateChangeIssue { get; init; } = "";
    public string State { get; init; } = "installed";
    public bool CanRecover { get; init; }
    public List<string> RecoveryIssues { get; init; } = [];
    public string Health { get; init; } = "unknown";
    public List<string> HealthReasons { get; init; } = [];
    public List<string> SupportedActions { get; init; } = [];
}

sealed record CheckResult(string Icon, string Name, string Message);

sealed class GameReport
{
    public bool MatchesVersion13 { get; set; }
    public required string GamePath { get; init; }
    public List<CheckResult> Checks { get; } = [];
    public List<string> ActiveAsiFiles { get; } = [];
    public bool HasErrors => Checks.Any(x => x.Icon == "[X]");
}

static class GameScanner
{
    private const long Nfsmw13SpeedExeSize = 6_029_312;

    private static bool HasGameExecutableFormat(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            var headers = reader.PEHeaders;
            return headers.CoffHeader.Machine == Machine.I386
                && headers.CoffHeader.Characteristics.HasFlag(Characteristics.ExecutableImage)
                && !headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll)
                && headers.PEHeader is { Magic: PEMagic.PE32, Subsystem: Subsystem.WindowsGui, AddressOfEntryPoint: > 0 };
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static GameReport Scan(string inputPath)
    {
        var gamePath = InstallEngine.NormalizeGamePath(inputPath);
        var report = new GameReport { GamePath = gamePath };
        var exe = Path.Combine(gamePath, "speed.exe");

        if (!Directory.Exists(gamePath))
        {
            report.Checks.Add(new("[X]", "Game directory", "directory does not exist"));
            return report;
        }

        if (!File.Exists(exe))
            report.Checks.Add(new("[X]", "speed.exe", "missing"));
        else
        {
            var size = new FileInfo(exe).Length;
            report.MatchesVersion13 = size == Nfsmw13SpeedExeSize && HasGameExecutableFormat(exe);
            report.Checks.Add(report.MatchesVersion13
                ? new("[OK]", "speed.exe", $"Size and executable format match the known 1.3 build ({size:N0} bytes)")
                : new("[!]", "speed.exe", $"Could not verify the expected 1.3 size and executable format ({size:N0} bytes)"));
        }

        AddMarker(report, gamePath, "dinput8.dll", "ASI loader");
        AddMarker(report, gamePath, "scripts", "scripts directory");
        AddMarker(report, gamePath, "AttribMods", "runtime VLT scripts");
        AddMarker(report, gamePath, "TexturePacks", "external texture packs");

        foreach (var language in new[] { "English.bin", "Russian.bin", "Labels.bin" })
        {
            var file = Path.Combine(gamePath, "LANGUAGES", language);
            report.Checks.Add(File.Exists(file)
                ? new("[OK]", language, "present")
                : new("[!]", language, "missing"));
        }

        report.ActiveAsiFiles.AddRange(Directory.EnumerateFiles(gamePath, "*.asi", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .Order(StringComparer.OrdinalIgnoreCase));
        var scripts = Path.Combine(gamePath, "scripts");
        if (Directory.Exists(scripts))
            report.ActiveAsiFiles.AddRange(Directory.EnumerateFiles(scripts, "*.asi", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Cast<string>()
                .Order(StringComparer.OrdinalIgnoreCase));
        return report;
    }

    private static void AddMarker(GameReport report, string gamePath, string relative, string description)
    {
        var path = Path.Combine(gamePath, relative);
        report.Checks.Add(File.Exists(path) || Directory.Exists(path)
            ? new("[OK]", description, $"{relative} present")
            : new("[--]", description, $"{relative} absent (clean or not installed)"));
    }
}

sealed class ModReport
{
    public required string InputPath { get; init; }
    public required string SourceType { get; init; }
    public List<string> Entries { get; } = [];
    public List<string> BinaryScripts { get; } = [];
    public List<string> VltScripts { get; } = [];
    public List<string> CarAssetPaths { get; } = [];
    public List<string> Types { get; } = [];
    public List<InstallQuestion> Questions { get; } = [];
    public List<string> Warnings { get; } = [];
    public bool HasRussianResources { get; set; }
    public string Pipeline => BinaryScripts.Count > 0 && VltScripts.Count > 0 ? "Binary + VLT"
        : BinaryScripts.Count > 0 ? "Binary"
        : VltScripts.Count > 0 ? "VLT"
        : "assets/files only";
}

static class ModInspector
{
    public static ModReport InspectSnapshot(string inputPath, string root, CancellationToken cancellationToken)
    {
        var report = new ModReport
        {
            InputPath = Path.GetFullPath(inputPath),
            SourceType = Directory.Exists(inputPath) ? "directory" : Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant()
        };
        InspectDirectory(report, root, cancellationToken);
        DeduplicateQuestions(report);
        return report;
    }

    public static ModReport Inspect(string inputPath, CancellationToken cancellationToken = default, TimeSpan? externalTimeout = null)
    {
        var timeout = externalTimeout ?? ExternalCommandRunner.DefaultTimeout;
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(inputPath);
        var report = new ModReport
        {
            InputPath = fullPath,
            SourceType = Directory.Exists(fullPath) ? "directory" : Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant()
        };

        if (Directory.Exists(fullPath))
        {
            InstallEngine.ValidateRootPath(fullPath, "mod source root");
            InspectPackage(report, fullPath, cancellationToken);
            DeduplicateQuestions(report);
            return report;
        }
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("mod input does not exist", fullPath);

        var extension = Path.GetExtension(fullPath);
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".7z", StringComparison.OrdinalIgnoreCase))
        {
            var temp = Path.Combine(Path.GetTempPath(), "NfsMwModTool", $"inspect-{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                ExtractArchive(fullPath, temp, extension, cancellationToken, timeout);
                var selected = EdCarRegistration.SelectArchiveVariant(temp, cancellationToken, timeout, ExtractWithSevenZip);
                InspectPackage(report, selected, cancellationToken);
                DeduplicateQuestions(report);
                return report;
            }
            catch (InvalidDataException)
            {
                report.Warnings.Add("Расширение архива не совпало с содержимым; пробую открыть через 7-Zip.");
                try
                {
                    ExtractWithSevenZip(fullPath, temp, cancellationToken, timeout);
                    var selected = EdCarRegistration.SelectArchiveVariant(temp, cancellationToken, timeout, ExtractWithSevenZip);
                    InspectPackage(report, selected, cancellationToken);
                    DeduplicateQuestions(report);
                    return report;
                }
                catch (Exception ex)
                {
                    report.Warnings.Add($"Не удалось разобрать архив: {ex.Message}");
                    return report;
                }
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
            }
        }

        var sevenZip = FindSevenZip();
        if (sevenZip is null)
        {
            report.Warnings.Add("7z/rar archives need 7z.exe for inspection; no standard installation was found");
            return report;
        }
        var start = new ProcessStartInfo(sevenZip)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("l");
        start.ArgumentList.Add("-slt");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(fullPath);
        var result = ExternalCommandRunner.Run(start, timeout, cancellationToken);
        if (!result.OutputDrained || !result.TerminationConfirmed)
            throw new InvalidOperationException("7z process tree/output could not be confirmed stopped");
        if (result.Cancelled)
            throw new OperationCanceledException("7z archive inspection was cancelled");
        if (result.TimedOut)
            throw new TimeoutException("7z archive inspection timed out");
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"7z could not inspect the archive: {result.StandardError.Trim()}");
        foreach (var line in result.StandardOutput.SplitLines())
            if (line.StartsWith("Path = ", StringComparison.Ordinal))
                AddEntry(report, line[7..]);
        return report;
    }

    private static void InspectPackage(ModReport report, string root, CancellationToken cancellationToken)
    {
        InspectDirectory(report, root, cancellationToken);
        if (report.BinaryScripts.Count == 0 && report.VltScripts.Count > 0 &&
            report.Entries.Any(path => path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) &&
            InstallEngine.BuildManifestFromSourceRoot(root, InstallEngine.PackageDisplayName(report.InputPath), cancellationToken).Registration != null)
            EdCarRegistration.Annotate(report);
    }

    private static void InspectDirectory(ModReport report, string root, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file);
            if (MostWantedPackages.OtherGame(relative)) continue;
            AddEntry(report, relative);
            if (file.EndsWith(".end", StringComparison.OrdinalIgnoreCase)
                || (file.EndsWith(".nfsms", StringComparison.OrdinalIgnoreCase) && !VltScriptMaterializer.IsOgviAlternative(file)))
                report.Questions.AddRange(QuestionExtractor.Extract(file, relative));
        }
    }

    private static void ExtractArchive(string archivePath, string destination, string extension, CancellationToken cancellationToken, TimeSpan timeout)
    {
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                ArchiveSafety.ExtractZip(archivePath, destination, cancellationToken);
            }
            catch (InvalidDataException)
            {
                if (FindSevenZip() is null) throw;
                ExtractWithSevenZip(archivePath, destination, cancellationToken, timeout);
                ArchiveSafety.ValidateExtractedTree(destination, cancellationToken);
            }
            return;
        }
        if (FindSevenZip() is null)
            throw new InvalidOperationException("7z.exe нужен для архивов RAR и 7z");
        ExtractWithSevenZip(archivePath, destination, cancellationToken, timeout);
        ArchiveSafety.ValidateExtractedTree(destination, cancellationToken);
    }

    private static void ExtractWithSevenZip(string archivePath, string destination, CancellationToken cancellationToken, TimeSpan timeout)
    {
        var sevenZip = FindSevenZip() ?? throw new InvalidOperationException("7z.exe не найден");
        ArchiveSafety.ValidateSevenZipArchive(archivePath, sevenZip, destination, cancellationToken, timeout);
        var start = new ProcessStartInfo(sevenZip)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("x");
        start.ArgumentList.Add("-y");
        start.ArgumentList.Add($"-o{destination}");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(archivePath);
        var result = ExternalCommandRunner.Run(start, timeout, cancellationToken);
        if (!result.OutputDrained || !result.TerminationConfirmed)
            throw new InvalidOperationException("7z process tree/output could not be confirmed stopped");
        if (result.Cancelled)
            throw new OperationCanceledException("7z extraction was cancelled");
        if (result.TimedOut)
            throw new TimeoutException("7z extraction timed out");
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"7z extraction failed: {result.StandardError.Trim()}");
    }

    private static void DeduplicateQuestions(ModReport report)
    {
        var questions = report.Questions
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                if (!first.Prompt.StartsWith("VLT option:", StringComparison.OrdinalIgnoreCase))
                    return first;
                return new InstallQuestion
                {
                    Id = first.Id,
                    Source = first.Source,
                    Kind = first.Kind,
                    Prompt = first.Prompt,
                    Options = group.SelectMany(question => question.Options)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList()
                };
            })
            .ToList();
        report.Questions.Clear();
        report.Questions.AddRange(questions);
    }

    private static void AddEntry(ModReport report, string entry)
    {
        entry = entry.Replace('/', '\\').TrimStart('\\');
        report.Entries.Add(entry);
        var extension = Path.GetExtension(entry);
        if (entry.EndsWith(".end", StringComparison.OrdinalIgnoreCase))
        {
            report.BinaryScripts.Add(entry);
            AddType(report, "Binary");
        }
        if (entry.EndsWith(".nfsms", StringComparison.OrdinalIgnoreCase))
        {
            report.VltScripts.Add(entry);
            AddType(report, "VLT");
        }
        if (entry.Contains("CARS\\", StringComparison.OrdinalIgnoreCase)
            || entry.EndsWith("GEOMETRY.BIN", StringComparison.OrdinalIgnoreCase)
            || entry.EndsWith("TEXTURES.BIN", StringComparison.OrdinalIgnoreCase)
            || entry.EndsWith("VINYLS.BIN", StringComparison.OrdinalIgnoreCase))
        {
            report.CarAssetPaths.Add(entry);
            AddType(report, "Cars");
        }
        if (extension.Equals(".asi", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(entry), "dinput8.dll", StringComparison.OrdinalIgnoreCase))
            AddType(report, "ASI");
        if (extension is ".wav" or ".mp3" or ".ogg" or ".flac" or ".gin")
            AddType(report, "Audio");
        if (extension is ".dds" or ".tpk" or ".fng" || entry.Contains("Textures\\", StringComparison.OrdinalIgnoreCase))
            AddType(report, "Graphics");
        if (entry.Contains("HUD", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("FNGs\\", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("CustomHUD", StringComparison.OrdinalIgnoreCase))
            AddType(report, "HUD");
        if (entry.Contains("gameplay", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("UnlimiterData", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
            AddType(report, "Gameplay/config");
        if (entry.Contains("LANGUAGES\\", StringComparison.OrdinalIgnoreCase)
            || (partsAreLanguageFile(entry) && extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)))
            AddType(report, "Languages");
        if (entry.Contains("Russian", StringComparison.OrdinalIgnoreCase)) report.HasRussianResources = true;

        static bool partsAreLanguageFile(string value) => value.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length == 1
            && new[] { "chinese", "danish", "dutch", "finnish", "french", "german", "italian", "japanese", "korean", "polish", "spanish", "swedish" }
                .Contains(Path.GetFileNameWithoutExtension(value), StringComparer.OrdinalIgnoreCase);
    }

    private static void AddType(ModReport report, string type)
    {
        if (!report.Types.Contains(type, StringComparer.OrdinalIgnoreCase)) report.Types.Add(type);
    }

    private static string? FindSevenZip() => ToolLocator.FindSevenZip();
}

sealed class InstallQuestion
{
    public string Id { get; init; } = "";
    public required string Source { get; init; }
    public required string Kind { get; init; }
    public required string Prompt { get; init; }
    public List<string> Options { get; init; } = [];
}

static class InstallQuestionIds
{
    public static string ForSource(string source, string kind, string prompt, int occurrence)
    {
        var stableSource = source.Replace('\\', '/').ToUpperInvariant();
        var key = $"{stableSource}\0{kind.ToLowerInvariant()}\0{prompt}\0{occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        return "q-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }

    public static string ForVltGroup(string group) =>
        ForSource("VLT-GROUP", "vlt", $"VLT option: {group}", 0);
}

static class QuestionExtractor
{
    private static readonly System.Text.RegularExpressions.Regex Quoted = new("\"([^\"]*)\"", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex VltControl = new(
        "^\\s*ui_control\\s+(radiobutton|checkbox)\\s+(\\S+)\\s+(\\S+)\\s+\"([^\"]*)\"",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static IEnumerable<InstallQuestion> Extract(string path, string relativePath)
    {
        var lines = File.ReadAllLines(path);
        var occurrence = 0;
        if (path.EndsWith(".end", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in lines)
            {
                var trimmed = line.TrimStart();
                var command = trimmed.StartsWith("combobox ", StringComparison.OrdinalIgnoreCase) ? "combobox"
                    : trimmed.StartsWith("checkbox ", StringComparison.OrdinalIgnoreCase) ? "checkbox" : null;
                if (command is null) continue;
                var values = Quoted.Matches(line).Select(x => x.Groups[1].Value).ToList();
                if (values.Count == 0) continue;
                var prompt = values[^1];
                if (prompt.Contains("please save all your profiles", StringComparison.OrdinalIgnoreCase))
                {
                    yield return new InstallQuestion
                    {
                        Id = InstallQuestionIds.ForSource(relativePath, "notice", prompt, occurrence++),
                        Source = relativePath,
                        Kind = "notice",
                        Prompt = prompt
                    };
                    continue;
                }
                var options = command == "checkbox" ? new[] { "No", "Yes" } : values.Take(values.Count - 1).Distinct(StringComparer.OrdinalIgnoreCase);
                yield return new InstallQuestion
                {
                    Id = InstallQuestionIds.ForSource(relativePath, command, prompt, occurrence++),
                    Source = relativePath,
                    Kind = command,
                    Prompt = prompt,
                    Options = options.ToList()
                };
            }
            yield break;
        }

        var vltGroups = new Dictionary<string, (string Kind, List<string> Options)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var match = VltControl.Match(line);
            if (!match.Success) continue;
            var kind = match.Groups[1].Value.ToLowerInvariant();
            var group = match.Groups[2].Value;
            var option = match.Groups[4].Value;
            if (option.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
            if (!vltGroups.TryGetValue(group, out var value))
                value = (kind, []);
            if (!value.Options.Contains(option, StringComparer.OrdinalIgnoreCase)) value.Options.Add(option);
            vltGroups[group] = value;
        }
        foreach (var (group, value) in vltGroups)
        {
            if (value.Kind == "checkbox")
            {
                var prompt = value.Options.Count == 1 && !string.IsNullOrWhiteSpace(value.Options[0])
                    ? value.Options[0] : $"VLT option: {group}";
                yield return new InstallQuestion
                {
                    Id = InstallQuestionIds.ForVltGroup(group),
                    Source = relativePath,
                    Kind = value.Kind,
                    Prompt = prompt,
                    Options = ["No", "Yes"]
                };
            }
            else if (value.Options.Count > 0)
            {
                var prompt = $"VLT option: {group}";
                yield return new InstallQuestion
                {
                    Id = InstallQuestionIds.ForVltGroup(group),
                    Source = relativePath,
                    Kind = value.Kind,
                    Prompt = prompt,
                    Options = value.Options
                };
            }
        }
    }

}

sealed class InstallPlan
{
    public List<PlanStep> Steps { get; } = [];
    public bool Blocked { get; set; }
}

sealed record PlanStep(string Icon, string Message);

static class InstallPlanner
{
    public static InstallPlan Build(GameReport game, ModReport mod)
    {
        var plan = new InstallPlan();
        if (game.HasErrors)
        {
            plan.Blocked = true;
            plan.Steps.Add(new("[X]", "Game preflight has blocking errors"));
        }
        else plan.Steps.Add(new("[OK]", "Game preflight passed"));
        if (mod.BinaryScripts.Count > 0) plan.Steps.Add(new("[→]", $"Binary stage detected ({mod.BinaryScripts.Count} .end script(s)); execution is not enabled in MVP"));
        if (mod.VltScripts.Count > 0) plan.Steps.Add(new("[→]", $"VLT stage detected ({mod.VltScripts.Count} .nfsms script(s)); execution is not enabled in MVP"));
        if (mod.CarAssetPaths.Count > 0) plan.Steps.Add(new("[→]", $"Car assets detected ({mod.CarAssetPaths.Count} path(s))"));
        if (!mod.HasRussianResources) plan.Steps.Add(new("[!]", "No Russian resource/script entry detected; do not assume the car name will be localized"));
        plan.Steps.Add(new("[i]", "No files were changed: this command is a dry-run planner"));
        return plan;
    }
}

static class StringExtensions
{
    public static IEnumerable<string> SplitLines(this string value) => value.Replace("\r\n", "\n").Split('\n');
}
