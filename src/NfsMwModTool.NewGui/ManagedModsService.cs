namespace NfsMwModTool.NewGui;

/// <summary>
/// Joins read-only manager inventory with the existing transaction-aware CLI
/// action runner. It does not implement a second game-file mutation path.
/// </summary>
internal sealed class ManagedModsService
{
    private readonly ReadOnlyAnalysisService _readOnly;
    private readonly InstallOperationService _mutations;

    public ManagedModsService(string? cliPath = null)
    {
        _readOnly = new ReadOnlyAnalysisService(cliPath);
        _mutations = new InstallOperationService(cliPath);
    }

    public Task<IReadOnlyList<ModManagerEntry>> LoadAsync(string gamePath, CancellationToken cancellationToken) =>
        _readOnly.GetManagedModsAsync(gamePath, cancellationToken);

    public Task<ManagedModActionOutcome> ExecuteAsync(
        string command,
        string gamePath,
        string transactionPath) =>
        _mutations.RunManagedModActionAsync(command, gamePath, transactionPath);
}
