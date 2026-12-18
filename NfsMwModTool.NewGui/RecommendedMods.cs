using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal sealed record RecommendedMod(
    string Id, string Name, string Author, string TitleRu, string TitleEn,
    string DescriptionRu, string DescriptionEn, string Plugin,
    string DownloadUrl, string AuthorUrl, long Length, string Sha256);

internal static class RecommendedMods
{
    private static readonly HttpClient Client = new();

    internal static readonly RecommendedMod Unlimiter = new("nfsmw-unlimiter", "NFSMW.Unlimiter.v4.0.1.1337", "nlgxzef",
        "NFSMW Unlimiter", "NFSMW Unlimiter", "Поддержка дополнительных машин", "Add-on car support", "NFSMWUnlimiter.asi",
        "https://github.com/nlgxzef/NFSMWUnlimiter/releases/download/v4.0.1.1337/NFSMW.Unlimiter.v4.0.1.1337.zip",
        "https://github.com/nlgxzef/NFSMWUnlimiter/releases/tag/v4.0.1.1337", 13410530,
        "48E480D1F3AE051A1903F95268313E34395ADBC021FCEA9D91E07CE6272DC944");

    internal static readonly RecommendedMod TexWizard = new("texwizard-mw", "TexWizard_MW", "R-033",
        "TexWizard 1.2", "TexWizard 1.2", "Текстуры SunSet", "SunSet textures", "TexWizard.asi",
        "https://github.com/R-033/texwizard/releases/download/1.2/TexWizard_MW.zip",
        "https://github.com/R-033/texwizard/releases/tag/1.2", 171289,
        "9F9B8AFA11C6E8944EA1A73D8AFD2CA0442373B4B49A8A5C20803091D82D1C88");

    public static IReadOnlyList<RecommendedMod> Load()
    {
        using var manifest = typeof(RecommendedMods).Assembly.GetManifestResourceStream("recommended_mods.json")
            ?? throw new InvalidOperationException("The recommendations catalog is missing.");
        return JsonSerializer.Deserialize<RecommendedMod[]>(manifest) ?? [];
    }

    public static async Task<string> DownloadAsync(RecommendedMod mod, string cacheRoot, CancellationToken cancellationToken)
    {
        var versionDirectory = Path.Combine(cacheRoot, mod.Id, mod.Sha256);
        var archive = Path.Combine(versionDirectory, mod.Name + ".zip");
        if (File.Exists(archive) && await MatchesArchiveAsync(archive, mod, cancellationToken).ConfigureAwait(false))
            return archive;

        Directory.CreateDirectory(versionDirectory);
        var partial = Path.Combine(versionDirectory, Guid.NewGuid().ToString("N") + ".download");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        try
        {
            using var response = await Client.GetAsync(mod.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != mod.Length)
                throw new InvalidDataException("Unexpected archive size.");

            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, useAsync: true))
            {
                await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[64 * 1024];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    received += read;
                    if (received > mod.Length) throw new InvalidDataException("Unexpected archive size.");
                    await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }
            if (!await MatchesArchiveAsync(partial, mod, token).ConfigureAwait(false))
                throw new InvalidDataException("The download does not match the verified archive.");
            token.ThrowIfCancellationRequested();
            File.Move(partial, archive, overwrite: true);
            return archive;
        }
        finally
        {
            try { File.Delete(partial); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> MatchesArchiveAsync(string path, RecommendedMod mod, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return stream.Length == mod.Length
            && Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false))
                .Equals(mod.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static string PrepareInstallArchive(RecommendedMod mod, string archive, CancellationToken token)
    {
        if (mod.Id != "widescreen-fix") return archive;

        var directory = Path.Combine(Path.GetDirectoryName(archive)!, "intro-enabled");
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, Path.GetFileName(archive));
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            File.Copy(archive, temporary);
            using (var package = ZipFile.Open(temporary, ZipArchiveMode.Update))
            {
                var entry = package.GetEntry("scripts/NFSMostWanted.WidescreenFix.ini")
                    ?? throw new InvalidDataException("The Widescreen Fix settings file is missing.");
                using var file = entry.Open();
                string settings;
                using (var reader = new StreamReader(file, leaveOpen: true))
                    settings = reader.ReadToEnd();

                // With this release, skipping the intro can crash the game during startup.
                var updated = Regex.Replace(settings, @"(?m)^(SkipIntro[ \t]*=[ \t]*)1\b", "${1}0");
                if (updated == settings)
                    throw new InvalidDataException("The Widescreen Fix intro setting is missing or unexpected.");
                file.SetLength(0);
                file.Position = 0;
                using var writer = new StreamWriter(file, leaveOpen: true);
                writer.Write(updated);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
