using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record SavePathChange(string Previous, string Current)
{
    public static SavePathChange? Detect(string gamePath, string? previous)
    {
        if (previous == null) return null;
        try
        {
            var current = SaveLocations.Resolve(Path.GetFullPath(gamePath)).SavePath;
            return previous.Equals(current, StringComparison.OrdinalIgnoreCase) ? null : new(previous, current);
        }
        // Reporting a folder switch must never turn a committed operation into a failure.
        catch (Exception) { return null; }
    }

    public override string ToString() =>
        $"Save folder changed. Existing profiles were not moved.\nPrevious: {Previous}\nCurrent: {Current}";
}

internal sealed record SaveLocations(string SavePath, string BackupPath)
{
    private const string WidescreenFix = @"scripts\NFSMostWanted.WidescreenFix";

    internal static bool IsWidescreenFixFile(string target) =>
        target.Equals(WidescreenFix + ".asi", StringComparison.OrdinalIgnoreCase)
        || target.Equals(WidescreenFix + ".ini", StringComparison.OrdinalIgnoreCase);

    public static SaveLocations Resolve(string gamePath)
    {
        try
        {
            gamePath = AbsolutePath(gamePath);
            var qa = System.Environment.GetEnvironmentVariable("MWMM_QA_SAVES_ROOT");
            if (qa is not null)
            {
                qa = AbsolutePath(qa);
                var temp = AbsolutePath(Path.GetTempPath());
                if (!IsChild(qa, temp) || !IsChild(gamePath, temp))
                    throw new InvalidDataException("The QA save root and game must be subdirectories of Temp.");
                CheckDirectory(qa);
            }

            CheckDirectory(gamePath);
            var parent = CustomDirectory(gamePath) ?? (qa is null
                ? AbsolutePath(System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments))
                : Path.Combine(qa, "Documents"));
            var savePath = Path.Combine(parent, "NFS Most Wanted");
            var store = qa is null
                ? Path.Combine(AbsolutePath(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData)),
                    "NfsMwModTool", "save-backups")
                : Path.Combine(qa, "store");
            if (savePath.Equals(store, StringComparison.OrdinalIgnoreCase) || IsChild(savePath, store) || IsChild(store, savePath))
                throw new InvalidDataException("The save directory and backup store overlap.");

            CheckDirectory(savePath);
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(savePath.ToUpperInvariant())));
            var backupPath = Path.Combine(store, key);
            CheckDirectory(backupPath);
            return new SaveLocations(savePath, backupPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException("Cannot access the save locations or Widescreen Fix settings.", ex);
        }
    }

    private static string? CustomDirectory(string gamePath)
    {
        var scripts = Path.Combine(gamePath, "scripts");
        var ini = Path.Combine(gamePath, WidescreenFix + ".ini");
        if (!Exists(Path.Combine(gamePath, "dinput8.dll"), directory: false)
            || !Exists(scripts, directory: true)
            || !Exists(Path.Combine(gamePath, WidescreenFix + ".asi"), directory: false)
            || !Exists(ini, directory: false))
            return null;

        var misc = false;
        foreach (var raw in File.ReadLines(ini))
        {
            var line = raw.Split([';', '#'], 2)[0].Trim();
            if (line.StartsWith('['))
            {
                misc = line.Equals("[MISC]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!misc) continue;
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || !pair[0].Equals("CustomUserFilesDirectoryInGameDir", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = pair[1];
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            if (value == "0") return null;
            if (value is ['.', '\\' or '/', ..]) value = value[2..];
            if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value))
                throw new InvalidDataException("The custom save directory must be relative to the game.");
            CheckSegments(value);
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, gamePath));
            if (!IsChild(full, gamePath))
                throw new InvalidDataException("The custom save directory escapes the game.");
            return full;
        }
        return null;
    }

    private static string AbsolutePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new InvalidDataException("An absolute directory path is required.");
        CheckSegments(path[Path.GetPathRoot(path)!.Length..]);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal static void CheckSegments(string path)
    {
        const string deviceName = @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[1-9¹²³]) *(\.|$)";
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(invalid) >= 0
                || Regex.IsMatch(part, deviceName, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException($"Unsafe save path component: {part}");
        }
    }

    private static bool IsChild(string path, string parent) =>
        path.Length > parent.Length && path.StartsWith(
            parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void CheckDirectory(string path)
    {
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!Exists(current, directory: true)) break;
        }
    }

    internal static bool Exists(string path, bool directory)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0 || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new InvalidDataException($"Unsafe save path: {path}");
        return true;
    }
}
