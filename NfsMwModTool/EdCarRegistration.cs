using System.Text;
using System.Text.RegularExpressions;

// Translate standard Ed racer packages into a Binary stage inside the existing transaction.
internal sealed record EdCarRegistration(string Model, string Donor, string Manufacturer, string Paint,
    string Spoiler, bool Skinnable, string Label, string Name, string SourceFolder)
{
    public const string Stage = "MWMM-CarRegistration.end";
    internal const string Dependency = "Ed configuration via Binary";
    private const string Symbols = @"\A[A-Z0-9_]+\z";

    // Only select the documented pair. Never guess between several add-ons or expand recursively.
    internal static string SelectArchiveVariant(string root, CancellationToken token, TimeSpan timeout,
        Action<string, string, CancellationToken, TimeSpan> extract)
    {
        var variants = Directory.GetFiles(root, "*.7z");
        if (variants.Length != 2) return root;
        var addon = variants.FirstOrDefault(path =>
            Path.GetFileName(path).Equals("Add-on Version.7z", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Contains("[Add-on]", StringComparison.OrdinalIgnoreCase));
        if (addon == null) return root;
        var alternative = Path.GetFileName(addon).Replace("Add-on", "Modloader", StringComparison.OrdinalIgnoreCase);
        if (!variants.Any(path => Path.GetFileName(path).Equals(alternative, StringComparison.OrdinalIgnoreCase))) return root;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (variants.Contains(file, StringComparer.OrdinalIgnoreCase)) continue;
            if (Path.GetExtension(file).ToLowerInvariant() is not (".txt" or ".md" or ".png" or ".jpg" or ".jpeg" or ".html" or ".css"))
                return root;
        }
        var inner = Directory.CreateDirectory(Path.Combine(root, $"addon-{Guid.NewGuid():N}")).FullName;
        extract(addon, inner, token, timeout);
        ArchiveSafety.ValidateExtractedTree(root, token);
        return inner;
    }

    public static void Annotate(ModReport inspection)
    {
        inspection.BinaryScripts.Add(Stage);
        inspection.Questions.RemoveAll(question =>
            question.Options.FirstOrDefault()?.Equals("Install Car (Files and Settings)", StringComparison.OrdinalIgnoreCase) == true
            && question.Options.All(option => option.StartsWith("Install Car (", StringComparison.OrdinalIgnoreCase)));
    }

    public static EdCarRegistration? Read(string root, string path)
    {
        var model = Path.GetFileNameWithoutExtension(path).ToUpperInvariant();
        if (model.Length is < 1 or > 13 || !Regex.IsMatch(model, Symbols)) return null;
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Split("//", 2)[0].Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1].Trim();
            else if (line.Split('=', 2, StringSplitOptions.TrimEntries) is [var key, var value]
                && !data.TryAdd(section + "/" + key, value)) return null;
        }
        string Field(string key) => data.GetValueOrDefault(key, "").ToUpperInvariant();
        var manufacturer = Field("INFO/Manufacturer");
        var donor = Field("COLLISION/CopyFrom");
        var paint = Field("INFO/DefaultBasePaint");
        var spoiler = Field("SPOILER/SpoilerSet");
        var name = data.GetValueOrDefault("RESOURCES/Name", "");
        var label = Field("RESOURCES/Label");
        if (Field("INFO/Class") is not ("RACERS" or "RACING" or "PLAYER")
            || Field("INFO/UsageType") is not ("" or "0") || Field("INFO/Skinnable") is not ("0" or "1")
            || donor == model || donor.Length > 13 || manufacturer.Length > 15 || paint.Length > 64
            || !Regex.IsMatch(donor, Symbols) || !Regex.IsMatch(manufacturer, Symbols) || !Regex.IsMatch(paint, Symbols)
            || spoiler is not ("SPOILER" or "SPOILER_CARRERA" or "SPOILER_HATCH" or "SPOILER_PORSCHES" or "SPOILER_NULL")
            || label != $"CARNAME_{manufacturer}_{model}" || !Regex.IsMatch(name, @"\A[A-Za-z0-9 .()+&'_-]{1,80}\z"))
            return null;
        var folder = Path.GetDirectoryName(path)!;
        if (!File.Exists(Path.Combine(folder, $"SECONDARY_LOGO_{model}.dds")) ||
            (manufacturer is not ("TOYOTA" or "MITSUBISHI") &&
                !File.Exists(Path.Combine(folder, $"CARSELECT_MANUFACTURER_{manufacturer}.dds")))) return null;
        return new(model, donor, manufacturer, paint, spoiler, Field("INFO/Skinnable") == "1",
            label, name, Path.GetRelativePath(root, folder));
    }

    public bool Matches(PreparedVltScript? script, List<ManifestAsset> assets)
    {
        if (script == null) return false;
        bool Has(string pattern) => script.DatabaseCommands.Any(line =>
            Regex.IsMatch(line.Trim(), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        bool MatchesModel(string field)
        {
            var command = new Regex($@"^update_field\s+pvehicle\s+{Model}\s+MODEL\s+{field}\s+(.+)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var last = script.DatabaseCommands.Select(line => command.Match(line.Trim())).LastOrDefault(m => m.Success);
            return last != null && last.Groups[1].Value.Equals(Model, StringComparison.OrdinalIgnoreCase);
        }
        return Has($@"^copy_node\s+pvehicle\s+\S+\s+racers\s+{Model}$")
            && Has($@"^copy_node\s+frontend\s+\S+\s+{Manufacturer}\s+{Model}$")
            && MatchesModel("Visual") && MatchesModel("Collision")
            && new[] { "GEOMETRY.BIN", "TEXTURES.BIN" }.All(file =>
                assets.Any(a => a.Target.Equals($@"CARS\{Model}\{file}", StringComparison.OrdinalIgnoreCase)));
    }

    public bool TryReuseManufacturer(IReadOnlyList<string> commands, string error, out int index)
    {
        index = -1;
        var match = Regex.Match(error,
            $@"\AVLT-ERROR: vlt-flattened\.nfsms, line (\d+): The child node '{Manufacturer}' of the class 'frontend' with the same name already exists\.\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var line) || line < 1 || line > commands.Count)
            return false;
        index = line - 1;
        return Regex.IsMatch(commands[index].Trim(), $@"^copy_node\s+frontend\s+\w+\s+\w+\s+{Manufacturer}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public string WriteStage(string snapshot, string game)
    {
        var dir = Directory.CreateDirectory(Path.Combine(snapshot, $"mwmm-registration-{Guid.NewGuid():N}")).FullName;
        var wrapper = Path.Combine(dir, Stage);
        File.WriteAllText(wrapper, """
            [VERSN1]
            {
              "Usage": "User",
              "Game": "MostWanted",
              "Directory": "",
              "Endscript": "register.end",
              "Files": ["FRONTEND\FRONTB.LZC", "GLOBAL\GLOBALB.LZC"],
              "Links": [
                { "LoadType": "Attributes", "PathType": "Absolute", "File": "GLOBAL\attributes.bin" },
                { "LoadType": "FeAttrib", "PathType": "Absolute", "File": "GLOBAL\fe_attrib.bin" },
                { "LoadType": "Labels", "PathType": "Absolute", "File": "LANGUAGES\Labels.bin" }
              ]
            }
            """);
        var commands = new StringBuilder("[VERSN2]\n");
        const string global = @"GLOBAL\GLOBALB.LZC";
        foreach (var table in new[] { "CarTypeInfos", "Collisions", "DBModelParts" })
            commands.AppendLine($"copy_collection {global} {table} {Donor} {Model}");
        commands.AppendLine($"update_collection {global} CarTypeInfos {Model} ManufacturerName {Manufacturer}");
        commands.AppendLine($"update_collection {global} CarTypeInfos {Model} DefaultBasePaint {Paint}");
        commands.AppendLine($"update_collection {global} CarTypeInfos {Model} IsSkinnable {Skinnable}");
        commands.AppendLine($"add_collection {global} SlotOverrides {Model}_PART_SPOILER");
        commands.AppendLine($"update_collection {global} SlotOverrides {Model}_PART_SPOILER InfoMainOverride {Spoiler}");
        const string textures = @"FRONTEND\FRONTB.LZC TPKBlocks";
        foreach (var logo in new[] { "CARSELECT_MANUFACTURER_" + Manufacturer, "SECONDARY_LOGO_" + Model })
        {
            var source = Path.Combine(snapshot, SourceFolder, logo + ".dds");
            if (logo.StartsWith("CARSELECT_MANUFACTURER_", StringComparison.Ordinal) && !File.Exists(source)) continue;
            File.Copy(source, Path.Combine(dir, logo + ".dds"));
            commands.AppendLine($"if collection_exists {textures} DEFAULT");
            commands.AppendLine("do");
            commands.AppendLine($"add_or_replace_texture {textures} DEFAULT {logo} {logo} {logo}.dds");
            commands.AppendLine("else");
            commands.AppendLine($"add_or_replace_texture {textures} FRONTENDTEXTURES {logo} {logo} {logo}.dds");
            commands.AppendLine("end");
        }
        foreach (var file in new[] { @"LANGUAGES\English.bin", @"LANGUAGES\Russian.bin" })
        {
            if (!File.Exists(Path.Combine(game, file))) continue;
            commands.AppendLine($"new negate {file}");
            commands.AppendLine($"add_or_update_string {file} STRBlocks GLOBAL AUTO {Label} \"{Name}\"");
        }
        File.WriteAllText(Path.Combine(dir, "register.end"), commands.ToString());
        return Path.GetRelativePath(snapshot, wrapper);
    }
}
