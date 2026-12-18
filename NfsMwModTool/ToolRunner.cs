using System.Diagnostics;
using System.Security.Cryptography;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

[JsonConverter(typeof(JsonStringEnumConverter))]
enum ExternalStageStatus
{
    NotRun,
    Completed,
    CompletedWithWarnings,
    Failed,
    RecoveryRequired,
    TimedOut,
    Cancelled
}

sealed class ExternalStageResult
{
    public required string Stage { get; init; }
    public required ExternalStageStatus Status { get; init; }
    public string Summary { get; init; } = "";
    public List<string> Diagnostics { get; init; } = [];
    public bool TerminationConfirmed { get; init; } = true;
    public bool IsFinalizable => Status is ExternalStageStatus.NotRun
        or ExternalStageStatus.Completed
        or ExternalStageStatus.CompletedWithWarnings;
}

sealed class ExternalStageFailureException(ExternalStageResult result) : Exception(result.Summary)
{
    public ExternalStageResult Result { get; } = result;
}

sealed class GuidedInstallResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecoveryRequired { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavePathChange? SavePathChange { get; init; }
    public bool Success { get; init; }
    public bool AwaitingProfileSave { get; init; }
    public required string TransactionPath { get; init; }
    public string TransactionState { get; set; } = "unknown";
    public List<string> Messages { get; init; } = [];
    public List<string> Errors { get; init; } = [];
    public List<ExternalStageResult> Stages { get; init; } = [];
}

sealed class GuidedDatabaseFile
{
    public required string Target { get; init; }
    public required string BeforeSha256 { get; init; }
    public string AfterSha256 { get; set; } = "";
    public bool ExistedBefore { get; init; }
}

sealed class GuidedDatabaseSnapshot
{
    public required string GamePath { get; init; }
    public required string BackupPath { get; init; }
    public bool BinaryWriteInProgress { get; set; }
    public List<GuidedDatabaseFile> Files { get; init; } = [];
}

static class ToolRunner
{
    private const string SkipProfileSaveAnswerKey = "__mwmm_skip_profile_save";
    private const string SkipOptionalWheelAnswerKey = "__mwmm_skip_optional_wheels";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan DefaultExternalStageTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProcessTreeKillWait = TimeSpan.FromSeconds(5);

    public static SafeInstallPlan BuildInstallPreflight(
        GameReport game,
        ModManifest manifest,
        ReplacementPolicy replace,
        string? sourceRoot = null,
        bool allowExistingInstallation = false,
        string? allowedPendingTransactionPath = null,
        string? replacingTransactionPath = null,
        PreparedVltScript? preparedVlt = null,
        IReadOnlyDictionary<string, string>? answers = null)
    {
        string? vltIssue = null;
        if (preparedVlt is null && sourceRoot is not null && manifest.VltStages.Count > 0)
        {
            try
            {
                var entry = ChooseScript(manifest.VltStages, ".nfsms")!;
                preparedVlt = VltScriptMaterializer.Prepare(sourceRoot, entry, game.GamePath, answers);
                manifest = PrepareGuidedManifest(manifest, answers, preparedVlt);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                vltIssue = ex.Message;
            }
        }
        var plan = InstallEngine.BuildInstallPlan(
            game,
            manifest,
            replace,
            allowExistingInstallation,
            allowedPendingTransactionPath,
            replacingTransactionPath);

        if (vltIssue is null && manifest.Registration is { } registration)
        {
            if (!registration.Matches(preparedVlt, manifest.Assets))
                AddPreflightIssue(plan, "Ed The Car Dealer configuration does not match the selected car files and settings.");
            else
                plan.Steps.Add(new InstallStep("[i]", $"Register car with Binary: {registration.Name}"));
        }
        // Report tools and missing game plugins together so setup can resolve them in order.
        var skipToolChecks = plan.Blocked && !plan.Conflicts.All(issue =>
            issue.Contains("NFSMWUnlimiter.asi is not active", StringComparison.Ordinal)
            || issue.Contains("dinput8.dll is missing", StringComparison.Ordinal)
            || issue.StartsWith("TexWizard 1.2 for Most Wanted is required.", StringComparison.Ordinal)
            || issue.StartsWith("Existing file differs:", StringComparison.Ordinal));
        // A script selection error must not hide independent missing components.
        if (vltIssue is not null) AddPreflightIssue(plan, vltIssue);
        if (skipToolChecks) return plan;

        try { GameProcessGuard.EnsureClosed(game.GamePath); }
        catch (GameProcessGuardException ex)
        {
            AddPreflightIssue(plan, ex.Message);
        }
        catch (Exception ex)
        {
            AddPreflightIssue(plan, "Could not verify that the game is closed: " + ex.Message);
        }

        try
        {
            foreach (var issue in GetGuidedPreflightIssues(game.GamePath, manifest, sourceRoot, preparedVlt))
                AddPreflightIssue(plan, issue);
        }
        catch (Exception ex)
        {
            AddPreflightIssue(plan, "Could not verify the guided installation: " + ex.Message);
        }
        return plan;
    }

    private static void AddPreflightIssue(SafeInstallPlan plan, string issue)
    {
        if (plan.Conflicts.Contains(issue, StringComparer.OrdinalIgnoreCase)) return;
        plan.Conflicts.Add(issue);
        plan.Steps.Add(new InstallStep("[X]", issue));
    }

