namespace NfsMwModTool.NewGui;

internal static class CliLocator
{
    private const string FileName = "NfsMwModTool.exe";
    private static string PackagedPath => Path.Combine(AppContext.BaseDirectory, "data", FileName);
    private static bool IsPortable => typeof(CliLocator).Assembly.GetName().Name == "MWMM";
    internal static string? MissingPackageFile => IsPortable ? FindMissingFile(AppContext.BaseDirectory) : null;

    // These ship with MWMM. Binary and VltEd are optional downloads stored separately.
    private static readonly string[] RequiredFiles =
    [
        @"data\" + FileName,
        @"data\tools\binary-host\NfsMwBinaryHost.exe",
        @"data\tools\vlt\NfsMwVltHost.Net48.exe",
        @"data\tools\vlt\NfsMwVltHost.Net48.exe.config",
        @"data\tools\7zip\7z.exe",
        @"data\tools\7zip\7z.dll"
    ];

    internal static string? FindMissingFile(string root)
    {
        if (!Directory.Exists(Path.Combine(root, "data"))) return "data";
        if (!Directory.Exists(Path.Combine(root, "data", "tools"))) return @"data\tools";
        return RequiredFiles.FirstOrDefault(file => new FileInfo(Path.Combine(root, file)) is not { Exists: true, Length: > 0 });
    }

    internal static string RepairMessage(string path, bool english)
    {
        var folder = path is "data" or @"data\tools";
        var problem = english
            ? folder ? $"The {path} folder is missing." : $"The file {path} is missing or empty."
            : folder ? $"Нет папки «{path}»." : $"Файл «{path}» отсутствует или пуст.";
        return problem + (english
            ? "\nExtract the entire MWMM ZIP into a new folder."
            : "\nРаспакуйте весь архив MWMM в новую папку.");
    }

    internal static string Resolve(string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.GetFullPath(configured);
            if (File.Exists(path)) return path;
            throw new FileNotFoundException("Настроенный файл NfsMwModTool.exe не найден.", path);
        }

        if (File.Exists(PackagedPath)) return PackagedPath;
        // Only development builds may use a loose CLI or the local Release output.
        if (!IsPortable)
        {
            var adjacent = Path.Combine(AppContext.BaseDirectory, FileName);
            if (File.Exists(adjacent)) return adjacent;
            var local = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
                "NfsMwModTool", "bin", "Release", "net10.0", FileName));
            if (File.Exists(local)) return local;
        }
        throw new FileNotFoundException("Распакуйте весь архив. Папка data должна быть рядом с MWMM.exe.", PackagedPath);
    }
}
