using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using NfsMwModTool.NewGui;

internal static class ToolSetupTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        CheckPortableFiles(check);
        const string binary = "Binary is required by this package but was not found. The game was not changed.";
        const string vlt = "VltEd is required by this package but was not found. The game was not changed.";
        check(ToolPackage.Required([binary, vlt, binary]).SequenceEqual([ToolPackage.Binary, ToolPackage.VltEd]),
            "two missing tools form one ordered setup without duplicates");
        check(ToolPackage.Required([vlt, "Existing file differs: x"]).SequenceEqual([ToolPackage.VltEd])
            && ToolPackage.Required(["Unsupported file"]).Length == 0,
            "a mod only requests tools named by its preflight");
        check(ToolPackage.Binary.Ready(new ComponentStatus(true, false))
            && !ToolPackage.VltEd.Ready(new ComponentStatus(true, false)), "already installed tools are skipped");

        byte[] bytes = [0, 1, 2, 3, 4];
        var test = ToolPackage.Binary with { Length = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
        using var http = new HttpClient(new DownloadStub());
        var actual = await ToolDownloads.FetchAsync(test, null, CancellationToken.None, http);
        check(bytes.SequenceEqual(actual), "verified archive bytes are returned unchanged");
        foreach (var bad in new[] { test with { Sha256 = "wrong" }, test with { Length = 4 }, test with { Length = 6 } })
        {
            try
            {
                await ToolDownloads.FetchAsync(bad, null, CancellationToken.None, http);
                check(false, "incorrect component reached import");
            }
            catch (InvalidDataException) { check(true, "archive integrity or size mismatch stops import"); }
        }
        try
        {
            await ToolDownloads.FetchAsync(test, null, new CancellationToken(true), http);
            check(false, "a cancelled download must not import");
        }
        catch (OperationCanceledException) { check(true, "component cancellation is observed"); }
        try
        {
            await ToolDownloads.FetchAsync(ToolPackage.VltEd, null, CancellationToken.None, http);
            check(false, "untrusted storage host accepted");
        }
        catch (InvalidDataException) { check(true, "MEGA metadata cannot redirect setup to an unrelated host"); }

        // AES-CTR with a zero key and nonce, one complete block and one extra byte.
        var vector = ToolPackage.VltEd with
        {
            DownloadUrl = "https://mega.nz/file/fixture#" + new string('A', 43),
            Length = 17,
            Sha256 = Convert.ToHexString(SHA256.HashData(new byte[17]))
        };
        using var publicFile = new HttpClient(new DownloadStub(validPublicFile: true));
        var decoded = await ToolDownloads.FetchAsync(vector, null, CancellationToken.None, publicFile);
        check(decoded.SequenceEqual(new byte[17]), "a MEGA public file is verified after decoding its partial final block");
    }

    private static void CheckPortableFiles(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("mwmm-package-");
        try
        {
            string? Missing() => CliLocator.FindMissingFile(root.FullName);
            check(Missing() == "data", "a standalone executable asks for data");
            root.CreateSubdirectory("data");
            check(Missing() == @"data\tools", "missing tools are a package error, not an archive error");
            string[] files = [@"data\NfsMwModTool.exe", @"data\tools\binary-host\NfsMwBinaryHost.exe",
                @"data\tools\vlt\NfsMwVltHost.Net48.exe", @"data\tools\vlt\NfsMwVltHost.Net48.exe.config",
                @"data\tools\7zip\7z.exe", @"data\tools\7zip\7z.dll"];
            foreach (var file in files)
            {
                var path = Path.Combine(root.FullName, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "fixture");
            }
            check(Missing() == null, "optional downloads are not required for first launch");
            foreach (var file in files)
            {
                var path = Path.Combine(root.FullName, file);
                File.Delete(path);
                check(Missing() == file && CliLocator.RepairMessage(file, false).Contains(file)
                    && CliLocator.RepairMessage(file, true).Contains(file), $"identify missing {file} in both languages");
                File.WriteAllText(path, "");
                check(Missing() == file, $"empty {file} is not ready");
                File.WriteAllText(path, "fixture");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class DownloadStub(bool validPublicFile = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = (request.Method == HttpMethod.Post, validPublicFile) switch
                {
                    (true, true) => new StringContent("""[{"s":17,"g":"https://test.userstorage.mega.co.nz/file"}]"""),
                    (true, false) => new StringContent("""[{"s":1244912,"g":"https://userstorage.mega.co.nz.invalid/fake"}]"""),
                    (false, true) => new ByteArrayContent(Convert.FromHexString("66E94BD4EF8A2C3B884CFA59CA342B2E58")),
                    _ => new ByteArrayContent([0, 1, 2, 3, 4])
                }
            });
        }
    }
}
