using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

if (args.Length is not (3 or 5))
{
    Console.Error.WriteLine("Expected paths to Binary.dll, the launch profile, and the Endscript.");
    return 2;
}

try
{
    var binaryPath = Path.GetFullPath(args[0]);
    var componentPath = Path.GetDirectoryName(binaryPath)!;
    var context = AssemblyLoadContext.Default;
    var resolver = new AssemblyDependencyResolver(binaryPath);
    context.Resolving += (_, name) =>
    {
        var path = resolver.ResolveAssemblyToPath(name) ?? Path.Combine(componentPath, name.Name + ".dll");
        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    };
    Environment.CurrentDirectory = componentPath;
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
    CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture;
    var binary = context.LoadFromAssemblyPath(binaryPath);
    var endscript = context.LoadFromAssemblyPath(Path.Combine(componentPath, "Endscript.dll"));
    Type EndscriptType(string name) => endscript.GetType("Endscript." + name, throwOnError: true)!;

    // The original launcher initializes the hash lists before loading a profile.
    binary.GetType("Binary.Program", throwOnError: true)!
        .GetMethod("SetDependencyPaths", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [componentPath]);
    EndscriptType("Version").GetProperty("Value")!.SetValue(null, binary.GetName().Version);

    var profilePath = Path.GetFullPath(args[1]);
    var scriptPath = Path.GetFullPath(args[2]);
    object?[] launchArguments = [profilePath, null];
    EndscriptType("Core.Launch").GetMethod("Deserialize")!.Invoke(null, launchArguments);
    dynamic launch = launchArguments[1]!;
    launch.ThisDir = Path.GetDirectoryName(profilePath)!;
    if (launch.UsageID.ToString() != "Modder" || !Directory.Exists((string)launch.Directory))
        throw new InvalidDataException("Invalid Binary launch profile.");

    object gameId = launch.GameID;
    dynamic profile = EndscriptType("Profiles.BaseProfile").GetMethod("NewProfile", [gameId.GetType(), typeof(string)])!
        .Invoke(null, [gameId, launch.Directory])!;
    RequireNoErrors((IEnumerable)profile.Load(launch));
    dynamic parser = Activator.CreateInstance(EndscriptType("Core.EndScriptParser"), scriptPath)!;
    object commands = parser.Read();
    dynamic manager = Activator.CreateInstance(EndscriptType("Core.EndScriptManager"), profile, commands, scriptPath)!;
    manager.CommandChase();
    while (!manager.ProcessScript())
    {
        dynamic command = manager.CurrentCommand;
        var names = new List<string>();
        if (command.GetType().Name == "CheckboxCommand") names.AddRange(["no", "yes"]);
        else foreach (var option in command.Options) names.Add((string)option.Name);
        Console.WriteLine((string)command.Description);
        Console.WriteLine($"Select one [{string.Join(", ", names)}]:");
        var answer = Console.ReadLine();
        var choice = names.FindIndex(name => string.Equals(name, answer, StringComparison.OrdinalIgnoreCase));
        if (choice < 0) throw new InvalidDataException($"No valid answer for '{command.Description}'.");
        command.Choice = choice;
    }

    var scriptErrors = new List<string>();
    foreach (dynamic error in manager.Errors)
        scriptErrors.Add($"{error.Filename}:{error.Index}: {error.Error} ({error.Line})");
    RequireNoErrors(scriptErrors);
    if (args.Length == 5) ValidateCar(profile, args[3], args[4], prepare: true);
    RequireNoErrors((IEnumerable)profile.Save());
    if (args.Length == 5)
    {
        dynamic saved = EndscriptType("Profiles.BaseProfile").GetMethod("NewProfile", [gameId.GetType(), typeof(string)])!
            .Invoke(null, [gameId, launch.Directory])!;
        RequireNoErrors((IEnumerable)saved.Load(launch));
        ValidateCar(saved, args[3], args[4], prepare: false);
        Console.WriteLine($"Verified saved car registration: {args[4]}");
    }
    return 0;

    void ValidateCar(dynamic loaded, string donor, string model, bool prepare)
    {
        dynamic map = Activator.CreateInstance(EndscriptType("Core.CollectionMap"), (object)loaded, scriptPath)!;
        const string file = @"GLOBAL\GLOBALB.LZC";
        dynamic info = map.GetCollection(file, "CarTypeInfos", model);
        if (info.UsageType.ToString() != "Racer") throw new InvalidDataException("Expected a racer car.");
        map.GetCollection(file, "Collisions", model);
        map.GetCollection(file, "SlotOverrides", model + "_PART_SPOILER");
        dynamic parts = map.GetCollection(file, "DBModelParts", model);
        var prefix = donor + "_";
        var count = 0;
        foreach (dynamic part in parts.ModelCarParts)
        {
            // Binary clones the collection, but retains the donor's individual part keys.
            string label = part.PartLabel;
            if (prepare && label.StartsWith(prefix, StringComparison.Ordinal))
            {
                label = model + label[donor.Length..];
                part.PartLabel = label;
                foreach (dynamic attribute in part.Attributes)
                    if (attribute.Value is string value && value.StartsWith(prefix, StringComparison.Ordinal))
                        attribute.Value = model + value[donor.Length..];
            }
            if (!label.StartsWith(model + "_", StringComparison.Ordinal))
                throw new InvalidDataException($"Invalid part for {model}: {label}");
            count++;
        }
        if (count == 0) throw new InvalidDataException($"No parts found for {model}.");
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.GetBaseException());
    return 1;
}

static void RequireNoErrors(IEnumerable errors)
{
    var messages = errors.Cast<object>().Select(error => error.ToString()).ToArray();
    if (messages.Length > 0) throw new InvalidDataException(string.Join(Environment.NewLine, messages));
}
