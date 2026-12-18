using System.Reflection;
using NfsMwModTool.NewGui;

internal static class HudConflictTests
{
    public static void Run(Action<bool, string> check)
    {
        var plan = new ReadOnlyAnalysisResult("QA", 1, 0, 0, 0, [], 0, 1, 0,
            false, false, false, [], [], []);
        var pair = plan with { HasHudConflict = true };
        check(MainForm.UseQuickInstall(plan) && !MainForm.UseQuickInstall(pair) && !pair.Blocked,
            "the HUD pair needs review without blocking installation");

        var root = Directory.CreateTempSubdirectory("mwmm-hud-");
        try
        {
            GuiSettings.UseQaFile(Path.Combine(root.FullName, "settings.json"));
            new GuiSettings { ShowWarnings = false, RememberGame = false, RememberMod = false }.Save();
            using var form = new MainForm();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            void Set(string name, object value) => typeof(MainForm).GetField(name, flags)!.SetValue(form, value);
            Set("_analysis", pair);
            Set("_analysisState", Enum.Parse(typeof(MainForm).GetNestedType("HomeAnalysisState", BindingFlags.NonPublic)!, "Ready"));
            foreach (var english in new[] { false, true })
            {
                Set("_english", english);
                var status = ((string Text, string Icon, Color Color, bool Spinning))
                    typeof(MainForm).GetMethod("GetAnalysisStatus", flags)!.Invoke(form, [true])!;
                check(status.Icon == "triangle-alert" && status.Text.Contains("HUD Adapter")
                    && status.Text.Contains("Widescreen Fix") && status.Text.Contains(english ? "gauges" : "прибор"),
                    $"home explains HUD clipping with warnings off ({(english ? "en" : "ru")})");
            }

            var game = root.CreateSubdirectory("game").FullName;
            var tx = root.CreateSubdirectory("tx");
            var saved = tx.CreateSubdirectory(@"after\scripts").FullName;
            var entry = new ModManagerEntry("qa", "unrelated name", "", game, tx.FullName, DateTimeOffset.UnixEpoch,
                "", 1, 0, 1, true, "disabled", false, []);
            const string hud = "NFSMWHUDAdapter.asi";
            const string wide = "NFSMostWanted.WidescreenFix.asi";
            foreach (var (first, second) in new[] { (hud, wide), (wide, hud) })
            {
                File.WriteAllText(Path.Combine(saved, first), "fixture");
                check(!MainForm.HasHudConflictOnEnable(entry), $"enabling {first} alone is safe");
                File.WriteAllText(Path.Combine(game, second), "fixture");
                check(MainForm.HasHudConflictOnEnable(entry), $"enabling {first} warns about active {second}");
                File.Delete(Path.Combine(game, second));
                File.Delete(Path.Combine(saved, first));
            }
            File.WriteAllText(Path.Combine(saved, hud), "fixture");
            File.WriteAllText(Path.Combine(saved, wide), "fixture");
            check(MainForm.HasHudConflictOnEnable(entry), "restoring both HUD plugins together warns");
        }
        finally { root.Delete(recursive: true); }
    }
}
