using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        var qaRoot = Path.Combine(Path.GetTempPath(), $"mwmm-manager-close-wait-qa-{Guid.NewGuid():N}");
        var gameRoot = Path.Combine(qaRoot, "disposable-game-marker");
        Directory.CreateDirectory(gameRoot);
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
            DarkTheme = true,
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
            var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
            form.Text = "Most Wanted Mod Manager — simulated safe wait (no backend running)";

            SetField(form, formType, "_currentPage", "mods");
            SetField(form, formType, "_managerOperationRunning", true);
            SetField(form, formType, "_modsStatusMessage", "Выполняю тестовое действие…");
            SetField(form, formType, "_modsLoadError", "");
            SetField(form, formType, "_modsLoading", false);
            SetField(form, formType, "_modsLoadedForGamePath", gameRoot);
            var modsView = formType.GetField("_modsView", BindingFlags.Instance | BindingFlags.NonPublic)!;
            modsView.SetValue(form, Enum.Parse(modsView.FieldType, "Managed"));
            formType.GetMethod("BuildNavigation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, null);
            formType.GetMethod("RenderPage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, [false]);

            var firstCloseAttempt = true;
            form.FormClosing += (_, e) =>
            {
                if (firstCloseAttempt)
                {
                    firstCloseAttempt = false;
                    return;
                }

                SetField(form, formType, "_managerOperationRunning", false);
                SetField(form, formType, "_closeAfterManagerOperation", false);
                e.Cancel = false;
            };

            Application.Run(form);
        }
        finally
        {
            DeleteQaRootIfSafe(qaRoot);
        }
    }

    private static void SetField(Form form, Type formType, string name, object value) =>
        formType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, value);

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
