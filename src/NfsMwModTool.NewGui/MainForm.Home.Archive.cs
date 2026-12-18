using System.IO.Compression;

namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private CancellationTokenSource? _archiveCheck;
    private bool _isManagerArchive;

    private async Task InspectArchiveAsync(string path)
    {
        _archiveCheck?.Cancel();
        var request = _archiveCheck = new CancellationTokenSource();
        try
        {
            var manager = await Task.Run(() => IsManagerArchive(path, request.Token), request.Token);
            if (request.IsCancellationRequested || IsDisposed || Disposing || _modPath != path) return;
            _isManagerArchive = manager;
            if (manager) UpdateHomePage();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_archiveCheck == request) _archiveCheck = null;
            request.Dispose();
        }
    }

    // The portable ZIP may be renamed or wrapped in another directory.
    internal static bool IsManagerArchive(string path, CancellationToken token = default)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.Entries.Count > 50_000) return false;
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name.StartsWith("NfsMwModTool.", StringComparison.OrdinalIgnoreCase)
                    || entry.Name.Equals("MWMM.exe", StringComparison.OrdinalIgnoreCase))
                    files.Add(entry.FullName.Replace('\\', '/'));
            }
            const string app = "NfsMwModTool.NewGui.exe";
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                var directory = file[..(file.LastIndexOf('/') + 1)];
                if (file.Equals(directory + "MWMM.exe", StringComparison.OrdinalIgnoreCase)
                    && files.Contains(directory + "data/NfsMwModTool.exe"))
                    return true;
                if (file.Equals(directory + app, StringComparison.OrdinalIgnoreCase)
                    && (files.Contains(directory + "NfsMwModTool.exe")
                        || files.Contains(directory + "NfsMwModTool.NewGui.dll")))
                    return true;
            }
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Leave the analysis error and retry action intact for unreadable archives.
        }
        return false;
    }
}
