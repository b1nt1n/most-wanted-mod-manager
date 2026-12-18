using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using static SaveLocations;

internal sealed record SaveBackupInfo(string Id, DateTimeOffset CreatedUtc, string Reason, string ModName,
    string[] Profiles, int FileCount, long Bytes, bool Valid, string[]? CompatibilityWarning = null);

internal sealed record RestoreWarning(string? BackupId, string[] Profiles);
internal sealed record SaveBackupResult(string SavePath, string BackupPath, SaveBackupInfo[] Backups, bool Changed,
    string? Error, RestoreWarning? InterruptedRestore = null);

internal sealed class SaveBackups(SaveLocations paths, string gamePath)
{
    // Store the entire small set in memory so every file is checked before restore begins.
    private const int MaxFiles = 10000;
    private const int MaxBytes = 128 * 1024 * 1024;
    private const int MaxMetadataBytes = 256 * 1024;
    private const string MetadataName = "mwmm.json";
    private const string Timestamp = "yyyyMMddHHmmssfffffff";
    private sealed record Metadata(DateTimeOffset CreatedUtc, string Reason, string ModName, string Location,
        JsonElement? Mods = null);

    // One journal scan per operation under the game lock, even when listing many backups.
    private readonly Lazy<Dictionary<string, string>?> activeMods = new(() => ReadActiveMods(gamePath));

