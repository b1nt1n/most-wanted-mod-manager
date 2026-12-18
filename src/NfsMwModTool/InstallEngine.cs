using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

sealed class ModManifest
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string FormatVersion { get; init; } = "1";
    public string Game { get; init; } = "Need for Speed Most Wanted (2005)";
    public List<ManifestAsset> Assets { get; init; } = [];
    public List<string> BinaryStages { get; init; } = [];
    internal EdCarRegistration? Registration { get; init; }
    public List<string> VltStages { get; init; } = [];
    public List<string> Dependencies { get; init; } = [];
    public List<string> DirectDatabaseAssets { get; init; } = [];
    public List<string> AmbiguousTargets { get; init; } = [];
    public HashSet<string> BinaryFileTargets { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Warnings { get; init; } = [];
}

sealed record ManifestAsset(string Source, string Target, string Sha256, long Length)
{
    internal string? ExpectedOriginal { get; init; }
    internal byte[]? GeneratedContent { get; init; }
}
sealed record InstallStep(string Icon, string Message);

readonly record struct ReplacementPolicy(bool Files, bool Loader)
{
    public static bool IsLoader(string target) => target.Equals("dinput8.dll", StringComparison.OrdinalIgnoreCase);
    public bool Allows(string target) => IsLoader(target) ? Loader : Files;
}

sealed class SafeInstallPlan
{
    public string? SourceFingerprint { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModReport? Inspection { get; set; }
    public bool MatchesVersion13 { get; init; }
    public required string GamePath { get; init; }
    public required string ModId { get; init; }
    public string? RegisteredCarName { get; init; }
    public bool RequiresExplicitUpgrade { get; set; }
    public bool LoaderChoiceAvailable { get; set; }
    public string? ReplacingTransaction { get; set; }
    public string? ReplacingSource { get; set; }
    public List<string> Dependencies { get; init; } = [];
    public List<InstallStep> Steps { get; init; } = [];
    public List<InstallFilePreview> Files { get; init; } = [];
    public List<InstallDatabasePreview> DatabaseFiles { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HudConflictWarning { get; set; }
    public List<string> Conflicts { get; init; } = [];
    public bool Blocked => Conflicts.Count > 0;
}

sealed record InstallFilePreview(string Source, string Target, long Length, string Status);
sealed record InstallDatabasePreview(string Target, string Reason);

sealed class InstallResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecoveryRequired { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavePathChange? SavePathChange { get; set; }
    public bool Success { get; init; }
    public string? TransactionPath { get; init; }
    public string TransactionState { get; set; } = "unknown";
    public List<string> CopiedFiles { get; init; } = [];
    public List<string> Errors { get; init; } = [];
}

sealed class RollbackResult
{
    public List<string> RemovedDirectories { get; init; } = [];
    public List<string> RetainedFiles { get; init; } = [];
    internal string? PreviousSavePath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavePathChange? SavePathChange { get; set; }
    public bool Success => Conflicts.Count == 0 && Errors.Count == 0;
    public List<string> RestoredFiles { get; init; } = [];
    public List<string> Conflicts { get; init; } = [];
    public List<string> Errors { get; init; } = [];
}

sealed class TransactionFile
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Derived { get; init; }
    public required string Target { get; init; }
    public required string Source { get; init; }
    public required string AfterSha256 { get; set; }
    public required string BeforeSha256 { get; init; }
    public bool ExistedBefore { get; init; }
}

sealed class TransactionRecord
{
    public string FormatVersion { get; init; } = "2";
    public required string Id { get; init; }
    public required string GamePath { get; init; }
    public required string BackupPath { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; set; }
    // Transactions written before journal v2 have no state field. Keep them
    // visible as legacy history instead of blocking every existing game.
    public string State { get; set; } = "legacy";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AbortedBeforeGuidedStages { get; set; }
    public List<TransactionFile> Files { get; init; } = [];
    // Missing on older journals. An empty map starts a fresh chain for each target.
    public Dictionary<string, string>? InheritedBaselines { get; set; }
    public List<string> CreatedDirectories { get; init; } = [];

    public bool IsEmptyAssetInstall(InstalledModRecord mod) =>
        mod.InstallMode == "assets" && Files.Count == 0 && CreatedDirectories.Count == 0
        && mod.BinaryStages.Count == 0 && mod.VltStages.Count == 0;
}

sealed class InstalledModRecord
{
    public string? SourceFingerprint { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SourcePath { get; init; }
    public required string GamePath { get; init; }
    public required string TransactionPath { get; init; }
    public required string InstallMode { get; init; }
    public string State { get; set; } = "installed";
    public DateTimeOffset InstalledUtc { get; init; }
    public List<string> BinaryStages { get; init; } = [];
    public List<string> VltStages { get; init; } = [];

    [JsonIgnore]
    public string PackageName
    {
        get
        {
            // Older releases stripped the last extension even from folder names.
            if (string.IsNullOrWhiteSpace(SourcePath)) return Name;
            var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(SourcePath));
            if (Path.GetExtension(leaf).ToLowerInvariant() is ".zip" or ".7z" or ".rar")
                return Name;
            return Path.GetFileNameWithoutExtension(leaf).Equals(Name, StringComparison.OrdinalIgnoreCase)
                ? leaf : Name;
        }
    }

    [JsonIgnore]
    public bool IsRegisteredCar => BinaryStages.Contains(EdCarRegistration.Stage, StringComparer.Ordinal)
        && Id.StartsWith("ed-", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string Identity => IsRegisteredCar ? "car:" + Id : "mod:" + PackageName;

    public bool Matches(ModManifest manifest) => string.Equals(Identity,
        manifest.Registration == null ? "mod:" + manifest.Name : "car:" + manifest.Id, StringComparison.OrdinalIgnoreCase);

    public bool NeedsCarSupport(string gamePath) => IsRegisteredCar &&
        (!File.Exists(Path.Combine(gamePath, "dinput8.dll")) ||
         !(File.Exists(Path.Combine(gamePath, "scripts", "NFSMWUnlimiter.asi")) ||
           File.Exists(Path.Combine(gamePath, "NFSMWUnlimiter.asi"))));

    public const string MissingCarSupport = "Enable NFSMW Unlimiter and its ASI loader before restoring this car.";
}

sealed class ModStateResult
{
    public List<string> RemovedDirectories { get; init; } = [];
    public List<string> RetainedFiles { get; init; } = [];
    internal string? PreviousSavePath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavePathChange? SavePathChange { get; set; }
    public bool Success { get; init; }
    public required string State { get; init; }
    public List<string> ChangedFiles { get; init; } = [];
    public List<string> Errors { get; init; } = [];
}

sealed class OwnershipRegistry
{
    public string FormatVersion { get; init; } = "1";
    public required string GamePath { get; init; }
    public List<OwnershipTarget> Targets { get; set; } = [];
}

sealed class OwnershipEntry
{
    public required string Target { get; init; }
    public required string TransactionPath { get; init; }
    public required string AfterFile { get; init; }
    public required string BackupFile { get; init; }
    public required string AfterSha256 { get; init; }
    public required string BeforeSha256 { get; init; }
    public bool ExistedBefore { get; init; }
    public required string State { get; init; }
    public DateTimeOffset InstalledUtc { get; init; }
    [JsonIgnore]
    public DateTimeOffset UpdatedUtc { get; init; }
    public string? BaselineId { get; init; }
    public bool Derived { get; init; }
    public required string ModName { get; init; }
}

sealed record StateChangePlan(string Target, string BeforeSha256, string DesiredSha256, string? DesiredSource);
sealed class StateChangeJournal
{
    public required string GamePath { get; init; }
    public required string TransactionPath { get; init; }
    public required string OriginalState { get; init; }
    public string? OriginalTransactionState { get; init; }
    public required string TargetState { get; init; }
    public required string BackupRoot { get; init; }
    public string Phase { get; set; } = "applying";
    public List<StateChangeSnapshot> Snapshots { get; init; } = [];
}
// An empty hash means absence. Null means a legacy journal did not record the intended result.
sealed record StateChangeSnapshot(string Target, bool Existed, string BackupFile, string BeforeSha256, string? DesiredSha256 = null);

sealed record TrackedStateFile(string Target, string BeforeSha256, string AfterSha256, bool ExistedBefore, string BackupFile, bool Derived = false);

sealed record PendingTransaction(string TransactionPath, string State, DateTimeOffset UpdatedUtc);

sealed class GameOperationBusyException() : InvalidOperationException(
    "another NfsMwModTool operation is already running for this game directory");

sealed class GameOperationLock : IDisposable
{
    private readonly Mutex _mutex;
    private bool _held;

    private GameOperationLock(Mutex mutex) => _mutex = mutex;

    public static GameOperationLock Acquire(string gamePath)
    {
        var canonical = InstallEngine.NormalizeGamePath(gamePath).ToUpperInvariant();
        var name = "Local\\NfsMwModTool.Game." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        var mutex = new Mutex(false, name);
        var operationLock = new GameOperationLock(mutex);
        try { operationLock._held = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { operationLock._held = true; }
        if (!operationLock._held)
        {
            mutex.Dispose();
            throw new GameOperationBusyException();
        }
        return operationLock;
    }

    public void Dispose()
    {
        if (_held) _mutex.ReleaseMutex();
        _mutex.Dispose();
        _held = false;
    }
}

static class InstallEngine
{
    public static string NormalizeGamePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static string PackageDisplayName(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Directory.Exists(full) ? Path.GetFileName(full) : Path.GetFileNameWithoutExtension(full);
    }

    public const string EdTheCarDealer = "Ed The Car Dealer";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] AssetRoots =
    [
        // These are safe direct-copy roots. Binary's GLOBAL/FRONTB texture inputs
        // are intentionally excluded: they must be packed by Binary, not copied
        // as if they were game directories.
        "CARS", "scripts", "LANGUAGES", "TexturePacks"
    ];

    private static readonly string[] IgnoredExtensions = [".end", ".nfsms", ".txt", ".md", ".url"];
    private static readonly string[] CarAssetNames = ["GEOMETRY.BIN", "TEXTURES.BIN", "VINYLS.BIN"];
    private static readonly string[] LanguageFileNames = [
        "chinese.bin", "danish.bin", "dutch.bin", "finnish.bin", "french.bin", "german.bin",
        "italian.bin", "japanese.bin", "korean.bin", "polish.bin", "spanish.bin", "swedish.bin"
    ];

    public static bool IsDirectAssetPath(string path, bool allowRoot = false)
    {
        var separator = path.IndexOf('\\');
        return (separator > 0 || allowRoot)
            && AssetRoots.Contains(separator > 0 ? path[..separator] : path, StringComparer.OrdinalIgnoreCase);
    }

