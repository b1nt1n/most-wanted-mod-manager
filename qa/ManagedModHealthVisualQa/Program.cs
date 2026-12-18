using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var showLibrary = args.Contains("--library", StringComparer.OrdinalIgnoreCase);
        var qaRoot = Path.Combine(Path.GetTempPath(), $"mwmm-managed-health-qa-{Guid.NewGuid():N}");
        var gameRoot = Path.Combine(qaRoot, "disposable-game-marker");
        var transactionPath = Path.Combine(qaRoot, "synthetic-transaction");
        Directory.CreateDirectory(gameRoot);
        Directory.CreateDirectory(transactionPath);
        File.WriteAllText(Path.Combine(gameRoot, "speed.exe"), "QA marker only; no game executable or backend operation.");
        var settingsPath = Path.Combine(qaRoot, "settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new
        {
            GamePath = gameRoot,
            ModPath = "",
            Language = "ru",
            RememberGame = true,
            RememberMod = false,
            ShowWarnings = true,
            AutoForgetAfterRemoval = false,
            DarkTheme = false,
            PendingGamePath = "",
            PendingTransactionPath = "",
            LastOperationLogPath = ""
        }));

        try
        {
            var guiAssembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "NfsMwModTool.NewGui.dll"));
            var settingsType = guiAssembly.GetType("NfsMwModTool.NewGui.GuiSettings", throwOnError: true)!;
            settingsType.GetMethod("UseQaFile", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .Invoke(null, [settingsPath]);

            var formType = guiAssembly.GetType("NfsMwModTool.NewGui.MainForm", throwOnError: true)!;
            var entryType = guiAssembly.GetType("NfsMwModTool.NewGui.ModManagerEntry", throwOnError: true)!;
            var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
            form.Text = showLibrary
                ? "Most Wanted Mod Manager — QA (synthetic library; no backend)"
                : "Most Wanted Mod Manager — QA (synthetic file drift; no backend)";

            object?[] entryArguments =
            [
                "qa-drift", showLibrary ? "Road textures and surface reflections" : "QA mod — file changed by another mod",
                Path.Combine(qaRoot, "source"), gameRoot,
                transactionPath, showLibrary ? new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero) : DateTimeOffset.UnixEpoch,
                "изменён другим модом", 4, 0, 4, true,
                "installed", false, Array.Empty<string>()
            ];
            var entryConstructor = entryType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(candidate => candidate.GetParameters().Length == entryArguments.Length);
            var entry = entryConstructor.Invoke(entryArguments);
            SetProperty(entry, entryType, "HasFileDrift", true);
            SetProperty(entry, entryType, "BackendCanEnable", true);
            SetProperty(entry, entryType, "HealthCode", "drifted");
            SetProperty(entry, entryType, "HealthReasons", new[] { "changed-by-other-mod" });
            SetProperty(entry, entryType, "BackendSupportedActions", Array.Empty<string>());

            var entries = Array.CreateInstance(entryType, showLibrary ? 7 : 1);
            entries.SetValue(entry, 0);
            if (showLibrary)
            {
                void AddEntry(int index, string name, string state, int files,
                    bool metadata = true, bool canRecover = false, string health = "healthy")
                {
                    var values = (object?[])entryArguments.Clone();
                    values[0] = $"qa-library-{index}";
                    values[1] = name;
                    values[4] = Path.Combine(qaRoot, $"qa-transaction-{index}");
                    values[5] = new DateTimeOffset(2026, 11, 22 - index, 12, 0, 0, TimeSpan.Zero);
                    values[6] = state;
                    values[7] = values[9] = files;
                    values[10] = metadata;
                    values[11] = state;
                    values[12] = canRecover;
                    var item = entryConstructor.Invoke(values);
                    SetProperty(item, entryType, "HealthCode", health);
                    if (canRecover)
                        SetProperty(item, entryType, "HealthReasons", new[] { "transaction-integrity" });
                    entries.SetValue(item, index);
                }
                AddEntry(1, "Widescreen Fix", "installed", 4);
                AddEntry(2, "Alternative HUD", "disabled", 8);
                AddEntry(3, "Lighting preset", "awaiting-profile-save", 12);
                AddEntry(4, "Garage signage", "recovery-required", 10, canRecover: true, health: "damaged");
                AddEntry(5, "Legacy texture archive", "legacy", 6, metadata: false, health: "legacy");
                AddEntry(6, "Archived effects preset", "rolledback", 9);
            }
            SetField(form, formType, "_currentPage", "mods");
            SetField(form, formType, "_modsView", Enum.Parse(formType.GetField("_modsView",
                BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType, "Managed"));
            SetField(form, formType, "_managedMods", entries);
            SetField(form, formType, "_modsLoadError", "");
            SetField(form, formType, "_modsLoading", false);
            SetField(form, formType, "_modsStatusMessage", "");
            SetField(form, formType, "_modsLoadedForGamePath", gameRoot);
            formType.GetMethod("BuildNavigation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, null);
            formType.GetMethod("RenderPage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, [false]);

            Application.Run(form);
        }
        finally
        {
            DeleteQaRootIfSafe(qaRoot);
        }
    }

    private static void SetField(Form form, Type type, string name, object value) =>
        type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, value);

    private static void SetProperty(object target, Type type, string name, object value) =>
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void DeleteQaRootIfSafe(string path)
    {
        var fullRoot = Path.GetFullPath(path);
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var relative = Path.GetRelativePath(tempRoot, fullRoot);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to clean a QA directory outside the temporary folder.");

        if (Directory.Exists(fullRoot)) Directory.Delete(fullRoot, recursive: true);
    }
}
