#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Globalization;
using System.Threading;

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: NfsMwVltProbe.Net48.exe <NFS-VltEd.exe>");
    return 1;
}

var mode = args[0].ToLowerInvariant();
var assemblyPath = Path.GetFullPath(mode is "load" or "parse" or "execute" or "stage-save" ? args.ElementAtOrDefault(1) ?? "" : args[0]);
if (!File.Exists(assemblyPath))
{
    Console.Error.WriteLine("VltEd assembly does not exist: " + assemblyPath);
    return 1;
}
var assemblyDirectory = Path.GetDirectoryName(assemblyPath);
Directory.SetCurrentDirectory(assemblyDirectory);
// ModScript numeric literals are consistently written with a dot.  Do not
// inherit a Windows UI locale such as ru-RU, where VltEd would parse them as
// invalid values and report hundreds of false command failures.
Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
AppDomain.CurrentDomain.AssemblyResolve += (_, eventArgs) =>
{
    var name = new AssemblyName(eventArgs.Name).Name + ".dll";
    var candidate = Path.Combine(assemblyDirectory, name);
    return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
};

try
{
    var assembly = Assembly.LoadFrom(assemblyPath);
    if (mode == "load") return ProbeDatabaseLoad(assembly, args.ElementAtOrDefault(2));
    if (mode == "parse") return ProbeScriptParser(assembly, args.ElementAtOrDefault(2));
    if (mode == "execute") return ProbeScriptExecute(assembly, args.ElementAtOrDefault(2), args.ElementAtOrDefault(3));
    if (mode == "stage-save") return ProbeStageSave(assembly, args.ElementAtOrDefault(2), args.ElementAtOrDefault(3), args.ElementAtOrDefault(4));
    Console.WriteLine("Assembly: " + assembly.FullName);
    var matches = 0;
    foreach (var type in assembly.GetTypes())
    {
        MethodInfo[] methods;
        try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly); }
        catch { continue; }
        foreach (var method in methods)
        {
            try
            {
                var parameters = method.GetParameters();
                var load = parameters.Length == 4 && parameters[0].ParameterType.IsEnum
                    && parameters[1].ParameterType == typeof(string) && parameters[2].ParameterType == typeof(string);
                var save = parameters.Length == 3 && parameters[0].ParameterType == typeof(bool)
                    && parameters[1].ParameterType == typeof(string);
                var parse = parameters.Length == 1 && parameters[0].ParameterType == typeof(string)
                    && typeof(IEnumerable).IsAssignableFrom(method.ReturnType);
                if (!load && !save && !parse) continue;
                Console.WriteLine("TYPE " + type.FullName);
                Console.WriteLine("  " + method);
                matches++;
            }
            catch { }
        }
    }
    Console.WriteLine("Matches=" + matches);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 2;
}