    private static Dictionary<string, string>? ReadActiveMods(string game)
    {
        try
        {
            var mods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in InstallEngine.GetManagedMods(game, requireComplete: true))
            {
                if (mod.State is not ("installed" or "awaiting-profile-save")) continue;
                // A reinstall of identical content should still match. Older journals lack a fingerprint.
                var version = string.IsNullOrWhiteSpace(mod.SourceFingerprint)
                    ? Path.GetFileName(Path.TrimEndingDirectorySeparator(mod.TransactionPath)) : mod.SourceFingerprint;
                if (string.IsNullOrWhiteSpace(mod.Name) || string.IsNullOrWhiteSpace(version)) return null;
                if (mod.State == "awaiting-profile-save") version = "pending:" + version;
                if (!mods.TryAdd(mod.PackageName, version)) return null;
            }
            return mods;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unavailable inventory must not prevent recovery of a valid profile.
            return null;
        }
    }

    private string[]? CompareMods(JsonElement? saved)
    {
        // Optional or unrecognized mod data must never invalidate the save files.
        if (saved is not { ValueKind: JsonValueKind.Object } mods || activeMods.Value is not { } current) return null;
        var differences = new HashSet<string>(current.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in mods.EnumerateObject())
        {
            var name = entry.Name;
            var version = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version)) return null;
            if (string.Equals(current.GetValueOrDefault(name), version, StringComparison.OrdinalIgnoreCase))
                differences.Remove(name);
            else
                differences.Add(name);
        }
        return differences.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string BeforeInstall(string game, string mod, string reason, CancellationToken token) =>
        BeforeChange(game, InstallEngine.PackageDisplayName(mod), reason, token);

    // Install and state transitions already hold the game lock. Always take the save lock second.
    public static string BeforeChange(string game, string modName, string reason, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        GameProcessGuard.EnsureClosed(game, anyInstallation: true);
        try
        {
            var locations = SaveLocations.Resolve(Path.GetFullPath(game));
            using var guard = GameOperationLock.Acquire(locations.SavePath);
            var store = new SaveBackups(locations, game);
            store.Save(store.Capture(token), reason, modName, token);
            token.ThrowIfCancellationRequested();
            return locations.SavePath;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or GameOperationBusyException or ArgumentException)
        {
            throw new InvalidOperationException("Could not back up game saves. Operation stopped before writing files.", error);
        }
    }

    public static SaveBackupResult Run(string? game, string command, string? id, string? profile, bool apply)
    {
        SaveLocations? paths = null;
        var changed = false;
        SaveBackupResult Error(string code) => new(paths?.SavePath ?? "", paths?.BackupPath ?? "", [],
            changed || code == "partial", changed ? "refresh" : code);
        try
        {
            if (string.IsNullOrWhiteSpace(game) || !File.Exists(Path.Combine(game, "speed.exe")))
                return Error("missing");
            game = Path.GetFullPath(game);
            using var gameLock = GameOperationLock.Acquire(game);
            paths = SaveLocations.Resolve(game);
            // Several installations may share the same Documents folder.
            using var saveLock = GameOperationLock.Acquire(paths.SavePath);
            var store = new SaveBackups(paths, game);
            if (command != "saves")
            {
                GameProcessGuard.EnsureClosed(game, anyInstallation: true);
                if (command == "backup-saves")
                    changed = store.Save(store.Capture(), "manual", "").Created;
                else
                {
                    if (command != "restore-saves" || !apply || !IsId(id) || profile is "")
                        return Error("unsafe");
                    if (!Exists(Path.Combine(paths.BackupPath, id + ".zip"), false)) return Error("missing");
                    var backup = store.Load(id!);
                    if (!backup.Info.Valid) return Error("damaged");
                    if (backup.Info.Profiles.Length == 0 ||
                        profile != null && !backup.Info.Profiles.Contains(profile, StringComparer.OrdinalIgnoreCase))
                        return Error("missing");
                    changed = store.Restore(game, backup.Files, profile == null ? backup.Info.Profiles : [profile]);
                }
            }
            var list = store.Ids().Select(key => store.Load(key).Info).ToArray();
            return new(paths.SavePath, paths.BackupPath, list, changed, null, store.ReadWarning());
        }
        catch (GameOperationBusyException) { return Error("busy"); }
        catch (GameProcessGuardException) { return Error("game-running"); }
        catch (SaveRollbackException) { return Error("partial"); }
        catch (SaveChangedException) { return Error("changed"); }
        catch (FileNotFoundException) { return Error("missing"); }
        catch (DirectoryNotFoundException) { return Error("missing"); }
        catch (InvalidDataException) { return Error("unsafe"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Error("failed");
        }
    }

    private static bool IsId(string? id) => id is { Length: 86 } && id[21] == '-'
        && id[..21].All(char.IsAsciiDigit) && id[22..].All(char.IsAsciiHexDigit);

    private IEnumerable<string> Ids() => Directory.Exists(paths.BackupPath)
        ? Directory.EnumerateFiles(paths.BackupPath, "*.zip").Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(IsId).OrderDescending(StringComparer.Ordinal)
        : [];

    private static void ValidateName(string relative)
    {
        CheckSegments(relative);
        var parts = relative.Split('/');
        if (relative.Contains('\\') || parts.Any(string.IsNullOrWhiteSpace)
            || !(parts.Length == 2 && parts[0].Equals(parts[1], StringComparison.OrdinalIgnoreCase)
                || parts.Length == 3 && parts[1].Equals("Presets", StringComparison.OrdinalIgnoreCase)
                    && parts[2].EndsWith(".bin", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unexpected save entry.");
    }

    private static byte[] ReadFile(Stream source, long size, ref long total)
    {
        if (size < 0 || size > MaxBytes - total) throw new InvalidDataException("Save backup is too large.");
        total += size;
        var bytes = new byte[(int)size];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException("Unexpected save size.");
        return bytes;
    }

    private Dictionary<string, byte[]> Capture(CancellationToken token = default)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (!Exists(paths.SavePath, true)) return files;
        long total = 0;
        void Include(string file)
        {
            token.ThrowIfCancellationRequested();
            if (files.Count >= MaxFiles || !Exists(file, false)) throw new InvalidDataException("Incomplete profile.");
            var relative = Path.GetRelativePath(paths.SavePath, file).Replace('\\', '/');
            ValidateName(relative);
            using var source = File.OpenRead(file);
            files.Add(relative, ReadFile(source, source.Length, ref total));
        }
        foreach (var directory in Directory.EnumerateDirectories(paths.SavePath))
        {
            token.ThrowIfCancellationRequested();
            if (!Exists(directory, true)) throw new SaveChangedException();
            var profile = Path.Combine(directory, Path.GetFileName(directory));
            if (Exists(profile, false)) Include(profile);
            var presets = Path.Combine(directory, "Presets");
            if (!profile.Equals(presets, StringComparison.OrdinalIgnoreCase) && Exists(presets, true))
                foreach (var file in Directory.EnumerateFiles(presets, "*.bin")) Include(file);
        }
        return files;
    }

    private static bool Same(Dictionary<string, byte[]> left, Dictionary<string, byte[]> right) =>
        left.Count == right.Count && left.All(pair =>
            right.TryGetValue(pair.Key, out var other) && pair.Value.AsSpan().SequenceEqual(other));

    private (bool Created, string? Id) Save(Dictionary<string, byte[]> files, string reason, string mod,
        CancellationToken token = default)
    {
        if (files.Count == 0) return (false, null);
        if (Ids().FirstOrDefault() is { } last)
        {
            var previous = Load(last);
            if (previous.Info.CompatibilityWarning is [] && Same(files, previous.Files)) return (false, last);
        }

        Directory.CreateDirectory(paths.BackupPath);
        var temp = Path.Combine(paths.BackupPath, $"{Guid.NewGuid():N}.tmp");
        var metadata = new Metadata(DateTimeOffset.UtcNow, reason, mod, Path.GetFileName(paths.BackupPath),
            JsonSerializer.SerializeToElement(activeMods.Value));
        var header = JsonSerializer.SerializeToUtf8Bytes(metadata);
        if (header.Length > MaxMetadataBytes)
            header = JsonSerializer.SerializeToUtf8Bytes(metadata with { Mods = null });
        try
        {
            string id;
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var data = zip.CreateEntry(MetadataName).Open()) data.Write(header);
                    foreach (var (name, bytes) in files)
                    {
                        token.ThrowIfCancellationRequested();
                        using var target = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                        target.Write(bytes);
                    }
                }
                stream.Flush(true);
                stream.Position = 0;
                id = metadata.CreatedUtc.ToString(Timestamp, CultureInfo.InvariantCulture)
                    + "-" + Convert.ToHexString(SHA256.HashData(stream));
            }
            if (!Same(files, ReadArchive(temp, id).Files)) throw new InvalidDataException("Backup verification failed.");
            token.ThrowIfCancellationRequested();
            File.Move(temp, Path.Combine(paths.BackupPath, id + ".zip"));
            return (true, id);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private (SaveBackupInfo Info, Dictionary<string, byte[]> Files) Load(string id)
    {
        var file = Path.Combine(paths.BackupPath, id + ".zip");
        try
        {
            if (!Exists(file, false)) throw new FileNotFoundException();
            return ReadArchive(file, id);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            DateTimeOffset.TryParseExact(id[..21], Timestamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp);
            return (new(id, timestamp, "", "", [], 0, 0, false), new());
        }
    }

    private (SaveBackupInfo Info, Dictionary<string, byte[]> Files) ReadArchive(string path, string id)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes + 16 * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(stream)) != id[22..])
            throw new InvalidDataException("Save backup checksum mismatch.");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var header = zip.GetEntry(MetadataName);
        if (header is null || header.Length > MaxMetadataBytes || zip.Entries.Count < 2 || zip.Entries.Count > MaxFiles + 1)
            throw new InvalidDataException("Invalid save archive.");
        using var input = header.Open();
        var meta = JsonSerializer.Deserialize<Metadata>(input);
        if (meta == null || meta.Location != Path.GetFileName(paths.BackupPath)
            || meta.Reason is not ("manual" or "restore" or "install" or "upgrade" or "resume" or "enable" or "disable" or "remove" or "recover")
            || meta.ModName == null)
            throw new InvalidDataException("Invalid save metadata.");
        long total = 0;
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry == header) continue;
            ValidateName(entry.FullName);
            using var source = entry.Open();
            files.Add(entry.FullName, ReadFile(source, entry.Length, ref total));
        }
        // Keep orphaned presets and empty files in the snapshot, but never restore them as a profile.
        var profiles = files.Keys.Select(name => name.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => files.TryGetValue($"{name}/{name}", out var main) && main.Length > 0)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return (new(id, meta.CreatedUtc, meta.Reason, meta.ModName, profiles, files.Count, total, true,
            CompareMods(meta.Mods)), files);
    }

    private string WarningPath => Path.Combine(paths.BackupPath, "restore-pending.json");

    private RestoreWarning? ReadWarning()
    {
        if (!Exists(WarningPath, false)) return null;
        try
        {
            if (JsonSerializer.Deserialize<RestoreWarning>(TransactionStorage.Read(WarningPath)) is { Profiles: not null } warning
                && !warning.Profiles.Any(string.IsNullOrWhiteSpace))
                return warning;
        }
        catch (JsonException) { }
        // A damaged marker must still warn, without blocking manual recovery.
        return new(null, []);
    }

    private void WriteWarning(RestoreWarning? warning)
    {
        if (warning == null)
        {
            File.Delete(WarningPath);
            return;
        }
        TransactionStorage.Write(WarningPath, JsonSerializer.Serialize(warning));
        using var marker = File.Open(WarningPath, FileMode.Open, FileAccess.Write, FileShare.Read);
        marker.Flush(true);
    }

    private bool Restore(string game, Dictionary<string, byte[]> desired, string[] profiles)
    {
        var current = Capture();
        var selected = profiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changes = desired.Where(pair => selected.Contains(pair.Key.Split('/')[0])
            && (!current.TryGetValue(pair.Key, out var old) || !pair.Value.AsSpan().SequenceEqual(old))).ToArray();
        var prior = ReadWarning();
        var remaining = prior?.Profiles.Where(name => !selected.Contains(name)).ToArray() ?? [];
        var after = remaining.Length == 0 ? null : new RestoreWarning(prior?.BackupId, remaining);
        if (changes.Length == 0)
        {
            if (prior != null && (after == null || remaining.Length != prior.Profiles.Length)) WriteWarning(after);
            return false;
        }

        var snapshot = Save(current, "restore", "");
        GameProcessGuard.EnsureClosed(game, anyInstallation: true);
        if (SaveLocations.Resolve(game) != paths || !Same(current, Capture())) throw new SaveChangedException();

        var written = new Stack<KeyValuePair<string, byte[]>>();
        // Publish before the first replacement. Never replay files when listing backups.
        var affected = changes.Select(pair => pair.Key.Split('/')[0])
            .Union(prior?.Profiles ?? [], StringComparer.OrdinalIgnoreCase).ToArray();
        WriteWarning(new(prior == null ? snapshot.Id : prior.BackupId, affected));
        try
        {
            foreach (var pair in changes)
            {
                current.TryGetValue(pair.Key, out var old);
                Replace(pair.Key, old, pair.Value);
                written.Push(pair);
            }
        }
        catch (Exception error)
        {
            // Revert only files we wrote that still match the restored bytes.
            var incomplete = false;
            while (written.TryPop(out var pair))
            {
                current.TryGetValue(pair.Key, out var old);
                try { Replace(pair.Key, pair.Value, old); }
                catch (Exception) { incomplete = true; }
            }
            if (incomplete) throw new SaveRollbackException(error);
            if (error is not SaveRollbackException) WriteWarning(prior);
            throw;
        }
        try { WriteWarning(after); }
        catch (Exception error) { throw new SaveRollbackException(error); }
        return true;
    }

    private void Replace(string name, byte[]? expected, byte[]? replacement)
    {
        var target = InstallEngine.ResolveContainedMetadataPath(paths.SavePath, name, "save file");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + $".{Guid.NewGuid():N}.tmp";
        var displaced = temp + ".previous";
        try
        {
            if (replacement != null) File.WriteAllBytes(temp, replacement);
            if (Exists(target, false) != (expected != null)) throw new SaveChangedException();
            if (expected == null)
            {
                File.Move(temp, target);
                return;
            }
            using (var original = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!Matches(original, expected)) throw new SaveChangedException();
                if (replacement == null) File.Move(target, displaced);
                else File.Replace(temp, target, displaced);
            }

            // A rename can change the file at the path even while the handle is open.
            // Only discard contents already protected by the snapshot.
            bool unchanged;
            using (var prior = File.OpenRead(displaced)) unchanged = Matches(prior, expected);
            if (unchanged) File.Delete(displaced);
            else
            {
                if (replacement == null) File.Move(displaced, target);
                else
                {
                    using var current = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (!Matches(current, replacement)) throw new SaveChangedException();
                    File.Replace(displaced, target, null);
                }
                throw new SaveChangedException();
            }
        }
        catch (Exception ex) when (File.Exists(displaced)) { throw new SaveRollbackException(ex); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static bool Matches(Stream file, byte[] bytes) =>
        file.Length == bytes.Length && SHA256.HashData(file).AsSpan().SequenceEqual(SHA256.HashData(bytes));

    private sealed class SaveRollbackException(Exception cause) : IOException("Save recovery incomplete.", cause);
    private sealed class SaveChangedException : IOException;
}
