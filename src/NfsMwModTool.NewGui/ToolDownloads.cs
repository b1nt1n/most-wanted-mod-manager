using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal sealed record ToolPackage(string Kind, string Name, string Source, string FileName,
    string DownloadUrl, string AuthorUrl, int Length, string Sha256)
{
    internal static readonly ToolPackage Binary = new("binary", "Binary 2.8.3", "GitHub", "Binary_v2.8.3.zip",
        "https://github.com/SpeedReflect/Binary/releases/download/v2.8.3/Binary_v2.8.3.zip",
        "https://github.com/SpeedReflect/Binary/releases/tag/v2.8.3", 3538050,
        "91A9DF678C0451C438F0557D100907DBF623A13ABFDDEBB0C769F903759E55D0");
    internal static readonly ToolPackage VltEd = new("vlt", "NFS-VltEd 4.6", "MEGA", "NFS-VltEd 4.6.7z",
        "https://mega.nz/file/7fpQEboB#i7pvOuI1-X1ATczJLTLs6oPn9TJfaNiC1tVxxq411xI",
        "https://nfs-tools.blogspot.com/2019/02/nfs-vlted-v46-released.html", 1244912,
        "7BBE25EB6567F376F883B5880396D6AAF1A7A55F7B0889E7A44C664C376D8ED4");
    internal static readonly ToolPackage[] All = [Binary, VltEd];

    internal bool Ready(ComponentStatus status) => Kind == "binary" ? status.Binary : status.VltEd;

    internal static ToolPackage[] Required(IReadOnlyList<string> issues) =>
        All.Where(tool => issues.Any(issue => issue.StartsWith(
            tool == Binary ? "Binary is required" : "VltEd is required", StringComparison.OrdinalIgnoreCase))).ToArray();
}

internal static class ToolDownloads
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { MaxResponseContentBufferSize = 64 * 1024 };

    internal static async Task<byte[]> FetchAsync(ToolPackage tool, IProgress<int>? progress,
        CancellationToken token, HttpClient? client = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        ct.ThrowIfCancellationRequested();
        client ??= Client;
        var link = new Uri(tool.DownloadUrl);
        bool mega = tool.Kind == "vlt";
        var url = mega ? await GetPublicFileAsync(client, link, tool.Length, ct).ConfigureAwait(false) : link;
        for (int redirect = 0; redirect <= 3; redirect++)
        {
            var host = url.IdnHost;
            bool allowed = mega
                ? host.EndsWith(".userstorage.mega.co.nz", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(".userstorage.mega.nz", StringComparison.OrdinalIgnoreCase)
                : host is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";
            if (!allowed || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0)
                throw new InvalidDataException("Unexpected download host.");

            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                response.Headers.Location is { } next)
            {
                url = new Uri(url, next);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long size && size != tool.Length)
                throw new InvalidDataException("Unexpected archive length.");
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bytes = new byte[tool.Length];
            int previous = -1;
            for (int received = 0; received < bytes.Length;)
            {
                int count = await source.ReadAsync(bytes.AsMemory(received), ct).ConfigureAwait(false);
                if (count == 0) throw new InvalidDataException("Incomplete download.");
                received += count;
                int percentage = received * 100 / bytes.Length;
                if (percentage != previous) progress?.Report(percentage);
                previous = percentage;
            }
            if (await source.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("Oversized download.");
            if (mega) DecodePublicFile(link, bytes);
            ct.ThrowIfCancellationRequested();
            if (Convert.ToHexString(SHA256.HashData(bytes)) != tool.Sha256)
                throw new InvalidDataException("Downloaded archive failed verification.");
            return bytes;
        }
        throw new HttpRequestException("Too many redirects.");
    }

    private static async Task<Uri> GetPublicFileAsync(HttpClient client, Uri link, int size, CancellationToken token)
    {
        // The author published a single file. Only its public handle goes to MEGA.
        var query = new[] { new { a = "g", g = 1, p = link.Segments[^1], ssl = 2 } };
        using var response = await client.PostAsJsonAsync(
            $"https://g.api.mega.co.nz/cs?id={Random.Shared.Next(10000000, 99999999)}", query, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 1 ||
            doc.RootElement[0] is not { ValueKind: JsonValueKind.Object } entry ||
            !entry.TryGetProperty("s", out var length) || !length.TryGetInt32(out var expected) || expected != size ||
            !entry.TryGetProperty("g", out var location) || !Uri.TryCreate(location.GetString(), UriKind.Absolute, out var url))
            throw new HttpRequestException("This public download is unavailable.");
        return url;
    }

    private static void DecodePublicFile(Uri link, byte[] bytes)
    {
        // MEGA public links carry a 32-byte file key in the URL fragment.
        // The first half XOR the second is the AES key. The counter starts at zero.
        var key = Base64Url.DecodeFromChars(link.Fragment.AsSpan(1));
        for (int i = 0; i < 16; i++) key[i] ^= key[i + 16];
        using var aes = Aes.Create();
        aes.Key = key[..16];
        var counters = new byte[(bytes.Length + 15) / 16 * 16];
        for (int offset = 0; offset < counters.Length; offset += 16)
        {
            key.AsSpan(16, 8).CopyTo(counters.AsSpan(offset));
            BinaryPrimitives.WriteInt64BigEndian(counters.AsSpan(offset + 8), offset / 16);
        }
        var mask = aes.EncryptEcb(counters, PaddingMode.None);
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= mask[i];
    }

    internal static async Task<bool> MatchesAsync(FileStream stream, ToolPackage tool, CancellationToken token) =>
        stream.Length == tool.Length && Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) == tool.Sha256;

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token,
        [MarshalAs(UnmanagedType.LPWStr)] out string path);

    internal static async Task<byte[]> WaitForBrowserAsync(ToolPackage tool, CancellationToken token)
    {
        var downloadsId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(downloadsId, 0, IntPtr.Zero, out var downloads) != 0)
            throw new DirectoryNotFoundException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var pattern = Path.GetFileNameWithoutExtension(tool.FileName) + "*" + Path.GetExtension(tool.FileName);
        while (true)
        {
            foreach (var file in Directory.EnumerateFiles(downloads, pattern))
            {
                timeout.Token.ThrowIfCancellationRequested();
                try
                {
                    if (new FileInfo(file).Length != tool.Length) continue;
                    await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                        65536, FileOptions.Asynchronous);
                    if (stream.Length != tool.Length) continue;
                    var data = new byte[tool.Length];
                    await stream.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
                    if (Convert.ToHexString(SHA256.HashData(data)) == tool.Sha256) return data;
                }
                catch (IOException) { } // The browser is still writing or renaming the file.
            }
            await Task.Delay(1100, timeout.Token).ConfigureAwait(false);
        }
    }
}