static int ProbeDatabaseLoad(Assembly assembly, string? gamePath)
{
    if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        throw new DirectoryNotFoundException("game path is missing or does not exist");
    var owner = assembly.GetTypes().FirstOrDefault(x => x.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) is not null)
        ?? throw new InvalidOperationException("database owner type was not found");
    Console.WriteLine("Required files:");
    foreach (var relative in new[] { @"GLOBAL\attributes.bin", @"GLOBAL\fe_attrib.bin", @"GLOBAL\gameplay.bin", @"GLOBAL\GLOBALA.BUN", @"GLOBAL\GlobalB.lzc", @"FRONTEND\FrontB.lzc" })
        Console.WriteLine($"  {relative}: {File.Exists(Path.Combine(gamePath, relative))}");
    var databaseProperty = owner.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!;
    var databaseType = databaseProperty.PropertyType;
    var toolVersion = assembly.GetName().Version ?? new Version(4, 6);
    InvokeStatic(assembly, "A." + (char)0x16 + (char)0x04 + (char)0x09, new[] { toolVersion });
    InvokeStatic(assembly, "A." + (char)0x18 + (char)0x04 + (char)0x09, new object[] { $"{toolVersion.Major}.{toolVersion.Minor}" });
    // UI culture setup is deliberately skipped in the headless probe; it is
    // not needed to load the MW database and some obfuscated setter wrappers
    // assume WinForms-owned state.
    InvokeStaticNoArgs(assembly, "A." + (char)0x10 + (char)0x14);
    InvokeStaticNoArgs(assembly, "A." + (char)0x07 + (char)0x14);
    InvokeStaticNoArgs(assembly, "A." + (char)0x0E + (char)0x04 + (char)0x09);
    InvokeStaticBool(assembly, "A." + (char)0x13 + (char)0x04 + (char)0x09, false);
    // Keep the probe independent from MainForm. Its Database property is a UI
    // convenience and is not present on every form; the VLT engine is the
    // database type itself.
    var load = databaseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(x => { try { var p = x.GetParameters(); return p.Length == 4 && p[0].ParameterType.IsEnum && p[1].ParameterType == typeof(string) && p[2].ParameterType == typeof(string); } catch { return false; } })
        ?? throw new InvalidOperationException("database load method was not found");
    var enumType = load.GetParameters()[0].ParameterType;
    foreach (var detectorType in assembly.GetTypes())
    {
        MethodInfo[] detectorMethods;
        try { detectorMethods = detectorType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly); }
        catch { continue; }
        foreach (var detector in detectorMethods)
        {
            try
            {
                var parameters = detector.GetParameters();
                if (parameters.Length != 1 || parameters[0].ParameterType != typeof(string) || detector.ReturnType != enumType) continue;
                var value = detector.Invoke(detector.IsStatic ? null : Activator.CreateInstance(detectorType), new object[] { Path.GetFullPath(gamePath) });
                Console.WriteLine("Detected game enum: " + value + " (" + Convert.ToInt32(value) + ")");
                goto detector_done;
            }
            catch { }
        }
    }
detector_done:
    var gameEnum = Enum.ToObject(enumType, 3);
    var fileSets = new[]
    {
        new[] { "db", "frontend", "cars", "commerce" },
        new[] { "attributes", "commerce", "fe_attrib", "cars_vault", "gameplay", "gameplay.lzc" },
        new[] { "attributes", "fe_attrib", "gameplay" },
        new[] { "attributes.bin", "fe_attrib.bin", "gameplay.bin" }
    };
    Console.WriteLine("Database type: " + databaseType.FullName);
    Console.WriteLine("Load method: " + load);
    foreach (var fileSet in fileSets)
    {
        var database = Activator.CreateInstance(databaseType) ?? throw new InvalidOperationException("could not construct database");
        try { load.Invoke(database, new object?[] { gameEnum, Path.GetFullPath(gamePath), "GLOBAL", fileSet }); }
        catch (Exception ex) { Console.WriteLine("Files=" + string.Join(",", fileSet) + " invoke=" + ex.GetBaseException().Message); continue; }
        var success = databaseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(x => x.GetParameters().Length == 0 && x.ReturnType == typeof(bool))
            .Select(x => { try { return x.Invoke(database, null); } catch { return null; } }).FirstOrDefault();
        var loadedFiles = databaseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(x => x.GetParameters().Length == 0 && typeof(System.Collections.IEnumerable).IsAssignableFrom(x.ReturnType) && x.ReturnType != typeof(string));
        var loaded = "";
        if (loadedFiles is not null) { try { loaded = string.Join(",", ((IEnumerable)loadedFiles.Invoke(database, null)!).Cast<object>().Select(x => x.ToString())); } catch { } }
        Console.WriteLine("Files=" + string.Join(",", fileSet) + " loaded=" + success + " entries=" + loaded);
    }
    return 0;
}

static void InvokeStaticNoArgs(Assembly assembly, string typeName)
{
    var type = assembly.GetType(typeName, false);
    if (type is null) return;
    var method = type.GetMethod(((char)0x11).ToString(), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
        null, Type.EmptyTypes, null);
    method?.Invoke(null, null);
}

