sealed class InstallSourceSnapshot : IDisposable
{
    public required string RootPath { get; init; }
    public required string Fingerprint { get; init; }
    public const string ChangedMessage = "The mod contents changed after review. Check the mod again.";

    public bool Matches(string? expected) =>
        expected is null || string.Equals(Fingerprint, expected, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (Directory.Exists(RootPath))
            Directory.Delete(RootPath, true);
    }
}
