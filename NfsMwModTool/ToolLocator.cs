static class ToolLocator
{
    public static string? FindSevenZip()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "7zip", "7z.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "7z.exe"),
            Path.Combine(AppContext.BaseDirectory, "7z.exe"),
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe"
        };
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            candidates.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Path.Combine(x, "7z.exe")));
        }
        return candidates
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(candidate => File.Exists(candidate)
                && File.Exists(Path.Combine(Path.GetDirectoryName(candidate)!, "7z.dll")));
    }
}