static void InvokeStaticBool(Assembly assembly, string typeName, bool value)
{
    var type = assembly.GetType(typeName, false);
    if (type is null) return;
    var method = type.GetMethod(((char)0x11).ToString(), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
        null, new[] { typeof(bool) }, null);
    method?.Invoke(null, new object[] { value });
}

static void InvokeStatic(Assembly assembly, string typeName, object[] arguments)
{
    var type = assembly.GetType(typeName, false);
    if (type is null) return;
    var method = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .FirstOrDefault(x => x.Name == ((char)0x11).ToString() && x.GetParameters().Length == arguments.Length);
    method?.Invoke(null, arguments);
}

static int ProbeScriptParser(Assembly assembly, string? scriptPath)
{
    if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
        throw new FileNotFoundException("script path is missing", scriptPath);
    foreach (var type in assembly.GetTypes())
    {
        MethodInfo[] methods;
        try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly); }
        catch { continue; }
        foreach (var method in methods)
        {
            try
            {
                var parameters = method.GetParameters();
                if (parameters.Length != 1 || parameters[0].ParameterType != typeof(string)
                    || method.ReturnType == typeof(string) || !method.ReturnType.IsGenericType
                    || !typeof(IEnumerable).IsAssignableFrom(method.ReturnType)) continue;
                var instance = method.IsStatic ? null : Activator.CreateInstance(type);
                var value = method.Invoke(instance, new object[] { Path.GetFullPath(scriptPath) }) as IEnumerable;
                if (value is null) continue;
                var items = value.Cast<object>().Take(8).ToList();
                if (items.Count == 0) continue;
                Console.WriteLine("Parser type: " + type.FullName);
                Console.WriteLine("Parser method: " + method);
                Console.WriteLine("Items: " + items.Count);
                Console.WriteLine("Item type: " + items[0].GetType().FullName);
                var owner = assembly.GetTypes().FirstOrDefault(x => x.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) is not null);
                var databaseType = owner?.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)?.PropertyType;
                if (databaseType is not null)
                {
                    var scriptType = assembly.GetType("A." + (char)0x12 + (char)0x07, false);
                    if (scriptType is not null)
                    {
                        var commands = items.ToList();
                        var commandListType = typeof(System.Collections.Generic.List<>).MakeGenericType(items[0].GetType());
                        var commandList = Activator.CreateInstance(commandListType)!;
                        var add = commandListType.GetMethod("Add")!;
                        foreach (var item in commands) add.Invoke(commandList, new[] { item });
                        var factory = scriptType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                            .FirstOrDefault(x => x.ReturnType == scriptType && x.GetParameters().Length == 1);
                        Console.WriteLine("Script type: " + scriptType.FullName);
                        Console.WriteLine("Script factory: " + factory);
                        if (factory is not null)
                        {
                            var script = factory.Invoke(null, new[] { commandList });
                            Console.WriteLine("Script factory result: " + (script is null ? "null" : "created"));
                            var execute = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                                .FirstOrDefault(x => x.GetParameters().Length == 2 && x.GetParameters().Any(p => p.ParameterType == databaseType) && x.GetParameters().Any(p => p.ParameterType == scriptType));
                            Console.WriteLine("Batch execute: " + execute);
                        }
                    }
                }
                return 0;
            }
            catch { }
        }
    }
    Console.WriteLine("No parser candidate returned items.");
    return 3;
}

