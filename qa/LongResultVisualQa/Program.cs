using System.Reflection;
using System.Windows.Forms;

ApplicationConfiguration.Initialize();

var qaRoot = Path.Combine(Path.GetTempPath(), $"mwmm-long-result-visual-qa-{Guid.NewGuid():N}");
Directory.CreateDirectory(qaRoot);

try
{
    var settingsPath = Path.Combine(qaRoot, "settings.json");
    File.WriteAllText(settingsPath, "{}");

    var guiAssembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "NfsMwModTool.NewGui.dll"));
    var settingsType = guiAssembly.GetType("NfsMwModTool.NewGui.GuiSettings", throwOnError: true)!;
    settingsType.GetMethod("UseQaFile", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
        .Invoke(null, [settingsPath]);

    var formType = guiAssembly.GetType("NfsMwModTool.NewGui.MainForm", throwOnError: true)!;
    var form = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
    var stageType = guiAssembly.GetType("NfsMwModTool.NewGui.InstallStageOutcome", throwOnError: true)!;
    var outcomeType = guiAssembly.GetType("NfsMwModTool.NewGui.InstallOperationOutcome", throwOnError: true)!;

    const string repeatedDiagnostic = "QA-only sample diagnostic. The backend reported a long message so the result layout can be checked for wrapping, clipping, vertical scrolling, and footer overlap. ";
    string LongBlock(string marker) => string.Join(Environment.NewLine,
        Enumerable.Range(1, 10).Select(line => $"{marker} {line:D2}: {repeatedDiagnostic}{marker}-END-{line:D2}"));

    var transactionPath = Path.Combine(qaRoot, "transactions",
        string.Join(Path.DirectorySeparatorChar,
            Enumerable.Repeat("transaction-segment-" + new string('t', 42), 5)),
        "transaction.json");
    var stage = Activator.CreateInstance(stageType,
        ["external-stage-with-a-long-qa-label", "RecoveryRequired", LongBlock("STAGE"), new[] { LongBlock("DIAGNOSTIC") }, false])!;
    var stages = Array.CreateInstance(stageType, 1);
    stages.SetValue(stage, 0);
    var outcome = Activator.CreateInstance(outcomeType,
        [false, false, true, transactionPath,
            new[] { LongBlock("MESSAGE-A"), LongBlock("MESSAGE-B") },
            new[] { LongBlock("ERROR-A"), LongBlock("ERROR-B") },
            Array.Empty<string>(), stages, 2, false, false,
            LongBlock("DETAILS"), Path.Combine(qaRoot, "operation.log"), "recovery-required"])!;

    SetPrivateField(form, "_currentPage", "install");
    SetPrivateField(form, "_installWizardStep", Enum.Parse(
        formType.GetNestedType("InstallWizardStep", BindingFlags.NonPublic)!, "Result"));
    SetPrivateField(form, "_wizardModPath", Path.Combine(qaRoot, "mods", "Long QA-only mod name"));
    SetPrivateField(form, "_wizardGamePath", Path.Combine(qaRoot, "fake-game-root"));
    SetPrivateField(form, "_gamePath", Path.Combine(qaRoot, "fake-game-root"));
    SetPrivateField(form, "_modsLoadedForGamePath", Path.Combine(qaRoot, "fake-game-root"));
    SetPrivateField(form, "_lastOperation", outcome);
    SetPrivateField(form, "_lastOperationLogPath", Path.Combine(qaRoot, "operation.log"));
    SetPrivateField(form, "_showWarnings", true);
    form.Text = "Most Wanted Mod Manager — Long-result visual QA (synthetic data only)";

    formType.GetMethod("BuildNavigation", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
    formType.GetMethod("RenderPage", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(form, [false]);
    Application.Run(form);

    var progressForm = (Form)Activator.CreateInstance(formType, nonPublic: true)!;
    SetPrivateField(progressForm, "_currentPage", "install");
    SetPrivateField(progressForm, "_installWizardStep", Enum.Parse(
        formType.GetNestedType("InstallWizardStep", BindingFlags.NonPublic)!, "Progress"));
    SetPrivateField(progressForm, "_wizardModPath", Path.Combine(qaRoot, "mods", "Progress QA mod"));
    SetPrivateField(progressForm, "_wizardGamePath", Path.Combine(qaRoot, "fake-game-root"));
    progressForm.Text = "Most Wanted Mod Manager — synthetic progress visual QA (no writer running)";
    formType.GetMethod("RenderPage", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(progressForm, [false]);
    Application.Run(progressForm);
}
finally
{
    DeleteQaRootIfSafe(qaRoot);
}

static void SetPrivateField(object target, string name, object value)
{
    var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(target.GetType().FullName, name);
    field.SetValue(target, value);
}

static void DeleteQaRootIfSafe(string path)
{
    var fullRoot = Path.GetFullPath(path);
    var tempRoot = Path.GetFullPath(Path.GetTempPath());
    var relative = Path.GetRelativePath(tempRoot, fullRoot);
    if (Path.IsPathRooted(relative) || relative is "." or ".."
        || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new InvalidOperationException("Refusing to clean a QA directory outside the temporary folder.");

    if (Directory.Exists(fullRoot)) Directory.Delete(fullRoot, recursive: true);
}
