using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class MostWantedPackages
{
    // Some releases ship a complete scripts directory for each game.
    private static readonly HashSet<string> OtherEditions = new(StringComparer.OrdinalIgnoreCase)
    {
        "NFSC", "NFS Carbon", "Need for Speed Carbon", "NFSPS", "NFS ProStreet", "Need for Speed ProStreet",
        "NFSU", "NFSU1", "NFS Underground", "Need for Speed Underground", "NFSU2", "NFS Underground 2",
        "Need for Speed Underground 2", "NFSUC", "NFS Undercover", "Need for Speed Undercover", "NFSMW2012",
        "NFSCHDReflections", "NFSPSHDReflections", "NFSUHDReflections", "NFSU2HDReflections"
    };

    public static bool OtherGame(string relative)
    {
        var parts = relative.Split('\\', '/');
        for (var i = 0; i < parts.Length - 1; i++)
            if (OtherEditions.Contains(parts[i])) return true;
        return OtherEditions.Contains(Path.GetFileNameWithoutExtension(parts[^1]));
    }

    internal const string SunSet = @"scripts\SunSet.asi";
    internal const string TexWizard = @"scripts\TexWizard.asi";
    private const string Config = @"scripts\TexWizard.json";
    private const string Pack = @"TexturePacks\SunSet";
    private const string WizardHash = "116E96E5E6F43941324BFF8B420D9BFCFCF6A96D09E116D8C075BF4FF6F9151D";
    private static readonly HashSet<string> ShaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "IDI_CAR_FX", "IDI_GLOSSYWINDOW_FX", "IDI_PARTICLES_FX", "IDI_SCREENFILTER_FX",
        "IDI_SKYBOX_FX", "IDI_TREE_FX", "IDI_WORLDNOFOG_FX", "IDI_WORLDNORMALMAPNOFOG_FX",
        "IDI_WORLDNORMALMAP_FX", "IDI_WORLDPRELIT_FX", "IDI_WORLDREFLECT_FX", "IDI_WORLD_FX"
    };

    public static bool IsShader(string[] parts) => parts.Length >= 2
        && parts[^2].Equals("shaders", StringComparison.OrdinalIgnoreCase) && ShaderNames.Contains(parts[^1]);

    public static void ConfigureWidescreenFix(string root, Dictionary<string, ManifestAsset> entries)
    {
        const string ini = @"scripts\NFSMostWanted.WidescreenFix.ini";
        if (!entries.ContainsKey(@"scripts\NFSMostWanted.WidescreenFix.asi")
            || !entries.TryGetValue(ini, out var asset) || asset.Length > 1024 * 1024) return;

        // SkipIntro=1 can crash version 1.3 at launch. Latin1 keeps every other byte intact.
        var content = File.ReadAllBytes(Path.Combine(root, asset.Source));
        var start = content.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        var text = Encoding.Latin1.GetString(content, start, content.Length - start);
        var misc = false;
        var changed = false;
        foreach (var range in text.AsSpan().Split('\n'))
        {
            var line = text.AsSpan()[range];
            var comment = line.IndexOfAny(';', '#');
            if (comment >= 0) line = line[..comment];
            line = line.TrimEnd();
            if (line.TrimStart().StartsWith("["))
                misc = line.TrimStart().Equals("[MISC]", StringComparison.OrdinalIgnoreCase);
            var equals = line.IndexOf('=');
            if (!misc || equals < 0 || !line[..equals].Trim().Equals("SkipIntro", StringComparison.OrdinalIgnoreCase)
                || !line[(equals + 1)..].Trim().SequenceEqual("1")) continue;

            content[start + range.Start.Value + line.Length - 1] = (byte)'0';
            changed = true;
        }
        if (changed)
            entries[ini] = asset with { GeneratedContent = content, Sha256 = Convert.ToHexString(SHA256.HashData(content)) };
    }

    public static IReadOnlyList<ManifestAsset> WithDependencies(string game, ModManifest manifest,
        Func<string, string?>? dependencyPath = null)
    {
        if (!manifest.Dependencies.Contains("TexWizard")) return manifest.Assets;
        var targets = manifest.Assets.Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ShaderNames.Any(name => !targets.Contains(@"shaders\" + name))
            || !targets.Contains(Pack + @"\meta.json") || !targets.Contains(Pack + @"\TEXTURES.BIN")
            || !targets.Contains(@"scripts\yaml-cpp.dll") || !targets.Contains(@"scripts\SunSetData\Config.yml"))
            throw new InvalidDataException("SunSet is incomplete. Choose the full archive with shaders and textures.");

        dependencyPath ??= relative => InstallEngine.ResolveContainedMetadataPath(game, relative, "TexWizard");
        var plugin = dependencyPath(TexWizard);
        var file = dependencyPath(Config);
        if (targets.Contains(TexWizard) || targets.Contains(Config))
            throw new InvalidDataException("Install TexWizard and SunSet from separate archives.");
        if (!File.Exists(plugin))
            throw new InvalidDataException("TexWizard 1.2 for Most Wanted is required. Install TexWizard_MW.zip first.");
        using var input = File.OpenRead(plugin);
        if (Convert.ToHexString(SHA256.HashData(input)) != WizardHash)
            throw new InvalidDataException("TexWizard version not recognized. Use TexWizard_MW.zip from release 1.2.");

        const string invalid = "TexWizard.json is invalid. Repair TexWizard before installing SunSet.";
        if (!File.Exists(file) || new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException(invalid);
        var original = File.ReadAllBytes(file);
        byte[] content;
        try
        {
            using var stream = new MemoryStream(original);
            if (JsonNode.Parse(stream) is not JsonObject json || json["packs"] is not JsonArray packs)
                throw new InvalidDataException(invalid);
            var present = false;
            foreach (var item in packs)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var path))
                    throw new InvalidDataException(invalid);
                present |= path.Replace('/', '\\').TrimEnd('\\').Equals(Pack, StringComparison.OrdinalIgnoreCase);
            }
            if (!present) packs.Add(Pack);
            content = present ? original : JsonSerializer.SerializeToUtf8Bytes(json, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException(invalid, ex);
        }

        // Both files participate in normal ownership, drift checks and rollback.
        return [.. manifest.Assets,
            new ManifestAsset(TexWizard, TexWizard, WizardHash, input.Length) { ExpectedOriginal = WizardHash },
            new ManifestAsset(Config, Config, Convert.ToHexString(SHA256.HashData(content)), content.Length)
            {
                ExpectedOriginal = Convert.ToHexString(SHA256.HashData(original)), GeneratedContent = content
            }];
    }
}
