using System.IO.Compression;
using System.Diagnostics;
using System.Globalization;

static class ArchiveSafety
{
    public const int MaxEntries = 50_000;
    public const long MaxEntryBytes = 512L * 1024 * 1024;
    public const long MaxUncompressedBytes = 4L * 1024 * 1024 * 1024;
    public const int MaxPathDepth = 32;
    public const double MaxCompressionRatio = 1_000;
    private const long FreeSpaceReserve = 64L * 1024 * 1024;

    public static void ExtractZip(string archivePath, string destination, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var files = ValidateZipEntries(archive, destination, cancellationToken);
        EnsureFreeSpace(destination, files.TotalUncompressedBytes);

        long copiedTotal = 0;
        foreach (var entry in files.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = NormalizeRelative(entry.FullName);
            var target = Path.GetFullPath(Path.Combine(destination, relative));
            EnsureUnderRoot(destination, target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
            CopyBounded(input, output, cancellationToken, ref copiedTotal);
        }

        ValidateExtractedTree(destination, cancellationToken);
    }

    public static void ValidateExtractedTree(string root, CancellationToken cancellationToken)
    {
        var fullRoot = Path.GetFullPath(root);
        CheckReparsePoint(fullRoot);
        var pending = new Stack<string>();
        pending.Push(fullRoot);
        var entries = 0;
        long bytes = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            CheckReparsePoint(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckReparsePoint(entry);
                entries++;
                if (entries > MaxEntries)
                    throw new ArchiveLimitExceededException($"archive contains more than {MaxEntries:N0} extracted entries");

                var relative = Path.GetRelativePath(fullRoot, entry);
                if (GetDepth(relative) > MaxPathDepth)
                    throw new ArchiveLimitExceededException($"archive extraction depth exceeds {MaxPathDepth}");

                if (Directory.Exists(entry))
                {
                    pending.Push(entry);
                    continue;
                }

                var length = new FileInfo(entry).Length;
                if (length > MaxEntryBytes)
                    throw new ArchiveLimitExceededException($"extracted file exceeds {MaxEntryBytes / (1024 * 1024):N0} MiB: {relative}");
                bytes += length;
                if (bytes > MaxUncompressedBytes)
                    throw new ArchiveLimitExceededException($"archive exceeds {MaxUncompressedBytes / (1024 * 1024 * 1024):N0} GiB uncompressed");
            }
        }
    }

    public static void ValidateSevenZipArchive(
        string archivePath,
        string sevenZip,
        string destination,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        var start = new ProcessStartInfo(sevenZip)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("l");
        start.ArgumentList.Add("-ba");
        start.ArgumentList.Add("-slt");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(archivePath);
        var result = ExternalCommandRunner.Run(start, timeout, cancellationToken);
        if (!result.OutputDrained || !result.TerminationConfirmed)
            throw new InvalidOperationException("7z metadata process tree/output could not be confirmed stopped");
        if (result.Cancelled)
            throw new OperationCanceledException("7z archive metadata inspection was cancelled");
        if (result.TimedOut)
            throw new TimeoutException("7z archive metadata inspection timed out");
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"7z could not inspect archive metadata: {result.StandardError.Trim()}");

        var entries = 0;
        long total = 0;
        // With -ba, 7-Zip omits the archive header and separates entry records with blank lines.
        var blocks = System.Text.RegularExpressions.Regex.Split(result.StandardOutput.Trim(), @"\r?\n[ \t]*\r?\n");
        foreach (var block in blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(block)) continue;
            var lines = block.SplitLines().ToList();
            var path = GetProperty(lines, "Path");
            if (string.IsNullOrEmpty(path) || GetProperty(lines, "Size") is null)
                throw new InvalidDataException("7z returned incomplete archive entry metadata");

            entries++;
            if (entries > MaxEntries)
                throw new ArchiveLimitExceededException($"archive contains more than {MaxEntries:N0} entries");
            var relative = NormalizeRelative(path);
            EnsureUnderRoot(destination, Path.GetFullPath(Path.Combine(destination, relative)));
            if (GetDepth(relative) > MaxPathDepth)
                throw new ArchiveLimitExceededException($"archive path depth exceeds {MaxPathDepth}: {relative}");