    public static GuidedInstallResult Run(
        string gamePath,
        string modPath,
        InstallSourceSnapshot package,
        ReplacementPolicy replace,
        IReadOnlyDictionary<string, string>? answers = null,
        string? existingTransactionPath = null,
        bool continueProfilePhase = false,
        CancellationToken cancellationToken = default,
        TimeSpan? externalStageTimeout = null,
        string? previousSavePath = null)
    {
        var stageTimeout = externalStageTimeout ?? DefaultExternalStageTimeout;
        if (stageTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(externalStageTimeout));
        var messages = new List<string>();
        var errors = new List<string>();
        var stages = new List<ExternalStageResult>();
        var manifest = InstallEngine.BuildManifestFromSourceRoot(
            package.RootPath,
            InstallEngine.PackageDisplayName(modPath),
            cancellationToken, answers);
        var game = GameScanner.Scan(gamePath);
        PreparedVltScript? preparedVlt = null;
        try
        {
            if (ChooseScript(manifest.VltStages, ".nfsms") is { } entry)
                preparedVlt = VltScriptMaterializer.Prepare(package.RootPath, entry, game.GamePath, answers);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            var issues = GetGuidedPreflightIssues(game.GamePath, manifest, package.RootPath, preparedVlt: null);
            if (!issues.Contains(ex.Message, StringComparer.OrdinalIgnoreCase)) issues.Add(ex.Message);
            return new GuidedInstallResult
            {
                Success = false,
                AwaitingProfileSave = continueProfilePhase,
                TransactionPath = existingTransactionPath ?? "",
                Errors = issues
            };
        }
        var installManifest = PrepareGuidedManifest(manifest, answers, preparedVlt);
        var plan = BuildInstallPreflight(
            game,
            installManifest,
            replace,
            package.RootPath,
            allowExistingInstallation: existingTransactionPath is not null,
            allowedPendingTransactionPath: existingTransactionPath,
            preparedVlt: preparedVlt);
        if (plan.Blocked)
        {
            errors.AddRange(plan.Conflicts);
            return new GuidedInstallResult
            {
                Success = false,
                AwaitingProfileSave = continueProfilePhase,
                TransactionPath = existingTransactionPath ?? "",
                TransactionState = continueProfilePhase ? "awaiting-profile-save" : "unknown",
                Messages = messages,
                Errors = errors,
                Stages = stages
            };
        }

        if (installManifest.Registration is { } registration)
            messages.Add($"[i] Register car with Binary: {registration.Name}");

        previousSavePath ??= SaveBackups.BeforeInstall(game.GamePath, modPath,
            continueProfilePhase ? "resume" : "install", cancellationToken);
        var transactionPath = existingTransactionPath is null
            ? InstallEngine.CreatePendingTransaction(game.GamePath)
            : Path.GetFullPath(existingTransactionPath);
        var continuationWritesStarted = false;
        void BeginContinuationWrites()
        {
            if (!continueProfilePhase || continuationWritesStarted) return;
            VerifyGuidedFiles(game.GamePath, transactionPath, afterBinary: true);
            cancellationToken.ThrowIfCancellationRequested();
            InstallEngine.SetTransactionState(transactionPath, "resuming-binary");
            continuationWritesStarted = true;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (continueProfilePhase)
            {
                InstallEngine.ValidateGuidedContinuation(game.GamePath, transactionPath);
            }
            else
            {
                CreateDatabaseSnapshot(game.GamePath, transactionPath, manifest);
                var safe = InstallEngine.Apply(game.GamePath, modPath, package, installManifest, replace, transactionPath,
                    finalize: false, cancellationToken: cancellationToken);
                if (!safe.Success)
                {
                    errors.AddRange(safe.Errors);
                    RestoreTransaction(game.GamePath, transactionPath, errors);
                    return new GuidedInstallResult { Success = false, TransactionPath = transactionPath, Messages = messages, Errors = errors, Stages = stages };
                }
                if (manifest.Assets.Any(x => IsOptionalWheelAsset(x.Target))
                    && !installManifest.Assets.Any(x => IsOptionalWheelAsset(x.Target)))
                    messages.Add("      Skipped optional wheel resources because the Binary answer selected No.");
                if (preparedVlt is { FileCopies.Count: > 0 })
                    messages.Add($"      VLT selected {preparedVlt.FileCopies.Count} file copies for the install transaction.");
            }
            using var source = ScriptSource.OpenDirectory(package.RootPath);
            GameProcessGuard.EnsureClosed(game.GamePath);

            var binary = ChooseScript(manifest.BinaryStages, ".end");
            if (binary is not null)
            {
                // Some Binary packages move their own dinput8.dll after the asset phase.
                // Feed those scripts the chosen bytes in our disposable snapshot only.
                var loader = InstallEngine.ResolveContainedMetadataPath(game.GamePath, "dinput8.dll", "ASI loader");
                string? keptLoaderHash = null;
                if (!replace.Loader && File.Exists(loader))
                {
                    keptLoaderHash = Sha256(loader);
                    var bundled = installManifest.Assets.SingleOrDefault(asset => ReplacementPolicy.IsLoader(asset.Target));
                    if (manifest.BinaryFileTargets.Contains("dinput8.dll") && bundled != null
                        && !string.Equals(bundled.Sha256, keptLoaderHash, StringComparison.OrdinalIgnoreCase))
                    {
                        var payload = InstallEngine.ResolveContainedMetadataPath(package.RootPath, bundled.Source, "bundled ASI loader");
                        File.Copy(loader, payload, overwrite: true);
                    }
                }
                var binaryExe = FindBinary(game.GamePath);
                if (binaryExe is null)
                {
                    var missing = FailedBinary("Binary.exe was not found.");
                    stages.Add(missing);
                    throw new ExternalStageFailureException(missing);
                }
                var useBinaryHost = manifest.Registration != null || !IsHeadlessBinary(binaryExe);
                if (manifest.Registration is { } car)
                    binary = car.WriteStage(source.RootPath, game.GamePath);
                string? helper = null;
                if (RequiresSpeedReflect(source.RootPath))
                {
                    helper = FindSpeedReflect(game.GamePath, binaryExe);
                    if (helper is null)
                    {
                        var missing = FailedBinary("This Binary script requires SpeedReflect.asi, but the helper was not found.");
                        stages.Add(missing);
                        throw new ExternalStageFailureException(missing);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    BeginContinuationWrites();
                    if (InstallEngine.ApplySupportFile(game.GamePath, transactionPath, "scripts\\SpeedReflect.asi", helper, replace.Files))
                        messages.Add("      Installed Binary runtime helper: scripts\\SpeedReflect.asi");
                }
                if (helper is not null || useBinaryHost)
                    binaryExe = PrepareBinaryRuntime(binaryExe, helper, transactionPath, messages);
                messages.Add($"[1/2] Binary CLI: {binary}");
                messages.Add($"      Binary executable: {binaryExe}");
                var binaryResult = RunBinaryCli(
                    binaryExe,
                    useBinaryHost,
                    source.RootPath,
                    binary,
                    game.GamePath,
                    answers,
                    messages,
                    ShouldPauseForProfileSave(manifest, answers) && !continueProfilePhase
                        ? "New Installation"
                        : continueProfilePhase ? "Continue Installation" : null,
                    cancellationToken,
                    stageTimeout,
                    () =>
                    {
                        BeginContinuationWrites();
                        var snapshot = LoadSnapshot(transactionPath)
                            ?? throw new InvalidOperationException("guided database snapshot is missing");
                        snapshot.BinaryWriteInProgress = true;
                        SaveSnapshotAtomically(transactionPath, snapshot);
                    }, manifest.Registration);
                stages.Add(binaryResult);
                RequireFinalizable(binaryResult);
                if (keptLoaderHash != null && (!File.Exists(loader) || Sha256(loader) != keptLoaderHash))
                    throw new InvalidDataException("Binary changed the protected dinput8.dll. The installation cannot continue.");
            }
            else
            {
                stages.Add(NotRun("Binary", "Binary stage was not found."));
                messages.Add("[1/2] Binary stage not found; skipped.");
            }

            if (ShouldPauseForProfileSave(manifest, answers) && !continueProfilePhase)
            {
                FinalizeDatabaseSnapshot(transactionPath);
                InstallEngine.CaptureGuidedCheckpoint(transactionPath);
                SaveGuidedAnswers(transactionPath, answers);
                InstallEngine.SetTransactionState(transactionPath, "awaiting-profile-save");
                InstallEngine.SetManagedModState(transactionPath, "awaiting-profile-save");
                messages.Add("[PAUSED] Binary New Installation completed.");
                messages.Add("      Launch the game, save every profile once, close the game, then choose Continue installation.");
                return new GuidedInstallResult
                {
                    Success = false,
                    AwaitingProfileSave = true,
                    TransactionPath = transactionPath,
                    Messages = messages,
                    Stages = stages
                };
            }

            if (binary is not null)
            {
                FinalizeDatabaseSnapshot(transactionPath);
                if (continueProfilePhase) InstallEngine.CaptureGuidedCheckpoint(transactionPath);
            }

            if (preparedVlt?.IsFilesOnly == true)
            {
                stages.Add(new ExternalStageResult
                {
                    Stage = "VLT",
                    Status = ExternalStageStatus.Completed,
                    Summary = "Selected VLT file copies were applied transactionally."
                });
            }
            else if (preparedVlt is not null)
            {
                var vltExe = FindVltEd(game.GamePath) ?? throw new InvalidOperationException("VltEd executable is missing.");
                var vltHost = FindVltHost() ?? throw new InvalidOperationException("VLT staging host is missing.");
                var flattened = Path.Combine(transactionPath, "vlt-flattened.nfsms");
                var staging = Path.Combine(transactionPath, "vlt-staging");
                File.WriteAllLines(flattened, preparedVlt.DatabaseCommands);
                Directory.CreateDirectory(staging);
                messages.Add($"[2/2] VLT headless: {preparedVlt.EntryPoint}");
                var vltResult = RunVltHost(vltHost, vltExe, game.GamePath, flattened, staging, messages, cancellationToken, stageTimeout);
                if (manifest.Registration is { } car && vltResult.Status == ExternalStageStatus.Failed
                    && vltResult.Diagnostics is [var error] && !Directory.EnumerateFileSystemEntries(staging).Any()
                    && car.TryReuseManufacturer(preparedVlt.DatabaseCommands, error, out var index))
                {
                    // The failed host exited without publishing. Re-run the entire script on fresh data.
                    cancellationToken.ThrowIfCancellationRequested();
                    messages.Add($"      Reusing registered manufacturer {car.Manufacturer}.");
                    File.WriteAllLines(flattened, preparedVlt.DatabaseCommands.Where((_, i) => i != index));
                    vltResult = RunVltHost(vltHost, vltExe, game.GamePath, flattened, staging, messages, cancellationToken, stageTimeout);
                }
                stages.Add(vltResult);
                RequireFinalizable(vltResult);
                VerifyGuidedFiles(game.GamePath, transactionPath, afterBinary: binary is not null);
                cancellationToken.ThrowIfCancellationRequested();
                if (!replace.Loader && File.Exists(Path.Combine(staging, "dinput8.dll"))
                    && File.Exists(Path.Combine(game.GamePath, "dinput8.dll")))
                    throw new InvalidDataException("VLT tried to replace the protected dinput8.dll.");
                var stagedFiles = InstallEngine.ApplyStagedFiles(game.GamePath, transactionPath, staging, cancellationToken);
                messages.Add(stagedFiles.Count == 0
                    ? "      VLT data is already up to date; no database files needed replacing."
                    : $"      Applied {stagedFiles.Count} generated VLT file(s) transactionally.");
            }
            else
            {
                stages.Add(NotRun("VLT", "VLT stage was not found."));
                messages.Add("[2/2] VLT stage not found; skipped.");
            }

            FinalizeDatabaseSnapshot(transactionPath);
            InstallEngine.CaptureAfterState(transactionPath);
            messages.Add("[OK] External tools closed; transaction finalized.");
            return new GuidedInstallResult
            {
                Success = true, TransactionPath = transactionPath, Messages = messages, Stages = stages,
                SavePathChange = SavePathChange.Detect(game.GamePath, previousSavePath)
            };
        }
        catch (ExternalStageFailureException ex)
        {
            errors.Add(ex.Result.Summary);
            errors.AddRange(ex.Result.Diagnostics);
            messages.Add($"[!] {ex.Result.Stage} result is {ex.Result.Status}; restoring the transaction.");
            if (!ex.Result.TerminationConfirmed)
            {
                messages.Add("[!] External writer termination was not confirmed; transaction kept for manual recovery.");
                InstallEngine.SetTransactionState(transactionPath, "recovery-required");
                InstallEngine.SetManagedModState(transactionPath, "recovery-required");
                return new GuidedInstallResult { Success = false, TransactionPath = transactionPath, Messages = messages, Errors = errors, Stages = stages };
            }
            CaptureGuidedFailureState(transactionPath, errors);
            RestoreTransaction(game.GamePath, transactionPath, errors);
            return new GuidedInstallResult { Success = false, TransactionPath = transactionPath, Messages = messages, Errors = errors, Stages = stages };
        }
        catch (Exception ex) when (continueProfilePhase && !continuationWritesStarted)
        {
            errors.Add(ex.Message);
            messages.Add("[!] The continuation did not start. The pending installation is still available.");
            return new GuidedInstallResult
            {
                Success = false,
                AwaitingProfileSave = true,
                TransactionPath = transactionPath,
                TransactionState = "awaiting-profile-save",
                Messages = messages,
                Errors = errors,
                Stages = stages
            };
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            messages.Add("[!] Restoring the transaction after the guided stage failed or was cancelled.");
            CaptureGuidedFailureState(transactionPath, errors);
            RestoreTransaction(game.GamePath, transactionPath, errors);
            return new GuidedInstallResult { Success = false, TransactionPath = transactionPath, Messages = messages, Errors = errors, Stages = stages };
        }
    }

    private static List<string> GetGuidedPreflightIssues(string gamePath, ModManifest manifest, string? sourceRoot,
        PreparedVltScript? preparedVlt)
    {
        var issues = new List<string>();
        foreach (var (scripts, extension) in new[] { (manifest.BinaryStages, ".end"), (manifest.VltStages, ".nfsms") })
        {
            try { _ = ChooseScript(scripts, extension); }
            catch (InvalidOperationException ex) { issues.Add(ex.Message); }
        }
        var binaryExe = manifest.BinaryStages.Count > 0 ? FindBinary(gamePath) : null;
        if (manifest.BinaryStages.Count > 0 && binaryExe is null)
            issues.Add("Binary is required by this package but was not found. The game was not changed.");
        else if (manifest.Registration != null && (FindBinaryHost() is null || binaryExe == null
            || !File.Exists(Path.Combine(Path.GetDirectoryName(binaryExe)!, "Binary.dll"))))
            issues.Add("Binary is required for automatic car registration. Set up Binary 2.8.3 in Settings.");
        else if (binaryExe is not null
            && sourceRoot is not null
            && RequiresSpeedReflect(sourceRoot)
            && FindSpeedReflect(gamePath, binaryExe) is null)
            issues.Add("This Binary script requires SpeedReflect.asi, but the helper was not found. The game was not changed.");
        if (manifest.VltStages.Count > 0 && preparedVlt?.IsFilesOnly != true)
        {
            if (FindVltEd(gamePath) is null)
                issues.Add("VltEd is required by this package but was not found. The game was not changed.");
            else if (FindVltHost() is null)
                issues.Add("The VLT staging host is required to apply the database changes. The game was not changed.");
        }
        return issues;
    }

    public static GuidedInstallResult Resume(
        string gamePath,
        string transactionPath,
        CancellationToken cancellationToken = default,
        TimeSpan? externalStageTimeout = null)
    {
        try
        {
            var mod = InstallEngine.ValidateGuidedContinuation(gamePath, transactionPath);
            cancellationToken.ThrowIfCancellationRequested();
            GameProcessGuard.EnsureClosed(gamePath);
            using var package = InstallEngine.CreateSourceSnapshot(mod.SourcePath, cancellationToken, externalStageTimeout);
            if (string.IsNullOrEmpty(mod.SourceFingerprint))
                throw new InvalidOperationException("This paused installation predates package verification. Roll it back before reinstalling.");
            if (!package.Matches(mod.SourceFingerprint))
                throw new InvalidOperationException("The paused mod changed. Restore the original package before continuing.");
            var answers = LoadGuidedAnswers(transactionPath);
            return Run(
                gamePath,
                mod.SourcePath,
                package,
                replace: new ReplacementPolicy(Files: true, Loader: false),
                answers,
                Path.GetFullPath(transactionPath),
                continueProfilePhase: true,
                cancellationToken,
                externalStageTimeout);
        }
        catch (Exception ex)
        {
            return new GuidedInstallResult
            {
                Success = false,
                AwaitingProfileSave = InstallEngine.ReadTransactionStateForResult(transactionPath, gamePath) == "awaiting-profile-save",
                TransactionPath = Path.GetFullPath(transactionPath),
                Errors = [ex.Message],
                Messages = ["[!] Profile-safe continuation was not started."]
            };
        }
    }

    private static ExternalStageResult NotRun(string stage, string summary) => new()
    {
        Stage = stage,
        Status = ExternalStageStatus.NotRun,
        Summary = summary
    };

    private static void RequireFinalizable(ExternalStageResult result)
    {
        if (!result.IsFinalizable)
            throw new ExternalStageFailureException(result);
    }

    public static bool HasRunningInterruptedBinary(string transactionPath)
    {
        if (LoadSnapshot(transactionPath)?.BinaryWriteInProgress != true) return false;
        var processes = Process.GetProcessesByName("Binary").Concat(Process.GetProcessesByName("NfsMwBinaryHost")).ToArray();
        try { return processes.Any(process => !process.HasExited); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public static HashSet<string> RestoreDatabaseSnapshot(string transactionPath, RollbackResult result, TransactionRecord transaction)
    {
        var errors = result.Errors;
        var snapshot = LoadSnapshot(transactionPath);
        if (snapshot is null)
        {
            CleanupSnapshotTemporaryArtifacts(transactionPath, errors);
            return [];
        }
        var validationErrors = ValidateSnapshotMetadata(transactionPath, snapshot, transaction.GamePath);
        if (validationErrors.Count > 0)
        {
            errors.AddRange(validationErrors);
            CleanupSnapshotTemporaryArtifacts(transactionPath, errors);
            return [];
        }
        var incompleteTransaction = transaction.State is not ("installed" or "rolledback" or "legacy");
        var journaledAfterHashes = transaction.Files.ToDictionary(file => file.Target, file => file.AfterSha256, StringComparer.OrdinalIgnoreCase);
        foreach (var file in snapshot.Files.AsEnumerable().Reverse())
        {
            try
            {
                var target = InstallEngine.ResolveContainedMetadataPath(snapshot.GamePath, file.Target, $"snapshot target {file.Target}");
                var current = File.Exists(target) ? Sha256(target) : "";
                if (file.ExistedBefore && string.Equals(current, file.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.RestoredFiles.Add($"{file.Target} (already restored)");
                    continue;
                }
                if (!file.ExistedBefore && !File.Exists(target))
                {
                    result.RestoredFiles.Add($"{file.Target} (already absent)");
                    continue;
                }
                // A blank hash alone never authorizes overwriting or deleting a new file.
                if (incompleteTransaction && (snapshot.BinaryWriteInProgress
                    || file.ExistedBefore && current.Length == 0 && string.IsNullOrWhiteSpace(file.AfterSha256)))
                {
                    if (file.ExistedBefore)
                    {
                        var backup = InstallEngine.ResolveContainedMetadataPath(snapshot.BackupPath, file.Target, $"snapshot backup for {file.Target}");
                        InstallEngine.VerifyBackup(backup, file.BeforeSha256, file.Target);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(backup, target, true);
                    }
                    else if (File.Exists(target))
                        File.Delete(target);
                    result.RestoredFiles.Add($"{file.Target} (restored from incomplete snapshot)");
                    continue;
                }
                var safeToRestore = !string.IsNullOrWhiteSpace(file.AfterSha256)
                    && string.Equals(current, file.AfterSha256, StringComparison.OrdinalIgnoreCase);
                safeToRestore |= incompleteTransaction && File.Exists(target)
                    && journaledAfterHashes.TryGetValue(file.Target, out var journaledHash)
                    && string.Equals(current, journaledHash, StringComparison.OrdinalIgnoreCase);
                if (!safeToRestore)
                {
                    result.Conflicts.Add($"guided transaction has unknown or changed after-state, left untouched: {file.Target}");
                    continue;
                }
                if (file.ExistedBefore)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var backup = InstallEngine.ResolveContainedMetadataPath(snapshot.BackupPath, file.Target, $"snapshot backup for {file.Target}");
                    InstallEngine.VerifyBackup(backup, file.BeforeSha256, file.Target);
                    File.Copy(backup, target, true);
                }
                else if (File.Exists(target))
                    File.Delete(target);
                result.RestoredFiles.Add(file.Target);
            }
            catch (Exception ex) { errors.Add($"rollback of {file.Target} failed: {ex.Message}"); }
        }
        CleanupSnapshotTemporaryArtifacts(transactionPath, errors);
        return snapshot.Files.Select(file => file.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void CleanupSnapshotTemporaryArtifacts(string transactionPath, List<string> errors)
    {
        try
        {
            foreach (var temporary in Directory.EnumerateFiles(transactionPath, "guided-database.json.nfsmwsnapshot-*", SearchOption.TopDirectoryOnly))
                File.Delete(temporary);
        }
        catch (Exception ex) { errors.Add($"cleanup of snapshot temporary file failed: {ex.Message}"); }
    }

    private static void RestoreTransaction(string gamePath, string transactionPath, List<string> errors)
    {
        var errorCountBeforeRestore = errors.Count;
        var rollback = InstallEngine.Rollback(gamePath, transactionPath);
        errors.AddRange(rollback.Errors);
        errors.AddRange(rollback.Conflicts);
        InstallEngine.SetManagedModState(transactionPath,
            errors.Count == errorCountBeforeRestore ? "rolledback" : "recovery-required");
    }

    private static void CaptureGuidedFailureState(string transactionPath, List<string> errors)
    {
        // Only Binary writes in place. VLT output is journaled by ApplyStagedFiles.
        try
        {
            if (LoadSnapshot(transactionPath)?.BinaryWriteInProgress == true)
                FinalizeDatabaseSnapshot(transactionPath);
        }
        catch (Exception ex) { errors.Add($"Could not capture guided after-state before rollback: {ex.Message}"); }
    }

    public static List<string> ValidateSnapshotMetadata(string transactionPath, GuidedDatabaseSnapshot snapshot, string expectedGamePath)
    {
        var errors = new List<string>();
        try
        {
            var fullGamePath = InstallEngine.NormalizeGamePath(expectedGamePath);
            if (!string.Equals(fullGamePath, InstallEngine.NormalizeGamePath(snapshot.GamePath), StringComparison.OrdinalIgnoreCase))
                errors.Add("guided snapshot belongs to a different game directory");
            InstallEngine.ValidateContainedMetadataPath(transactionPath, snapshot.BackupPath, "snapshot backup root");
            if (!Directory.Exists(snapshot.BackupPath)) errors.Add("guided snapshot backup directory does not exist");
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in snapshot.Files)
            {
                if (!seenTargets.Add(file.Target)) errors.Add($"duplicate snapshot target: {file.Target}");
                _ = InstallEngine.ResolveContainedMetadataPath(fullGamePath, file.Target, $"snapshot target {file.Target}");
                var backup = InstallEngine.ResolveContainedMetadataPath(snapshot.BackupPath, file.Target, $"snapshot backup for {file.Target}");
                if (!file.ExistedBefore) continue;
                if (!File.Exists(backup))
                {
                    errors.Add($"snapshot backup is missing: {file.Target}");
                    continue;
                }
                try { InstallEngine.VerifyBackup(backup, file.BeforeSha256, file.Target); }
                catch (Exception ex) { errors.Add(ex.Message); }
            }
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }
        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IEnumerable<string> ReadBinaryFileTargets(string scriptPath)
    {
        using var reader = File.OpenText(scriptPath);
        var line = reader.ReadLine();
        if (string.Equals(line?.Trim(), "[VERSN1]", StringComparison.OrdinalIgnoreCase))
        {
            // Binary's VERSN1 wrapper stores Windows paths with literal backslashes.
            using var wrapper = JsonDocument.Parse(reader.ReadToEnd().Replace(@"\", @"\\"), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (wrapper.RootElement.TryGetProperty("Files", out var files))
                foreach (var file in files.EnumerateArray())
                    yield return (file.GetString() ?? throw new InvalidDataException("Binary wrapper contains an empty file target"))
                        .Replace('/', '\\');
            yield break;
        }

        const string path = "(?:\"([^\"]+)\"|([^\\s]+))";
        var moveOrCopy = new Regex($@"^\s*(move_file|copy_file)\s+\S+\s+(absolute|relative)\s+(absolute|relative)\s+{path}\s+{path}(?=\s|$)", RegexOptions.IgnoreCase);
        for (; line is not null; line = reader.ReadLine())
        {
            var match = moveOrCopy.Match(line);
            if (!match.Success) continue;
            if (match.Groups[1].Value.Equals("move_file", StringComparison.OrdinalIgnoreCase)
                && match.Groups[2].Value.Equals("absolute", StringComparison.OrdinalIgnoreCase))
                yield return ReadPath(match, 4);
            if (match.Groups[3].Value.Equals("absolute", StringComparison.OrdinalIgnoreCase))
                yield return ReadPath(match, 6);
        }

        static string ReadPath(Match match, int group) =>
            (match.Groups[group].Success ? match.Groups[group].Value : match.Groups[group + 1].Value).Replace('/', '\\');
    }

    private static void CreateDatabaseSnapshot(string gamePath, string transactionPath, ModManifest manifest)
    {
        var backupPath = Path.Combine(transactionPath, "database-backup");
        Directory.CreateDirectory(backupPath);
        InstallEngine.ValidateRootPath(gamePath, "game root");
        var snapshot = new GuidedDatabaseSnapshot { GamePath = InstallEngine.NormalizeGamePath(gamePath), BackupPath = backupPath };
        var targets = InstallEngine.GetGuidedDatabaseFiles(gamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        targets.UnionWith(manifest.BinaryFileTargets);
        if (manifest.BinaryStages.Count > 0)
        {
            // The declared targets need not include every write made by a Binary script.
            targets.Add("dinput8.dll");
            // Binary wheel scripts can move each resource to its .BACC sidecar.
            // Capture the sidecars before direct assets or Binary change them.
            targets.Add(@"CARS\WHEELS\GEOMETRY.BIN.BACC");
            targets.Add(@"CARS\WHEELS\TEXTURES.BIN.BACC");
        }
        foreach (var relative in targets.Order(StringComparer.OrdinalIgnoreCase))
            CaptureFile(relative);
        SaveSnapshotAtomically(transactionPath, snapshot);

        void CaptureFile(string relative)
        {
            var file = InstallEngine.ResolveContainedMetadataPath(gamePath, relative, $"guided database target {relative}");
            var existed = File.Exists(file);
            var beforeHash = "";
            if (existed)
            {
                var backup = InstallEngine.ResolveContainedMetadataPath(backupPath, relative, $"guided database backup {relative}");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(file, backup, true);
                beforeHash = Sha256(backup);
            }
            snapshot.Files.Add(new GuidedDatabaseFile
            {
                Target = relative,
                BeforeSha256 = beforeHash,
                ExistedBefore = existed
            });
        }
    }

    private static void VerifyGuidedFiles(string gamePath, string transactionPath, bool afterBinary)
    {
        var snapshot = LoadSnapshot(transactionPath) ?? throw new InvalidOperationException("guided database snapshot is missing");
        var record = JsonSerializer.Deserialize<TransactionRecord>(
            TransactionStorage.Read(Path.Combine(transactionPath, "transaction.json")), JsonOptions)
            ?? throw new InvalidOperationException("transaction record could not be read");
        // Direct copies supersede the initial backup. Binary's checkpoint supersedes both.
        var expected = snapshot.Files.ToDictionary(file => file.Target,
            file => afterBinary ? file.AfterSha256 : file.BeforeSha256, StringComparer.OrdinalIgnoreCase);
        foreach (var file in record.Files)
            if (!afterBinary || !expected.ContainsKey(file.Target))
                expected[file.Target] = file.AfterSha256;
        foreach (var (relative, hash) in expected)
        {
            var target = InstallEngine.ResolveContainedMetadataPath(gamePath, relative, "guided target");
            var current = File.Exists(target) ? Sha256(target) : "";
            if (!string.Equals(current, hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"File changed during guided installation: {relative}");
        }
    }

    private static void FinalizeDatabaseSnapshot(string transactionPath)
    {
        var snapshot = LoadSnapshot(transactionPath) ?? throw new InvalidOperationException("guided database snapshot is missing");
        foreach (var file in snapshot.Files)
        {
            var target = Path.Combine(snapshot.GamePath, file.Target);
            file.AfterSha256 = File.Exists(target) ? Sha256(target) : "";
        }
        snapshot.BinaryWriteInProgress = false;
        SaveSnapshotAtomically(transactionPath, snapshot);
    }

    private static void SaveSnapshotAtomically(string transactionPath, GuidedDatabaseSnapshot snapshot)
    {
        var path = Path.Combine(transactionPath, "guided-database.json");
        TransactionStorage.Write(path, JsonSerializer.Serialize(snapshot, JsonOptions), "nfsmwsnapshot");
    }

    private static GuidedDatabaseSnapshot? LoadSnapshot(string transactionPath)
    {
        var path = Path.Combine(transactionPath, "guided-database.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<GuidedDatabaseSnapshot>(TransactionStorage.Read(path), JsonOptions) : null;
    }

    private static bool IsProfileSafeUnlimiter(ModManifest manifest) =>
        manifest.Assets.Any(asset => asset.Target.Equals(@"scripts\NFSMWUnlimiter.asi", StringComparison.OrdinalIgnoreCase));

    private static bool RequiresProfileSavePhase(ModManifest manifest) =>
        IsProfileSafeUnlimiter(manifest)
        && manifest.BinaryStages.Count > 0
        && manifest.VltStages.Count > 0;

    private static bool ShouldPauseForProfileSave(
        ModManifest manifest,
        IReadOnlyDictionary<string, string>? answers) =>
        RequiresProfileSavePhase(manifest)
        && !(answers?.Any(x =>
            x.Value.Contains("No Profiles", StringComparison.OrdinalIgnoreCase)
            && (x.Key.Contains("choose what to do", StringComparison.OrdinalIgnoreCase)
                || HasTrueAnswer(answers, SkipProfileSaveAnswerKey))) ?? false);

    private static ModManifest PrepareGuidedManifest(
        ModManifest manifest,
        IReadOnlyDictionary<string, string>? answers,
        PreparedVltScript? preparedVlt)
    {
        var skipOptionalWheelAssets = HasTrueAnswer(answers, SkipOptionalWheelAnswerKey)
            || (answers?.Any(x =>
                x.Key.Contains("Install wheels with NFSC-Style UV mapping", StringComparison.OrdinalIgnoreCase)
                && x.Value.Equals("No", StringComparison.OrdinalIgnoreCase)) ?? false);
        if (!skipOptionalWheelAssets && preparedVlt is null) return manifest;

        return new ModManifest
        {
            Id = manifest.Id,
            Name = manifest.Name,
            FormatVersion = manifest.FormatVersion,
            Game = manifest.Game,
            Assets = manifest.Assets
                .Where(x => (!skipOptionalWheelAssets || !IsOptionalWheelAsset(x.Target))
                    && preparedVlt?.DeclaredCopyTargets.Contains(x.Target) != true)
                .Concat(preparedVlt?.FileCopies ?? [])
                .ToList(),
            BinaryStages = [.. manifest.BinaryStages],
            Registration = manifest.Registration,
            VltStages = [.. manifest.VltStages],
            Dependencies = [.. manifest.Dependencies],
            DirectDatabaseAssets = [.. manifest.DirectDatabaseAssets],
            AmbiguousTargets = manifest.AmbiguousTargets
                .Where(target => preparedVlt?.DeclaredCopyTargets.Contains(target) != true
                    && !(skipOptionalWheelAssets && IsOptionalWheelAsset(target)))
                .ToList(),
            BinaryFileTargets = new(manifest.BinaryFileTargets, StringComparer.OrdinalIgnoreCase),
            Warnings = [.. manifest.Warnings]
        };
    }

    private static bool HasTrueAnswer(IReadOnlyDictionary<string, string>? answers, string key) =>
        answers is not null
        && answers.TryGetValue(key, out var value)
        && value.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool IsOptionalWheelAsset(string target)
    {
        var normalized = target.Replace("\\", "", StringComparison.Ordinal).Replace("/", "", StringComparison.Ordinal);
        return normalized.Equals("CARSWHEELSGEOMETRY.BIN", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("CARSWHEELSTEXTURES.BIN", StringComparison.OrdinalIgnoreCase);
    }

    private static void SaveGuidedAnswers(string transactionPath, IReadOnlyDictionary<string, string>? answers)
    {
        var path = Path.Combine(transactionPath, "guided-answers.json");
        var temporary = path + $".nfsmwtmp-{Guid.NewGuid():N}";
        File.WriteAllText(temporary, JsonSerializer.Serialize(
            answers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            JsonOptions));
        File.Move(temporary, path, true);
    }

    private static IReadOnlyDictionary<string, string>? LoadGuidedAnswers(string transactionPath)
    {
        var path = Path.Combine(transactionPath, "guided-answers.json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException("saved guided answers could not be read");
    }

    internal static string? ChooseScript(IEnumerable<string> scripts, string extension)
    {
        var candidates = scripts
            .Where(x => x.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .Where(x => !Path.GetFileName(x).Contains("uninstall", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;

        // Only a package-level wrapper is a safe implicit entrypoint. If two
        // wrappers exist at the same level, silently choosing one can skip a
        // required stage, so fail closed and require an explicit package fix.
        var minimumDepth = candidates.Min(x => x.Count(c => c == '\\'));
        var entrypoints = candidates
            .Where(x => x.Count(c => c == '\\') == minimumDepth)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (entrypoints.Count > 1)
            throw new InvalidOperationException(
                $"multiple top-level {extension} entrypoints were found; installation is blocked: {string.Join(", ", entrypoints)}");
        return entrypoints[0];
    }

    private static ExternalStageResult RunVltHost(
        string host,
        string vlted,
        string gamePath,
        string script,
        string staging,
        List<string> messages,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = Path.GetDirectoryName(host)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("stage-save");
        start.ArgumentList.Add(vlted);
        start.ArgumentList.Add(gamePath);
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(staging);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start VLT host");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var interruption = WaitForProcessExit(process, timeout, cancellationToken);
        if (interruption is not null)
        {
            var diagnostics = DrainProcessOutput(stdout, stderr, messages);
            return InterruptedStage("VLT", interruption.Value, diagnostics.Lines);
        }
        var output = DrainProcessOutput(stdout, stderr, messages);
        if (!output.Completed)
            return UnconfirmedOutputStage("VLT", output.Lines);
        var outputLines = output.Lines;
        if (process.ExitCode != 0)
            return new ExternalStageResult
            {
                Stage = "VLT",
                Status = ExternalStageStatus.Failed,
                Summary = $"VLT host exited with code {process.ExitCode}.",
                Diagnostics = outputLines.Where(x => x.StartsWith("VLT-ERROR: ", StringComparison.Ordinal))
                    .Concat([stderr.Result.Trim()]).Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            };

        var protocol = outputLines.LastOrDefault(x => x.StartsWith("MWMM-VLT-RESULT ", StringComparison.Ordinal));
        if (protocol is null)
            return new ExternalStageResult
            {
                Stage = "VLT",
                Status = ExternalStageStatus.RecoveryRequired,
                Summary = "VLT host did not provide a machine-readable verification result.",
                Diagnostics = ["The transaction was not finalized because VLT command and save errors are unknown."]
            };

        // Count the host's output before ApplyStagedFiles skips byte-identical files.
        var report = Regex.Match(protocol,
            @"\AMWMM-VLT-RESULT status=completed save=verified commands=[0-9]+ staged=([0-9]+) errors=0\z");
        if (!report.Success || !int.TryParse(report.Groups[1].Value, out var expected))
            return new ExternalStageResult
            {
                Stage = "VLT",
                Status = ExternalStageStatus.RecoveryRequired,
                Summary = "VLT host completed only an unverified execution/save attempt.",
                Diagnostics = [protocol, "The transaction was restored rather than reporting a false success."]
            };
        var actual = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Count();
        if (actual != expected)
            return new ExternalStageResult
            {
                Stage = "VLT",
                Status = ExternalStageStatus.Failed,
                Summary = $"VLT host reported {expected} staged file(s), but found {actual}.",
                Diagnostics = [protocol]
            };
        return new ExternalStageResult { Stage = "VLT", Status = ExternalStageStatus.Completed, Summary = "VLT host verified execution and save." };
    }

    private static ExternalStageResult RunBinaryCli(
        string executable,
        bool useBinaryHost,
        string sourceRoot,
        string wrapperRelative,
        string gamePath,
        IReadOnlyDictionary<string, string>? answers,
        List<string> messages,
        string? forcedAction,
        CancellationToken cancellationToken,
        TimeSpan timeout,
        Action beforeStart,
        EdCarRegistration? registration)
    {
        var wrapper = Path.GetFullPath(Path.Combine(sourceRoot, wrapperRelative));
        EnsurePackagePath(sourceRoot, wrapper);
        if (!File.Exists(wrapper)) throw new FileNotFoundException("Binary wrapper was not found", wrapper);
        var actualRelative = ReadEndscriptReference(wrapper);
        var actual = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(wrapper)!, actualRelative));
        EnsurePackagePath(sourceRoot, actual);
        if (!File.Exists(actual)) throw new FileNotFoundException("Binary target script was not found", actual);

        var profilePath = Path.Combine(Path.GetTempPath(), "NfsMwModTool", $"profile-{Guid.NewGuid():N}.end");
        Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
        var profile = File.ReadAllText(wrapper);
        profile = ReplaceJsonString(profile, "Usage", "Modder");
        profile = ReplaceJsonString(profile, "Directory", gamePath);
        File.WriteAllText(profilePath, profile);
        var errorLog = Path.Combine(Path.GetDirectoryName(executable)!, "EndError.log");
        var errorLogLineCount = File.Exists(errorLog) ? File.ReadAllLines(errorLog).Length : 0;
        string? localHost = null;
        try
        {
            var questions = CollectBinaryAnswers(actual, sourceRoot, answers, forcedAction);
            var binaryDirectory = Path.GetDirectoryName(executable)!;
            if (useBinaryHost)
            {
                var host = FindBinaryHost() ?? throw new InvalidOperationException("The MWMM Binary adapter was not found.");
                localHost = Path.Combine(binaryDirectory, Path.GetFileName(host));
                File.Copy(host, localHost, overwrite: true);
            }
            var start = new ProcessStartInfo(localHost ?? executable)
            {
                WorkingDirectory = binaryDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(useBinaryHost ? Path.Combine(binaryDirectory, "Binary.dll") : "user");
            start.ArgumentList.Add(profilePath);
            start.ArgumentList.Add(actual);
            if (registration != null)
            {
                start.ArgumentList.Add(registration.Donor);
                start.ArgumentList.Add(registration.Model);
            }
            cancellationToken.ThrowIfCancellationRequested();
            beforeStart();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start Binary CLI");
            var answered = new HashSet<int>();
            var promptErrors = new List<Exception>();
            var outputErrors = new List<string>();
            var stdout = Task.Run(async () =>
            {
                string? activePrompt = null;
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
                {
                    if (line.Length > 0) messages.Add($"      {line}");
                    var normalized = line.Trim();
                    if (IsBinaryFailureOutput(normalized)) outputErrors.Add(normalized);
                    var promptIndex = FindUnansweredQuestion(questions, answered, normalized);
                    if (promptIndex >= 0)
                    {
                        activePrompt = normalized;
                        continue;
                    }
                    if (normalized.StartsWith("Select one", StringComparison.OrdinalIgnoreCase))
                    {
                        if (activePrompt is null)
                        {
                            promptErrors.Add(new InvalidOperationException("Binary CLI requested an answer without a known prompt"));
                            break;
                        }
                        var answerIndex = FindUnansweredQuestion(questions, answered, activePrompt);
                        if (answerIndex < 0)
                        {
                            promptErrors.Add(new InvalidOperationException($"No answer was mapped for Binary prompt: {activePrompt}"));
                            break;
                        }
                        var answer = questions[answerIndex].Kind == "checkbox"
                            ? (questions[answerIndex].Value == "Yes" ? "YES" : "NO")
                            : questions[answerIndex].Value;
                        process.StandardInput.WriteLine(answer);
                        answered.Add(answerIndex);
                        activePrompt = null;
                    }
                }
                process.StandardInput.Close();
            });
            var stderr = process.StandardError.ReadToEndAsync();
            var interruption = WaitForProcessExit(process, timeout, cancellationToken);
            if (interruption is not null)
            {
                try { process.StandardInput.Close(); } catch { }
                var diagnostics = DrainProcessOutput(stdout, stderr, messages);
                return InterruptedStage("Binary", interruption.Value, diagnostics.Lines);
            }
            var output = DrainProcessOutput(stdout, stderr, messages);
            if (!output.Completed)
                return UnconfirmedOutputStage("Binary", output.Lines);
            if (promptErrors.Count > 0)
                return FailedBinary(promptErrors[0].Message);
            if (process.ExitCode != 0)
                return FailedBinary($"Binary CLI exited with code {process.ExitCode}: {stderr.Result.Trim()}");
            outputErrors.AddRange(stderr.Result.SplitLines().Select(line => line.Trim()).Where(IsBinaryFailureOutput));
            if (outputErrors.Count > 0)
                return FailedBinary("Binary printed an error or exception even though its process exited successfully.", outputErrors);
            var logResult = ReportBinaryErrors(errorLog, errorLogLineCount, messages);
            if (logResult is not null) return logResult;
            messages.Add("      Binary CLI completed without opening its GUI.");
            return new ExternalStageResult { Stage = "Binary", Status = ExternalStageStatus.Completed, Summary = "Binary completed without reported errors." };
        }
        finally
        {
            if (File.Exists(profilePath)) File.Delete(profilePath);
            if (localHost is not null)
            {
                try { File.Delete(localHost); }
                catch (IOException) { /* Preserve the runtime if the child is still running. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static ExternalStageResult FailedBinary(string summary, IEnumerable<string>? diagnostics = null) => new()
    {
        Stage = "Binary",
        Status = ExternalStageStatus.Failed,
        Summary = summary,
        Diagnostics = diagnostics?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? []
    };

    private static ExternalStageResult InterruptedStage(
        string stage,
        ProcessInterruption interruption,
        IEnumerable<string> diagnostics)
    {
        var status = !interruption.TerminationConfirmed
            ? ExternalStageStatus.RecoveryRequired
            : interruption.Kind == ProcessInterruptionKind.Cancelled
            ? ExternalStageStatus.Cancelled
            : ExternalStageStatus.TimedOut;
        var action = interruption.Kind == ProcessInterruptionKind.Cancelled ? "cancelled" : "timed out";
        return new ExternalStageResult
        {
            Stage = stage,
            Status = status,
            Summary = !interruption.TerminationConfirmed
                ? $"{stage} writer could not be confirmed stopped; the transaction was kept for manual recovery."
                : $"{stage} stage {action} after the safe external-process limit; the transaction will be restored.",
            Diagnostics = diagnostics.Where(x => !string.IsNullOrWhiteSpace(x)).ToList(),
            TerminationConfirmed = interruption.TerminationConfirmed
        };
    }

    private static ExternalStageResult UnconfirmedOutputStage(string stage, IEnumerable<string> diagnostics) => new()
    {
        Stage = stage,
        Status = ExternalStageStatus.RecoveryRequired,
        Summary = $"{stage} exited, but an output stream remained open; external writer termination was not confirmed.",
        Diagnostics = diagnostics.Where(x => !string.IsNullOrWhiteSpace(x)).ToList(),
        TerminationConfirmed = false
    };

    private static ProcessInterruption? WaitForProcessExit(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            process.WaitForExitAsync()
                .WaitAsync(timeout, cancellationToken)
                .GetAwaiter()
                .GetResult();
            return null;
        }
        catch (TimeoutException)
        {
            return new ProcessInterruption(ProcessInterruptionKind.TimedOut, TerminateProcessTree(process));
        }
        catch (OperationCanceledException)
        {
            return new ProcessInterruption(ProcessInterruptionKind.Cancelled, TerminateProcessTree(process));
        }
    }

    private static OutputDrainResult DrainProcessOutput(Task stdout, Task stderr, List<string> messages)
    {
        try { Task.WaitAll(new Task[] { stdout, stderr }, ProcessTreeKillWait); }
        catch { }
        var lines = new List<string>();
        if (stdout is Task<string> stdoutText && stdoutText.IsCompletedSuccessfully)
            lines.AddRange(stdoutText.Result.SplitLines().Where(x => x.Length > 0));
        if (stderr is Task<string> stderrText && stderrText.IsCompletedSuccessfully)
            lines.AddRange(stderrText.Result.SplitLines().Where(x => x.Length > 0));
        messages.AddRange(lines.Select(x => $"      {x}"));
        return new OutputDrainResult(lines, stdout.IsCompleted && stderr.IsCompleted);
    }

    private static bool TerminateProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { return false; }
        try
        {
            process.WaitForExit((int)ProcessTreeKillWait.TotalMilliseconds);
            return process.HasExited;
        }
        catch { return false; }
    }

    private readonly record struct ProcessInterruption(ProcessInterruptionKind Kind, bool TerminationConfirmed);
    private readonly record struct OutputDrainResult(List<string> Lines, bool Completed);

    private enum ProcessInterruptionKind
    {
        TimedOut,
        Cancelled
    }

    private static bool IsBinaryFailureOutput(string line) => line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Exception:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase);

    private static ExternalStageResult? ReportBinaryErrors(string errorLog, int previousLineCount, List<string> messages)
    {
        if (!File.Exists(errorLog)) return null;
        var lines = File.ReadAllLines(errorLog);
        var newLines = previousLineCount <= lines.Length ? lines.Skip(previousLineCount).ToList() : lines.ToList();
        var blocks = System.Text.RegularExpressions.Regex.Split(string.Join(Environment.NewLine, newLines), "(?=File:\\s*)")
            .Where(x => x.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (blocks.Count == 0) return null;
        var fatal = blocks.Where(x => !IsKnownNonFatalBinaryError(x)).ToList();
        var optional = blocks.Count - fatal.Count;
        if (optional > 0)
            messages.Add($"      Binary warnings: {optional} optional resource operation(s) were skipped.");
        if (fatal.Count > 0)
            return FailedBinary($"Binary reported {fatal.Count} error(s) in EndError.log.", fatal);
        return new ExternalStageResult
        {
            Stage = "Binary",
            Status = ExternalStageStatus.CompletedWithWarnings,
            Summary = $"Binary completed with {optional} explicitly accepted optional warning(s).",
            Diagnostics = blocks
        };
    }

    private static bool IsKnownNonFatalBinaryError(string block)
    {
        var lower = block.ToLowerInvariant();
        if (lower.Contains("collection named global does not exist")
            && lower.Contains("languages\\spanish.bin")
            && lower.Contains("strings\\spanish.end"))
            return true;
        return lower.Contains("texture named ") && lower.Contains("already exists");
    }

    private static string ReadEndscriptReference(string wrapper)
    {
        var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(wrapper), "\\\"Endscript\\\"\\s*:\\s*\\\"([^\\\"]+)\\\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidOperationException($"Binary wrapper has no Endscript field: {wrapper}");
        return match.Groups[1].Value.Replace('/', '\\');
    }

    private static string ReplaceJsonString(string json, string property, string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var pattern = $"\\\"{System.Text.RegularExpressions.Regex.Escape(property)}\\\"\\s*:\\s*\\\"[^\\\"]*\\\"";
        return System.Text.RegularExpressions.Regex.Replace(json, pattern, $"\"{property}\": \"{escaped}\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static List<(string Kind, string Prompt, string Value)> CollectBinaryAnswers(
        string actualScript,
        string sourceRoot,
        IReadOnlyDictionary<string, string>? answers,
        string? forcedAction = null)
    {
        var result = new List<(string Kind, string Prompt, string Value)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scriptRoot = Path.GetDirectoryName(Path.GetFullPath(actualScript))!;
        Visit(actualScript);
        return result;

        void Visit(string file)
        {
            file = Path.GetFullPath(file);
            EnsurePackagePath(sourceRoot, file);
            if (!visited.Add(file) || !File.Exists(file)) return;
            var relativeSource = Path.GetRelativePath(sourceRoot, file).Replace('/', '\\');
            foreach (var question in QuestionExtractor.Extract(file, relativeSource))
            {
                if (question.Kind == "notice")
                {
                    // Binary represents a notice as a yes/no continue prompt in CLI mode.
                    result.Add((question.Kind, question.Prompt, "Yes"));
                    continue;
                }
                result.Add((question.Kind, question.Prompt, ChooseBinaryValue(question, answers, forcedAction)));
            }
            foreach (var line in File.ReadLines(file))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("append ", StringComparison.OrdinalIgnoreCase)) continue;
                var child = trimmed[7..].Trim().Trim('"');
                var rootedChild = Path.Combine(scriptRoot, child);
                var localChild = Path.Combine(Path.GetDirectoryName(file)!, child);
                Visit(File.Exists(rootedChild) ? rootedChild : localChild);
            }
        }
    }

    private static string ChooseBinaryValue(
        InstallQuestion question,
        IReadOnlyDictionary<string, string>? answers,
        string? forcedAction = null)
    {
        if (!string.IsNullOrWhiteSpace(forcedAction)
            && question.Prompt.Contains("choose what to do", StringComparison.OrdinalIgnoreCase))
        {
            var selectedAction = question.Options.FirstOrDefault(x =>
                string.Equals(x, forcedAction, StringComparison.OrdinalIgnoreCase));
            if (selectedAction is not null) return selectedAction;
            throw new InvalidOperationException(
                $"Binary does not offer the required action '{forcedAction}' for prompt '{question.Prompt}'.");
        }
        if (answers is not null)
        {
            if (answers.TryGetValue(question.Id, out var selectedById)
                && question.Options.Contains(selectedById, StringComparer.OrdinalIgnoreCase))
                return selectedById;
            // Accept answers saved by earlier GUI versions that used the prompt
            // itself as the key. New clients always send the stable question ID.
            if (answers.TryGetValue(question.Prompt, out var selectedByPrompt)
                && question.Options.Contains(selectedByPrompt, StringComparer.OrdinalIgnoreCase))
                return selectedByPrompt;
        }
        if (question.Kind == "checkbox")
        {
            if (question.Prompt.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) return "No";
            if (question.Prompt.Contains("install", StringComparison.OrdinalIgnoreCase)) return "Yes";
            return question.Prompt.Contains("wheels", StringComparison.OrdinalIgnoreCase) ? "Yes" : "No";
        }
        if (question.Prompt.Contains("choose what to do", StringComparison.OrdinalIgnoreCase)
            && question.Options.Any(x => x.Contains("No Profiles", StringComparison.OrdinalIgnoreCase)))
            return question.Options.FirstOrDefault(x => x.Equals("New Installation", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Choose an installation mode explicitly. No Profiles cannot be selected automatically.");
        if (question.Prompt.Contains("limit adjuster", StringComparison.OrdinalIgnoreCase)) return question.Options.FirstOrDefault(x => x.StartsWith("No", StringComparison.OrdinalIgnoreCase)) ?? question.Options[^1];
        if (question.Prompt.Contains("most wanted", StringComparison.OrdinalIgnoreCase)) return question.Options.FirstOrDefault(x => x.StartsWith("Normal", StringComparison.OrdinalIgnoreCase)) ?? question.Options[0];
        if (question.Prompt.Contains("vinyl resolution", StringComparison.OrdinalIgnoreCase)) return question.Options.FirstOrDefault(x => x.StartsWith("512", StringComparison.OrdinalIgnoreCase)) ?? question.Options[0];
        if (question.Prompt.Contains("leather", StringComparison.OrdinalIgnoreCase)) return question.Options.FirstOrDefault(x => x.StartsWith("Black", StringComparison.OrdinalIgnoreCase)) ?? question.Options[0];
        return question.Options[0];
    }

    private static void EnsurePackagePath(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!pathFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            && !pathFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Binary script path escapes the package root: {path}");
    }

    private static int FindUnansweredQuestion(List<(string Kind, string Prompt, string Value)> questions, HashSet<int> answered, string prompt)
    {
        for (var index = 0; index < questions.Count; index++)
            if (!answered.Contains(index) && string.Equals(questions[index].Prompt, prompt, StringComparison.OrdinalIgnoreCase))
                return index;
        return -1;
    }

    internal static string? FindBinary(string gamePath)
    {
        var imported = ExternalComponents.Find("binary");
        if (imported is not null && FindBinaryHost() is not null) return imported;
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "binary", "Binary.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "Binary_v2.8.3", "Binary.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "_deps", "SpeedReflectBinary", "Binary", "bin", "Release", "netcoreapp3.1", "Binary.exe")),
            Path.Combine(gamePath, "dwmods", "tools", "Binary_v2.8.3", "Binary.exe"),
            Path.Combine(gamePath, "dwmods", "Binary_v2.8.3", "Binary.exe")
        };
        return candidates
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(IsHeadlessBinary);
    }

    internal static string? FindBinaryHost() => new[]
    {
        Path.Combine(AppContext.BaseDirectory, "tools", "binary-host", "NfsMwBinaryHost.exe"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "NfsMwBinaryHost", "bin", "Release", "net10.0", "win-x86", "publish", "NfsMwBinaryHost.exe"))
    }.FirstOrDefault(File.Exists);

    private static bool IsHeadlessBinary(string executable)
    {
        var assemblyPath = Path.Combine(Path.GetDirectoryName(executable)!, "Binary.dll");
        if (!File.Exists(assemblyPath)) return false;
        try
        {
            var context = new BinaryProbeLoadContext(assemblyPath);
            try
            {
                var assembly = context.LoadFromAssemblyPath(assemblyPath);
                var program = assembly.GetType("Binary.Program", throwOnError: false);
                return program?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .Any(method =>
                    {
                        if (!string.Equals(method.Name, "Main", StringComparison.Ordinal)) return false;
                        var parameters = method.GetParameters();
                        return parameters.Length == 1 && parameters[0].ParameterType == typeof(string[]);
                    }) == true;
            }
            finally
            {
                context.Unload();
            }
        }
        catch
        {
            return false;
        }
    }

    private sealed class BinaryProbeLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public BinaryProbeLoadContext(string assemblyPath)
            : base($"BinaryProbe-{Guid.NewGuid():N}", isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(assemblyPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }

    private static string? FindSpeedReflect(string gamePath, string binaryExe) => new[]
    {
        Path.Combine(Path.GetDirectoryName(binaryExe)!, "SpeedReflect.asi"),
        Path.Combine(AppContext.BaseDirectory, "tools", "binary", "SpeedReflect.asi"),
        Path.Combine(AppContext.BaseDirectory, "tools", "Binary_v2.8.3", "SpeedReflect.asi"),
        Path.Combine(gamePath, "dwmods", "tools", "Binary_v2.8.3", "SpeedReflect.asi"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "_deps", "SpeedReflectBinary", "Binary", "SpeedReflect.asi"))
    }.Select(Path.GetFullPath).FirstOrDefault(File.Exists);

    private static string PrepareBinaryRuntime(string binaryExe, string? helper, string transactionPath, List<string> messages)
    {
        var binaryDirectory = Path.GetDirectoryName(binaryExe)!;
        var runtimeDirectory = Path.Combine(transactionPath, "binary-runtime");
        CopyDirectory(binaryDirectory, runtimeDirectory);
        if (helper is not null) File.Copy(helper, Path.Combine(runtimeDirectory, "SpeedReflect.asi"), true);
        File.WriteAllText(Path.Combine(runtimeDirectory, "EndError.log"), "");
        File.WriteAllText(Path.Combine(runtimeDirectory, "MainLog.txt"), "");

        var mainKeys = Path.Combine(runtimeDirectory, "mainkeys");
        if (helper is not null && !Directory.Exists(mainKeys))
        {
            var helperKeys = Path.Combine(Path.GetDirectoryName(helper)!, "mainkeys");
            if (Directory.Exists(helperKeys)) CopyDirectory(helperKeys, mainKeys);
        }

        var runtimeExe = Path.Combine(runtimeDirectory, Path.GetFileName(binaryExe));
        if (!File.Exists(runtimeExe)) throw new FileNotFoundException("Binary runtime copy could not be prepared", runtimeExe);
        messages.Add("      Prepared isolated Binary runtime.");
        return runtimeExe;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("EndError.log", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MainLog.txt", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destination, name), true);
        }
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.TopDirectoryOnly))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private static bool RequiresSpeedReflect(string sourceRoot)
    {
        foreach (var script in Directory.EnumerateFiles(sourceRoot, "*.end", SearchOption.AllDirectories))
        {
            try
            {
                if (File.ReadLines(script).Any(x => x.Contains("speedreflect", StringComparison.OrdinalIgnoreCase))) return true;
            }
            catch { }
        }
        return false;
    }

    internal static string? FindVltEd(string gamePath) => ExternalComponents.Find("vlt") ?? new[]
    {
        Path.Combine(AppContext.BaseDirectory, "tools", "vlt", "1NFS-VltEd.exe"),
        Path.Combine(AppContext.BaseDirectory, "tools", "1NFS-VltEd.exe"),
        Path.Combine(gamePath, "dwmods", "1NFS-VltEd.exe"),
        Path.Combine(AppContext.BaseDirectory, "1NFS-VltEd.exe")
    }.FirstOrDefault(File.Exists);

    internal static string? FindVltHost() => new[]
    {
        Path.Combine(AppContext.BaseDirectory, "tools", "vlt", "NfsMwVltHost.Net48.exe"),
        Path.Combine(AppContext.BaseDirectory, "tools", "NfsMwVltHost", "NfsMwVltHost.Net48.exe"),
        Path.Combine(AppContext.BaseDirectory, "NfsMwVltHost.Net48.exe"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "NfsMwVltHost.Net48", "bin", "Release", "net48", "NfsMwVltHost.Net48.exe"))
    }.FirstOrDefault(File.Exists);

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private sealed class ScriptSource : IDisposable
    {
        public required string RootPath { get; init; }
        private string? TemporaryPath { get; init; }

        public static ScriptSource OpenDirectory(string rootPath)
        {
            InstallEngine.ValidateRootPath(rootPath, "source snapshot root");
            return new ScriptSource { RootPath = Path.GetFullPath(rootPath) };
        }

        public static ScriptSource Open(string inputPath, CancellationToken cancellationToken, TimeSpan timeout)
        {
            var full = Path.GetFullPath(inputPath);
            if (Directory.Exists(full))
            {
                InstallEngine.ValidateRootPath(full, "mod source root");
                return new ScriptSource { RootPath = full };
            }
            if (!File.Exists(full)) throw new FileNotFoundException("mod input does not exist", full);
            var temp = Path.Combine(Path.GetTempPath(), "NfsMwModTool", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                if (Path.GetExtension(full).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        ArchiveSafety.ExtractZip(full, temp, cancellationToken);
                    }
                    catch (InvalidDataException)
                    {
                        // Some mod archives are RAR5 files mislabeled as .zip.
                        Directory.Delete(temp, true);
                        Directory.CreateDirectory(temp);
                        ExtractWithSevenZip(full, temp, cancellationToken, timeout);
                    }
                }
                else
                {
                    ExtractWithSevenZip(full, temp, cancellationToken, timeout);
                }
                ArchiveSafety.ValidateExtractedTree(temp, cancellationToken);
            }
            catch
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
                catch { }
                throw;
            }
            return new ScriptSource { RootPath = temp, TemporaryPath = temp };
        }

        public void Dispose()
        {
            if (TemporaryPath is not null && Directory.Exists(TemporaryPath)) Directory.Delete(TemporaryPath, true);
        }

        private static void ExtractWithSevenZip(string archivePath, string destination, CancellationToken cancellationToken, TimeSpan timeout)
        {
            var sevenZip = ToolLocator.FindSevenZip();
            if (sevenZip is null) throw new InvalidOperationException("7z.exe is required for non-ZIP archives");
            ArchiveSafety.ValidateSevenZipArchive(archivePath, sevenZip, destination, cancellationToken, timeout);
            var start = new ProcessStartInfo(sevenZip)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("x"); start.ArgumentList.Add("-y"); start.ArgumentList.Add($"-o{destination}"); start.ArgumentList.Add("--"); start.ArgumentList.Add(archivePath);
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
    }
}

sealed record PreparedVltScript(
    string EntryPoint,
    List<string> DatabaseCommands,
    List<ManifestAsset> FileCopies,
    HashSet<string> DeclaredCopyTargets)
{
    public bool IsFilesOnly => DatabaseCommands.Count == 0 && FileCopies.Count > 0;
}

static class VltScriptMaterializer
{
    // File names alone do not prove that the alternate installer targets this game and editor.
    public static bool IsOgviAlternative(string file)
    {
        if (!Path.GetFileName(file).Equals("Install - OGVI.nfsms", StringComparison.OrdinalIgnoreCase))
            return false;
        var vlt = Path.Combine(Path.GetDirectoryName(file)!, "Install - VLTEd.nfsms");
        return File.Exists(vlt) && File.ReadLines(vlt)
            .Select(line => line.Trim())
            .Where(line => line.Length != 0 && !line.StartsWith('#'))
            .Take(2)
            .SequenceEqual(["version 4.6", "game MW"], StringComparer.OrdinalIgnoreCase);
    }

    private static readonly System.Text.RegularExpressions.Regex Control = new(
        "^\\s*ui_control\\s+(radiobutton|checkbox)\\s+(\\S+)\\s+(\\S+)\\s+\"([^\"]*)\"",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex Option = new(
        "^\\s*ui_option\\s+(\\S+)(?:\\s+(\\S+))?\\s*$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex Script = new(
        "^\\s*script\\s+(.+)$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private const string PathArgument = "(?:\"([^\"]+)\"|([^\\s\"]+))";
    private static readonly Regex FileCopy = new($@"^file_copy\s+{PathArgument}\s+{PathArgument}$", RegexOptions.IgnoreCase);
    private static readonly Regex FolderCreate = new($@"^folder_create\s+{PathArgument}$", RegexOptions.IgnoreCase);

    // Ed identity is needed before upgrade matching, when there is no game path yet.
    // Project destinations through the same option and include rules as Prepare, without opening payloads.
    public static HashSet<string> SelectedTargets(string sourceRoot, IEnumerable<string> directTargets,
        IReadOnlyList<string> stages, IReadOnlyDictionary<string, string>? answers)
    {
        var targets = directTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (stages.Count == 0) return targets;
        try
        {
            var wrapper = ToolRunner.ChooseScript(stages, ".nfsms")!;
            var copies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var declared = VisitSelection(sourceRoot, wrapper, answers, (_, raw) =>
            {
                var copy = FileCopy.Match(raw.Trim());
                if (copy.Success) copies.Add(CopyTarget(copy));
            });
            targets.ExceptWith(declared);
            targets.UnionWith(copies);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            // The full VLT preflight reports the error and blocks the installation.
        }
        return targets;
    }

    private static HashSet<string> VisitSelection(string sourceRoot, string wrapperRelative,
        IReadOnlyDictionary<string, string>? answers, Action<string, string> emit)
    {
        var wrapper = Path.GetFullPath(Path.Combine(sourceRoot, wrapperRelative));
        if (!File.Exists(wrapper)) throw new FileNotFoundException("VLT wrapper was not found", wrapper);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkboxes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = SelectOptions(sourceRoot, wrapper, answers, declared, checkboxes);
        Visit(sourceRoot, wrapper, selected, checkboxes, emit, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return declared;
    }

    public static PreparedVltScript Prepare(string sourceRoot, string wrapperRelative, string gamePath,
        IReadOnlyDictionary<string, string>? answers)
    {
        var output = new List<string>();
        var copies = new Dictionary<string, ManifestAsset>(StringComparer.OrdinalIgnoreCase);
        var declared = VisitSelection(sourceRoot, wrapperRelative, answers,
            (file, raw) =>
            {
                var line = raw.Trim();
                var verb = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
                if (verb.Equals("file_copy", StringComparison.OrdinalIgnoreCase))
                {
                    var match = FileCopy.Match(line);
                    if (!match.Success) throw new InvalidOperationException($"Invalid VLT file_copy in {Path.GetFileName(file)}.");
                    var source = InstallEngine.ResolveContainedMetadataPath(Path.GetDirectoryName(file)!, ReadArgument(match, 1), "VLT copy source");
                    InstallEngine.ValidateContainedMetadataPath(sourceRoot, source, "VLT copy source");
                    var target = ReadTarget(gamePath, CopyTarget(match), allowRoot: false);
                    using var stream = File.OpenRead(source);
                    copies[target] = new ManifestAsset(Path.GetRelativePath(sourceRoot, source), target,
                        Convert.ToHexString(SHA256.HashData(stream)), stream.Length);
                }
                else if (verb.Equals("folder_create", StringComparison.OrdinalIgnoreCase))
                {
                    var match = FolderCreate.Match(line);
                    if (!match.Success) throw new InvalidOperationException($"Invalid VLT folder_create in {Path.GetFileName(file)}.");
                    // The install journal creates the parents of the selected files.
                    _ = ReadTarget(gamePath, ReadArgument(match, 1), allowRoot: true);
                }
                else if (verb.StartsWith("file_", StringComparison.OrdinalIgnoreCase)
                    || verb.StartsWith("folder_", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Unsupported VLT file operation: {verb}.");
                else output.Add(raw);
            });
        return new PreparedVltScript(wrapperRelative, output, copies.Values.ToList(), declared);
    }

    private static string ReadArgument(Match match, int group) =>
        (match.Groups[group].Success ? match.Groups[group] : match.Groups[group + 1]).Value.Replace('/', '\\');

    // Match declared targets to direct assets even when the option is inactive.
    private static string CopyTarget(Match match) =>
        Path.TrimEndingDirectorySeparator(Regex.Replace(ReadArgument(match, 3), @"\\+", @"\"));

    private static string ReadTarget(string gamePath, string relative, bool allowRoot)
    {
        var full = InstallEngine.ResolveContainedMetadataPath(gamePath, relative, "VLT file destination");
        var target = Path.TrimEndingDirectorySeparator(Path.GetRelativePath(gamePath, full));
        if (!InstallEngine.IsDirectAssetPath(target, allowRoot))
            throw new InvalidOperationException("VLT file operations require a supported game asset folder.");
        return target;
    }

    private static Dictionary<string, string> SelectOptions(string sourceRoot, string wrapper, IReadOnlyDictionary<string, string>? answers,
        HashSet<string> declaredCopyTargets, HashSet<string> checkboxes)
    {
        var groups = new Dictionary<string, List<(string Kind, string Id, string Label)>>(StringComparer.OrdinalIgnoreCase);
        CollectControls(sourceRoot, wrapper, groups, declaredCopyTargets, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var selected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (group, values) in groups)
        {
            var answerKey = $"VLT option: {group}";
            var kind = values[0].Kind;
            if (values.Any(value => !string.Equals(value.Kind, kind, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"VLT option group '{group}' mixes checkbox and radio controls.");
            var id = InstallQuestionIds.ForVltGroup(group);
            var requested = answers is not null && answers.TryGetValue(id, out var selectedById)
                ? selectedById
                : answers is not null && answers.TryGetValue(answerKey, out var selectedLabel)
                    ? selectedLabel
                    : null;
            if (kind.Equals("checkbox", StringComparison.OrdinalIgnoreCase))
            {
                checkboxes.Add(group);
                if (string.IsNullOrWhiteSpace(requested) || requested.Equals("No", StringComparison.OrdinalIgnoreCase))
                    continue;
                var candidate = values.FirstOrDefault(x =>
                    string.Equals(x.Label, requested, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Id, requested, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(candidate.Id) && requested.Equals("Yes", StringComparison.OrdinalIgnoreCase))
                    candidate = values.FirstOrDefault(x => !x.Label.Contains("uninstall", StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(candidate.Id))
                    throw new InvalidOperationException($"VLT checkbox answer '{requested}' does not match option group '{group}'.");
                selected[group] = candidate.Id;
                continue;
            }

            var chosen = values.FirstOrDefault(x => requested is not null
                && (string.Equals(x.Label, requested, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Id, requested, StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrWhiteSpace(requested) && string.IsNullOrEmpty(chosen.Id))
                throw new InvalidOperationException($"VLT answer '{requested}' does not match option group '{group}'.");
            if (string.IsNullOrWhiteSpace(requested))
                chosen = values.FirstOrDefault(x => !x.Label.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
                    && x.Label.Contains("normal", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(chosen.Id))
                chosen = values.FirstOrDefault(x => !x.Label.Contains("uninstall", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(chosen.Id)) selected[group] = chosen.Id;
        }
        return selected;
    }

    private static void CollectControls(string sourceRoot, string file, Dictionary<string, List<(string Kind, string Id, string Label)>> groups,
        HashSet<string> declaredCopyTargets, HashSet<string> visited)
    {
        file = Path.GetFullPath(file);
        EnsureUnderRoot(sourceRoot, file);
        if (!visited.Add(file) || !File.Exists(file)) return;
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            var copy = FileCopy.Match(line);
            if (copy.Success)
            {
                declaredCopyTargets.Add(CopyTarget(copy));
                continue;
            }
            var control = Control.Match(line);
            if (control.Success)
            {
                var group = control.Groups[2].Value;
                if (!groups.TryGetValue(group, out var values)) groups[group] = values = [];
                values.Add((control.Groups[1].Value, control.Groups[3].Value, control.Groups[4].Value));
                continue;
            }
            var script = Script.Match(line);
            if (script.Success)
            {
                var child = script.Groups[1].Value.Trim().Trim('"').Replace('/', '\\');
                CollectControls(sourceRoot, Path.Combine(Path.GetDirectoryName(file)!, child), groups, declaredCopyTargets, visited);
            }
        }
    }

    private static void Visit(string sourceRoot, string file, Dictionary<string, string> selected, HashSet<string> checkboxes,
        Action<string, string> emit, HashSet<string> visited)
    {
        file = Path.GetFullPath(file);
        EnsureUnderRoot(sourceRoot, file);
        if (!visited.Add(file)) return;
        var active = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("ui_text", StringComparison.OrdinalIgnoreCase)
                || line.Equals("version 4.6", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("ui_image", StringComparison.OrdinalIgnoreCase) || line.StartsWith("ui_control", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("#mod", StringComparison.OrdinalIgnoreCase)) continue;
            var option = Option.Match(line);
            if (option.Success)
            {
                var group = option.Groups[1].Value;
                var value = option.Groups[2].Value;
                // Checkbox blocks repeat the bare group name to open and close.
                // A bare radio group only closes its current option.
                if (value.Length == 0)
                {
                    if (!active.Remove(group) && checkboxes.Contains(group))
                        active[group] = "";
                }
                else active[group] = value;
                continue;
            }
            if (!active.All(x => selected.TryGetValue(x.Key, out var value)
                    && (x.Value.Length == 0 || string.Equals(value, x.Value, StringComparison.OrdinalIgnoreCase))))
                continue;
            if (line.StartsWith("game", StringComparison.OrdinalIgnoreCase) && (line.Length == 4 || char.IsWhiteSpace(line[4])))
            {
                var game = line[4..].Trim();
                if (!Regex.IsMatch(game, @"\A(?:NFS\s*)?(?:MW|Most\s*Wanted)(?:\s*2005)?\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidOperationException($"Unsupported VLT game '{game}' in {Path.GetFileName(file)}. Expected MW.");
                continue;
            }
            var script = Script.Match(line);
            if (script.Success)
            {
                var child = script.Groups[1].Value.Trim().Trim('"').Replace('/', '\\');
                Visit(sourceRoot, Path.Combine(Path.GetDirectoryName(file)!, child), selected, checkboxes, emit, visited);
                continue;
            }
            emit(file, raw);
        }
    }

    private static void EnsureUnderRoot(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!pathFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            && !pathFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"VLT script path escapes the package root: {path}");
    }
}
