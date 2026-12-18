using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;

internal static class Program
{
    private const string RootVariable = "MWMM_WIZARD_VISUAL_QA_ROOT";
    private const string ModName = "NFSMostWanted.WidescreenFix (wizard QA)";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "inspect" or "plan" or "mods" or "install" or "upgrade")
            return FakeBackend(args);

        ApplicationConfiguration.Initialize();
        var root = Path.Combine(Path.GetTempPath(), $"mwmm-wizard-visual-qa-{Guid.NewGuid():N}");
        var game = Path.Combine(root, "game");
        var mod = Path.Combine(root, ModName);
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(mod);
        var gameMarker = Path.Combine(game, "speed.exe");
        var sourceMarker = Path.Combine(mod, "source.txt");
        File.WriteAllText(gameMarker, "QA marker, not an executable. No game writer is used.");
        File.WriteAllText(sourceMarker, "Synthetic visual-QA source. Never copied to the game.");
        var beforeGame = Hash(gameMarker);
        var beforeSource = Hash(sourceMarker);
        Environment.SetEnvironmentVariable(RootVariable, root);
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, JsonSerializer.Serialize(new
        {
            GamePath = game, ModPath = mod, Language = "ru", RememberGame = true,
            RememberMod = true, DarkTheme = true, ShowWarnings = true,
            AutoForgetAfterRemoval = false
        }));

        try
        {
            var assembly = Assembly.Load("NfsMwModTool.NewGui");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            assembly.GetType("NfsMwModTool.NewGui.GuiSettings", true)!.GetMethod("UseQaFile", flags)!
                .Invoke(null, [settings]);
            assembly.GetType("NfsMwModTool.NewGui.Motion", true)!.GetField("ForceReduced", flags)!
                .SetValue(null, !args.Contains("--motion", StringComparer.OrdinalIgnoreCase));
            var formType = assembly.GetType("NfsMwModTool.NewGui.MainForm", true)!;
            using var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
            var self = Environment.ProcessPath ?? throw new InvalidOperationException("QA apphost is unavailable.");
            foreach (var pair in new[]
            {
                ("_analysisService", "ReadOnlyAnalysisService"),
                ("_installOperationService", "InstallOperationService"),
                ("_managedModsService", "ManagedModsService")
            })
            {
                var service = Activator.CreateInstance(assembly.GetType("NfsMwModTool.NewGui." + pair.Item2, true)!, [self]);
                formType.GetField(pair.Item1, flags)!.SetValue(form, service);
            }
            form.Text = "Most Wanted Mod Manager — Wizard visual QA (fake backend only)";
            Console.WriteLine("QA_ROOT=" + root);
            Application.Run(form);
            if (Hash(gameMarker) != beforeGame || Hash(sourceMarker) != beforeSource
                || Directory.GetFiles(game, "*", SearchOption.AllDirectories).Length != 1)
                throw new InvalidOperationException("QA game/source markers unexpectedly changed.");
            Console.WriteLine("PASS fake-backend wizard leaves game and source markers unchanged");
            return 0;
        }
        finally
        {
            var relative = Path.GetRelativePath(Path.GetTempPath(), root);
            if (Path.IsPathRooted(relative) || relative is "." or ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing QA cleanup outside the temporary directory.");
            Directory.Delete(root, recursive: true);
        }
    }

    private static int FakeBackend(string[] args)
    {
        var root = Environment.GetEnvironmentVariable(RootVariable);
        if (string.IsNullOrWhiteSpace(root)) return 90;
        var game = Path.Combine(root, "game");
        var mod = Path.Combine(root, ModName);
        string Option(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : "";
        }
        foreach (var pair in new[] { ("--game", game), ("--mod", mod) })
        {
            var supplied = Option(pair.Item1);
            if (supplied.Length > 0 && !string.Equals(Path.GetFullPath(supplied), pair.Item2, StringComparison.OrdinalIgnoreCase))
                return 91;
        }
        object[] questions =
        [
            new { Id = "qa-choice", Source = "QA ONLY", Kind = "combobox", Required = true,
                Prompt = "Выберите вариант / Choose an option. Этот обязательный вопрос проверяет перенос длинной подписи и сохранение выбора после изменения масштаба окна.",
                Options = new[] { "Стандартный вариант / Standard option", "Расширенный вариант с длинным описанием / Extended option with a long description that must wrap without hiding its ending" } },
            new { Id = "qa-checkbox", Source = "QA ONLY", Kind = "checkbox", Required = true,
                Prompt = "Необязательное включение функции / Enable a feature. Снятый флажок — допустимый явный ответ «Нет».", Options = Array.Empty<string>() },
            new { Id = "qa-notice", Source = "QA ONLY", Kind = "notice", Required = true,
                Prompt = "QA ONLY: это информационное уведомление не требует ответа. Проверка выполняется с подставным backend и не устанавливает игровые файлы.", Options = Array.Empty<string>() }
        ];
        if (args[0] == "inspect")
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Pipeline = "QA synthetic", Entries = new[] { "QA" },
                BinaryScripts = new[] { "QA ONLY" }, VltScripts = Array.Empty<string>(), Questions = questions,
                Warnings = new[] { "QA ONLY: no game writer is used." } }));
            return 0;
        }
        if (args[0] == "plan")
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Blocked = false, RequiresExplicitUpgrade = false,
                Files = new[] { "QA visual data only" }, DatabaseFiles = Array.Empty<string>(), Conflicts = Array.Empty<string>(),
                Steps = new[] { new { Message = "QA ONLY: simulated install review; no files are written." } } }));
            return 0;
        }
        if (args[0] == "mods") { Console.WriteLine("[]"); return 0; }

        var cancel = Option("--cancel-file");
        if (cancel.Length == 0) return 92;
        var relativeCancel = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(cancel));
        if (Path.IsPathRooted(relativeCancel) || relativeCancel is "." or ".."
            || relativeCancel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return 93;
        var timer = Stopwatch.StartNew();
        while (!File.Exists(cancel) && timer.Elapsed < TimeSpan.FromSeconds(60)) Thread.Sleep(50);
        var cancelled = File.Exists(cancel);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Success = !cancelled, AwaitingProfileSave = false, RecoveryRequired = false,
            TransactionPath = Path.Combine(root, "synthetic-transaction"),
            TransactionState = cancelled ? "rolledback" : "installed",
            Messages = new[] { "QA ONLY: synthetic outcome; no game files or backups were written." },
            Errors = Array.Empty<string>(), CopiedFiles = Array.Empty<string>(), Stages = Array.Empty<object>(),
            CancellationRequested = cancelled, TimedOut = false
        }));
        return cancelled ? 2 : 0;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
