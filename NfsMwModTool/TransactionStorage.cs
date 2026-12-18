using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

static class TransactionStorage
{
    public static string Read(string path)
    {
        // A scan for another game can overlap the atomic replacement of this journal.
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static void Write(string path, string content, string suffix = "nfsmwtmp")
    {
        var temporary = path + $".{suffix}-{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(temporary, content);
            for (var delay = 20; ; delay *= 2)
            {
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    return;
                }
                catch (Exception error) when (delay <= 320 && error is IOException or UnauthorizedAccessException
                    && (error.HResult & 0xffff) is 5 or 32 or 33)
                {
                    // Older readers may briefly hold the destination without delete sharing.
                    Thread.Sleep(delay);
                }
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}

// Only during synchronous preflight or inventory. Release all pins before mutation.
// Keep the original handle open without write/delete sharing and check the identity
// of each reopened path. A path, length or timestamp alone cannot prove equality.
sealed class BackupReadScope : IDisposable
{
    [ThreadStatic] private static BackupReadScope? current;
    private readonly BackupReadScope? previous = current;
    private readonly Dictionary<string, (FileStream Stream, FileId Id, string Hash)> backups = new();
    private readonly Dictionary<string, (FileStream Stream, FileId Id, string Hash)> sharedTargets = new();
    private int smallBackups;

    public BackupReadScope() => current = this;
    public static BackupReadScope? Current => current;

    public string Sha256(string path, bool sharedTarget = false)
    {
        var input = File.OpenRead(path);
        try
        {
            const int fileIdInfo = 18;
            var id = default(FileId);
            var files = sharedTarget ? sharedTargets : backups;
            var smallBackup = !sharedTarget && input.Length < 64 * 1024;
            var reusable = OperatingSystem.IsWindows()
                && GetFileInformationByHandleEx(input.SafeFileHandle, fileIdInfo, out id, Marshal.SizeOf<FileId>())
                && id.Index != Guid.Empty;
            if (reusable && files.TryGetValue(path, out var pinned) && pinned.Id == id)
                return pinned.Hash;

            var hash = Convert.ToHexStringLower(SHA256.HashData(input));
            // Leave capacity for large backups and shared targets even in long histories.
            if (reusable && files.Count < (sharedTarget ? 64 : 512) && (!smallBackup || smallBackups < 64)
                && files.TryAdd(path, (input, id, hash)))
            {
                if (smallBackup) smallBackups++;
                input = null;
            }
            return hash;
        }
        finally { input?.Dispose(); }
    }

    public void Dispose()
    {
        if (current != this) return;
        current = previous;
        foreach (var file in backups.Values) file.Stream.Dispose();
        foreach (var file in sharedTargets.Values) file.Stream.Dispose();
        backups.Clear();
        sharedTargets.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileId(long Volume, Guid Index);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int infoClass, out FileId info, int size);
}
