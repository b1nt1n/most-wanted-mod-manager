using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using NfsMwModTool.NewGui;

internal static class UiStateTests
{
    // The regression executable substitutes for the CLI. It only returns synthetic results.
    public static bool TryReplyToFixture(string[] args)
    {
        if (args is not ["install" or "resume" or "mods" or "plan", "--game", var game, ..]
            || !game.StartsWith(Path.Combine(Path.GetTempPath(), "mwmm-ui-state-"), StringComparison.OrdinalIgnoreCase))
            return false;

        if (args[0] == "plan")
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                SourceFingerprint = new string('a', 64), MatchesVersion13 = true, Inspection = new { },
                Files = new[] { new { Status = "new", Target = "scripts/test.asi" } }
            }));
            return true;
        }
        if (args[0] == "mods")
        {
            if (!Directory.Exists(Path.Combine(game, "transaction")))
            {
                Console.WriteLine("[]");
                return true;
            }
            Console.WriteLine(JsonSerializer.Serialize(new[] { new
            {
                HasMetadata = true, State = "awaiting-profile-save", Health = "healthy",
                TransactionPath = Path.Combine(game, "transaction"),
                SourcePath = Path.Combine(Path.GetDirectoryName(game)!, RecommendedMods.Unlimiter.Name + ".zip")
            } }));
            return true;
        }

        var paused = args[0] == "install" && args.Contains("--guided");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Success = !paused, AwaitingProfileSave = paused,
            TransactionPath = Path.Combine(game, "transaction"),
            TransactionState = paused ? "awaiting-profile-save" : "installed"
        }));
        Environment.ExitCode = paused ? 10 : 0;
        return true;
    }

    public static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("mwmm-ui-state-").FullName;
        try
        {
            GuiSettings.UseQaFile(Path.Combine(root, "settings.json"));
            var game = Directory.CreateDirectory(Path.Combine(root, "A")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "B")).FullName;
            Directory.CreateDirectory(Path.Combine(game, "transaction"));
            var original = Path.Combine(root, "Car.zip");
            var another = Path.Combine(root, "Other.zip");
            var archive = Path.Combine(root, RecommendedMods.Unlimiter.Name + ".zip");
            foreach (var file in new[] { original, another, archive, Path.Combine(game, "speed.exe"), Path.Combine(other, "speed.exe") })
                File.WriteAllText(file, "fixture");

            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var cli = Path.ChangeExtension(Assembly.GetEntryAssembly()!.Location, ".exe");
            using var first = new MainForm();
            var form = first;
            void Set(string key, object value) => typeof(MainForm).GetField(key, flags)!.SetValue(form, value);
            object Get(string key) => typeof(MainForm).GetField(key, flags)!.GetValue(form)!;
            object? Call(string method, params object[] args) => typeof(MainForm).GetMethod(method, flags)!.Invoke(form, args);
            ActionButton Find(string name) => (ActionButton)form.Controls.Find(name, true).Single();
            // Exercise the click handlers without ever showing a window.
            void Click(string name) => typeof(Control).GetMethod("OnClick", flags)!.Invoke(Find(name), [EventArgs.Empty]);
            var question = new InstallQuestionInfo("mode", "setup.end", "combobox", "Please choose what to do.",
                ["New Installation", "New Installation (No Profiles)"], true);
            var plan = new ReadOnlyAnalysisResult("QA", 1, 1, 1, 1, [question], 0, 1, 1, false, false, false, [], [], []);
            string? rechecked = null;
            void SelectGame(string path, string mod)
            {
                Set("_gamePath", path);
                Set("_modsLoadedForGamePath", path);
                Set("_modPath", mod);
                Set("_currentPage", "home");
                Set("_installOperationService", new InstallOperationService(cli));
                Set("_analysisService", new ReadOnlyAnalysisService(cli));
                Set("_managedModsService", new ManagedModsService(cli));
                Set("_analysisQueue", new ModAnalysisQueue((_, source, _, _) =>
                {
                    rechecked = source;
                    return Task.FromResult(plan);
                }));
            }
            void RunOperation(bool resume) => Wait((Task)Call("RunInstallOperationAsync", resume)!);
            void Wait(Task operation)
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!operation.IsCompleted && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                if (!operation.IsCompleted) throw new TimeoutException("UI fixture did not finish.");
                operation.GetAwaiter().GetResult();
            }

            SelectGame(game, original);
            Call("OpenInstallReview", original, plan with { Questions = [], QuestionCount = 0,
                BinaryScriptCount = 0, VltScriptCount = 0 });
            RunOperation(false);
            var outcome = (InstallOperationOutcome)Get("_lastOperation");
            SelectGame(game, another);
            Call("OpenInstallReview", another, plan);
            check(outcome.Success && ((string)Call("GetOperationSummary", outcome)!).StartsWith("Car · "),
                "a new review cannot rename the last completed installation");
            Click("wizard-review-next");
            Set("_wizardModPath", Path.Combine(root, "missing.zip"));
            RunOperation(false);
            check(outcome.OperationLogPath.Length > 0
                && !((string)Call("GetOperationDetailsText")!).Contains(outcome.OperationLogPath),
                "an operation without a log never links the previous report");

            SelectGame(game, original);
            Call("OpenInstallReview", archive, plan);
            Click("wizard-review-next");
            Click("install-question-0-option-1");
            var mode = Find("install-question-0-option-1").AccessibilityObject;
            check(mode.Role == AccessibleRole.RadioButton && mode.State.HasFlag(AccessibleStates.Checked),
                "assistive technology can identify the checked wizard option");
            Click("install-question-0-option-0");
            check(!mode.State.HasFlag(AccessibleStates.Checked), "the old option is no longer checked");
            Call("RenderPage", false);
            check(Find("install-question-0-option-0").AccessibilityObject.State.HasFlag(AccessibleStates.Checked),
                "the checked option follows changes and page rebuilds");
            RunOperation(false);
            check(((InstallOperationOutcome)Get("_lastOperation")).AwaitingProfileSave, "the fixture pauses the dependency");
            Set("_modsLoadedForGamePath", game);
            var disabled = new ModManagerEntry("qa", "Widescreen Fix", archive, game, game, DateTimeOffset.UnixEpoch,
                "", 1, 0, 1, true, "disabled", false, []);
            Set("_managedMods", new[] { disabled });
            Call("OpenMods", ManagedModsView.Recommended);
            check(!Find("mwfixes-install").Enabled && !Find("widescreen-fix-install").Enabled
                && form.Controls.Find("recommended-status", true).Length == 1,
                "paused games explain why recommendations cannot be installed");

            Set("_managedMods", Array.Empty<ModManagerEntry>());
            SelectGame(other, another);
            Call("OpenMods", ManagedModsView.Recommended);
            check(Find("mwfixes-install").Enabled, "an unrelated game's pause does not block recommendations");
            byte[] fixture = [1, 2, 3];
            var fix = RecommendedMods.Load().Single(item => item.Id == "mwfixes") with
            {
                DownloadUrl = "fixture://offline", Length = fixture.Length, Sha256 = Convert.ToHexString(SHA256.HashData(fixture))
            };
            var cache = Directory.CreateDirectory(Path.Combine(GuiSettings.RecommendedDownloadsDirectory, fix.Id, fix.Sha256));
            File.WriteAllBytes(Path.Combine(cache.FullName, fix.Name + ".zip"), fixture);
            Wait((Task)Call("InstallRecommendedModAsync", fix)!);
            var latest = (InstallOperationOutcome)Get("_lastOperation");
            check(latest.Success && ((string)Call("GetOperationSummary", latest)!).StartsWith(fix.Name + " · ")
                && latest.OperationLogPath == GuiSettings.Load().LastOperationLogPath
                && ((string)Call("GetOperationDetailsText")!).Contains(latest.TransactionPath),
                "a recommended fix replaces the previous outcome, name and log together");

            Directory.CreateDirectory(Path.Combine(other, "transaction"));
            SelectGame(other, another);
            Call("OpenInstallReview", archive, plan);
            Click("wizard-review-next");
            Click("install-question-0-option-0");
            RunOperation(false);
            Set("_rememberMod", false);
            Call("SaveSettings");
            check(!File.ReadAllText(Path.Combine(root, "settings.json")).Contains("Car.zip"),
                "turning off Remember mod stops persisting the triggering archive");
            Set("_rememberMod", true);
            Call("SaveSettings");
            var otherLog = GuiSettings.Load().LastOperationLogPath;
            using var reopened = new MainForm();
            form = reopened;
            SelectGame(game, another);
            Wait((Task)Call("RefreshManagedModsAsync", false, true)!);
            Call("StartResumeWizard");
            check((string)Get("_currentPage") == "install", "the inventory rediscovers the first game's pause");
            check(!((string)Call("GetOperationDetailsText")!).Contains(otherLog),
                "the paused wizard never presents a different game's log");
            RunOperation(true);
            check(((InstallOperationOutcome)Get("_lastOperation")).Success && rechecked == original
                && GuiSettings.Load().ModPath == original,
                "resuming a dependency rechecks the triggering mod after game switch and restart");
            SelectGame(other, original);
            Wait((Task)Call("RefreshManagedModsAsync", false, true)!);
            Call("StartResumeWizard");
            RunOperation(true);
            check(rechecked == another, "completing the first dependency preserves the second game's original mod");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
