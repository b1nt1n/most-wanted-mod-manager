using System.Text.Json.Serialization;

sealed class OwnershipTarget
{
    public required string Target { get; init; }
    // BuildOwnershipRegistry sorts from earliest to latest, including history.
    public List<OwnershipEntry> Owners { get; } = [];

    [JsonIgnore]
    public OwnershipEntry? Active => Owners.LastOrDefault(owner => owner.State == "installed");

    [JsonIgnore]
    public OwnershipEntry Baseline => BaselineFor(Active ?? Owners[^1]);

    public OwnershipEntry BaselineFor(OwnershipEntry owner)
    {
        if (owner.BaselineId is null)
        {
            // Legacy journals only record the before and after bytes. Follow matching
            // predecessors, stopping at an independently edited original.
            var index = Owners.IndexOf(owner);
            while (index > 0 && owner.ExistedBefore)
            {
                var previous = Owners.FindLastIndex(index - 1, entry =>
                    string.Equals(entry.AfterSha256, owner.BeforeSha256, StringComparison.OrdinalIgnoreCase));
                if (previous < 0) break;
                owner = Owners[previous];
                index = previous;
            }
            return owner;
        }

        if (owner.BaselineId.Length == 0) return owner;
        return Owners.FirstOrDefault(entry => string.Equals(
            Path.GetFileName(entry.TransactionPath), owner.BaselineId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Missing original backup for {Target}.");
    }

    public OwnershipEntry? AfterChange(OwnershipEntry current, bool enable) =>
        Owners.LastOrDefault(owner => owner == current ? enable : owner.State == "installed");

    public string? CheckTransition(OwnershipEntry current, bool enable)
    {
        var baseline = Baseline;
        if (enable)
        {
            var own = BaselineFor(current);
            if (own.ExistedBefore != baseline.ExistedBefore
                || !string.Equals(own.BeforeSha256, baseline.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                return $"The original file changed since this mod was installed: {Target}";
        }

        // Script results contain the lower layers' edits. A whole-file snapshot
        // can only be replayed on top of the bytes that produced it.
        var previousHash = baseline.BeforeSha256;
        foreach (var entry in Owners)
        {
            if (entry == current ? !enable : entry.State != "installed") continue;
            if (entry.Derived && !string.Equals(previousHash, entry.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                return entry == current
                    ? $"The saved mod needs an earlier version of the file: {Target}"
                    : $"Remove the dependent mod first: {entry.ModName} ({Target})";
            previousHash = entry.AfterSha256;
        }
        return null;
    }
}