static int ProbeScriptExecute(Assembly assembly, string? gamePath, string? scriptPath)
{
    if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath)) throw new DirectoryNotFoundException("game path is missing or does not exist");
    if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath)) throw new FileNotFoundException("script path is missing", scriptPath);
    var owner = assembly.GetTypes().FirstOrDefault(x => x.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) is not null)
        ?? throw new InvalidOperationException("database owner type was not found");
    var databaseType = owner.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!.PropertyType;
    InvokeStaticNoArgs(assembly, "A." + (char)0x10 + (char)0x14);
    InvokeStaticNoArgs(assembly, "A." + (char)0x07 + (char)0x14);
    var database = Activator.CreateInstance(databaseType) ?? throw new InvalidOperationException("could not construct database");
    var load = databaseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(x => { try { var p = x.GetParameters(); return p.Length == 4 && p[0].ParameterType.IsEnum && p[1].ParameterType == typeof(string) && p[2].ParameterType == typeof(string); } catch { return false; } })
        ?? throw new InvalidOperationException("database load method was not found");
    load.Invoke(database, new object?[] { Enum.ToObject(load.GetParameters()[0].ParameterType, 3), Path.GetFullPath(gamePath), "GLOBAL", new[] { "attributes.bin", "fe_attrib.bin", "gameplay.bin" } });
    var parserType = assembly.GetType("A." + (char)0x02 + (char)0x07, false)
        ?? throw new InvalidOperationException("VLT parser type was not found");
    var parser = Activator.CreateInstance(parserType) ?? throw new InvalidOperationException("could not construct VLT parser");
    var parse = parserType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .First(x => x.Name == ((char)0x11).ToString() && x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType == typeof(string));
    var items = ((IEnumerable)parse.Invoke(parser, new object[] { Path.GetFullPath(scriptPath) })!).Cast<object>().ToList();
    var scriptType = assembly.GetType("A." + (char)0x12 + (char)0x07, false) ?? throw new InvalidOperationException("VLT script type was not found");
    var commandListType = typeof(System.Collections.Generic.List<>).MakeGenericType(items[0].GetType());
    var commandList = Activator.CreateInstance(commandListType)!;
    var add = commandListType.GetMethod("Add")!;
    foreach (var item in items) add.Invoke(commandList, new[] { item });
    var factory = scriptType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).First(x => x.ReturnType == scriptType && x.GetParameters().Length == 1);
    var script = factory.Invoke(null, new[] { commandList })!;
    var execute = parserType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .First(x => x.GetParameters().Length == 2 && x.GetParameters().Any(p => p.ParameterType == scriptType) && x.GetParameters().Any(p => p.ParameterType == databaseType));
    var parameters = execute.GetParameters();
    var invokeArgs = parameters[0].ParameterType == scriptType ? new object[] { script, database } : new object[] { database, script };
    execute.Invoke(null, invokeArgs);
    var commandErrors = CollectCommandErrors(items);
    var changed = databaseType.GetProperty("UnsavedChanges", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(database);
    Console.WriteLine("Parsed commands: " + items.Count);
    Console.WriteLine("Batch execute: " + execute);
    Console.WriteLine("UnsavedChanges: " + changed);
    Console.WriteLine("Save called: false");
    foreach (var error in commandErrors) Console.WriteLine("VLT-ERROR: " + error);
    Console.WriteLine("VLT command errors: " + commandErrors.Count);
    return commandErrors.Count == 0 ? 0 : 3;
}

