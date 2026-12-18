using System.Reflection;
using System.Security.Cryptography;

internal static class ExternalComponents
{
    private static string Root => Environment.GetEnvironmentVariable("MWMM_COMPONENTS_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NfsMwModTool.NewGui", "components");

    // Pin the extracted runtime, so a different archive format or wrapper folder is harmless.
    private static readonly (string Name, string Sha256)[] BinaryFiles =
    [
        ("Binary.exe", "D2805172F33627CADB30FECD3CF2C6D0224FB8CAA677080E87ABDE1EBDFDD694"),
        ("Binary.dll", "262A4443927E61E556BB0429A5F2CAE97827ABEF5B049B85A7104DBFE9B63B33"),
        ("Binary.deps.json", "7A675DEDF3A261ADE704C0E7099AA5D63B48D350BA86A1AAB02B6B4488F78C81"),
        ("Binary.runtimeconfig.json", "24474CC0696D2A527F5635030A43D9B49B0E6993AB4BF01F3C33EC3413303FED"),
        ("CoreExtensions.dll", "6BABEA6ED0194F3BD24D9D7BE7D9A978564279721469E5E012E3E8F7529AE4A2"),
        ("DevIL.dll", "9C9FBB292C9B1367576583D634754B72784B8D827483541385150132031260EB"),
        ("Endscript.dll", "383C8AA0E9A5B2398F32A14F3786E55686D96AF50E381D6B4153D02D4DAD7508"),
        ("ILU.dll", "A3540C29567D2FC092DA49F53858FC54B69D4681BB640A68B0A79511B8FD6622"),
        ("ILWrapper.dll", "EA6DE3373BC66E8FB18E8357EF6C47713C5E987105407F78C4CA236AD39274A2"),
        ("LZCompressLib.dll", "379BF59F8E11E7BB10E154031C7E66F0E13A4E0888A2B658A8F6FAFB9BE8ADC2"),
        ("Microsoft.Win32.SystemEvents.dll", "072C4C3BD30BB673FEF956B577724D194A7BE840458BC9E4428EFE55E4B8E444"),
        ("Nikki.dll", "8FA8907947E29C8FDD6627F13E6F775668399538404264B1C5E6AD148CE3F7DF"),
        ("SpeedReflect.asi", "3EF35D470C3B7E795157D65E78617C164EAAFECF60493A797991629A70A54181"),
        ("System.Drawing.Common.dll", "4DF59BB668FF03F81743403EDB54A0136FA7A20B761FD35B3BA7ACD29A58B73D"),
        (@"mainkeys\mostwanted.txt", "0C6F9AD517384689B300725D48552528065047D2E3F6DF82E6FCBA440DC70EF8")
    ];
    private const string VltEdSha256 = "FE664654F0B1248C978B4E8D6E4CC6A139BA16E3876421C0A12F507E23A743A5";

    public static object Status(string gamePath) => new
    {
        Binary = ToolRunner.FindBinary(gamePath) is not null,
        VltEd = ToolRunner.FindVltEd(gamePath) is not null && ToolRunner.FindVltHost() is not null
    };

    private static void RequireAdapter(string kind)
    {
        var missing = kind switch
        {
            "binary" when ToolRunner.FindBinaryHost() == null => @"tools\binary-host\NfsMwBinaryHost.exe",
            "vlt" when ToolRunner.FindVltHost() == null => @"tools\vlt\NfsMwVltHost.Net48.exe",
            _ => null
        };
        if (missing != null)
            throw new FileNotFoundException($"MWMM file missing: {missing}. Extract the complete MWMM archive again.");
    }

    public static string? Find(string kind)
    {
        var directory = Path.Combine(Root, kind);
        var pointer = Path.Combine(directory, "active");
        if (!File.Exists(pointer)) return null;
        var version = File.ReadAllText(pointer);
        if (!Guid.TryParseExact(version, "N", out _)) return null;
        return FindExecutable(kind, Path.Combine(directory, version));
    }

    public static void Import(string kind, string archivePath, CancellationToken cancellationToken)
    {
        if (kind is not ("binary" or "vlt")) throw new ArgumentException("Unknown component.");
        RequireAdapter(kind);
        if (!File.Exists(archivePath) || Directory.Exists(archivePath))
            throw new ArgumentException("Select a downloaded component archive.");
        using var source = InstallEngine.CreateSourceSnapshot(archivePath, cancellationToken);
        var candidates = Directory.EnumerateDirectories(source.RootPath, "*", SearchOption.AllDirectories)
            .Prepend(source.RootPath)
            .Where(directory => FindExecutable(kind, directory) is not null)
            .Take(2)
            .ToArray();
        if (candidates.Length != 1)
            throw new InvalidDataException(kind == "binary"
                ? "The archive must contain one complete copy of Binary 2.8.3."
                : "The archive must contain one copy of NFS-VltEd 4.6.");
        var componentRoot = candidates[0];
        var destination = Path.Combine(Root, kind);
        var version = Guid.NewGuid().ToString("N");
        var payload = Path.Combine(destination, version);
        var temporaryPointer = Path.Combine(destination, version + ".active");
        try
        {
            Directory.CreateDirectory(payload);
            foreach (var file in Directory.EnumerateFiles(componentRoot, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(payload, Path.GetRelativePath(componentRoot, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            if (kind == "binary")
            {
                foreach (var (name, hash) in BinaryFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    VerifyFile(Path.Combine(payload, name), hash);
                }
            }
            else
                VerifyFile(FindExecutable(kind, payload) ?? throw new InvalidDataException("Missing NFS-VltEd 4.6."), VltEdSha256);

            File.WriteAllText(temporaryPointer, version);
            cancellationToken.ThrowIfCancellationRequested();
            RequireAdapter(kind);
            File.Move(temporaryPointer, Path.Combine(destination, "active"), overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPointer);
            if (Directory.Exists(payload)) Directory.Delete(payload, recursive: true);
            throw;
        }
    }

    private static void VerifyFile(string path, string expected)
    {
        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != expected)
            throw new InvalidDataException($"Component file failed verification: {Path.GetFileName(path)}");
    }

    private static string? FindExecutable(string kind, string directory)
    {
        if (kind == "binary")
        {
            return BinaryFiles.All(file => File.Exists(Path.Combine(directory, file.Name)))
                && IsAssembly(Path.Combine(directory, "Binary.dll"), "Binary", 2, 8, 3)
                ? Path.Combine(directory, "Binary.exe") : null;
        }
        return new[] { "NFS-VltEd.exe", "1NFS-VltEd.exe" }
            .Select(file => Path.Combine(directory, file))
            .FirstOrDefault(file => File.Exists(file) && IsAssembly(file, "NFS-VltEd", 4, 6, 0));
    }

    private static bool IsAssembly(string path, string name, int major, int minor, int build)
    {
        try
        {
            var assembly = AssemblyName.GetAssemblyName(path);
            return assembly.Name == name && assembly.Version is { } version
                && (version.Major, version.Minor, version.Build) == (major, minor, build);
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