            var size = ParseSize(GetProperty(lines, "Size"), relative);
            if (size > MaxEntryBytes)
                throw new ArchiveLimitExceededException($"archive entry exceeds {MaxEntryBytes / (1024 * 1024):N0} MiB: {relative}");
            total += size;
            if (total > MaxUncompressedBytes)
                throw new ArchiveLimitExceededException($"archive exceeds {MaxUncompressedBytes / (1024 * 1024 * 1024):N0} GiB uncompressed");

            var packed = ParseSize(GetProperty(lines, "Packed Size"), relative);
            if (size > 0 && packed > 0 && size / (double)packed > MaxCompressionRatio)
                throw new ArchiveLimitExceededException($"archive compression ratio exceeds {MaxCompressionRatio:N0}: {relative}");
        }

        if (entries == 0)
            throw new InvalidOperationException("7z returned no archive entries");
        EnsureFreeSpace(destination, total);
    }

    private static ZipValidationResult ValidateZipEntries(ZipArchive archive, string destination, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > MaxEntries)
            throw new ArchiveLimitExceededException($"archive contains more than {MaxEntries:N0} entries");

        var files = new List<ZipArchiveEntry>();
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = NormalizeRelative(entry.FullName);
            if (GetDepth(relative) > MaxPathDepth)
                throw new ArchiveLimitExceededException($"archive path depth exceeds {MaxPathDepth}: {relative}");
            var target = Path.GetFullPath(Path.Combine(destination, relative));
            EnsureUnderRoot(destination, target);
            if (string.IsNullOrEmpty(entry.Name)) continue;

            if (entry.Length > MaxEntryBytes)
                throw new ArchiveLimitExceededException($"archive entry exceeds {MaxEntryBytes / (1024 * 1024):N0} MiB: {relative}");
            total += entry.Length;
            if (total > MaxUncompressedBytes)
                throw new ArchiveLimitExceededException($"archive exceeds {MaxUncompressedBytes / (1024 * 1024 * 1024):N0} GiB uncompressed");
            var compressed = Math.Max(1, entry.CompressedLength);
            if (entry.Length > 0 && entry.Length / (double)compressed > MaxCompressionRatio)
                throw new ArchiveLimitExceededException($"archive compression ratio exceeds {MaxCompressionRatio:N0}: {relative}");
            files.Add(entry);
        }
        return new ZipValidationResult(files, total);
    }

    private static void CopyBounded(Stream input, Stream output, CancellationToken cancellationToken, ref long total)
    {
        var buffer = new byte[64 * 1024];
        var entryBytes = 0L;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entryBytes += read;
            total += read;
            if (entryBytes > MaxEntryBytes)
                throw new ArchiveLimitExceededException($"archive entry exceeded {MaxEntryBytes / (1024 * 1024):N0} MiB while extracting");
            if (total > MaxUncompressedBytes)
                throw new ArchiveLimitExceededException($"archive exceeded {MaxUncompressedBytes / (1024 * 1024 * 1024):N0} GiB while extracting");
            output.Write(buffer, 0, read);
        }
    }

    private static void EnsureFreeSpace(string destination, long bytes)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(destination));
        if (string.IsNullOrWhiteSpace(root)) return;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < bytes + FreeSpaceReserve)
            throw new ArchiveLimitExceededException("not enough free space for safe archive extraction");
    }

    private static string? GetProperty(IEnumerable<string> lines, string name)
    {
        var prefix = name + " = ";
        return lines.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim();
    }

    private static long ParseSize(string? value, string relative)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result < 0)
            throw new InvalidDataException($"7z returned an invalid size for archive entry: {relative}");
        return result;
    }

    private static string NormalizeRelative(string path)
    {
        var relative = path.Replace('/', '\\').TrimStart('\\');
        if (relative.IndexOf('\0') >= 0) throw new ArchiveLimitExceededException("archive entry contains a null character");
        return relative;
    }

    private static int GetDepth(string relative) => relative
        .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
        .Length;

    private static void CheckReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"archive extraction contains a reparse point: {path}");
    }

    private static void EnsureUnderRoot(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!pathFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            && !pathFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveLimitExceededException($"archive entry escapes extraction root: {path}");
    }

    private sealed record ZipValidationResult(List<ZipArchiveEntry> Files, long TotalUncompressedBytes);
}

sealed class ArchiveLimitExceededException : InvalidOperationException
{
    public ArchiveLimitExceededException(string message) : base(message) { }
}