static int ProbeStageSave(Assembly assembly, string? gamePath, string? scriptPath, string? stagingPath)
{
    if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath)) throw new DirectoryNotFoundException("game path is missing or does not exist");
    if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath)) throw new FileNotFoundException("script path is missing", scriptPath);
    if (string.IsNullOrWhiteSpace(stagingPath)) throw new ArgumentException("staging path is required");
    stagingPath = Path.GetFullPath(stagingPath);
    if (Directory.Exists(stagingPath) && Directory.EnumerateFileSystemEntries(stagingPath).Any()) throw new IOException("staging path must be empty");
    Directory.CreateDirectory(stagingPath);

    var owner = assembly.GetTypes().FirstOrDefault(x => x.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) is not null)
        ?? throw new InvalidOperationException("database owner type was not found");
    var databaseType = owner.GetProperty("Database", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!.PropertyType;
    InvokeStaticNoArgs(assembly, "A." + (char)0x10 + (char)0x14);
    InvokeStaticNoArgs(assembly, "A." + (char)0x07 + (char)0x14);
    var database = Activator.CreateInstance(databaseType) ?? throw new InvalidOperationException("could not construct database");
    var load = databaseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(x => { try { var p = x.GetParameters(); return p.Length == 4 && p[0].ParameterType.IsEnum && p[1].ParameterType == typeof(string) && p[2].ParameterType == typeof(string); } catch { return false; } })
        ?? throw new InvalidOperationException("database load method was not found");
    load.Invoke(database, new object?[] { Enum.ToObject(load.GetParameters()[0].ParameterType, 3), Path.GetFullPath(gamePath), "GLOBAL", new[] { "attributes.bin", "fe_attrib.bin", "gameplay.bin" } });

    var parserType = assembly.GetType("A." + (char)0x02 + (char)0x07, false) ?? throw new InvalidOperationException("VLT parser type was not found");
    var parser = Activator.CreateInstance(parserType) ?? throw new InvalidOperationException("could not construct VLT parser");
    var parse = parserType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).First(x => x.Name == ((char)0x11).ToString() && x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType == typeof(string));
    var items = ((IEnumerable)parse.Invoke(parser, new object[] { Path.GetFullPath(scriptPath) })!).Cast<object>().ToList();
    var scriptType = assembly.GetType("A." + (char)0x12 + (char)0x07, false) ?? throw new InvalidOperationException("VLT script type was not found");
    var commandListType = typeof(System.Collections.Generic.List<>).MakeGenericType(items[0].GetType());
    var commandList = Activator.CreateInstance(commandListType)!;
    var add = commandListType.GetMethod("Add")!;
    foreach (var item in items) add.Invoke(commandList, new[] { item });
    var factory = scriptType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).First(x => x.ReturnType == scriptType && x.GetParameters().Length == 1);
    var script = factory.Invoke(null, new[] { commandList })!;
    var execute = parserType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .First(x => x.GetParameters().Length == 2 && x.GetParameters().Any(p => p.ParameterType == scriptType) && x.GetParameters().Any(p => p.ParameterType == databaseType));
    execute.Invoke(null, execute.GetParameters()[0].ParameterType == scriptType ? new object[] { script, database } : new object[] { database, script });

    var commandErrors = CollectCommandErrors(items);
    if (commandErrors.Count > 0)
    {
        foreach (var error in commandErrors) Console.WriteLine("VLT-ERROR: " + error);
        Console.WriteLine("MWMM-VLT-RESULT status=failed save=not-attempted commands=" + items.Count + " errors=" + commandErrors.Count);
        return 3;
    }

    var save = databaseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(x => { try { var p = x.GetParameters(); return p.Length == 3 && p[0].ParameterType == typeof(bool) && p[1].ParameterType == typeof(Func<string, string>) && p[2].ParameterType == typeof(Action<string, MemoryStream>); } catch { return false; } })
        ?? throw new InvalidOperationException("database save method was not found");
    var destination = stagingPath;
    string MapSavePath(string value)
    {
        var relative = value;
        if (Path.IsPathRooted(relative)) relative = RelativePath(Path.GetFullPath(gamePath), relative);
        relative = relative.TrimStart('\\', '/');
        var mapped = Path.Combine(destination, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(mapped));
        return mapped;
    }
    var unsavedBeforeSave = ReadBooleanProperty(databaseType, database, "UnsavedChanges");
    var saveResult = save.Invoke(database, new object?[] { true, new Func<string, string>(MapSavePath), null });
    var outputs = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).Select(x => RelativePath(destination, x)).OrderBy(x => x).ToList();
    var unsavedAfterSave = ReadBooleanProperty(databaseType, database, "UnsavedChanges");
    if (saveResult is bool saved && !saved)
    {
        Console.WriteLine("VLT-ERROR: VltEd save method returned false.");
        Console.WriteLine("MWMM-VLT-RESULT status=failed save=returned-false commands=" + items.Count + " errors=1");
        return 4;
    }
    if (unsavedBeforeSave == true && outputs.Count == 0)
    {
        Console.WriteLine("VLT-ERROR: VltEd reported pending changes but produced no staged database file.");
        Console.WriteLine("MWMM-VLT-RESULT status=failed save=no-staged-output commands=" + items.Count + " errors=1");
        return 4;
    }
    if (unsavedAfterSave == true)
    {
        Console.WriteLine("VLT-ERROR: VltEd still reports unsaved changes after save.");
        Console.WriteLine("MWMM-VLT-RESULT status=failed save=still-dirty commands=" + items.Count + " errors=1");
        return 4;
    }
    Console.WriteLine("Parsed commands: " + items.Count);
    Console.WriteLine("Save method: " + save);
    Console.WriteLine("Staged files: " + outputs.Count);
    foreach (var output in outputs) Console.WriteLine("  " + output + " (" + new FileInfo(Path.Combine(destination, output)).Length + " bytes)");
    Console.WriteLine("Game files changed: false");
    Console.WriteLine("MWMM-VLT-RESULT status=completed save=verified commands=" + items.Count + " staged=" + outputs.Count + " errors=0");
    return 0;
}

