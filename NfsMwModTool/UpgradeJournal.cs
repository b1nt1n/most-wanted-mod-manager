using System.Text.Json;

// Removing the old mod and installing its replacement are separate transactions.
// Keep their recovery intent beside the old mod, even before the replacement exists.
internal sealed record UpgradeJournal(string GamePath, string TransactionPath, string OriginalState,
    string ReplacementFingerprint) : IDisposable
{
    // Guided installation repeats preflight under the same game lock.
    [ThreadStatic] private static string? current;

    private static string Marker(string path) => Path.Combine(path, "upgrade.json");

    internal static bool IsPending(string transactionPath) =>
        !string.Equals(transactionPath, current, StringComparison.OrdinalIgnoreCase)
        && File.Exists(Marker(transactionPath));

    internal static UpgradeJournal Begin(InstalledModRecord previous, string fingerprint)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(previous.TransactionPath));
        if (IsPending(path)) throw new InvalidOperationException("Recover the interrupted upgrade first.");
        var journal = new UpgradeJournal(previous.GamePath, path, previous.State, fingerprint);
        TransactionStorage.Write(Marker(path), JsonSerializer.Serialize(journal));
        current = path;
        return journal;
    }

    public void Dispose() => current = null;

    internal void Complete() => File.Delete(Marker(TransactionPath));

    internal static RollbackResult Recover(string gamePath, string path)
    {
        var result = new RollbackResult();
        try
        {
            var game = InstallEngine.NormalizeGamePath(gamePath);
            GameProcessGuard.EnsureClosed(game);
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var transaction = JsonSerializer.Deserialize<TransactionRecord>(TransactionStorage.Read(Path.Combine(path, "transaction.json")))
                ?? throw new InvalidDataException("Missing upgrade transaction.");
            result.Errors.AddRange(InstallEngine.ValidateTransactionMetadata(path, transaction, game));
            if (!result.Success) return result;
            var marker = InstallEngine.ResolveContainedMetadataPath(path, "upgrade.json", "upgrade journal");
            var journal = JsonSerializer.Deserialize<UpgradeJournal>(TransactionStorage.Read(marker));
            if (journal is null || journal.OriginalState is not ("installed" or "disabled")
                || !string.Equals(journal.TransactionPath, path, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(InstallEngine.NormalizeGamePath(journal.GamePath), game, StringComparison.OrdinalIgnoreCase)
                || journal.ReplacementFingerprint is not { Length: 64 } || !journal.ReplacementFingerprint.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid upgrade journal for this transaction.");

            // A crash can also interrupt removal itself or a previous recovery attempt.
            if (InstallEngine.HasInterruptedStateChange(path))
            {
                result = InstallEngine.Rollback(game, path);
                if (!result.Success) return result;
                if (InstallEngine.HasInterruptedStateChange(path))
                    throw new IOException("The interrupted mod state change still needs recovery.");
            }

            var mod = JsonSerializer.Deserialize<InstalledModRecord>(TransactionStorage.Read(Path.Combine(path, "mod.json")));
            if (mod is null || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.TransactionPath)),
                    path, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(InstallEngine.NormalizeGamePath(mod.GamePath), game, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Upgrade metadata does not match the previous installation.");
            var state = InstallEngine.ReadTransactionStateForResult(path, game);
            if (mod.State == journal.OriginalState && state == "installed")
            {
                // Removal never committed, or the previous version was already restored.
                journal.Complete();
                return result;
            }
            if (state != "rolledback" || mod.State != "rolledback")
                throw new InvalidDataException("Unexpected state of the previous installation.");

            result.Errors.AddRange(InstallEngine.GetMutationSafetyIssues(game));
            if (!result.Success) return result;
            var replacement = InstallEngine.GetManagedMods(game).SingleOrDefault(other =>
                string.Equals(other.Identity, mod.Identity, StringComparison.OrdinalIgnoreCase));
            if (replacement is not null)
            {
                // The replacement can commit just before the process exits. Never undo it.
                if (replacement.SourceFingerprint != journal.ReplacementFingerprint
                    || InstallEngine.ReadTransactionStateForResult(replacement.TransactionPath, game)
                        is not ("installed" or "awaiting-profile-save"))
                    throw new InvalidOperationException("Another installation must be resolved before restoring this upgrade.");
            }
            else
            {
                if (InstallEngine.GetPendingTransactions(game).Any(item =>
                    !string.Equals(item.TransactionPath, path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Recover the unfinished installation before restoring the previous version.");
                var restore = InstallEngine.ChangeModState(game, path, journal.OriginalState == "installed");
                result.Errors.AddRange(restore.Errors);
                result.RestoredFiles.AddRange(restore.ChangedFiles);
                if (!restore.Success) return result;
            }
            journal.Complete();
        }
        catch (Exception ex) { result.Errors.Add(ex.Message); }
        return result;
    }
}
