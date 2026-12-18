using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;

ApplicationConfiguration.Initialize();
var root = Path.Combine(Path.GetTempPath(), $"mwmm-dpi-layout-probe-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    var settingsPath = Path.Combine(root, "settings.json");
    File.WriteAllText(settingsPath, "{}");
    var assembly = Assembly.Load("NfsMwModTool.NewGui");
    var flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    assembly.GetType("NfsMwModTool.NewGui.GuiSettings", true)!.GetMethod("UseQaFile", flags)!
        .Invoke(null, [settingsPath]);
    assembly.GetType("NfsMwModTool.NewGui.Motion", true)!.GetField("ForceReduced", flags)!.SetValue(null, true);
    var formType = assembly.GetType("NfsMwModTool.NewGui.MainForm", true)!;
    var entryType = assembly.GetType("NfsMwModTool.NewGui.ModManagerEntry", true)!;
    using var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
    var fakeGame = Path.Combine(root, "game-marker");
    var entries = Array.CreateInstance(entryType, 40);
    for (var i = 0; i < entries.Length; i++)
    {
        var entry = Activator.CreateInstance(entryType,
            [$"qa-{i}", $"QA mod {i:D2} — readable row title", "QA source", fakeGame,
                Path.Combine(root, $"transaction-{i}"), DateTimeOffset.UnixEpoch,
                "установлен", 4, 0, 4, true, "installed", false, Array.Empty<string>()])!;
        entries.SetValue(entry, i);
    }
    Set("_gamePath", fakeGame);
    Set("_modsLoadedForGamePath", fakeGame);
    Set("_managedMods", entries);
    Set("_currentPage", "mods");
    form.Text = "Most Wanted Mod Manager — DPI layout probe (synthetic rows only)";
    var previous = "";
    using var timer = new System.Windows.Forms.Timer { Interval = 500 };
    timer.Tick += (_, _) =>
    {
        var page = (Control)formType.GetField("_page", flags)!.GetValue(form)!;
        var firstRow = page.Controls.Find("managed-mod-row-0", true).FirstOrDefault();
        var title = firstRow?.Controls.OfType<Label>().FirstOrDefault();
        var data = JsonSerializer.Serialize(new
        {
            FormDpi = form.DeviceDpi,
            FormSize = form.ClientSize,
            MinimumSize = form.MinimumSize,
            WorkingArea = Screen.FromControl(form).WorkingArea,
            ScreenCount = Screen.AllScreens.Length,
            AutoScaleDimensions = form.AutoScaleDimensions,
            CurrentAutoScaleDimensions = form.CurrentAutoScaleDimensions,
            PageDpi = page.DeviceDpi,
            PageSize = page.Size,
            RowDpi = firstRow?.DeviceDpi,
            RowSize = firstRow?.Size,
            TitleDpi = title?.DeviceDpi,
            TitleSize = title?.Size,
            TitleFont = title?.Font.Size,
            TitleFontHeight = title?.Font.Height,
            ExpectedTitleFont = 17f * form.DeviceDpi / 96,
            FontMatchesDpi = title is null || Math.Abs(title.Font.Size - 17f * form.DeviceDpi / 96) < 0.01f
        });
        if (data == previous) return;
        previous = data;
        Console.WriteLine(data);
    };
    form.Shown += (_, _) =>
    {
        formType.GetMethod("RenderPage", flags)!.Invoke(form, [false]);
        timer.Start();
    };
    Application.Run(form);

    void Set(string name, object value) => formType.GetField(name, flags)!.SetValue(form, value);
}
finally
{
    var relative = Path.GetRelativePath(Path.GetTempPath(), root);
    if (Path.IsPathRooted(relative) || relative is "." or ".."
        || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new InvalidOperationException("Refusing to clean a probe outside the temporary directory.");
    Directory.Delete(root, recursive: true);
}