static bool? ReadBooleanProperty(Type type, object instance, string name)
{
    var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    return property?.PropertyType == typeof(bool) ? (bool?)property.GetValue(instance) : null;
}

static List<string> CollectCommandErrors(IEnumerable commands)
{
    var errors = new List<string>();
    foreach (object command in commands)
    {
        try
        {
            var resultType = FindCommandResultType(command.GetType());
            if (resultType is null)
            {
                errors.Add("Cannot verify the result type for " + DescribeCommand(command) + ".");
                continue;
            }
            var failed = resultType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .FirstOrDefault(x => x.IsSpecialName && x.ReturnType == typeof(bool) && x.GetParameters().Length == 0);
            var messages = resultType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .FirstOrDefault(x => x.ReturnType == typeof(string) && x.GetParameters().Length == 1
                    && x.GetParameters()[0].ParameterType.IsArray
                    && x.GetParameters()[0].ParameterType.GetElementType()!.IsEnum);
            if (failed is null || messages is null)
            {
                errors.Add("Cannot verify the error API for " + DescribeCommand(command) + ".");
                continue;
            }
            if (!(bool)failed.Invoke(command, null)!) continue;
            var enumType = messages.GetParameters()[0].ParameterType.GetElementType()!;
            var detail = messages.Invoke(command, new object[] { Array.CreateInstance(enumType, 0) }) as string;
            errors.Add(DescribeCommand(command) + ": " + (string.IsNullOrWhiteSpace(detail) ? "VltEd reported a command error." : detail));
        }
        catch (Exception ex)
        {
            errors.Add("Cannot verify " + DescribeCommand(command) + ": " + ex.GetBaseException().Message);
        }
    }
    return errors;
}

static Type? FindCommandResultType(Type commandType)
{
    for (var type = commandType; type is not null; type = type.BaseType)
    {
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var hasErrorFlag = methods.Any(x => x.IsSpecialName && x.ReturnType == typeof(bool) && x.GetParameters().Length == 0);
        var hasMessages = methods.Any(x => x.ReturnType == typeof(string) && x.GetParameters().Length == 1
            && x.GetParameters()[0].ParameterType.IsArray && x.GetParameters()[0].ParameterType.GetElementType()!.IsEnum);
        if (hasErrorFlag && hasMessages) return type;
    }
    return null;
}

static string DescribeCommand(object command)
{
    var type = command.GetType();
    var script = type.GetProperty("ScriptName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(command) as string;
    var line = type.GetProperty("LineNumber", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(command);
    return !string.IsNullOrWhiteSpace(script) && line is not null ? script + ", line " + line : command.ToString() ?? type.FullName ?? "command";
}

static string RelativePath(string root, string path)
{
    var baseUri = new Uri(Path.GetFullPath(root).TrimEnd('\\') + "\\");
    var pathUri = new Uri(Path.GetFullPath(path));
    return Uri.UnescapeDataString(baseUri.MakeRelativeUri(pathUri).ToString()).Replace('/', '\\');
}
