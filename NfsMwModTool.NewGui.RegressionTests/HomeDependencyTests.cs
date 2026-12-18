using System.Reflection;
using NfsMwModTool.NewGui;

internal static class HomeDependencyTests
{
    private const string Loader = "This mod contains an ASI plugin, but dinput8.dll is missing. Install an ASI Loader first.";
    private const string CarLoader = "This mod requires an ASI loader, but dinput8.dll is missing.";
    private const string Unlimiter = @"This mod contains scripts\UnlimiterData, but NFSMWUnlimiter.asi is not active. Install Unlimiter first.";
    private const string Binary = "Binary is required by this package but was not found. The game was not changed.";
    private const string VltEd = "VltEd is required by this package but was not found. The game was not changed.";

    public static void Run(Action<bool, string> check)
    {
        var mod = RecommendedMods.Unlimiter;
        check(mod.Name == "NFSMW.Unlimiter.v4.0.1.1337" && mod.Length == 13410530
            && mod.Sha256 == "48E480D1F3AE051A1903F95268313E34395ADBC021FCEA9D91E07CE6272DC944"
            && mod.DownloadUrl.EndsWith("/v4.0.1.1337/" + mod.Name + ".zip", StringComparison.Ordinal),
            "Unlimiter uses the verified archive identity");
        check(MainForm.RequiredHomeMod([Loader])?.Id == "widescreen-fix"
            && MainForm.RequiredHomeMod([CarLoader, Loader, Unlimiter]) == mod
            && MainForm.RequiredHomeMod([Unlimiter, CarLoader, Binary, VltEd]) == null,
            "tools precede Unlimiter and its bundled loader precedes a separate widescreen fix");
        check(MainForm.RequiredHomeMod(["Binary can replace the existing ASI Loader."]) == null
            && MainForm.RequiredHomeMod([Loader, "Game preflight has blocking errors."]) == null
            && MainForm.RequiredHomeMod([Unlimiter, "Managed file changed outside the manager: x"]) == null,
            "loader replacement and unrelated blockers never authorize a download");
        var question = new InstallQuestionInfo("mode", "setup.end", "combobox", "NFSMW Unlimiter: Please choose what to do.",
            ["New Installation", "Continue Installation", "New Installation (No Profiles)", "Upgrade / Dirty Installation"], true);
        var plan = new ReadOnlyAnalysisResult("QA", 1, 1, 1, 1, [question], 0, 1, 1,
            false, false, false, [], [], []) { MatchesVersion13 = true };
        check(MainForm.CanReviewUnlimiter(plan) && !MainForm.UseQuickInstall(plan)
            && !MainForm.CanReviewUnlimiter(plan with { Questions = [] })
            && !MainForm.CanReviewUnlimiter(plan with { Blocked = true })
            && !MainForm.CanReviewUnlimiter(plan with { RequiresExplicitUpgrade = true })
            && !MainForm.CanReviewUnlimiter(plan with { VltScriptCount = 0 }),
            "Unlimiter needs a clean guided review with an explicit profile choice");

        var root = Directory.CreateTempSubdirectory("mwmm-dependency-ui-").FullName;
        var original = Path.Combine(root, "R35.zip");
        var archive = Path.Combine(root, mod.Name + ".zip");
        var marker = Path.Combine(root, "speed.exe");
        var settings = Path.Combine(root, "qa.json");
        try
        {
            foreach (var file in new[] { original, archive, marker }) File.WriteAllText(file, "fixture");
            GuiSettings.UseQaFile(settings);
            using var form = new MainForm();
            form.Show();
            Application.DoEvents();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            void Set(string name, object value) => typeof(MainForm).GetField(name, flags)!.SetValue(form, value);
            object? Call(string name, params object[] args) => typeof(MainForm).GetMethod(name, flags)!.Invoke(form, args);
            ActionButton Find(string name) => (ActionButton)form.Controls.Find(name, true).Single();
            Set("_gamePath", root);
            Set("_modsLoadedForGamePath", root);
            Set("_modPath", original);
            Set("_analysisState", Enum.Parse(typeof(MainForm).GetNestedType("HomeAnalysisState", BindingFlags.NonPublic)!, "Blocked"));
            var disabled = new ModManagerEntry("qa", mod.Name, archive, root, root, DateTimeOffset.UnixEpoch,
                "", 1, 0, 1, true, "disabled", false, []);
            foreach (var english in new[] { false, true })
            {
                Set("_english", english);
                Set("_managedMods", Array.Empty<ModManagerEntry>());
                void Show(params string[] conflicts)
                {
                    Set("_analysis", plan with { Blocked = true, Conflicts = conflicts });
                    Call("UpdateHomePage", false);
                }
                var button = Find("get-component");
                Show(Unlimiter, CarLoader, Binary, VltEd);
                check(button.Visible && button.Text == (english ? "Download and set up" : "Скачать и настроить"),
                    "mixed dependencies open tool setup first");
                Show(Loader);
                check(button.Visible && button.Text.Contains("Widescreen Fix"), "missing loader offers Widescreen Fix");
                Set("_managedMods", new[] { disabled with { Name = "NFSMostWanted.WidescreenFix" } });
                Show(CarLoader);
                check(button.Text.StartsWith(english ? "Enable" : "Включить"), "disabled widescreen fix is reused");
                Set("_managedMods", Array.Empty<ModManagerEntry>());
                Show(Unlimiter, CarLoader);
                check(button.Visible && button.Text.Contains("Unlimiter") && !Find("install").Visible
                    && !form.Controls.Find("replace-conflicts", true).Single().Visible,
                    "Home offers guided setup without a global replacement permission");
                Set("_managedMods", new[] { disabled });
                Show(Unlimiter);
                check(button.Text.StartsWith(english ? "Enable" : "Включить"), "disabled Unlimiter offers enable, not reinstall");
                Set("_managedMods", new[] { disabled with { BackendCanEnable = false } });
                Show(Unlimiter);
                check(button.Text == (english ? "My mods" : "Мои моды"), "unsafe enable opens management");
                Set("_managedMods", new[] { disabled with { HealthCode = "damaged" } });
                Show(Unlimiter);
                check(button.Text == (english ? "Recovery" : "Восстановление"), "damaged dependency opens recovery");
                Set("_managedMods", new[] { disabled with { State = "rolledback" } });
                Show(Unlimiter);
                check(button.IconName == "download", "history alone does not mean an active mod");
            }
            Call("OpenInstallReview", archive, plan);
            check(Find("wizard-home").Text == "Back to mod" && Find("wizard-review-next").Enabled,
                "Unlimiter review provides a direct return");
            Find("wizard-review-next").PerformClick();
            check(Call("ValidateInstallAnswers") is string && !Find("install-question-0-option-2").Selected,
                "no profile option is preselected");
            Find("install-question-0-option-0").PerformClick();
            var answers = (Dictionary<string, string>)Call("BuildInstallAnswers")!;
            Call("SaveSettings");
            check(answers["mode"] == "New Installation" && !answers.ContainsKey("__mwmm_skip_profile_save")
                && GuiSettings.Load().ModPath == original, "guided answers and remembered user archive stay separate");

            Set("_currentPage", "home");
            Set("_managedMods", new[] { disabled with { BackendCanEnable = false } });
            Set("_analysis", plan with { Blocked = true, Conflicts = [Unlimiter] });
            foreach (var changed in new[] { true, false })
            {
                var refresh = new TaskCompletionSource();
                Set("_modsLoadedForGamePath", "");
                Set("_modsLoading", true);
                Set("_modsRefreshTask", refresh.Task);
                Call("RenderPage", false);
                Find("get-component").PerformClick();
                Application.DoEvents();
                check(!Find("get-component").Enabled, "one click waits for the current inventory request");
                if (changed) Set("_analysis", plan with { Blocked = true, Conflicts = [Unlimiter] });
                Set("_modsLoadedForGamePath", root);
                Set("_modsLoading", false);
                refresh.SetResult();
                Application.DoEvents();
                check((string)typeof(MainForm).GetField("_currentPage", flags)!.GetValue(form)! == (changed ? "home" : "mods"),
                    changed ? "changed selection cancels the queued action" : "the first click uses the refreshed dependency state");
            }
        }
        finally
        {
            foreach (var file in new[] { original, archive, marker, settings, settings + ".bak" }) File.Delete(file);
            Directory.Delete(root);
        }
    }
}