    public static InstallSourceSnapshot CreateSourceSnapshot(
        string modPath,
        CancellationToken cancellationToken = default,
        TimeSpan? externalTimeout = null)
    {
        using var source = ModSource.Open(modPath, cancellationToken, externalTimeout ?? ExternalCommandRunner.DefaultTimeout);
        ArchiveSafety.ValidateExtractedTree(source.RootPath, cancellationToken);
        var snapshot = Path.Combine(Path.GetTempPath(), "NfsMwModTool", $"snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(snapshot);
        try
        {
            using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in Directory.EnumerateFiles(source.RootPath, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Normalize(Path.GetRelativePath(source.RootPath, file));
                var target = Path.GetFullPath(Path.Combine(snapshot, relative));
                EnsureUnderRoot(snapshot, target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // Bind the review to names and bytes, independent of timestamps or archive compression.
                fingerprint.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
                CopySourceFile(file, target, fingerprint, cancellationToken);
            }
            ArchiveSafety.ValidateExtractedTree(snapshot, cancellationToken);
            return new InstallSourceSnapshot
            {
                RootPath = snapshot,
                Fingerprint = Convert.ToHexString(fingerprint.GetHashAndReset())
            };
        }
        catch
        {
            try { if (Directory.Exists(snapshot)) Directory.Delete(snapshot, true); }
            catch { }
            throw;
        }
    }

    private static void CopySourceFile(string source, string target, IncrementalHash fingerprint, CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        fingerprint.AppendData(BitConverter.GetBytes(input.Length));
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fingerprint.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }
    }

    public static ModManifest BuildManifest(
        string modPath,
        CancellationToken cancellationToken = default,
        TimeSpan? externalTimeout = null)
    {
        using var source = ModSource.Open(modPath, cancellationToken, externalTimeout ?? ExternalCommandRunner.DefaultTimeout);
        return BuildManifestFromSourceRoot(
            source.RootPath,
            InstallEngine.PackageDisplayName(modPath),
            cancellationToken);
    }

    public static ModManifest BuildManifestFromSourceRoot(
        string sourceRoot,
        string displayName,
        CancellationToken cancellationToken = default) =>
        BuildManifestFromSourceRoot(sourceRoot, displayName, cancellationToken, null);

    internal static ModManifest BuildManifestFromSourceRoot(
        string sourceRoot,
        string displayName,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? answers)
    {
        ArchiveSafety.ValidateExtractedTree(sourceRoot, cancellationToken);
        var entries = new Dictionary<string, ManifestAsset>(StringComparer.OrdinalIgnoreCase);
        var ambiguousTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var binary = new List<string>();
        var vlt = new List<string>();
        var directDatabaseAssets = new List<string>();
        var binaryFileTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceRelative = Normalize(Path.GetRelativePath(sourceRoot, file));
            if (MostWantedPackages.OtherGame(sourceRelative)) continue;
            if (sourceRelative.EndsWith(".end", StringComparison.OrdinalIgnoreCase))
            {
                if (!Path.GetFileName(sourceRelative).Contains("uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    binary.Add(sourceRelative);
                    binaryFileTargets.UnionWith(ToolRunner.ReadBinaryFileTargets(file));
                }
                continue;
            }
            if (sourceRelative.EndsWith(".nfsms", StringComparison.OrdinalIgnoreCase))
            {
                if (!Path.GetFileName(sourceRelative).Contains("uninstall", StringComparison.OrdinalIgnoreCase)
                    && !VltScriptMaterializer.IsOgviAlternative(file))
                    vlt.Add(sourceRelative);
                continue;
            }
            if (!TryMapAsset(sourceRoot, sourceRelative, out var target))
            {
                var parent = Path.GetFileName(Path.GetDirectoryName(sourceRelative));
                if ((string.Equals(parent, "GLOBAL", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(parent, "FRONTEND", StringComparison.OrdinalIgnoreCase))
                    && IsDatabaseExtension(Path.GetExtension(sourceRelative)))
                    directDatabaseAssets.Add(sourceRelative);
                continue;
            }
            if (IgnoredExtensions.Contains(Path.GetExtension(sourceRelative), StringComparer.OrdinalIgnoreCase))
                continue;
            var asset = new ManifestAsset(sourceRelative, target, Sha256(file), new FileInfo(file).Length);
            if (!entries.TryAdd(target, asset) && entries[target].Sha256 != asset.Sha256)
                ambiguousTargets.Add(target);
        }

        if (binary.Count > 0)
            warnings.Add("Binary stages are detected but are not executed automatically yet.");
        if (vlt.Count > 0)
            warnings.Add("VLT stages are detected but are not executed automatically yet.");
        if (entries.Count == 0 && (binary.Count > 0 || vlt.Count > 0))
            warnings.Add("This mod contains only patch scripts; no safe file-copy stage was found.");

        var id = MakeId(displayName);
        var dependencies = DetectDependencies(sourceRoot);
        if (entries.ContainsKey(MostWantedPackages.SunSet)) dependencies.Add("TexWizard");
        MostWantedPackages.ConfigureWidescreenFix(sourceRoot, entries);
        var assets = entries.Values.OrderBy(x => x.Target, StringComparer.OrdinalIgnoreCase).ToList();
        EdCarRegistration? registration = null;
        if (binary.Count == 0)
        {
            var configs = EdCarConfigurations(sourceRoot, entries.Keys, vlt, answers).Take(2).ToArray();
            if (configs.Length == 1 && vlt.Count > 0) registration = EdCarRegistration.Read(sourceRoot, configs[0]);
            if (registration != null)
            {
                binary.Add(EdCarRegistration.Stage);
                dependencies.Add(EdCarRegistration.Dependency);
                if (!dependencies.Contains("NFSMW Unlimiter", StringComparer.OrdinalIgnoreCase))
                    dependencies.Add("NFSMW Unlimiter");
            }
            else if (configs.Length > 0) dependencies.Add(EdTheCarDealer);
        }
        if (dependencies.Contains("NFSMW Unlimiter", StringComparer.OrdinalIgnoreCase))
            warnings.Add("Мод требует NFSMW Unlimiter и ASI Loader (dinput8.dll).");
        return new ModManifest
        {
            Id = registration == null ? id : MakeId("ed-" + registration.Model),
            Name = registration?.Name ?? displayName,
            Registration = registration,
            Assets = assets,
            AmbiguousTargets = ambiguousTargets.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            BinaryStages = binary.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            VltStages = vlt.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Dependencies = dependencies,
            DirectDatabaseAssets = directDatabaseAssets,
            BinaryFileTargets = binaryFileTargets,
            Warnings = warnings
        };
    }

    public static SafeInstallPlan BuildInstallPlan(
        GameReport game,
        ModManifest manifest,
        ReplacementPolicy replace,
        bool allowExistingInstallation = false,
        string? allowedPendingTransactionPath = null,
        string? replacingTransactionPath = null)
    {
        var plan = new SafeInstallPlan
        {
            GamePath = game.GamePath,
            ModId = manifest.Id,
            RegisteredCarName = manifest.Registration?.Name,
            MatchesVersion13 = game.MatchesVersion13,
            Dependencies = [.. manifest.Dependencies]
        };
        if (manifest.Dependencies.Contains(EdTheCarDealer, StringComparer.OrdinalIgnoreCase))
        {
            const string issue = EdTheCarDealer + " registration is required for this car and cannot be verified by MWMM. Installation is blocked.";
            plan.Conflicts.Add(issue);
            plan.Steps.Add(new InstallStep("[X]", issue));
        }
        try { ValidateRootPath(game.GamePath, "game root"); }
        catch (Exception ex)
        {
            plan.Conflicts.Add($"Game root is not safe for mutation: {ex.Message}");
            return plan;
        }
        var transactionGateIssues = GetInstallTransactionGateIssues(game.GamePath, allowedPendingTransactionPath);
        if (transactionGateIssues.Count > 0)
        {
            plan.Conflicts.AddRange(transactionGateIssues);
            plan.Steps.Add(new InstallStep("[X]", transactionGateIssues[0]));
            return plan;
        }

        OwnershipRegistry? upgradeOwnership = null;
        string? fullReplacingTransactionPath = null;
        if (!string.IsNullOrWhiteSpace(replacingTransactionPath))
        {
            try
            {
                fullReplacingTransactionPath = Path.GetFullPath(replacingTransactionPath);
                EnsureUnderRoot(GetTransactionsRoot(), fullReplacingTransactionPath);
                EnsureNoReparsePoints(GetTransactionsRoot(), fullReplacingTransactionPath);
                var replacingRecord = LoadTransactionRecord(fullReplacingTransactionPath);
                if (!string.Equals(NormalizeGamePath(replacingRecord.GamePath), NormalizeGamePath(game.GamePath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("the existing installation belongs to another game directory");
                var metadataErrors = ValidateTransactionMetadata(fullReplacingTransactionPath, replacingRecord, game.GamePath);
                if (metadataErrors.Count > 0)
                    throw new InvalidOperationException(string.Join("; ", metadataErrors));
                var modPath = Path.Combine(fullReplacingTransactionPath, "mod.json");
                if (!File.Exists(modPath))
                    throw new InvalidOperationException("the existing installation has no managed-mod metadata");
                var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions)
                    ?? throw new InvalidOperationException("the existing mod metadata could not be read");
                if (!mod.Matches(manifest)
                    || mod.State is not ("installed" or "disabled"))
                    throw new InvalidOperationException("the selected transaction is not an active installation of this mod");
                upgradeOwnership = BuildOwnershipRegistry(game.GamePath);
                plan.ReplacingTransaction = fullReplacingTransactionPath;
                plan.ReplacingSource = mod.SourcePath;
                foreach (var target in upgradeOwnership.Targets)
                {
                    var owner = target.Owners.FirstOrDefault(entry => entry.State == "installed"
                        && string.Equals(entry.TransactionPath, fullReplacingTransactionPath, StringComparison.OrdinalIgnoreCase));
                    if (owner is not null && target.CheckTransition(owner, enable: false) is { } issue)
                    {
                        plan.Conflicts.Add(issue);
                        return plan;
                    }
                }
            }
            catch (Exception ex)
            {
                plan.Conflicts.Add("The existing installation cannot be safely previewed for upgrade: " + ex.Message);
                return plan;
            }
        }

        var existing = GetManagedMods(game.GamePath)
            .Where(x => x.Matches(manifest))
            .OrderByDescending(x => x.InstalledUtc)
            .ToList();
        if (manifest.Registration is { } car && existing.Count == 0 && !allowExistingInstallation &&
            (File.Exists(Path.Combine(game.GamePath, "CARS", car.Model, "GEOMETRY.BIN")) ||
             File.Exists(Path.Combine(game.GamePath, "CARS", car.Model, "TEXTURES.BIN"))))
            plan.Conflicts.Add($"Car files already exist. Remove the existing installation before registering {car.Model}.");
        if (!allowExistingInstallation && existing.Count > 0)
        {
            var current = existing[0];
            plan.RequiresExplicitUpgrade = true;
            plan.Conflicts.Add("An active installation of this mod already exists. Roll it back from Installed Mods before installing it again. Existing transaction: " + current.TransactionPath);
            plan.Steps.Add(new InstallStep("[!]", "Existing installation detected; automatic reinstall/upgrade is blocked"));
        }
        foreach (var target in manifest.AmbiguousTargets)
            plan.Conflicts.Add($"Multiple different files target the same path: {target}");
        if (manifest.Assets.Count == 0 && manifest.BinaryStages.Count == 0 && manifest.VltStages.Count == 0)
        {
            plan.Conflicts.Add("The package contains no installable assets or supported Binary/VLT stages.");
            plan.Steps.Add(new InstallStep("[X]", "Package is empty, unreadable, or unsupported; installation is blocked"));
        }
        if (manifest.DirectDatabaseAssets.Count > 0 && manifest.BinaryStages.Count == 0 && manifest.VltStages.Count == 0)
        {
            var missing = string.Join(", ", manifest.DirectDatabaseAssets.Order(StringComparer.OrdinalIgnoreCase));
            plan.Conflicts.Add($"This package requires directly replacing game databases, which is not supported: {missing}");
            plan.Steps.Add(new InstallStep("[X]", "Game database replacements would be skipped; partial installation is blocked"));
        }
        if (game.HasErrors)
        {
            plan.Conflicts.Add("Game preflight has blocking errors.");
            plan.Steps.Add(new InstallStep("[X]", "Game preflight failed"));
        }
        else
            plan.Steps.Add(new InstallStep("[OK]", "Game preflight passed"));

        plan.Steps.Add(new InstallStep("[i]", $"Manifest contains {manifest.Assets.Count} safe asset(s)"));
        var hasUnlimiterData = manifest.Assets.Any(x => x.Target.StartsWith("scripts\\UnlimiterData\\", StringComparison.OrdinalIgnoreCase));
        var requiresUnlimiter = hasUnlimiterData || manifest.Dependencies.Contains("NFSMW Unlimiter", StringComparer.OrdinalIgnoreCase);
        var installsUnlimiter = manifest.Assets.Any(x => string.Equals(x.Target, "scripts\\NFSMWUnlimiter.asi", StringComparison.OrdinalIgnoreCase));
        var hasUnlimiter = game.ActiveAsiFiles.Any(x => string.Equals(x, "NFSMWUnlimiter.asi", StringComparison.OrdinalIgnoreCase));
        var hasAsiLoader = File.Exists(Path.Combine(game.GamePath, "dinput8.dll"));
        var installsAsi = manifest.Assets.Any(x => x.Target.EndsWith(".asi", StringComparison.OrdinalIgnoreCase));
        var installsLoader = manifest.Assets.Any(x => string.Equals(x.Target, "dinput8.dll", StringComparison.OrdinalIgnoreCase));
        // An upgrade removes the old mod before applying the new one. Dependencies may
        // be restored from another owner or a backup, even if the new package omits them.
        string? DependencyPath(string relative)
        {
            if (upgradeOwnership is not null && fullReplacingTransactionPath is not null
                && TryGetStateAfterRemovingManagedMod(game.GamePath, fullReplacingTransactionPath, relative,
                    upgradeOwnership, out var restoredPath, out _))
                return restoredPath;
            return ResolveContainedMetadataPath(game.GamePath, relative, "dependency");
        }

        if (upgradeOwnership is not null)
        {
            try
            {
                if (requiresUnlimiter && !installsUnlimiter)
                    hasUnlimiter = File.Exists(DependencyPath(@"scripts\NFSMWUnlimiter.asi"))
                        || File.Exists(DependencyPath("NFSMWUnlimiter.asi"));
                if ((requiresUnlimiter || installsAsi) && !installsLoader)
                    hasAsiLoader = File.Exists(DependencyPath("dinput8.dll"));
            }
            catch (Exception ex)
            {
                plan.Conflicts.Add($"Cannot safely preview dependencies after removing the old version: {ex.Message}");
                return plan;
            }
        }
        if (requiresUnlimiter && !hasUnlimiter && !installsUnlimiter)
        {
            plan.Conflicts.Add("This mod contains scripts\\UnlimiterData, but NFSMWUnlimiter.asi is not active. Install Unlimiter first.");
            plan.Steps.Add(new InstallStep("[X]", "Required dependency missing: NFSMWUnlimiter.asi"));
        }
        if (requiresUnlimiter && !hasAsiLoader && !installsUnlimiter && !installsLoader)
        {
            plan.Conflicts.Add("This mod requires an ASI loader, but dinput8.dll is missing.");
            plan.Steps.Add(new InstallStep("[X]", "Required dependency missing: dinput8.dll"));
        }
        if (installsAsi && !hasAsiLoader && !installsLoader)
        {
            plan.Conflicts.Add("This mod contains an ASI plugin, but dinput8.dll is missing. Install an ASI Loader first.");
            plan.Steps.Add(new InstallStep("[X]", "Required dependency missing: ASI Loader (dinput8.dll)"));
        }
        var targets = (upgradeOwnership ?? BuildOwnershipRegistry(game.GamePath)).Targets
            .ToDictionary(x => x.Target, StringComparer.OrdinalIgnoreCase);
        var pausedFiles = string.IsNullOrWhiteSpace(allowedPendingTransactionPath) ? null
            : GetTrackedStateFiles(allowedPendingTransactionPath, LoadTransactionRecord(allowedPendingTransactionPath))
                .ToDictionary(file => file.Target, StringComparer.OrdinalIgnoreCase);
        bool HasDrift(string relative, string hash)
        {
            if (!targets.TryGetValue(relative, out var tracked) || tracked.Active is not { } active) return false;
            // A paused transaction covers the active owner until continuation is finalized.
            if (pausedFiles != null && pausedFiles.TryGetValue(relative, out var paused))
            {
                if (string.Equals(active.AfterSha256, paused.BeforeSha256, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(paused.AfterSha256, hash, StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (string.Equals(active.AfterSha256, hash, StringComparison.OrdinalIgnoreCase)) return false;
            plan.Conflicts.Add($"Managed file changed outside the manager: {relative}");
            return true;
        }
        if (installsAsi && !installsLoader && hasAsiLoader)
        {
            var loaderPath = ResolveContainedMetadataPath(game.GamePath, "dinput8.dll", "ASI loader");
            HasDrift("dinput8.dll", Sha256(loaderPath));
        }
        if (!installsLoader && manifest.BinaryFileTargets.Contains("dinput8.dll") && hasAsiLoader)
            plan.Conflicts.Add("Binary targets dinput8.dll without a matching loader in the mod. Check the package before installing.");
        if (manifest.BinaryStages.Count > 0 || manifest.VltStages.Count > 0)
        {
            var reason = manifest.BinaryStages.Count > 0 && manifest.VltStages.Count > 0 ? "Binary + VLT" : manifest.BinaryStages.Count > 0 ? "Binary" : "VLT";
            foreach (var target in GetGuidedDatabaseFiles(game.GamePath).Union(manifest.BinaryFileTargets, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var path = ResolveContainedMetadataPath(game.GamePath, target, $"guided database target {target}");
                    if (targets.ContainsKey(target)) HasDrift(target, File.Exists(path) ? Sha256(path) : "");
                }
                catch (Exception ex) { plan.Conflicts.Add(ex.Message); continue; }
                plan.DatabaseFiles.Add(new InstallDatabasePreview(target, reason));
            }
            plan.Steps.Add(new InstallStep("[i]", $"Database backup before {reason}: {plan.DatabaseFiles.Count} file(s)"));
        }
        IReadOnlyList<ManifestAsset> plannedAssets = manifest.Assets;
        try { plannedAssets = MostWantedPackages.WithDependencies(game.GamePath, manifest, DependencyPath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            plan.Conflicts.Add(ex.Message);
            plan.Steps.Add(new InstallStep("[X]", ex.Message));
        }
        var plannedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in plannedAssets)
        {
            var target = Path.Combine(game.GamePath, asset.Target.Replace('\\', Path.DirectorySeparatorChar));
            try
            {
                EnsureNoReparsePoints(game.GamePath, target);
                if (!plannedTargets.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target))))
                {
                    plan.Conflicts.Add($"Duplicate installation target: {asset.Target}");
                    continue;
                }
            }
            catch (Exception ex)
            {
                plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "unsafe-reparse-path"));
                plan.Conflicts.Add($"Unsafe reparse path for {asset.Target}: {ex.Message}");
                continue;
            }

            var projectedExists = File.Exists(target);
            var projectedHash = !projectedExists ? "" : upgradeOwnership is null ? Sha256(target) : UpgradeTargetHash(target);
            if (HasDrift(asset.Target, projectedHash)) continue;
            if (upgradeOwnership is not null && fullReplacingTransactionPath is not null)
            {
                try
                {
                    if (TryGetStateAfterRemovingManagedMod(
                        game.GamePath, fullReplacingTransactionPath, asset.Target, upgradeOwnership,
                        out var afterRemovalPath, out var afterRemovalHash))
                    {
                        projectedExists = afterRemovalPath is not null;
                        projectedHash = afterRemovalHash;
                    }
                }
                catch (Exception ex)
                {
                    plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "upgrade-state-unknown"));
                    plan.Conflicts.Add($"Cannot safely preview {asset.Target} after removing the old version: {ex.Message}");
                    continue;
                }
            }

            if (!projectedExists)
            {
                plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "new"));
                continue;
            }
            var same = string.Equals(projectedHash, asset.Sha256, StringComparison.OrdinalIgnoreCase);
            if (!same && ReplacementPolicy.IsLoader(asset.Target))
            {
                plan.LoaderChoiceAvailable = true;
                if (!replace.Loader)
                {
                    plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "dependency-present"));
                    plan.Steps.Add(new InstallStep("[=]", "Keep the existing dinput8.dll. To replace it use --replace-loader."));
                    continue;
                }
            }
            if (same)
            {
                plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "same"));
                plan.Steps.Add(new InstallStep("[=]", $"Already installed: {asset.Target}"));
            }
            else if (replace.Allows(asset.Target))
            {
                plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "replace"));
                plan.Steps.Add(new InstallStep("[~]", $"Replace with backup: {asset.Target}"));
            }
            else
            {
                plan.Files.Add(new InstallFilePreview(asset.Source, asset.Target, asset.Length, "conflict"));
                plan.Conflicts.Add($"Existing file differs: {asset.Target} (use --replace only when intentional)");
            }
        }
        const string adapter = "NFSMWHUDAdapter.asi";
        const string widescreen = "NFSMostWanted.WidescreenFix.asi";
        bool IncludesPlugin(string name) => plannedAssets.Any(asset =>
            asset.Target.Equals(name, StringComparison.OrdinalIgnoreCase)
            || asset.Target.Equals(@"scripts\" + name, StringComparison.OrdinalIgnoreCase));
        bool ActiveAfterRemoval(string name)
        {
            if (upgradeOwnership is not null)
            {
                try { return File.Exists(DependencyPath(@"scripts\" + name)) || File.Exists(DependencyPath(name)); }
                // An advisory must not block an upgrade if the projected state is unavailable.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException) { }
            }
            return game.ActiveAsiFiles.Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        var addsAdapter = IncludesPlugin(adapter);
        var addsWidescreen = IncludesPlugin(widescreen);
        if (addsAdapter && (addsWidescreen || ActiveAfterRemoval(widescreen))
            || addsWidescreen && ActiveAfterRemoval(adapter))
            plan.HudConflictWarning = "HUD Adapter and Widescreen Fix together may push gauges off screen. To avoid this, use Widescreen Fix without HUD Adapter.";

        if (manifest.BinaryStages.Count > 0)
            plan.Steps.Add(new InstallStep("[!]", $"Binary stage deferred ({manifest.BinaryStages.Count} .end script(s))"));
        if (manifest.VltStages.Count > 0)
            plan.Steps.Add(new InstallStep("[!]", $"VLT stage deferred ({manifest.VltStages.Count} .nfsms script(s))"));
        plan.Steps.Add(new InstallStep("[i]", "No files are changed without --apply"));
        return plan;
    }

    private static string UpgradeTargetHash(string path) =>
        BackupReadScope.Current?.Sha256(path, sharedTarget: true) ?? Sha256(path);

    private static bool TryGetStateAfterRemovingManagedMod(
        string gamePath,
        string transactionPath,
        string relativeTarget,
        OwnershipRegistry registry,
        out string? restoredPath,
        out string sha256)
    {
        restoredPath = null;
        sha256 = "";
        var ownership = registry.Targets.FirstOrDefault(x =>
            string.Equals(x.Target, relativeTarget, StringComparison.OrdinalIgnoreCase));
        if (ownership is null) return false;

        var currentOwner = ownership.Active;
        if (currentOwner is null
            || !string.Equals(currentOwner.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase))
            return false;

        var target = ResolveContainedMetadataPath(gamePath, relativeTarget, $"upgrade target {relativeTarget}");
        var actualHash = File.Exists(target) ? UpgradeTargetHash(target) : "";
        if (!string.Equals(actualHash, currentOwner.AfterSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("the installed file no longer matches the old mod's saved version");

        var nextOwner = ownership.AfterChange(currentOwner, enable: false);
        if (nextOwner is not null)
        {
            var afterFile = ResolveContainedMetadataPath(
                Path.Combine(nextOwner.TransactionPath, "after"), relativeTarget,
                $"upgrade owner state for {relativeTarget}");
            if (!File.Exists(afterFile) || !string.Equals(Sha256(afterFile), nextOwner.AfterSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("the next active mod's saved file is missing or damaged");
            restoredPath = afterFile;
            sha256 = nextOwner.AfterSha256;
            return true;
        }

        var baseline = ownership.Baseline;
        if (!baseline.ExistedBefore) return true;

        var backupRelativePath = Path.GetRelativePath(baseline.TransactionPath, baseline.BackupFile);
        var backup = ResolveContainedMetadataPath(
            baseline.TransactionPath, backupRelativePath,
            $"upgrade backup for {relativeTarget}");
        VerifyBackup(backup, baseline.BeforeSha256, relativeTarget);
        restoredPath = backup;
        sha256 = baseline.BeforeSha256;
        return true;
    }

    public static IReadOnlyList<string> GetGuidedDatabaseFiles(string gamePath)
    {
        var files = new List<string>();
        foreach (var root in new[] { "GLOBAL", "FRONTEND", "LANGUAGES" })
        {
            var directory = Path.Combine(gamePath, root);
            if (!Directory.Exists(directory)) continue;
            files.AddRange(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(x => IsDatabaseExtension(Path.GetExtension(x)))
                .Select(x => Normalize(Path.GetRelativePath(gamePath, x))));
        }
        foreach (var relative in new[] { @"CARS\TEXTURES.BIN", @"CARS\VINYLS.BIN" })
            if (File.Exists(Path.Combine(gamePath, relative))) files.Add(relative);
        return files.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string CreatePendingTransaction(string gamePath)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var transactionId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var transactionPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NfsMwModTool", "transactions", transactionId);
        var backupPath = Path.Combine(transactionPath, "backup");
        Directory.CreateDirectory(backupPath);
        var now = DateTimeOffset.UtcNow;
        TransactionStorage.Write(Path.Combine(transactionPath, "game.path"), fullGamePath + Environment.NewLine);
        SaveTransactionRecord(transactionPath, new TransactionRecord
        {
            Id = transactionId,
            GamePath = fullGamePath,
            BackupPath = backupPath,
            CreatedUtc = now,
            UpdatedUtc = now,
            State = "preparing"
        });
        return transactionPath;
    }

    public static IReadOnlyList<InstalledModRecord> GetManagedMods(string gamePath) =>
        GetManagedMods(gamePath, requireComplete: false);

    internal static IReadOnlyList<InstalledModRecord> GetManagedMods(string gamePath, bool requireComplete)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var root = GetTransactionsRoot();
        if (!Directory.Exists(root)) return [];
        var result = new List<InstalledModRecord>();
        foreach (var transactionPath in Directory.EnumerateDirectories(root))
        {
            if (requireComplete && Path.GetFileName(transactionPath).Equals("quarantine", StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.EnumerateDirectories(transactionPath).Any(path =>
                    string.Equals(ReadGameMarker(path), fullGamePath, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Mod inventory includes quarantined transactions.");
                continue;
            }
            var forGame = false;
            try
            {
                // Save compatibility needs a complete inventory, without rehashing game assets.
                TransactionRecord? record = null;
                if (requireComplete)
                {
                    record = LoadTransactionRecord(transactionPath);
                    if (!string.Equals(NormalizeGamePath(record.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase)) continue;
                    forGame = true;
                    if (record.State == "rolledback") continue;
                }
                var modPath = Path.Combine(transactionPath, "mod.json");
                if (!requireComplete && !File.Exists(modPath)) continue;
                var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions);
                if (record != null && (mod == null
                    || !string.Equals(NormalizeGamePath(mod.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(NormalizeGamePath(mod.TransactionPath), transactionPath, StringComparison.OrdinalIgnoreCase)
                    || (record.State, mod.State) is not (("installed" or "disabled", "installed" or "disabled")
                        or ("awaiting-profile-save", "awaiting-profile-save"))
                    || HasInterruptedStateChange(transactionPath)))
                    throw new InvalidDataException("Inconsistent mod metadata.");
                if (mod is null || !string.Equals(NormalizeGamePath(mod.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (mod.State is "installed" or "disabled" or "awaiting-profile-save")
                    result.Add(mod);
            }
            catch (Exception error)
            {
                if (requireComplete && (forGame || string.Equals(ReadGameMarker(transactionPath), fullGamePath, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Mod inventory is incomplete.", error);
                // Corrupt history is handled by the manager recovery view, not preflight.
            }
        }
        return result.OrderByDescending(x => x.InstalledUtc).ToList();
    }

    public static IReadOnlyList<PendingTransaction> GetPendingTransactions(string gamePath)
    {
        var result = new List<PendingTransaction>();
        ScanTransactions(NormalizeGamePath(gamePath), null, result);
        return result.OrderByDescending(x => x.UpdatedUtc).ToList();
    }

    // The install gate needs both answers from the same read of each journal.
    private static void ScanTransactions(string fullGamePath, List<string>? issues, List<PendingTransaction>? pending)
    {
        var root = GetTransactionsRoot();
        if (!Directory.Exists(root)) return;
        foreach (var transactionPath in Directory.EnumerateDirectories(root))
        {
            var recordPath = Path.Combine(transactionPath, "transaction.json");
            try
            {
                if (pending is null && !File.Exists(recordPath)) continue;
                var record = LoadTransactionRecord(transactionPath);
                if (!string.Equals(fullGamePath, NormalizeGamePath(record.GamePath), StringComparison.OrdinalIgnoreCase)) continue;
                var activeIssues = GetActiveTransactionIssues(transactionPath, record, fullGamePath);
                if (activeIssues.Count > 0)
                {
                    issues?.AddRange(activeIssues.Select(x => $"{Path.GetFileName(transactionPath)}: {x}"));
                    pending?.Add(new PendingTransaction(transactionPath, "corrupt-active", record.UpdatedUtc));
                    continue;
                }
                if (pending is null) continue;
                if (UpgradeJournal.IsPending(transactionPath))
                {
                    pending.Add(new PendingTransaction(transactionPath, "upgrade-interrupted", record.UpdatedUtc));
                    continue;
                }
                if (HasInterruptedStateChange(transactionPath))
                {
                    pending.Add(new PendingTransaction(transactionPath, "state-change-interrupted", record.UpdatedUtc));
                    continue;
                }
                if (string.Equals(record.State, "legacy", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.State, "installed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.State, "rolledback", StringComparison.OrdinalIgnoreCase)) continue;
                // GetActiveTransactionIssues already validated these two nonterminal states.
                var corrupt = record.State is not ("disabled" or "awaiting-profile-save")
                    && ValidateTransactionMetadata(transactionPath, record, fullGamePath).Count > 0;
                pending.Add(new PendingTransaction(transactionPath, corrupt ? "corrupt" : record.State, record.UpdatedUtc));
            }
            catch
            {
                var markerGamePath = ReadGameMarker(transactionPath);
                if (string.Equals(fullGamePath, markerGamePath, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(recordPath))
                        issues?.Add($"{Path.GetFileName(transactionPath)}: transaction metadata is unreadable");
                    pending?.Add(new PendingTransaction(transactionPath, "corrupt", File.GetLastWriteTimeUtc(transactionPath)));
                }
            }
        }
    }

    public static IReadOnlyList<string> GetInstallTransactionGateIssues(
        string gamePath,
        string? allowedPendingTransactionPath = null)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var pendingTransactions = new List<PendingTransaction>();
        IReadOnlyList<string> mutationSafetyIssues;
        try { mutationSafetyIssues = GetMutationSafetyIssues(fullGamePath, pendingTransactions); }
        catch (Exception ex)
        {
            return [$"Could not verify transaction safety: {ex.Message}"];
        }
        if (mutationSafetyIssues.Count > 0)
            return mutationSafetyIssues.Select(x => "Existing transaction requires recovery: " + x).ToArray();

        string? allowedPendingPath = null;
        if (!string.IsNullOrWhiteSpace(allowedPendingTransactionPath))
        {
            try { allowedPendingPath = Path.GetFullPath(allowedPendingTransactionPath); }
            catch (Exception ex)
            {
                return [$"The continuation transaction path is invalid: {ex.Message}"];
            }

            var continuation = pendingTransactions.FirstOrDefault(x =>
                string.Equals(Path.GetFullPath(x.TransactionPath), allowedPendingPath, StringComparison.OrdinalIgnoreCase));
            if (continuation is null
                || !string.Equals(continuation.State, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase))
                return ["The requested continuation is not a valid pending profile-save transaction."];
        }

        return pendingTransactions
            .OrderByDescending(x => x.UpdatedUtc)
            .Where(x => allowedPendingPath is null
                || !string.Equals(Path.GetFullPath(x.TransactionPath), allowedPendingPath, StringComparison.OrdinalIgnoreCase))
            .Select(x => $"Transaction {Path.GetFileName(x.TransactionPath)} is unfinished ({x.State}); recover it before installing another mod.")
            .ToArray();
    }

    public static IReadOnlyList<string> GetMutationSafetyIssues(string gamePath) =>
        GetMutationSafetyIssues(gamePath, null);

    private static IReadOnlyList<string> GetMutationSafetyIssues(string gamePath, List<PendingTransaction>? pending)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var root = GetTransactionsRoot();
        if (!Directory.Exists(root)) return [];
        var issues = new List<string>();
        var quarantineRoot = Path.Combine(root, "quarantine");
        if (Directory.Exists(quarantineRoot))
        {
            foreach (var quarantinePath in Directory.EnumerateDirectories(quarantineRoot))
            {
                try
                {
                    var markerPath = Path.Combine(quarantinePath, "quarantine.json");
                    if (!File.Exists(markerPath)) continue;
                    using var marker = JsonDocument.Parse(TransactionStorage.Read(markerPath));
                    var markerGame = marker.RootElement.TryGetProperty("GamePath", out var gameElement)
                        ? gameElement.GetString()
                        : null;
                    if (string.Equals(NormalizeGamePath(markerGame ?? ""), fullGamePath, StringComparison.OrdinalIgnoreCase))
                        issues.Add($"quarantined transaction requires manual resolution: {Path.GetFileName(quarantinePath)}");
                }
                catch { }
            }
        }
        ScanTransactions(fullGamePath, issues, pending);
        return issues.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string QuarantineCorruptTransaction(string gamePath, string transactionPath, string reason)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var root = GetTransactionsRoot();
        var source = Path.GetFullPath(transactionPath);
        EnsureUnderRoot(root, source);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"transaction directory does not exist: {source}");
        if (string.Equals(source.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("cannot quarantine the transaction root");

        try
        {
            _ = LoadTransactionRecord(source);
            throw new InvalidOperationException("transaction.json is readable; use recover instead of quarantine");
        }
        catch (JsonException) { }
        catch (FileNotFoundException) { }
        catch (InvalidOperationException ex) when (ex.Message.Contains("could not be read", StringComparison.OrdinalIgnoreCase)) { }

        var markerGamePath = ReadGameMarker(source);
        if (!string.Equals(NormalizeGamePath(markerGamePath ?? ""), fullGamePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("quarantine requires a readable game.path marker for the selected game");

        var quarantineRoot = Path.Combine(root, "quarantine");
        Directory.CreateDirectory(quarantineRoot);
        EnsureNoReparsePoints(root, quarantineRoot);
        var destination = Path.Combine(quarantineRoot, Path.GetFileName(source) + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        EnsureUnderRoot(root, destination);
        Directory.Move(source, destination);
        TransactionStorage.Write(Path.Combine(destination, "quarantine.json"), JsonSerializer.Serialize(new
        {
            GamePath = fullGamePath,
            OriginalPath = source,
            Reason = reason,
            QuarantinedUtc = DateTimeOffset.UtcNow
        }, JsonOptions));
        return destination;
    }

    public static List<string> GetActiveTransactionIssues(string transactionPath, TransactionRecord record, string expectedGamePath)
    {
        if (record.State is not ("installed" or "disabled" or "awaiting-profile-save")) return [];
        var issues = ValidateTransactionMetadata(transactionPath, record, expectedGamePath);
        var modPath = Path.Combine(transactionPath, "mod.json");
        if (!File.Exists(modPath))
            issues.Add("active transaction is missing mod.json");
        else
        {
            try
            {
                var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions)
                    ?? throw new InvalidOperationException("mod.json is empty");
                if (!string.Equals(NormalizeGamePath(mod.GamePath), NormalizeGamePath(expectedGamePath), StringComparison.OrdinalIgnoreCase))
                    issues.Add("mod.json belongs to another game directory");
                if (!string.Equals(Path.GetFullPath(mod.TransactionPath), Path.GetFullPath(transactionPath), StringComparison.OrdinalIgnoreCase))
                    issues.Add("mod.json transaction path does not match its directory");
                var consistentState = record.State switch
                {
                    "awaiting-profile-save" => mod.State == "awaiting-profile-save",
                    "installed" or "disabled" => mod.State is "installed" or "disabled",
                    _ => false
                };
                if (!consistentState)
                    issues.Add($"mod.json has inconsistent active state: {mod.State}");
            }
            catch (Exception ex) { issues.Add($"mod.json is unreadable: {ex.Message}"); }
        }
        if (HasInterruptedStateChange(transactionPath))
            issues.Add("state-change journal or backup is still present");
        var snapshotPath = Path.Combine(transactionPath, "guided-database.json");
        if (File.Exists(snapshotPath))
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<GuidedDatabaseSnapshot>(TransactionStorage.Read(snapshotPath), JsonOptions)
                    ?? throw new InvalidOperationException("guided snapshot is empty");
                issues.AddRange(ToolRunner.ValidateSnapshotMetadata(transactionPath, snapshot, expectedGamePath));
            }
            catch (Exception ex) { issues.Add($"guided snapshot is unreadable: {ex.Message}"); }
        }
        return issues.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<string> GetEnableStateIssues(string transactionPath, TransactionRecord record, string expectedGamePath)
    {
        var issues = ValidateTransactionMetadata(transactionPath, record, expectedGamePath);
        if (issues.Count > 0) return issues;
        try
        {
            var afterRoot = Path.Combine(Path.GetFullPath(transactionPath), "after");
            var trackedFiles = GetTrackedStateFiles(transactionPath, record);
            if (trackedFiles.Count == 0)
                issues.Add("no saved mod files are available to enable this installation");
            foreach (var file in trackedFiles)
            {
                if (string.IsNullOrWhiteSpace(file.AfterSha256)) continue;
                var after = ResolveContainedMetadataPath(afterRoot, file.Target, $"saved mod state for {file.Target}");
                if (!File.Exists(after))
                    issues.Add($"saved mod state is missing: {file.Target}");
                else if (!string.Equals(Sha256(after), file.AfterSha256, StringComparison.OrdinalIgnoreCase))
                    issues.Add($"saved mod state is damaged: {file.Target}");
            }
        }
        catch (Exception ex)
        {
            issues.Add("saved mod state could not be verified: " + ex.Message);
        }
        return issues.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static InstallResult Apply(string gamePath, string modPath, InstallSourceSnapshot package, ModManifest manifest, ReplacementPolicy replace,
        string? existingTransactionPath = null,
        bool finalize = true,
        CancellationToken cancellationToken = default)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        ValidateRootPath(fullGamePath, "game root");
        GameProcessGuard.EnsureClosed(fullGamePath);
        var sourceRoot = package.RootPath;
        var transactionPath = existingTransactionPath is null ? CreatePendingTransaction(fullGamePath) : Path.GetFullPath(existingTransactionPath);
        var record = LoadTransactionRecord(transactionPath);
        if (!string.Equals(fullGamePath, NormalizeGamePath(record.GamePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("transaction belongs to a different game directory");
        var validationErrors = ValidateTransactionMetadata(transactionPath, record, fullGamePath);
        if (validationErrors.Count > 0)
            throw new InvalidOperationException("transaction metadata is not safe: " + string.Join("; ", validationErrors));
        var result = new InstallResult { TransactionPath = transactionPath };
        var progressFile = Path.Combine(transactionPath, "asset-progress");
        var attempted = record.Files.Count;

        try
        {
            var assets = MostWantedPackages.WithDependencies(fullGamePath, manifest);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in assets)
                if (!targets.Add(ResolveContainedMetadataPath(fullGamePath, asset.Target, "asset target")))
                    throw new InvalidDataException($"Duplicate installation target: {asset.Target}");

            var writes = new List<(ManifestAsset Asset, string Source, string Target, int Count)>();
            foreach (var asset in assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.GetFullPath(Path.Combine(fullGamePath, asset.Target));
                EnsureUnderRoot(fullGamePath, target);
                var existed = File.Exists(target);
                var keepsLoader = existed && !replace.Loader && ReplacementPolicy.IsLoader(asset.Target);
                var keepExisting = keepsLoader || (existed
                    && string.Equals(Sha256(target), asset.Sha256, StringComparison.OrdinalIgnoreCase));
                if (existed && !replace.Allows(asset.Target) && !keepExisting)
                    throw new IOException($"existing file differs and --replace was not supplied: {asset.Target}");

                var source = Path.GetFullPath(Path.Combine(sourceRoot, asset.Source));
                EnsureUnderRoot(sourceRoot, source);
                var backupFile = Path.Combine(record.BackupPath, asset.Target);
                if (existed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
                    File.Copy(target, backupFile);
                }
                EnsureDestinationDirectory(fullGamePath, Path.GetDirectoryName(target)!, record, planOnly: true);
                var beforeHash = existed ? Sha256(backupFile) : "";
                if (asset.ExpectedOriginal != null && !asset.ExpectedOriginal.Equals(beforeHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"TexWizard file changed during installation: {asset.Target}");
                record.Files.Add(new TransactionFile
                {
                    Target = asset.Target,
                    Source = asset.Source,
                    Derived = asset.ExpectedOriginal != null,
                    BeforeSha256 = beforeHash,
                    AfterSha256 = keepsLoader ? beforeHash : asset.Sha256,
                    ExistedBefore = existed
                });
                // Identical assets still need an owner and a restorable after-state.
                if (!keepExisting) writes.Add((asset, source, target, record.Files.Count));
            }

            // Persist the complete plan once. Only the prefix recorded before each
            // rename can have reached the game, even if the process was terminated.
            if (writes.Count > 0)
            {
                TransactionStorage.Write(progressFile, JsonSerializer.Serialize(attempted));
                SaveTransactionRecord(transactionPath, record, "publishing-assets");
            }
            foreach (var (asset, source, target, count) in writes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = record.Files[count - 1];
                EnsureNoReparsePoints(fullGamePath, target);
                TransactionStorage.Write(progressFile, JsonSerializer.Serialize(count));
                attempted = count;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var temp = target + $".nfsmwtmp-{Guid.NewGuid():N}";
                try
                {
                    if (asset.GeneratedContent is { } content) File.WriteAllBytes(temp, content);
                    else File.Copy(source, temp);
                    cancellationToken.ThrowIfCancellationRequested();
                    var current = File.Exists(target) ? Sha256(target) : "";
                    if (!string.Equals(current, file.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"File changed during installation: {asset.Target}");
                    File.Move(temp, target, overwrite: file.ExistedBefore);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                result.CopiedFiles.Add(asset.Target);
            }

            if (manifest.Assets.Any(asset => asset.Target.EndsWith(".asi", StringComparison.OrdinalIgnoreCase))
                && !manifest.Assets.Any(asset => asset.Target.Equals("dinput8.dll", StringComparison.OrdinalIgnoreCase)))
            {
                const string loader = "dinput8.dll";
                var target = ResolveContainedMetadataPath(fullGamePath, loader, "ASI loader");
                var backup = Path.Combine(record.BackupPath, loader);
                File.Copy(target, backup);
                var hash = Sha256(backup);
                record.Files.Add(new TransactionFile
                {
                    Target = loader, Source = "[existing-loader]", ExistedBefore = true,
                    BeforeSha256 = hash, AfterSha256 = hash
                });
            }
            attempted = record.Files.Count;
            SaveTransactionRecord(transactionPath, record, finalize ? "assets-applied" : "guided-assets-applied");
            if (writes.Count > 0) File.Delete(progressFile);
            TransactionStorage.Write(Path.Combine(transactionPath, "mod.json"), JsonSerializer.Serialize(new InstalledModRecord
            {
                Id = manifest.Id,
                Name = manifest.Name,
                SourcePath = Path.GetFullPath(modPath),
                SourceFingerprint = package.Fingerprint,
                GamePath = fullGamePath,
                TransactionPath = transactionPath,
                InstallMode = finalize ? "assets" : "guided",
                State = "preparing",
                InstalledUtc = DateTimeOffset.UtcNow,
                BinaryStages = manifest.BinaryStages,
                VltStages = manifest.VltStages
            }, JsonOptions));
            if (finalize) CaptureAfterState(transactionPath);
            return new InstallResult
            {
                Success = true,
                TransactionPath = transactionPath,
                CopiedFiles = result.CopiedFiles
            };
        }
        catch (Exception ex)
        {
            result.Errors.Add(ex.Message);
            record.Files.RemoveRange(attempted, record.Files.Count - attempted);
            RestoreRecord(record, result.Errors, result.CopiedFiles);
            record.AbortedBeforeGuidedStages = !finalize;
            var state = result.Errors.Count == 1 ? "rolledback" : "recovery-required";
            try { UpdateModState(transactionPath, state); }
            catch (Exception metadataError)
            {
                result.Errors.Add(metadataError.Message);
                state = "recovery-required";
            }
            SaveTransactionRecord(transactionPath, record, state);
            return new InstallResult
            {
                Success = false,
                TransactionPath = transactionPath,
                CopiedFiles = result.CopiedFiles,
                Errors = result.Errors
            };
        }
    }

    public static List<string> ApplyStagedFiles(string gamePath, string transactionPath, string stagingPath, CancellationToken cancellationToken = default)
    {
        ValidateRootPath(gamePath, "game root");
        GameProcessGuard.EnsureClosed(gamePath);
        var record = LoadTransactionRecord(transactionPath);
        var copied = new List<string>();
        foreach (var source in Directory.EnumerateFiles(stagingPath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Normalize(Path.GetRelativePath(stagingPath, source));
            var target = Path.GetFullPath(Path.Combine(gamePath, relative));
            EnsureUnderRoot(gamePath, target);
            var afterHash = Sha256(source);
            if (File.Exists(target) && string.Equals(Sha256(target), afterHash, StringComparison.OrdinalIgnoreCase))
                continue;
            var existing = record.Files.FirstOrDefault(x => string.Equals(x.Target, relative, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                var existed = File.Exists(target);
                var backup = Path.Combine(record.BackupPath, relative);
                if (existed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(target, backup, true);
                }
                record.Files.Add(new TransactionFile
                {
                    Target = relative,
                    Source = "[generated-vlt]",
                    BeforeSha256 = existed ? Sha256(backup) : "",
                    AfterSha256 = afterHash,
                    ExistedBefore = existed
                });
            }
            else existing.AfterSha256 = afterHash;
            EnsureDestinationDirectory(gamePath, Path.GetDirectoryName(target)!, record);
            SaveTransactionRecord(transactionPath, record, "writing-vlt-staging");
            var temp = target + $".nfsmwtmp-{Guid.NewGuid():N}";
            File.Copy(source, temp, true);
            File.Move(temp, target, true);
            copied.Add(relative);
            cancellationToken.ThrowIfCancellationRequested();
        }
        SaveTransactionRecord(transactionPath, record, "guided-vlt-applied");
        return copied;
    }

    public static bool ApplySupportFile(string gamePath, string transactionPath, string targetRelative, string sourcePath, bool replace)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        ValidateRootPath(fullGamePath, "game root");
        var target = ResolveContainedMetadataPath(fullGamePath, targetRelative, $"support target {targetRelative}");
        var source = Path.GetFullPath(sourcePath);
        if (!File.Exists(source)) throw new FileNotFoundException("support file was not found", source);
        var sourceHash = Sha256(source);
        var identical = File.Exists(target) && string.Equals(Sha256(target), sourceHash, StringComparison.OrdinalIgnoreCase);
        if (File.Exists(target) && !identical && !replace)
            throw new IOException($"existing support file differs and --replace was not supplied: {targetRelative}");

        var record = LoadTransactionRecord(transactionPath);
        var relative = Normalize(targetRelative);
        var existing = record.Files.FirstOrDefault(x => string.Equals(x.Target, relative, StringComparison.OrdinalIgnoreCase));
        var existed = File.Exists(target);
        if (existing is null)
        {
            if (existed)
            {
                var backup = ResolveContainedMetadataPath(record.BackupPath, relative, $"backup for {relative}");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(target, backup, true);
            }
            record.Files.Add(new TransactionFile
            {
                Target = relative,
                Source = "[runtime-support]",
                BeforeSha256 = existed ? Sha256(target) : "",
                AfterSha256 = sourceHash,
                ExistedBefore = existed
            });
        }
        else existing.AfterSha256 = sourceHash;
        if (identical)
        {
            SaveTransactionRecord(transactionPath, record);
            return false;
        }
        EnsureDestinationDirectory(fullGamePath, Path.GetDirectoryName(target)!, record);
        SaveTransactionRecord(transactionPath, record, "writing-support");
        var temporary = target + $".nfsmwsupport-{Guid.NewGuid():N}";
        File.Copy(source, temporary, true);
        File.Move(temporary, target, true);
        SaveTransactionRecord(transactionPath, record, "support-applied");
        return true;
    }

    public static void CaptureAfterState(string transactionPath)
    {
        CaptureGuidedCheckpoint(transactionPath);
        UpdateModState(transactionPath, "installed");
        SetTransactionState(transactionPath, "installed");
    }

    public static ModStateResult ChangeModState(string gamePath, string transactionPath, bool enable)
    {
        return TransitionManagedMod(gamePath, transactionPath, enable ? "installed" : "disabled");
    }

    public static RollbackResult RemoveManagedMod(string gamePath, string transactionPath)
    {
        var result = TransitionManagedMod(gamePath, transactionPath, "rolledback");
        return new RollbackResult
        {
            PreviousSavePath = result.PreviousSavePath,
            RemovedDirectories = result.RemovedDirectories,
            RetainedFiles = result.RetainedFiles,
            RestoredFiles = result.ChangedFiles,
            Conflicts = [],
            Errors = result.Errors
        };
    }

    public static RollbackResult ForgetManagedMod(string gamePath, string transactionPath)
    {
        var result = new RollbackResult();
        try
        {
            var fullGamePath = NormalizeGamePath(gamePath);
            GameProcessGuard.EnsureClosed(fullGamePath);
            var root = GetTransactionsRoot();
            var fullTransactionPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(transactionPath));
            if (!Directory.Exists(fullTransactionPath))
                throw new DirectoryNotFoundException("transaction record was not found");
            EnsureUnderRoot(root, fullTransactionPath);
            EnsureNoReparsePoints(root, fullTransactionPath);

            var transactionFile = Path.Combine(fullTransactionPath, "transaction.json");
            var transaction = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(transactionFile), JsonOptions)
                ?? throw new InvalidOperationException("transaction record could not be read");
            if (!string.Equals(NormalizeGamePath(transaction.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("transaction belongs to another game directory");
            if (!string.Equals(transaction.State, "rolledback", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("мод можно удалить из списка только после отката");
            if (UpgradeJournal.IsPending(fullTransactionPath))
                throw new InvalidOperationException("Сначала завершите восстановление прерванного обновления.");

            var modFile = Path.Combine(fullTransactionPath, "mod.json");
            if (File.Exists(modFile))
            {
                var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modFile), JsonOptions);
                if (mod is not null && !string.Equals(mod.State, "rolledback", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("мод ещё не удалён из игры");
            }

            var registry = BuildOwnershipForMutation(fullGamePath, fullTransactionPath, forgetting: true);
            foreach (var target in registry.Targets)
            {
                if (target.Owners.Any(other =>
                    !string.Equals(other.TransactionPath, fullTransactionPath, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(other.BaselineId, Path.GetFileName(fullTransactionPath), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(target.BaselineFor(other).TransactionPath, fullTransactionPath, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidOperationException($"Сохранённая история нужна для восстановления файла другого мода: {target.Target}");
            }

            Directory.Delete(fullTransactionPath, recursive: true);
        }
        catch (Exception ex)
        {
            result.Errors.Add(ex.Message);
        }
        return result;
    }

    private static OwnershipRegistry BuildOwnershipForMutation(string gamePath, string transactionPath, bool forgetting = false)
    {
        // Inventory skips incomplete owners. Their shared files and inherited originals
        // must stay intact until recovery, including between publication and commit.
        using var backups = new BackupReadScope();
        var transactions = new List<PendingTransaction>();
        var issues = GetMutationSafetyIssues(gamePath, transactions);
        if (issues.Count != 0) throw new InvalidOperationException(string.Join("; ", issues));
        foreach (var pending in transactions)
        {
            if (pending.State == "disabled") continue;
            // Upgrade recovery itself re-enables the previous version under its marker.
            if (!forgetting && pending.State == "upgrade-interrupted"
                && string.Equals(pending.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase)) continue;
            // An empty preparation has not acquired any files or inherited backups.
            if (forgetting && pending.State == "preparing"
                && !File.Exists(Path.Combine(pending.TransactionPath, "guided-database.json"))
                && !File.Exists(Path.Combine(pending.TransactionPath, "mod.json"))
                && LoadTransactionRecord(pending.TransactionPath) is { Files.Count: 0, InheritedBaselines: null or { Count: 0 } })
                continue;
            throw new InvalidOperationException($"Сначала восстановите транзакцию {Path.GetFileName(pending.TransactionPath)} ({pending.State}).");
        }
        return BuildOwnershipRegistry(gamePath);
    }

    private static ModStateResult TransitionManagedMod(string gamePath, string transactionPath, string targetState)
    {
        var errors = new List<string>();
        var fullGamePath = NormalizeGamePath(gamePath);
        GameProcessGuard.EnsureClosed(fullGamePath);
        var fullTransactionPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(transactionPath));
        var originalState = "unknown";
        var originalTransactionState = "";
        var operationBackupRoot = "";
        var snapshots = new List<StateChangeSnapshot>();
        var published = 0;
        var stateWriteAttempted = false;
        var transactionStateWriteAttempted = false;
        try
        {
            var recordPath = Path.Combine(fullTransactionPath, "transaction.json");
            if (!File.Exists(recordPath)) throw new FileNotFoundException("transaction record was not found", recordPath);
            var transaction = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(recordPath), JsonOptions)
                ?? throw new InvalidOperationException("transaction record could not be read");
            originalTransactionState = transaction.State;
            if (!string.Equals(fullGamePath, NormalizeGamePath(transaction.GamePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("transaction belongs to another game directory");
            var transactionErrors = ValidateTransactionMetadata(fullTransactionPath, transaction, fullGamePath);
            if (transactionErrors.Count > 0) throw new InvalidOperationException(string.Join("; ", transactionErrors));
            var modPath = Path.Combine(fullTransactionPath, "mod.json");
            if (!File.Exists(modPath))
                throw new InvalidOperationException("Старая установка без метаданных не поддерживает отключение; установи мод заново.");
            var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions)
                ?? throw new InvalidOperationException("mod metadata could not be read");
            originalState = mod.State;
            if (HasInterruptedStateChange(fullTransactionPath))
                throw new InvalidOperationException("Сначала восстановите прерванное изменение состояния мода.");
            if (targetState is not ("installed" or "disabled" or "rolledback"))
                throw new InvalidOperationException("unsupported managed mod state");
            var targetTransactionState = string.Equals(targetState, "rolledback", StringComparison.OrdinalIgnoreCase)
                ? "rolledback"
                : "installed";
            if (string.Equals(mod.State, targetState, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(transaction.State, targetTransactionState, StringComparison.OrdinalIgnoreCase))
                    SaveTransactionRecord(fullTransactionPath, transaction, targetTransactionState);
                return new ModStateResult { Success = true, State = targetState };
            }
            if (mod.State is not ("installed" or "disabled" or "rolledback"))
                throw new InvalidOperationException($"mod has unsupported state: {mod.State}");

            if (targetState == "installed" && mod.NeedsCarSupport(fullGamePath))
                throw new InvalidOperationException(InstalledModRecord.MissingCarSupport);
            if (targetState == "installed" && GetManagedMods(fullGamePath).Any(other =>
                !string.Equals(other.TransactionPath, fullTransactionPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.Identity, mod.Identity, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Another version of this mod is already installed.");
            var registry = BuildOwnershipForMutation(fullGamePath, fullTransactionPath);
            SaveOwnershipRegistry(registry);
            var operations = new List<StateChangePlan>();
            var hasTrackedFiles = false;
            foreach (var ownership in registry.Targets)
            {
                var current = ownership.Owners.FirstOrDefault(owner =>
                    string.Equals(owner.TransactionPath, fullTransactionPath, StringComparison.OrdinalIgnoreCase));
                if (current is null) continue;
                hasTrackedFiles = true;
                var enable = targetState == "installed";
                if (ownership.CheckTransition(current, enable) is { } issue)
                {
                    errors.Add(issue);
                    continue;
                }
                var baseline = ownership.Baseline;
                var activeBefore = ownership.Active;
                var activeAfter = ownership.AfterChange(current, enable);

                var expectedBefore = activeBefore is not null ? activeBefore.AfterSha256 : baseline.ExistedBefore ? baseline.BeforeSha256 : "";
                var target = ResolveContainedMetadataPath(fullGamePath, current.Target, $"managed target {current.Target}");
                var actualHash = File.Exists(target) ? Sha256(target) : "";
                if (!string.Equals(actualHash, expectedBefore, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Файл изменён вне менеджера: {current.Target}");
                    continue;
                }
                if (activeAfter is not null)
                {
                    var after = ResolveContainedMetadataPath(Path.Combine(activeAfter.TransactionPath, "after"), current.Target, $"after-state for {current.Target}");
                    if (!File.Exists(after) || !string.Equals(Sha256(after), activeAfter.AfterSha256, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"Сохранённое состояние мода отсутствует или повреждено: {current.Target}");
                    if (!string.Equals(actualHash, activeAfter.AfterSha256, StringComparison.OrdinalIgnoreCase))
                        operations.Add(new StateChangePlan(current.Target, actualHash, activeAfter.AfterSha256, after));
                }
                else
                {
                    var desiredSource = baseline.ExistedBefore
                        ? baseline.BackupFile
                        : null;
                    if (baseline.ExistedBefore)
                    {
                        if (!File.Exists(desiredSource!)) errors.Add($"Базовый backup отсутствует: {current.Target}");
                        else
                        {
                            VerifyBackup(desiredSource!, baseline.BeforeSha256, current.Target);
                            if (!string.Equals(actualHash, baseline.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                                operations.Add(new StateChangePlan(current.Target, actualHash, baseline.BeforeSha256, desiredSource));
                        }
                    }
                    else if (File.Exists(target))
                        operations.Add(new StateChangePlan(current.Target, actualHash, "", null));
                }
            }
            if (!hasTrackedFiles && !(targetState == "rolledback" && transaction.IsEmptyAssetInstall(mod)
                && !File.Exists(Path.Combine(fullTransactionPath, "guided-database.json"))))
                errors.Add("Для этой установки не записаны восстанавливаемые файлы.");
            if (errors.Count > 0)
                return new ModStateResult { Success = false, State = originalState, Errors = errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList() };

            // Removing a disabled mod can have no file operations. Also cover loader-only changes.
            static bool AffectsProfiles(string target) =>
                target.StartsWith(@"CARS\", StringComparison.OrdinalIgnoreCase) || SaveLocations.IsWidescreenFixFile(target)
                || target.Equals(@"scripts\NFSMWUnlimiter.asi", StringComparison.OrdinalIgnoreCase)
                || target.Equals("NFSMWUnlimiter.asi", StringComparison.OrdinalIgnoreCase);
            string? previousSavePath = null;
            if (mod.IsRegisteredCar || transaction.Files.Any(file => AffectsProfiles(file.Target))
                || operations.Any(change => AffectsProfiles(change.Target) || change.Target.Equals("dinput8.dll", StringComparison.OrdinalIgnoreCase)))
                previousSavePath = SaveBackups.BeforeChange(fullGamePath, mod.Name, targetState switch
                {
                    "installed" => "enable",
                    "disabled" => "disable",
                    _ => "remove"
                });

            // A player may have recreated a directory while this mod was disabled.
            if (targetState == "installed")
            {
                transaction.CreatedDirectories.Clear();
                foreach (var operation in operations.Where(x => x.DesiredSource != null))
                    EnsureDestinationDirectory(fullGamePath, Path.GetDirectoryName(Path.Combine(fullGamePath, operation.Target))!,
                        transaction, planOnly: true);
            }
            operationBackupRoot = Path.Combine(fullTransactionPath, $"state-change-backup-{Guid.NewGuid():N}");
            Directory.CreateDirectory(operationBackupRoot);
            foreach (var operation in operations)
            {
                var target = ResolveContainedMetadataPath(fullGamePath, operation.Target, $"managed target {operation.Target}");
                var existed = operation.BeforeSha256.Length != 0;
                var backup = Path.Combine(operationBackupRoot, operation.Target);
                if (existed)
                {
                    CopyFileAtomically(target, backup);
                    VerifyBackup(backup, operation.BeforeSha256, operation.Target);
                }
                snapshots.Add(new StateChangeSnapshot(operation.Target, existed, backup, operation.BeforeSha256, operation.DesiredSha256));
            }
            SaveStateChangeJournal(fullTransactionPath, new StateChangeJournal
            {
                GamePath = fullGamePath,
                TransactionPath = fullTransactionPath,
                OriginalState = originalState,
                OriginalTransactionState = originalTransactionState,
                TargetState = targetState,
                BackupRoot = operationBackupRoot,
                Phase = "applying",
                Snapshots = [.. snapshots]
            });
            for (var operationIndex = 0; operationIndex < operations.Count; operationIndex++)
            {
                var operation = operations[operationIndex];
                var target = ResolveContainedMetadataPath(fullGamePath, operation.Target, $"managed target {operation.Target}");
                PublishStateFile(target, operation.DesiredSource, operation.BeforeSha256, operation.DesiredSha256);
                published++;
            }
            stateWriteAttempted = true;
            UpdateModState(fullTransactionPath, targetState);
            if (targetState == "installed" || !string.Equals(transaction.State, targetTransactionState, StringComparison.OrdinalIgnoreCase))
            {
                transactionStateWriteAttempted = true;
                SaveTransactionRecord(fullTransactionPath, transaction, targetTransactionState);
            }
            var refreshed = BuildOwnershipRegistry(fullGamePath);
            SaveOwnershipRegistry(refreshed);
            SaveStateChangeJournal(fullTransactionPath, new StateChangeJournal
            {
                GamePath = fullGamePath,
                TransactionPath = fullTransactionPath,
                OriginalState = originalState,
                OriginalTransactionState = originalTransactionState,
                TargetState = targetState,
                BackupRoot = operationBackupRoot,
                Phase = "committed",
                Snapshots = [.. snapshots]
            });
            CleanupStateChangeArtifacts(fullTransactionPath, operationBackupRoot);
            var result = new ModStateResult
            {
                Success = true,
                State = targetState,
                PreviousSavePath = previousSavePath,
                ChangedFiles = operations.Select(x => x.Target).ToList()
            };
            if (targetState != "installed")
            {
                if (originalState == "installed")
                    RemoveCreatedDirectories(transaction, result.RemovedDirectories, refreshed);
                ReportRetainedSettings(transaction, result.RetainedFiles);
            }
            return result;
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            var compensationFailed = false;
            foreach (var snapshot in snapshots.Take(published).Reverse())
            {
                try
                {
                    RestoreStateFile(fullGamePath, operationBackupRoot, snapshot);
                }
                catch (Exception restoreEx)
                {
                    compensationFailed = true;
                    errors.Add($"Не удалось вернуть {snapshot.Target}: {restoreEx.Message}");
                }
            }
            if (stateWriteAttempted && originalState is not "unknown")
            {
                try { UpdateModState(fullTransactionPath, originalState); }
                catch (Exception stateEx)
                {
                    compensationFailed = true;
                    errors.Add($"Не удалось вернуть состояние мода: {stateEx.Message}");
                }
            }
            if (transactionStateWriteAttempted && !string.IsNullOrWhiteSpace(originalTransactionState))
            {
                try
                {
                    var record = LoadTransactionRecord(fullTransactionPath);
                    SaveTransactionRecord(fullTransactionPath, record, originalTransactionState);
                }
                catch (Exception stateEx)
                {
                    compensationFailed = true;
                    errors.Add($"Не удалось вернуть состояние транзакции: {stateEx.Message}");
                }
            }
            if (!compensationFailed && operationBackupRoot.Length != 0)
                CleanupStateChangeArtifacts(fullTransactionPath, operationBackupRoot);
            return new ModStateResult { Success = false, State = originalState, Errors = errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
        }
    }

    private static List<TrackedStateFile> GetTrackedStateFiles(string transactionPath, TransactionRecord transaction)
    {
        var snapshotPath = Path.Combine(transactionPath, "guided-database.json");
        var snapshot = File.Exists(snapshotPath)
            ? JsonSerializer.Deserialize<GuidedDatabaseSnapshot>(TransactionStorage.Read(snapshotPath), JsonOptions) : null;
        return GetTrackedStateFiles(transaction, snapshot);
    }

    private static List<TrackedStateFile> GetTrackedStateFiles(TransactionRecord transaction, GuidedDatabaseSnapshot? snapshot)
    {
        var files = new Dictionary<string, TrackedStateFile>(StringComparer.OrdinalIgnoreCase);
        if (snapshot is not null)
            foreach (var file in snapshot.Files.Where(x => !string.IsNullOrWhiteSpace(x.AfterSha256)
                && !string.Equals(x.BeforeSha256, x.AfterSha256, StringComparison.OrdinalIgnoreCase)))
                files[file.Target] = new TrackedStateFile(file.Target, file.BeforeSha256, file.AfterSha256, file.ExistedBefore, Path.Combine(snapshot.BackupPath, file.Target), Derived: true);
        foreach (var file in transaction.Files.Where(x => !string.IsNullOrWhiteSpace(x.AfterSha256)))
            if (!files.ContainsKey(file.Target))
                files[file.Target] = new TrackedStateFile(file.Target, file.BeforeSha256, file.AfterSha256, file.ExistedBefore,
                    Path.Combine(transaction.BackupPath, file.Target), file.Derived);
        return files.Values.OrderBy(x => x.Target, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static OwnershipRegistry BuildOwnershipRegistry(string gamePath)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var registry = new OwnershipRegistry { GamePath = fullGamePath };
        var byTarget = new Dictionary<string, OwnershipTarget>(StringComparer.OrdinalIgnoreCase);
        var root = GetTransactionsRoot();
        if (!Directory.Exists(root)) return registry;
        foreach (var transactionPath in Directory.EnumerateDirectories(root))
        {
            try
            {
                var transactionFile = Path.Combine(transactionPath, "transaction.json");
                var modFile = Path.Combine(transactionPath, "mod.json");
                if (!File.Exists(transactionFile) || !File.Exists(modFile)) continue;
                var transaction = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(transactionFile), JsonOptions);
                if (transaction is null
                    || !string.Equals(NormalizeGamePath(transaction.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase)) continue;
                var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modFile), JsonOptions);
                if (mod is null
                    || !(transaction.State == "rolledback" && mod.State == "rolledback"
                        || transaction.State is ("installed" or "disabled") && mod.State is ("installed" or "disabled"))) continue;
                var validationErrors = ValidateTransactionMetadata(transactionPath, transaction, fullGamePath);
                if (validationErrors.Count > 0) continue;
                var snapshotFile = Path.Combine(transactionPath, "guided-database.json");
                GuidedDatabaseSnapshot? snapshot = null;
                if (File.Exists(snapshotFile))
                {
                    snapshot = JsonSerializer.Deserialize<GuidedDatabaseSnapshot>(TransactionStorage.Read(snapshotFile), JsonOptions);
                    if (snapshot is null || ToolRunner.ValidateSnapshotMetadata(transactionPath, snapshot, fullGamePath).Count > 0) continue;
                }
                var afterRoot = Path.Combine(transactionPath, "after");
                foreach (var file in GetTrackedStateFiles(transaction, snapshot))
                {
                    var afterFile = ResolveContainedMetadataPath(afterRoot, file.Target, $"after-state for {file.Target}");
                    var backupFile = file.ExistedBefore
                        ? file.BackupFile
                        : "";
                    if (!byTarget.TryGetValue(file.Target, out var target))
                    {
                        target = new OwnershipTarget { Target = file.Target };
                        byTarget.Add(file.Target, target);
                    }
                    target.Owners.Add(new OwnershipEntry
                    {
                        ModName = mod.PackageName,
                        Derived = file.Derived,
                        BaselineId = transaction.InheritedBaselines?.GetValueOrDefault(file.Target, ""),
                        Target = file.Target,
                        TransactionPath = Path.GetFullPath(transactionPath),
                        AfterFile = afterFile,
                        BackupFile = backupFile,
                        AfterSha256 = file.AfterSha256,
                        BeforeSha256 = file.BeforeSha256,
                        ExistedBefore = file.ExistedBefore,
                        State = mod.State,
                        UpdatedUtc = transaction.UpdatedUtc,
                        InstalledUtc = mod.InstalledUtc
                    });
                }
            }
            catch
            {
                // An invalid or unrelated transaction is not an owner. It remains
                // visible to the manager as a recovery/attention item.
            }
        }
        registry.Targets = byTarget.Values.OrderBy(x => x.Target, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var target in registry.Targets)
            target.Owners.Sort((a, b) =>
            {
                var date = a.InstalledUtc.CompareTo(b.InstalledUtc);
                return date != 0 ? date : StringComparer.OrdinalIgnoreCase.Compare(a.TransactionPath, b.TransactionPath);
            });
        return registry;
    }

    private static void SaveOwnershipRegistry(OwnershipRegistry registry)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NfsMwModTool", "ownership");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, OwnershipKey(registry.GamePath) + ".json");
        TransactionStorage.Write(path, JsonSerializer.Serialize(registry, JsonOptions));
    }

    private static string OwnershipKey(string gamePath)
    {
        var canonical = InstallEngine.NormalizeGamePath(gamePath).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static void PublishStateFile(string target, string? source, string expected, string desired)
    {
        void CheckCurrent()
        {
            var current = File.Exists(target) ? Sha256(target) : "";
            if (Directory.Exists(target) || !string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"File changed during operation, left untouched: {target}");
        }
        if (source is null)
        {
            CheckCurrent();
            File.Delete(target);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + $".nfsmwstate-{Guid.NewGuid():N}";
        try
        {
            File.Copy(source, temporary);
            VerifyBackup(temporary, desired, target);
            CheckCurrent();
            File.Move(temporary, target, overwrite: expected.Length != 0);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void RestoreStateFile(string game, string backupRoot, StateChangeSnapshot snapshot, bool checkOnly = false)
    {
        var target = ResolveContainedMetadataPath(game, snapshot.Target, "state-change target");
        var current = File.Exists(target) ? Sha256(target) : "";
        if (Directory.Exists(target)) throw new IOException($"Expected a file: {snapshot.Target}");
        string? backup = null;
        if (snapshot.Existed)
        {
            backup = ResolveContainedMetadataPath(backupRoot, snapshot.Target, "state-change backup");
            if (!string.Equals(backup, Path.GetFullPath(snapshot.BackupFile), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unexpected backup location for {snapshot.Target}");
            VerifyBackup(backup, snapshot.BeforeSha256, snapshot.Target);
        }
        else if (snapshot.BeforeSha256 != "")
            throw new InvalidDataException($"Unexpected original hash for {snapshot.Target}");

        if (string.Equals(current, snapshot.BeforeSha256, StringComparison.OrdinalIgnoreCase)) return;
        if (snapshot.DesiredSha256 == null || !string.Equals(current, snapshot.DesiredSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"File changed during operation, left untouched: {snapshot.Target}");
        if (!checkOnly) PublishStateFile(target, backup, current, snapshot.BeforeSha256);
    }


    private static void UpdateModState(string transactionPath, string state)
    {
        var modPath = Path.Combine(transactionPath, "mod.json");
        if (!File.Exists(modPath)) return;
        var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions);
        if (mod is null) return;
        mod.State = state;
        TransactionStorage.Write(modPath, JsonSerializer.Serialize(mod, JsonOptions));
    }

    public static void SetManagedModState(string transactionPath, string state) => UpdateModState(transactionPath, state);

    public static void SetTransactionState(string transactionPath, string state)
    {
        var record = LoadTransactionRecord(Path.GetFullPath(transactionPath));
        SaveTransactionRecord(Path.GetFullPath(transactionPath), record, state);
    }

    public static string ReadTransactionStateForResult(string? transactionPath, string? expectedGamePath)
    {
        if (string.IsNullOrWhiteSpace(transactionPath)) return "not-started";
        try
        {
            var fullTransactionPath = Path.GetFullPath(transactionPath);
            var transactionsRoot = GetTransactionsRoot();
            EnsureUnderRoot(transactionsRoot, fullTransactionPath);
            if (!Directory.Exists(fullTransactionPath)) return "unknown";
            EnsureNoReparsePoints(transactionsRoot, fullTransactionPath);

            var record = LoadTransactionRecord(fullTransactionPath);
            if (string.IsNullOrWhiteSpace(record.State)) return "unknown";
            if (!string.IsNullOrWhiteSpace(expectedGamePath)
                && !string.Equals(NormalizeGamePath(expectedGamePath), NormalizeGamePath(record.GamePath), StringComparison.OrdinalIgnoreCase))
                return "unknown";
            return record.State;
        }
        catch
        {
            // This field improves result classification; failure to read it must not hide the backend result.
            return "unknown";
        }
    }

    public static InstalledModRecord ValidateGuidedContinuation(string gamePath, string transactionPath)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var fullTransactionPath = Path.GetFullPath(transactionPath);
        var record = LoadTransactionRecord(fullTransactionPath);
        if (!string.Equals(fullGamePath, NormalizeGamePath(record.GamePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("transaction belongs to a different game directory");
        var transactionErrors = ValidateTransactionMetadata(fullTransactionPath, record, fullGamePath);
        if (transactionErrors.Count > 0)
            throw new InvalidOperationException("transaction metadata is not safe: " + string.Join("; ", transactionErrors));
        if (!string.Equals(record.State, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"transaction is not waiting for profile save (state: {record.State})");

        var modPath = Path.Combine(fullTransactionPath, "mod.json");
        if (!File.Exists(modPath))
            throw new InvalidOperationException("guided continuation metadata is missing");
        var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions)
            ?? throw new InvalidOperationException("guided continuation metadata could not be read");
        if (!string.Equals(NormalizeGamePath(mod.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("guided continuation metadata belongs to a different game directory");
        if (!string.Equals(mod.InstallMode, "guided", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("transaction is not a guided installation");
        if (!string.Equals(mod.State, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"guided mod is not waiting for profile save (state: {mod.State})");
        if (string.IsNullOrWhiteSpace(mod.SourcePath))
            throw new InvalidOperationException("guided continuation source path is missing");
        return mod;
    }

    public static void CaptureGuidedCheckpoint(string transactionPath)
    {
        var fullTransactionPath = Path.GetFullPath(transactionPath);
        var record = LoadTransactionRecord(fullTransactionPath);
        var directInstall = record.State == "assets-applied";
        // Only a guided stage can legitimately change the planned asset bytes.
        if (!directInstall)
        {
            foreach (var file in record.Files)
            {
                var target = ResolveContainedMetadataPath(record.GamePath, file.Target, "checkpoint target");
                if (File.Exists(target)) file.AfterSha256 = Sha256(target);
            }
        }
        var tracked = GetTrackedStateFiles(fullTransactionPath, record);
        var currentTargets = BuildOwnershipRegistry(record.GamePath).Targets
            .ToDictionary(target => target.Target, StringComparer.OrdinalIgnoreCase);
        record.InheritedBaselines = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in tracked)
        {
            if (currentTargets.TryGetValue(file.Target, out var target) && target.Active is not null)
                record.InheritedBaselines[file.Target] = Path.GetFileName(target.Baseline.TransactionPath);
        }
        SaveTransactionRecord(fullTransactionPath, record, record.State);

        var afterRoot = Path.Combine(fullTransactionPath, "after");
        foreach (var file in tracked)
        {
            var target = ResolveContainedMetadataPath(record.GamePath, file.Target, "checkpoint target");
            if (!directInstall && !File.Exists(target)) continue;
            // Keep the source open without write/delete sharing through the copy.
            using var input = directInstall ? File.OpenRead(target) : null;
            if (input != null && !string.Equals(Convert.ToHexString(SHA256.HashData(input)),
                file.AfterSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"File changed during installation: {file.Target}");
            var after = Path.Combine(afterRoot, file.Target);
            Directory.CreateDirectory(Path.GetDirectoryName(after)!);
            File.Copy(target, after, true);
        }
    }

    private static TransactionRecord LoadTransactionRecord(string transactionPath)
    {
        var recordPath = Path.Combine(transactionPath, "transaction.json");
        return JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(recordPath), JsonOptions)
            ?? throw new InvalidOperationException("transaction record could not be read");
    }

    private static void SaveTransactionRecord(string transactionPath, TransactionRecord record, string? state = null)
    {
        if (state is not null) record.State = state;
        record.UpdatedUtc = DateTimeOffset.UtcNow;
        var recordPath = Path.Combine(transactionPath, "transaction.json");
        TransactionStorage.Write(recordPath, JsonSerializer.Serialize(record, JsonOptions), "nfsmwjournal");
    }

    public static RollbackResult Rollback(string gamePath, string? transactionPath)
    {
        var result = new RollbackResult();
        try
        {
            GameProcessGuard.EnsureClosed(gamePath);
            var path = transactionPath is null ? FindLatestTransaction(gamePath) : Path.TrimEndingDirectorySeparator(Path.GetFullPath(transactionPath));
            if (path is null)
            {
                result.Errors.Add("no transaction was found");
                return result;
            }
            var recordPath = Path.Combine(path, "transaction.json");
            if (!File.Exists(recordPath))
            {
                result.Errors.Add($"transaction record missing: {recordPath}");
                return result;
            }
            TransactionRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(recordPath), JsonOptions);
            }
            catch (Exception ex)
            {
                result.Errors.Add($"transaction record is unreadable: {ex.Message}");
                return result;
            }
            if (record is null)
            {
                result.Errors.Add("transaction record is empty");
                return result;
            }
            if (!string.Equals(NormalizeGamePath(gamePath), NormalizeGamePath(record.GamePath), StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add("transaction belongs to a different game directory");
                return result;
            }
            var validationErrors = ValidateTransactionMetadata(path, record, gamePath);
            if (validationErrors.Count > 0)
            {
                result.Errors.AddRange(validationErrors);
                return result;
            }
            var modPath = Path.Combine(path, "mod.json");
            var mod = File.Exists(modPath)
                ? JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(modPath), JsonOptions)
                : null;
            if (mod != null && (!string.Equals(NormalizeGamePath(mod.GamePath), NormalizeGamePath(gamePath), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.TransactionPath)), path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Mod metadata belongs to a different installation.");
            if (mod == null && HasInterruptedStateChange(path))
                throw new InvalidDataException("Для восстановления состояния мода требуется mod.json.");
            if (RecoverInterruptedStateChange(path, record, result))
                return result;
            if (record.State == "publishing-assets")
            {
                var progress = ResolveContainedMetadataPath(path, "asset-progress", "asset progress");
                var count = JsonSerializer.Deserialize<int>(TransactionStorage.Read(progress));
                if (count < 0 || count > record.Files.Count) throw new InvalidDataException("Invalid asset progress.");
                record.Files.RemoveRange(count, record.Files.Count - count);
                record.AbortedBeforeGuidedStages = true;
            }
            if (record.State != "rolledback" && ToolRunner.HasRunningInterruptedBinary(path))
            {
                result.Errors.Add("Binary is still running. Close it before recovering the interrupted installation.");
                return result;
            }
            // A completed install can share files with later mods. A raw rollback
            // cannot decide which version to keep when the ownership entry is lost.
            if (record.State is "installed" or "disabled" or "rolledback")
            {
                if (record.State == "rolledback" && mod == null) return result;
                if (mod == null)
                    throw new InvalidDataException("Нет данных об установленном моде (mod.json). Файлы игры оставлены без изменений.");
                if (mod.State is "installed" or "disabled" or "rolledback")
                    return RemoveManagedMod(gamePath, path);
            }
            if (record.State is "legacy" or "installed" or "disabled" or "rolledback")
            {
                var tracked = GetTrackedStateFiles(path, record).Select(f => f.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var shared = BuildOwnershipRegistry(gamePath).Targets.FirstOrDefault(t => t.Active != null && tracked.Contains(t.Target));
                if (shared != null) throw new InvalidDataException($"Файл используется другим модом: {shared.Target}");
            }
            if (record.State == "awaiting-profile-save")
                SaveBackups.BeforeChange(gamePath, mod?.Name ?? "", "recover");
            CleanupTemporaryArtifacts(record, result.Errors);
            // ToolRunner retries rollback after Apply fails. No external writer ran yet,
            // so an unfinished database snapshot must not override the asset hash checks.
            var guidedTargets = record.AbortedBeforeGuidedStages ? [] : ToolRunner.RestoreDatabaseSnapshot(path, result, record);
            foreach (var file in record.Files.AsEnumerable().Reverse())
            {
                // The guided backup predates both the direct copy and any staged writes.
                if (guidedTargets.Contains(file.Target)) continue;
                var target = ResolveContainedMetadataPath(record.GamePath, file.Target, $"transaction target {file.Target}");
                if (!File.Exists(target))
                {
                    if (!file.ExistedBefore)
                    {
                        result.RestoredFiles.Add($"{file.Target} (already absent)");
                        continue;
                    }
                    result.Conflicts.Add($"missing after install, original not restored: {file.Target}");
                    continue;
                }
                if (file.ExistedBefore && string.Equals(Sha256(target), file.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.RestoredFiles.Add($"{file.Target} (already restored)");
                    continue;
                }
                if (!string.Equals(Sha256(target), file.AfterSha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.Conflicts.Add($"changed after install, left untouched: {file.Target}");
                    continue;
                }
                if (file.ExistedBefore)
                {
                    var backup = ResolveContainedMetadataPath(record.BackupPath, file.Target, $"backup for {file.Target}");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(backup, target, true);
                }
                else
                    File.Delete(target);
                result.RestoredFiles.Add(file.Target);
            }
            if (result.Success)
            {
                SaveTransactionRecord(path, record, "rolledback");
                UpdateModState(path, "rolledback");
                RemoveCreatedDirectories(record, result.RemovedDirectories);
                ReportRetainedSettings(record, result.RetainedFiles);
            }
            else
                SaveTransactionRecord(path, record, "recovery-required");
            return result;
        }
        catch (Exception ex)
        {
            result.Errors.Add(ex.Message);
            return result;
        }
    }

    private static void RestoreRecord(TransactionRecord record, List<string> errors, List<string> copied)
    {
        // The journal precedes File.Move. Only published files need undoing.
        var pending = copied.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in record.Files.AsEnumerable().Reverse())
        {
            if (!pending.Contains(file.Target)) continue;
            try
            {
                string? backup = null;
                if (file.ExistedBefore)
                {
                    backup = ResolveContainedMetadataPath(record.BackupPath, file.Target, $"backup for {file.Target}");
                    VerifyBackup(backup, file.BeforeSha256, file.Target);
                }
                var target = ResolveContainedMetadataPath(record.GamePath, file.Target, $"transaction target {file.Target}");
                var current = File.Exists(target) ? Sha256(target) : "";
                if (string.Equals(current, file.AfterSha256, StringComparison.OrdinalIgnoreCase))
                {
                    if (backup is not null) File.Copy(backup, target, true);
                    else File.Delete(target);
                }
                else if (!string.Equals(current, file.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"changed during install, left untouched: {file.Target}");
                    continue;
                }
                pending.Remove(file.Target);
            }
            catch (Exception ex) { errors.Add($"rollback of {file.Target} failed: {ex.Message}"); }
        }
        copied.RemoveAll(target => !pending.Contains(target));
        CleanupTemporaryArtifacts(record, errors);
        if (pending.Count == 0) RemoveCreatedDirectories(record, []);
    }

    public static bool HasInterruptedStateChange(string transactionPath)
    {
        var full = Path.GetFullPath(transactionPath);
        return File.Exists(Path.Combine(full, "state-change.json"))
            || Directory.EnumerateDirectories(full, "state-change-backup-*", SearchOption.TopDirectoryOnly).Any();
    }

    private static bool RecoverInterruptedStateChange(string transactionPath, TransactionRecord record, RollbackResult result)
    {
        var fullTransactionPath = Path.GetFullPath(transactionPath);
        var journalPath = Path.Combine(fullTransactionPath, "state-change.json");
        StateChangeJournal? journal = null;
        if (File.Exists(journalPath))
        {
            try
            {
                journal = JsonSerializer.Deserialize<StateChangeJournal>(TransactionStorage.Read(journalPath), JsonOptions);
                if (journal is null) throw new InvalidOperationException("state-change journal is empty");
                if (!string.Equals(NormalizeGamePath(journal.GamePath), NormalizeGamePath(record.GamePath), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(NormalizeGamePath(journal.TransactionPath), fullTransactionPath, StringComparison.OrdinalIgnoreCase)
                    || journal.Phase is not ("applying" or "committed") || journal.Snapshots == null
                    || string.IsNullOrWhiteSpace(journal.BackupRoot))
                    throw new InvalidDataException("state-change journal does not match the transaction");
            }
            catch (Exception ex)
            {
                result.Errors.Add($"state-change journal is unreadable: {ex.Message}");
                return true;
            }
        }

        var backupRoot = journal?.BackupRoot;
        if (string.IsNullOrWhiteSpace(backupRoot))
            backupRoot = Directory.EnumerateDirectories(fullTransactionPath, "state-change-backup-*", SearchOption.TopDirectoryOnly)
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();
        if (backupRoot is not null)
        {
            try
            {
                backupRoot = Path.GetFullPath(backupRoot);
                ValidateContainedMetadataPath(fullTransactionPath, backupRoot, "state-change backup root");
                if (!string.Equals(Path.GetDirectoryName(backupRoot), fullTransactionPath, StringComparison.OrdinalIgnoreCase)
                    || !Path.GetFileName(backupRoot).StartsWith("state-change-backup-", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("unexpected state-change backup path");
            }
            catch (Exception ex)
            {
                result.Errors.Add($"state-change backup root is invalid: {ex.Message}");
                return true;
            }
        }

        if (journal?.Phase is "committed")
        {
            if (backupRoot is not null) CleanupStateChangeArtifacts(fullTransactionPath, backupRoot);
            else DeleteStateChangeJournal(fullTransactionPath);
            if (File.Exists(journalPath))
                result.Errors.Add("could not clean up the committed state-change journal");
            return true;
        }

        if (backupRoot is null || !Directory.Exists(backupRoot))
        {
            if (journal is null) return false;
            result.Errors.Add("state-change backup directory is missing");
            return true;
        }

        foreach (var temporary in Directory.EnumerateFiles(backupRoot, "*.nfsmwbackup-*", SearchOption.AllDirectories))
        {
            try { File.Delete(temporary); }
            catch (Exception ex) { result.Errors.Add($"cleanup of partial state-change backup failed: {ex.Message}"); }
        }

        var snapshots = journal?.Snapshots ?? Directory.EnumerateFiles(backupRoot, "*", SearchOption.AllDirectories)
            .Select(file =>
            {
                var relative = Normalize(Path.GetRelativePath(backupRoot, file));
                return new StateChangeSnapshot(relative, true, file, Sha256(file));
            })
            .ToList();
        // Reject drift or a damaged backup before reverting even the first file.
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in snapshots)
            {
                var target = ResolveContainedMetadataPath(record.GamePath, snapshot.Target, "state-change target");
                if (!seen.Add(target)) throw new InvalidDataException($"Duplicate recovery target: {snapshot.Target}");
                RestoreStateFile(record.GamePath, backupRoot, snapshot, checkOnly: true);
            }
        }
        catch (Exception ex) { result.Errors.Add(ex.Message); return true; }
        foreach (var snapshot in snapshots.AsEnumerable().Reverse())
        {
            try
            {
                RestoreStateFile(record.GamePath, backupRoot, snapshot);
                result.RestoredFiles.Add($"{snapshot.Target} (state-change recovery)");
            }
            catch (Exception ex)
            {
                result.Errors.Add($"state-change recovery of {snapshot.Target} failed: {ex.Message}");
            }
        }

        if (result.Errors.Count == 0)
        {
            var originalState = journal?.OriginalState;
            var originalTransactionState = journal?.OriginalTransactionState;
            if (string.IsNullOrWhiteSpace(originalTransactionState))
            {
                originalTransactionState = string.Equals(journal?.TargetState, "rolledback", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(record.State, "rolledback", StringComparison.OrdinalIgnoreCase)
                    ? "installed"
                    : record.State;
            }
            try
            {
                if (!string.IsNullOrWhiteSpace(originalState)) UpdateModState(fullTransactionPath, originalState);
                SaveTransactionRecord(fullTransactionPath, record, originalTransactionState);
                if (journal is not null)
                {
                    journal.Phase = "committed";
                    SaveStateChangeJournal(fullTransactionPath, journal);
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"could not restore original transaction state: {ex.Message}");
            }
            if (result.Errors.Count == 0)
            {
                try { if (Directory.Exists(backupRoot)) Directory.Delete(backupRoot, true); }
                catch (Exception ex) { result.Errors.Add($"cleanup of state-change backup failed: {ex.Message}"); }
            }
            if (result.Errors.Count == 0)
                DeleteStateChangeJournal(fullTransactionPath);
        }
        return true;
    }

    private static void SaveStateChangeJournal(string transactionPath, StateChangeJournal journal) =>
        TransactionStorage.Write(Path.Combine(transactionPath, "state-change.json"), JsonSerializer.Serialize(journal, JsonOptions));

    private static void CopyFileAtomically(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + $".nfsmwbackup-{Guid.NewGuid():N}";
        File.Copy(source, temporary, true);
        File.Move(temporary, destination, true);
    }

    private static void CleanupStateChangeArtifacts(string transactionPath, string backupRoot)
    {
        var backupRemoved = !Directory.Exists(backupRoot);
        try
        {
            if (Directory.Exists(backupRoot)) Directory.Delete(backupRoot, true);
            backupRemoved = !Directory.Exists(backupRoot);
        }
        catch { }
        if (backupRemoved) DeleteStateChangeJournal(transactionPath);
    }

    private static void DeleteStateChangeJournal(string transactionPath)
    {
        try
        {
            var path = Path.Combine(transactionPath, "state-change.json");
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void CleanupTemporaryArtifacts(TransactionRecord record, List<string> errors)
    {
        foreach (var file in record.Files)
        {
            try
            {
                var target = ResolveContainedMetadataPath(record.GamePath, file.Target, $"temporary cleanup target {file.Target}");
                var directory = Path.GetDirectoryName(target);
                if (directory is null || !Directory.Exists(directory)) continue;
                var fileName = Path.GetFileName(target);
                foreach (var pattern in new[] { fileName + ".nfsmwtmp-*", fileName + ".nfsmwsupport-*" })
                    foreach (var temporary in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
                        if (Guid.TryParseExact(Path.GetFileName(temporary).AsSpan(pattern.Length - 1), "N", out _))
                            File.Delete(temporary);
            }
            catch (Exception ex)
            {
                errors.Add($"cleanup of temporary file for {file.Target} failed: {ex.Message}");
            }
        }
    }


    private static void EnsureDestinationDirectory(string gamePath, string directory, TransactionRecord record, bool planOnly = false)
    {
        var missing = new Stack<string>();
        var current = Path.GetFullPath(directory);
        while (!Directory.Exists(current))
        {
            EnsureUnderRoot(gamePath, current);
            missing.Push(Path.GetRelativePath(gamePath, current));
            var parent = Directory.GetParent(current)?.FullName;
            if (parent is null)
                throw new InvalidOperationException($"could not resolve parent directory: {current}");
            current = parent;
        }
        EnsureNoReparsePoints(gamePath, current);
        if (!planOnly)
        {
            Directory.CreateDirectory(directory);
            EnsureNoReparsePoints(gamePath, directory);
        }
        foreach (var relative in missing)
            if (!record.CreatedDirectories.Contains(relative, StringComparer.OrdinalIgnoreCase))
                record.CreatedDirectories.Add(relative);
    }

    private static void ReportRetainedSettings(TransactionRecord record, List<string> retained)
    {
        const string rain = @"scripts\NFSMostWanted.XboxRainDroplets";
        if (!record.Files.Any(f => f.Target.Equals(rain + ".asi", StringComparison.OrdinalIgnoreCase))) return;
        try
        {
            const string cfg = rain + ".cfg";
            if (File.Exists(ResolveContainedMetadataPath(record.GamePath, cfg, "rain settings"))) retained.Add(cfg);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private static void RemoveCreatedDirectories(TransactionRecord record, List<string> removed, OwnershipRegistry? registry = null)
    {
        // Restrict the journal to parents of actual targets, including only the published prefix on recovery.
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in record.Files)
            for (var parent = Path.GetDirectoryName(file.Target); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                parents.Add(parent);
        foreach (var relative in record.CreatedDirectories.Where(parents.Contains).OrderByDescending(x => x.Length))
        {
            try
            {
                if (relative.Split('\\').Any(part => part.ToLowerInvariant() is "mods" or "saves" or "mwmm-saves" or "nfs most wanted"))
                    continue;
                var directory = ResolveContainedMetadataPath(record.GamePath, relative, "created directory");
                if (!Directory.Exists(directory)) continue;
                var owner = registry?.Targets.FirstOrDefault(t => t.Active != null
                    && t.Target.StartsWith(relative + @"\", StringComparison.OrdinalIgnoreCase))?.Active;
                if (owner != null)
                {
                    // The creator's history may be forgotten before the last user of the directory is removed.
                    var path = ResolveContainedMetadataPath(owner.TransactionPath, "transaction.json", "directory owner");
                    var next = JsonNode.Parse(TransactionStorage.Read(path))!.AsObject();
                    var directories = (next["CreatedDirectories"] ??= new JsonArray()).AsArray();
                    if (!directories.Any(d => relative.Equals((string?)d, StringComparison.OrdinalIgnoreCase)))
                    {
                        directories.Add(relative);
                        TransactionStorage.Write(path, next.ToJsonString(JsonOptions));
                    }
                    continue;
                }
                if (Directory.EnumerateFileSystemEntries(directory).Any()) continue;
                Directory.Delete(directory, recursive: false);
                removed.Add(relative);
            }
            // Optional cleanup must never undo a committed file transition.
            catch (Exception) { }
        }
    }

    private static IEnumerable<string> EdCarConfigurations(string sourceRoot, IEnumerable<string> directTargets,
        IReadOnlyList<string> vlt, IReadOnlyDictionary<string, string>? answers)
    {
        HashSet<string>? targets = null;
        foreach (var cfg in Directory.EnumerateFiles(sourceRoot, "*.ini", SearchOption.AllDirectories))
        {
            if (MostWantedPackages.OtherGame(Path.GetRelativePath(sourceRoot, cfg))) continue;
            targets ??= VltScriptMaterializer.SelectedTargets(sourceRoot, directTargets, vlt, answers);
            var name = Path.GetFileNameWithoutExtension(cfg);
            var geometry = $"CARS\\{name}\\GEOMETRY.BIN";
            if (!targets.Contains(geometry)) continue;

            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var section = "";
            foreach (var line in File.ReadLines(cfg))
            {
                var value = line.Split("//", 2)[0].Trim();
                if (value.StartsWith('[') && value.EndsWith(']'))
                {
                    section = value[1..^1].Trim();
                    continue;
                }
                var delimiter = value.IndexOf('=');
                if (delimiter > 0 && !string.IsNullOrWhiteSpace(value[(delimiter + 1)..]))
                    fields.Add(section + "/" + value[..delimiter].Trim());
                if (fields.Contains("INFO/Manufacturer") && fields.Contains("INFO/Class") && fields.Contains("RESOURCES/Label"))
                {
                    yield return cfg;
                    break;
                }
            }
        }
    }

    private static List<string> DetectDependencies(string sourceRoot)
    {
        var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(file);
            if (!extension.Equals(".end", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".nfsms", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
                continue;
            if (MostWantedPackages.OtherGame(Path.GetRelativePath(sourceRoot, file))) continue;
            string text;
            try { text = File.ReadAllText(file); }
            catch { continue; }
            if (System.Text.RegularExpressions.Regex.IsMatch(text, "(?i)unlimiterdata|nfs mw unlimiter|nfsmwunlimiter\\.asi"))
                dependencies.Add("NFSMW Unlimiter");
        }
        return dependencies.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool TryMapAsset(string sourceRoot, string sourceRelative, out string target)
    {
        var parts = sourceRelative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (MostWantedPackages.IsShader(parts))
        {
            target = @"shaders\" + parts[^1];
            return true;
        }
        if (parts.Length == 1 && LanguageFileNames.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
        {
            target = $"LANGUAGES\\{parts[0]}";
            return true;
        }
        if (string.Equals(parts.LastOrDefault(), "dinput8.dll", StringComparison.OrdinalIgnoreCase))
        {
            target = "dinput8.dll";
            return true;
        }
        if (parts.Length == 1 && (Path.GetExtension(parts[0]).Equals(".asi", StringComparison.OrdinalIgnoreCase)
            || (Path.GetExtension(parts[0]).Equals(".ini", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(sourceRoot, Path.ChangeExtension(parts[0], ".asi"))))))
        {
            target = $"scripts\\{parts[0]}";
            return true;
        }
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!AssetRoots.Contains(parts[i], StringComparer.OrdinalIgnoreCase))
                continue;
            if (i > 0 && string.Equals(parts[i - 1], "_Textures", StringComparison.OrdinalIgnoreCase))
                continue;
            target = string.Join('\\', parts[i..]);
            return true;
        }

        // Many car packages are distributed as a named folder rather than as
        // CARS\\<car>.  Example: Nissan 370Z\\370Z\\GEOMETRY.BIN.  Binary's
        // script expects the latter layout in the game directory, so infer it
        // only when the containing folder is a real car bundle (geometry and
        // texture files are present).  Optional 512/1024 vinyl-only folders do
        // not pass this test and are intentionally left for the script choice.
        if (CarAssetNames.Contains(parts.LastOrDefault() ?? "", StringComparer.OrdinalIgnoreCase))
        {
            for (var i = parts.Length - 2; i >= 0; i--)
            {
                var candidateDirectory = Path.Combine(sourceRoot, Path.Combine(parts[..(i + 1)]));
                if (!File.Exists(Path.Combine(candidateDirectory, "GEOMETRY.BIN"))
                    || !File.Exists(Path.Combine(candidateDirectory, "TEXTURES.BIN")))
                    continue;
                target = $"CARS\\{parts[i]}\\{parts[^1]}";
                return true;
            }
        }
        target = "";
        return false;
    }

    private static string Normalize(string value) => value.Replace('/', '\\').TrimStart('\\');
    private static bool IsDatabaseExtension(string extension) => extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".lzc", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".bun", StringComparison.OrdinalIgnoreCase);

    private static string MakeId(string value)
    {
        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return new string(chars).Trim('-','_').ToLowerInvariant() is { Length: > 0 } id ? id : "mod";
    }
    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string? ReadGameMarker(string transactionPath)
    {
        try
        {
            var fullTransactionPath = Path.GetFullPath(transactionPath);
            EnsureUnderRoot(GetTransactionsRoot(), fullTransactionPath);
            if (Directory.Exists(fullTransactionPath)) EnsureNoReparsePoints(GetTransactionsRoot(), fullTransactionPath);
            var marker = Path.Combine(fullTransactionPath, "game.path");
            if (!File.Exists(marker)) return null;
            var value = TransactionStorage.Read(marker).Trim();
            return string.IsNullOrWhiteSpace(value) ? null : NormalizeGamePath(value);
        }
        catch
        {
            return null;
        }
    }

    public static List<string> ValidateTransactionMetadata(string transactionPath, TransactionRecord record, string? expectedGamePath = null)
    {
        var errors = new List<string>();
        try
        {
            var fullTransactionPath = Path.GetFullPath(transactionPath);
            EnsureUnderRoot(GetTransactionsRoot(), fullTransactionPath);
            if (!Directory.Exists(fullTransactionPath)) errors.Add("transaction directory does not exist");
            else EnsureNoReparsePoints(GetTransactionsRoot(), fullTransactionPath);

            var fullGamePath = NormalizeGamePath(record.GamePath);
            if (expectedGamePath is not null
                && !string.Equals(fullGamePath, NormalizeGamePath(expectedGamePath), StringComparison.OrdinalIgnoreCase))
                errors.Add("transaction belongs to a different game directory");
            if (!Directory.Exists(fullGamePath)) errors.Add("game directory does not exist");
            else EnsureNoReparsePoints(fullGamePath, fullGamePath);

            var backupRoot = Path.GetFullPath(record.BackupPath);
            EnsureUnderRoot(fullTransactionPath, backupRoot);
            if (!Directory.Exists(backupRoot)) errors.Add("transaction backup directory does not exist");

            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in record.Files)
            {
                var target = ResolveContainedMetadataPath(fullGamePath, file.Target, $"transaction target {file.Target}");
                if (!seenTargets.Add(target))
                    errors.Add($"duplicate transaction target: {file.Target}");
                var backup = ResolveContainedMetadataPath(backupRoot, file.Target, $"backup for {file.Target}");
                if (!file.ExistedBefore) continue;
                if (!File.Exists(backup))
                {
                    errors.Add($"backup is missing: {file.Target}");
                    continue;
                }
                if (!IsSha256(file.BeforeSha256))
                {
                    errors.Add($"backup hash is invalid: {file.Target}");
                    continue;
                }
                if (!string.Equals(BackupSha256(backup), file.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"backup hash mismatch: {file.Target}");
            }
            foreach (var directory in record.CreatedDirectories)
                _ = ResolveContainedMetadataPath(fullGamePath, directory, $"created directory {directory}");
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }
        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string ResolveContainedMetadataPath(string root, string relative, string label)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidOperationException($"{label} must be a relative path");
        var parts = relative.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(x => x is "." or ".."))
            throw new InvalidOperationException($"{label} contains a traversal segment");
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        EnsureUnderRoot(root, full);
        if (Directory.Exists(root) || File.Exists(root)) EnsureNoReparsePoints(root, full);
        return full;
    }

    public static void ValidateRootPath(string root, string label)
    {
        var full = Path.GetFullPath(root);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"{label} does not exist: {full}");
        EnsureNoReparsePoints(full, full);
    }

    public static void ValidateContainedMetadataPath(string root, string path, string label)
    {
        var full = Path.GetFullPath(path);
        EnsureUnderRoot(root, full);
        if (File.Exists(full) || Directory.Exists(full)) EnsureNoReparsePoints(root, full);
        if (string.IsNullOrWhiteSpace(label)) throw new ArgumentException("label is required", nameof(label));
    }

    private static string BackupSha256(string path) => BackupReadScope.Current?.Sha256(path) ?? Sha256(path);

    public static void VerifyBackup(string backupPath, string expectedHash, string relativeTarget)
    {
        if (!File.Exists(backupPath)) throw new InvalidOperationException($"backup is missing: {relativeTarget}");
        if (!IsSha256(expectedHash) || !string.Equals(BackupSha256(backupPath), expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"backup hash mismatch: {relativeTarget}");
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string GetTransactionsRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NfsMwModTool", "transactions");

    private static void EnsureNoReparsePoints(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        EnsureUnderRoot(rootFull, pathFull);
        var current = rootFull;
        CheckReparsePoint(current);
        var relative = Path.GetRelativePath(rootFull, pathFull);
        if (relative == ".") return;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current) || Directory.Exists(current)) CheckReparsePoint(current);
        }
    }

    private static void CheckReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"reparse point is not allowed in protected path: {path}");
    }

    private static void EnsureUnderRoot(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!pathFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            && !pathFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"path escapes root: {path}");
    }
    private static string? FindLatestTransaction(string gamePath)
    {
        var fullGamePath = NormalizeGamePath(gamePath);
        var root = GetTransactionsRoot();
        if (!Directory.Exists(root)) return null;
        return Directory.EnumerateDirectories(root)
            .Select(path =>
            {
                try
                {
                    var record = LoadTransactionRecord(path);
                    return string.Equals(NormalizeGamePath(record.GamePath), fullGamePath, StringComparison.OrdinalIgnoreCase)
                        ? (Path: path, Date: record.UpdatedUtc)
                        : ((string Path, DateTimeOffset Date)?)null;
                }
                catch { return null; }
            })
            .Where(x => x is not null)
            .Select(x => x!.Value)
            .OrderByDescending(x => x.Date)
            .Select(x => x.Path)
            .FirstOrDefault();
    }

    private sealed class ModSource : IDisposable
    {
        public required string RootPath { get; init; }
        private string? TemporaryPath { get; init; }

        public static ModSource Open(string inputPath, CancellationToken cancellationToken, TimeSpan timeout)
        {
            var full = Path.GetFullPath(inputPath);
            if (Directory.Exists(full))
            {
                EnsureNoReparsePoints(full, full);
                return new ModSource { RootPath = full };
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
                        // A number of mod sites label RAR5 files as .zip.  Retry
                        // with 7-Zip instead of forcing the user to rename it.
                        Directory.Delete(temp, true);
                        Directory.CreateDirectory(temp);
                        ExtractSevenZip(full, temp, cancellationToken, timeout);
                    }
                }
                else
                {
                    ExtractSevenZip(full, temp, cancellationToken, timeout);
                }
                ArchiveSafety.ValidateExtractedTree(temp, cancellationToken);
                var selected = EdCarRegistration.SelectArchiveVariant(temp, cancellationToken, timeout, ExtractSevenZip);
                return new ModSource { RootPath = selected, TemporaryPath = temp };
            }
            catch
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
                catch { }
                throw;
            }
        }

        public void Dispose()
        {
            if (TemporaryPath is not null && Directory.Exists(TemporaryPath))
                Directory.Delete(TemporaryPath, true);
        }

        private static void ExtractSevenZip(string archivePath, string destination, CancellationToken cancellationToken, TimeSpan timeout)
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
