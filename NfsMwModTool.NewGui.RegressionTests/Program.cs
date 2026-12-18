using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using NfsMwModTool.NewGui;

Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

if (UiStateTests.TryReplyToFixture(args)) return;

if (args.Length == 4 && args[0] == "--mwmm-readonly-cancel-child")
{
    File.WriteAllText(args[1], "ready");
    while (!File.Exists(args[2])) Thread.Sleep(20);
    File.WriteAllText(args[3], "exiting");
    Environment.Exit(0);
}

var checks = new List<string>();

void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException($"CHECK FAILED: {name}");
    checks.Add(name);
}

Check(MainForm.NextWizardStep(MainForm.InstallWizardStep.Review, MainForm.WizardMove.EditParameters, true)
      == MainForm.InstallWizardStep.Parameters
    && MainForm.NextWizardStep(MainForm.InstallWizardStep.Parameters, MainForm.WizardMove.BackToReview, true)
      == MainForm.InstallWizardStep.Review
    && MainForm.NextWizardStep(MainForm.InstallWizardStep.Review, MainForm.WizardMove.StartInstall, true) is null,
    "the wizard visits required parameters before writing files");
Check(MainForm.NextWizardStep(MainForm.InstallWizardStep.Result, MainForm.WizardMove.ResumeInstall, false)
      == MainForm.InstallWizardStep.Progress
    && MainForm.NextWizardStep(MainForm.InstallWizardStep.Progress, MainForm.WizardMove.ShowResult, false)
      == MainForm.InstallWizardStep.Result
    && MainForm.NextWizardStep(MainForm.InstallWizardStep.Review, MainForm.WizardMove.ResumeInstall, false) is null
    && MainForm.NextWizardStep(MainForm.InstallWizardStep.Result, MainForm.WizardMove.ResumeInstall, false, allowed: false) is null,
    "the wizard resumes only when an allowed continuation is still pending");

if (args.Length == 0)
{
    HudConflictTests.Run(Check);
    UiStateTests.Run(Check);
}
HomeDependencyTests.Run(Check);

var firstFrameSettings = Path.Combine(Path.GetTempPath(), $"mwmm-first-frame-{Guid.NewGuid():N}.json");
try
{
    GuiSettings.UseQaFile(firstFrameSettings);
    new GuiSettings { RememberGame = false, RememberMod = false }.Save();
    using var form = new MainForm();
    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
    var shell = (Control)typeof(MainForm).GetField("_sidebar", fields)!.GetValue(form)!;
    var header = (Control)typeof(MainForm).GetField("_breadcrumb", fields)!.GetValue(form)!;
    var paintedShellBeforeReveal = false;
    var paintedHeaderBeforeReveal = false;
    shell.Paint += (_, _) => paintedShellBeforeReveal |= form.Opacity == 0;
    header.Paint += (_, _) => paintedHeaderBeforeReveal |= form.Opacity == 0;
    Check(form.Opacity == 0, "the initial main window is transparent before first paint");
    form.Show();
    Application.DoEvents();
    Check(form.Opacity == 1 && paintedShellBeforeReveal && paintedHeaderBeforeReveal,
        "startup paints the navigation and breadcrumb before revealing the main window");
    var replace = (CheckBox)form.Controls.Find("replace-conflicts", true).Single();
    replace.Checked = true;
    typeof(MainForm).GetField("_modPath", fields)!.SetValue(form, "AnotherMod.zip");
    typeof(MainForm).GetMethod("RequestReadOnlyAnalysis", fields)!.Invoke(form, null);
    Check(!replace.Checked && !(bool)typeof(MainForm).GetField("_replaceConflictingFiles", fields)!.GetValue(form)!,
        "a new mod does not inherit permission to replace game files");
    var conflict = ManagedModsPolicy.LocalizeBackendMessage(
        @"Existing file differs: scripts\x.ini (use --replace only when intentional)", false);
    Check(conflict.Contains(@"scripts\x.ini") && !conflict.Contains("--replace"),
        "file conflicts in Russian name the file without CLI switches");
    Check(ManagedModsPolicy.LocalizeBackendMessage(
            "Restoring this mod would leave all its files overridden by other installed mods.", false)
            .Contains("отключите") && ManagedModsPolicy.LocalizeBackendMessage(
            @"changed during install, left untouched: scripts\x.ini", false).Contains(@"вашу версию: scripts\x.ini"),
        "blocked restore and changed-during-install warnings explain what happened in Russian");

    var game = Path.Combine(Path.GetTempPath(), $"mwmm-tabs-{Guid.NewGuid():N}");
    void Set(string field, object value) => typeof(MainForm).GetField(field, fields)!.SetValue(form, value);
    Control Find(string id) => form.Controls.Find(id, true).Single(control => control.Visible);
    void Click(string id) => ((ActionButton)Find(id)).PerformClick();
    Check(form.Font.FontFamily.Name == "Onest" && Theme.Font(17, FontStyle.Bold).FontFamily.Name == "Onest",
        "UI uses embedded Onest for regular and bold text");
    var mixedPaint = false;
    void CheckPaint(object? sender, PaintEventArgs e)
    {
        var current = (Control)typeof(MainForm).GetField("_page", fields)!.GetValue(form)!;
        mixedPaint |= shell.BackColor != Theme.Side || header.BackColor != Theme.Bg || current.BackColor != Theme.Bg;
    }
    header.Paint += CheckPaint;
    shell.Paint += CheckPaint;
    foreach (var dark in new[] { false, true, false, true })
    {
        Click("home-theme");
        Application.DoEvents();
        Check(Theme.Dark == dark && shell.BackColor == Theme.Side && header.BackColor == Theme.Bg
            && Find("home-theme").BackColor == Theme.Bg && Find("home-language").BackColor == Theme.Bg,
            "theme change updates the entire shell including the shortcut backgrounds");
    }
    header.Paint -= CheckPaint;
    shell.Paint -= CheckPaint;
    Check(!mixedPaint && form.Visible, "no mixed page, sidebar or header colors during repeated theme switches");
    Click("nav-settings");
    Check(form.Controls.Find("light-theme", true).Length == 0 && form.Controls.Find("dark-theme", true).Length == 0
        && Find("reduced-motion").Visible, "settings keep reduced motion without a second theme picker");
    Set("_gamePath", game);
    Set("_modsLoadedForGamePath", game);
    var samples = Enumerable.Range(0, 7).Select(i => new ModManagerEntry($"qa-{i}", $"Test {i}", "source",
        game, Path.Combine(game, $"transaction-{i}"), DateTimeOffset.UnixEpoch, "ok", 4, 0, 4, true,
        i < 2 ? "installed" : "rolledback", false, [])).ToArray();
    Set("_managedMods", samples);
    Click("nav-mods");
    var tab = Find("mods-filter-history");
    Check(Find("mods-refresh").Parent == Find("mods-recommended").Parent
        && Find("mods-refresh").Top == Find("mods-recommended").Top, "mod list commands align in the header");
    var viewport = Find("mods-list-viewport");
    var page = (Panel)typeof(MainForm).GetField("_page", fields)!.GetValue(form)!;
    var overlay = new TransitionLayer(page, 1);
    Click("mods-filter-recovery");
    Check(overlay.IsDisposed, "a tab change immediately drops the previous page animation");
    Click("mods-filter-history");
    Check(ReferenceEquals(tab, Find("mods-filter-history")) && ReferenceEquals(viewport, Find("mods-list-viewport"))
        && Find("mods-list-rows").Controls.Count == 5,
        "history and recovery share the live toolbar and viewport with all five history rows ready");
    var recommendations = page.Controls.Find("mods-recommended", true).SingleOrDefault();
    Check(recommendations is ActionButton && recommendations.Parent == page
        && recommendations.Bottom <= tab.Parent!.Top
        && tab.Parent.Controls.OfType<ActionButton>().Count(b => b.Name.StartsWith("mods-filter-")) == 3,
        "recommendations are a separate header action above the three library filters");
    Click("mods-recommended");
    Check(!tab.Visible && !viewport.Visible && !page.Controls.Find("mods-refresh", true).Single().Visible
        && Find("widescreen-fix-install").Visible && Find("mods-recommended").Text == "Назад к модам",
        "the recommended catalog has a way back instead of the library toolbar");
    var catalog = (Panel)Find("mods-additional-content");
    var catalogHeight = catalog.Height;
    catalog.Height = 175;
    catalog.PerformLayout();
    Check(catalog.VerticalScroll.Visible && Find("recommended-choose-game").Parent!.Width
        == Find("widescreen-fix-install").Parent!.Width,
        "the game folder prompt and recommended fixes reserve the scrollbar width only once");
    catalog.Height = catalogHeight;
    Click("mods-recommended");
    Check(ReferenceEquals(tab, Find("mods-filter-history")) && ((ActionButton)tab).Selected
        && Find("mods-list-rows").Controls.Count == 5 && Find("mods-refresh").Visible,
        "back from recommendations restores the history filter and original controls");
    Click("mods-recommended");
    var escaped = (bool)typeof(MainForm).GetMethod("ProcessCmdKey", fields)!
        .Invoke(form, [new Message(), Keys.Escape])!;
    Check(escaped && tab.Visible && ((ActionButton)tab).Selected, "Escape returns to the previous mods list");
    Click("mods-filter-managed");
    Check(ReferenceEquals(viewport, Find("mods-list-viewport")) && Find("mods-list-rows").Controls.Count == 2,
        "the active mods list has no stale history rows after leaving recommendations");
    Find("mods-more-1").Focus();
    Find("mods-filter-history").Focus();
    Click("mods-filter-history");
    Click("mods-filter-managed");
    Check(Find("mods-more-1").Focused, "keyboard navigation remembers the last action on each mods tab");
    var oldFailure = Task.FromException(new InvalidDataException("invalid previous report"));
    var stale = (Task)typeof(MainForm).GetMethod("LoadManagedModsAsync", fields)!
        .Invoke(form, [oldFailure, game, -1, false])!;
    Check(stale.IsCompletedSuccessfully, "a previous inventory failure does not poison a superseded refresh");
    Set("_modsLoading", false);
    var renamed = Path.ChangeExtension(firstFrameSettings, ".zip");
    try
    {
        using (var zip = ZipFile.Open(renamed, ZipArchiveMode.Create))
        {
            zip.CreateEntry("portable/NfsMwModTool.NewGui.exe");
            zip.CreateEntry("portable/NfsMwModTool.NewGui.dll");
        }
        Check(MainForm.IsManagerArchive(renamed), "a renamed portable manager archive is recognized by its contents");
        File.Delete(renamed);
        using (var zip = ZipFile.Open(renamed, ZipArchiveMode.Create))
        {
            zip.CreateEntry("Мой архив/MWMM.exe");
            zip.CreateEntry("Мой архив/data/NfsMwModTool.exe");
        }
        Check(MainForm.IsManagerArchive(renamed), "compact ZIP under a wrapper directory is recognized as the manager");
        File.Delete(renamed);
        using (var zip = ZipFile.Open(renamed, ZipArchiveMode.Create))
            zip.CreateEntry("MWMM.exe");
        Check(!MainForm.IsManagerArchive(renamed), "a filename alone does not identify the manager");
    }
    finally { File.Delete(renamed); }
}
finally
{
    File.Delete(firstFrameSettings);
    File.Delete(firstFrameSettings + ".bak");
    // The remaining console tests await worker tasks without a WinForms message loop.
    SynchronizationContext.SetSynchronizationContext(null);
}

await ToolSetupTests.RunAsync(Check);

var firstResult = new TaskCompletionSource<ReadOnlyAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
var secondResult = new TaskCompletionSource<ReadOnlyAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var delivered = new List<string>();
CancellationToken firstToken = default;
var analysisQueue = new ModAnalysisQueue((_, mod, _, token) =>
{
    if (mod == "first.zip")
    {
        firstToken = token;
        return firstResult.Task;
    }
    secondStarted.SetResult();
    return secondResult.Task;
});
void RecordResult(ReadOnlyAnalysisResult? result, Exception? error) => delivered.Add(result?.Pipeline ?? error!.Message);
ReadOnlyAnalysisResult ResultFor(string pipeline) =>
    new(pipeline, 1, 0, 0, 0, [], 0, 1, 0, false, false, false, [], [], []);
var simple = ResultFor("direct") with { NewFileCount = 1 };
Check(MainForm.UseQuickInstall(simple) && !MainForm.UseQuickInstall(null)
    && !MainForm.UseQuickInstall(simple with { Blocked = true })
    && !MainForm.UseQuickInstall(simple with { RequiresExplicitUpgrade = true })
    && !MainForm.UseQuickInstall(simple with { RequiresEdRegistration = true })
    && !MainForm.UseQuickInstall(simple with { QuestionCount = 1 })
    && !MainForm.UseQuickInstall(simple with { ReplaceConflictingFiles = true })
    && !MainForm.UseQuickInstall(simple with { LoaderChoiceAvailable = true })
    && !MainForm.UseQuickInstall(simple with { Replacements = ["scripts/test.ini"] })
    && !MainForm.UseQuickInstall(simple with { WarningCount = 1 })
    && !MainForm.UseQuickInstall(simple with { BinaryScriptCount = 1 })
    && !MainForm.UseQuickInstall(simple with { VltScriptCount = 1 }),
    "only a simple direct file install can proceed from Home to explicit confirmation");
analysisQueue.Start("game", "first.zip", false, RecordResult);
analysisQueue.Start("game", "second.zip", true, RecordResult);
Check(firstToken.IsCancellationRequested && !secondStarted.Task.IsCompleted,
    "changing archives cancels the previous check and waits for its process");
firstResult.SetResult(ResultFor("old result"));
await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
secondResult.SetResult(ResultFor("current result"));
await analysisQueue.Completion.WaitAsync(TimeSpan.FromSeconds(5));
Check(delivered.SequenceEqual(["current result"]),
    "only the latest check updates Home even when the cancelled check returns a result");

var archiveFixture = Path.Combine(Path.GetTempPath(), "mwmm-intro-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(archiveFixture);
var originalWidescreen = Path.Combine(archiveFixture, "Widescreen Fix.zip");
var preparedWidescreen = Path.Combine(archiveFixture, "intro-enabled", "Widescreen Fix.zip");
try
{
    const string settingsEntry = "scripts/NFSMostWanted.WidescreenFix.ini";
    const string originalSettings = "SkipIntro = 1 ; startup movies\r\nWindowedMode = 2\r\n";
    using (var zip = ZipFile.Open(originalWidescreen, ZipArchiveMode.Create))
    {
        using var writer = new StreamWriter(zip.CreateEntry(settingsEntry).Open());
        writer.Write(originalSettings);
    }

    var catalog = RecommendedMods.Load();
    var widescreen = catalog.Single(mod => mod.Id == "widescreen-fix");
    var crashFix = catalog.Single(mod => mod.Id == "mwfixes");
    var prepared = RecommendedMods.PrepareInstallArchive(widescreen, originalWidescreen, CancellationToken.None);
    string ReadSettings(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry(settingsEntry)!.Open());
        return reader.ReadToEnd();
    }
    Check(prepared == preparedWidescreen
        && ReadSettings(prepared) == originalSettings.Replace("SkipIntro = 1", "SkipIntro = 0")
        && ReadSettings(originalWidescreen) == originalSettings,
        "the recommended widescreen install preserves the startup movies and the original download");
    Check(RecommendedMods.PrepareInstallArchive(crashFix, originalWidescreen, CancellationToken.None) == originalWidescreen,
        "the startup workaround is specific to Widescreen Fix");
}
finally
{
    File.Delete(preparedWidescreen);
    File.Delete(originalWidescreen);
    if (Directory.Exists(Path.GetDirectoryName(preparedWidescreen)!)) Directory.Delete(Path.GetDirectoryName(preparedWidescreen)!);
    Directory.Delete(archiveFixture);
}

async Task RunFakeAutomaticForgetCliAsync(string[] cliArgs, string fixtureRoot)
{
    string GetOption(string name)
    {
        var index = Array.IndexOf(cliArgs, name);
        return index >= 0 && index + 1 < cliArgs.Length ? cliArgs[index + 1] : "";
    }

    var root = Path.GetFullPath(fixtureRoot);
    var expectedGamePath = Path.Combine(root, "game");
    var expectedTransactionPath = Path.Combine(root, "transaction");
    var suppliedGamePath = Path.GetFullPath(GetOption("--game"));
    var transactionPathIsValid = cliArgs[0] == "mods"
        || string.Equals(Path.GetFullPath(GetOption("--transaction")), expectedTransactionPath,
            StringComparison.OrdinalIgnoreCase);
    if (!string.Equals(suppliedGamePath, expectedGamePath, StringComparison.OrdinalIgnoreCase)
        || !transactionPathIsValid)
    {
        Console.Error.WriteLine("Fake CLI refused paths outside its disposable fixture.");
        Environment.ExitCode = 90;
        return;
    }

    var statePath = Path.Combine(root, "state.txt");
    var state = File.ReadAllText(statePath).Trim();
    switch (cliArgs[0])
    {
        case "mods":
            var entry = new
            {
                Id = "qa-entry",
                Name = "QA Mod",
                SourcePath = Path.Combine(root, "source"),
                GamePath = expectedGamePath,
                TransactionPath = expectedTransactionPath,
                InstalledUtc = DateTimeOffset.UnixEpoch,
                Status = state == "rolledback" ? "Удалён" : "Установлен",
                DirectFiles = 1,
                DatabaseFiles = 0,
                RestorableFiles = 1,
                HasMetadata = true,
                State = state,
                CanRecover = false,
                RecoveryIssues = Array.Empty<string>()
            };
            Console.WriteLine(JsonSerializer.Serialize(new[] { entry }));
            break;
        case "remove":
            File.WriteAllText(statePath, "rolledback");
            Console.WriteLine("{\"Success\":true,\"State\":\"rolledback\",\"RestoredFiles\":[\"fixture.bin\"]}");
            break;
        case "forget":
            Console.WriteLine("{\"Success\":false,\"State\":\"rolledback\",\"Errors\":[\"Injected failure removing history entry\"]}");
            Environment.ExitCode = 2;
            break;
    }
    await Task.CompletedTask;
}

var fakeAutoForgetRoot = Environment.GetEnvironmentVariable("MWMM_AUTO_FORGET_QA_ROOT");
if (!string.IsNullOrWhiteSpace(fakeAutoForgetRoot)
    && args.Length > 0
    && args[0] is ("mods" or "remove" or "forget"))
{
    await RunFakeAutomaticForgetCliAsync(args, fakeAutoForgetRoot);
    return;
}

InstallOperationOutcome Parse(string json) => InstallOperationService.ParseOutcome(
    "install",
    new InstallOperationService.MutatingCommandResult(
        ExitCode: 2,
        StandardOutput: json,
        StandardError: "",
        OutputTruncated: false,
        CancellationRequested: false,
        TimedOut: false,
        ProcessExited: true));

ModManagerEntry Entry(string name, string state, bool hasMetadata = true, string? status = null,
    bool canRecover = false, int restorableFiles = 2) => new(
        name, name, "C:\\mods\\" + name, "C:\\game", "C:\\transactions\\" + name,
        DateTimeOffset.UnixEpoch, status ?? state, 2, 1, restorableFiles,
        hasMetadata, state, canRecover, []);

ModManagerEntry ParseManagedModEntry(string json)
{
    using var document = JsonDocument.Parse(json);
    return ModManagerEntry.FromJson(document.RootElement);
}

async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        if (predicate()) return true;
        await Task.Delay(20);
    }
    return predicate();
}

async Task RunReadOnlyCancellationFaultInjection()
{
    var fixtureRoot = Path.Combine(Path.GetTempPath(), $"mwmm-readonly-cancel-qa-{Guid.NewGuid():N}");
    var operationDirectory = Path.Combine(fixtureRoot, "operation");
    var cancelFile = Path.Combine(operationDirectory, "cancel.signal");
    var readyFile = Path.Combine(fixtureRoot, "child.ready");
    var stopFile = Path.Combine(fixtureRoot, "child.stop");
    var exitFile = Path.Combine(fixtureRoot, "child.exited");
    Directory.CreateDirectory(operationDirectory);
    Process? child = null;
    var cleanupOwnershipTransferred = false;

    try
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--mwmm-readonly-cancel-child");
        start.ArgumentList.Add(readyFile);
        start.ArgumentList.Add(stopFile);
        start.ArgumentList.Add(exitFile);
        child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the cancellation fixture child.");
        Check(await WaitUntilAsync(() => File.Exists(readyFile), TimeSpan.FromSeconds(5)),
            "read-only cancellation fixture child starts and signals readiness");

        var killAttempts = 0;
        var terminated = await ReadOnlyAnalysisService.RequestCancellationAndWaitAsync(
            child,
            cancelFile,
            _ =>
            {
                killAttempts++;
                throw new Win32Exception(5, "Injected Kill failure for the read-only cancellation regression.");
            },
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100));
        Check(File.Exists(cancelFile), "read-only cancellation writes its cancel signal before attempting Kill");
        Check(!terminated && killAttempts == 1 && !child.HasExited,
            "a Win32 Kill failure is handled and reports termination as unconfirmed");

        ReadOnlyAnalysisService.ScheduleReadOnlyProcessCleanup(
            child, operationDirectory, Task.CompletedTask, Task.CompletedTask);
        cleanupOwnershipTransferred = true;
        child = null;
        Check(Directory.Exists(operationDirectory),
            "read-only operation evidence is retained while its child process may still run");

        File.WriteAllText(stopFile, "stop");
        var childExited = await WaitUntilAsync(() => File.Exists(exitFile), TimeSpan.FromSeconds(5));
        var operationCleaned = await WaitUntilAsync(() => !Directory.Exists(operationDirectory), TimeSpan.FromSeconds(5));
        Check(childExited && operationCleaned,
            "read-only operation evidence is deleted after the child process exits");
    }
    finally
    {
        if (child is not null)
        {
            try
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException
                or ArgumentException or TimeoutException or ObjectDisposedException) { }
            child.Dispose();
        }

        if (cleanupOwnershipTransferred)
        {
            if (!File.Exists(stopFile)) File.WriteAllText(stopFile, "stop");
            await WaitUntilAsync(() => !Directory.Exists(operationDirectory), TimeSpan.FromSeconds(5));
        }

        var fullRoot = Path.GetFullPath(fixtureRoot);
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var relative = Path.GetRelativePath(tempRoot, fullRoot);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to clean a cancellation fixture outside the temporary folder.");
        if (Directory.Exists(fullRoot)) Directory.Delete(fullRoot, recursive: true);
    }
}

await RunReadOnlyCancellationFaultInjection();

async Task RunAutomaticForgetFailureScenario()
{
    var fixtureRoot = Path.Combine(Path.GetTempPath(), $"mwmm-auto-forget-qa-{Guid.NewGuid():N}");
    var gamePath = Path.Combine(fixtureRoot, "game");
    var transactionPath = Path.Combine(fixtureRoot, "transaction");
    var qaSettingsPath = Path.Combine(fixtureRoot, "settings.json");
    var statePath = Path.Combine(fixtureRoot, "state.txt");
    var previousFixtureRoot = Environment.GetEnvironmentVariable("MWMM_AUTO_FORGET_QA_ROOT");

    try
    {
        Directory.CreateDirectory(gamePath);
        Directory.CreateDirectory(transactionPath);
        File.WriteAllText(Path.Combine(gamePath, "speed.exe"), "disposable QA marker");
        File.WriteAllText(statePath, "installed");
        Environment.SetEnvironmentVariable("MWMM_AUTO_FORGET_QA_ROOT", fixtureRoot);
        GuiSettings.UseQaFile(qaSettingsPath);

        var fakeCliPath = Path.ChangeExtension(Assembly.GetEntryAssembly()!.Location, ".exe");
        Check(File.Exists(fakeCliPath), "automatic history-removal fault injection has an isolated fake CLI apphost");
        var service = new ManagedModsService(fakeCliPath);
        var before = (await service.LoadAsync(gamePath, CancellationToken.None)).Single();
        Check(before.State == "installed" && before.CanRemove,
            "fake CLI loads a removable mod from the disposable game fixture");

        var removal = await service.ExecuteAsync("remove", gamePath, transactionPath);
        Check(removal.Success && File.ReadAllText(statePath) == "rolledback",
            "fake CLI confirms rollback without touching any real game files");
        Check(ManagedModsPolicy.ShouldAutoForgetAfterRemoval(true, removal.Success, "remove", before.State),
            "successful removal reaches the optional automatic history-removal step");

        var forget = await service.ExecuteAsync("forget", gamePath, transactionPath);
        Check(!forget.Success && forget.Errors.Contains("Injected failure removing history entry"),
            "fake CLI injects a typed failure in the history-removal step");
        var combined = ManagedModsPolicy.MergeAutomaticForgetFailure(removal, forget,
            "File rollback result:", "Could not remove the history entry:", "History-removal log: ");
        Check(!combined.Success
            && combined.State == "rolledback"
            && combined.Errors.Contains("Injected failure removing history entry")
            && combined.Details.Contains(removal.Details, StringComparison.Ordinal)
            && combined.Details.Contains(forget.Details, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(removal.OperationLogPath)
            && combined.OperationLogPath == removal.OperationLogPath
            && combined.Details.Contains(forget.OperationLogPath, StringComparison.Ordinal),
            "combined result reports partial failure and preserves both operation logs and diagnostics");

        var after = await service.LoadAsync(gamePath, CancellationToken.None);
        Check(after.Count == 1 && after[0].State == "rolledback" && after[0].CanForget,
            "failed history removal keeps the safely rolled-back entry available for a manual retry");
    }
    finally
    {
        Environment.SetEnvironmentVariable("MWMM_AUTO_FORGET_QA_ROOT", previousFixtureRoot);
        var fullRoot = Path.GetFullPath(fixtureRoot);
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var relative = Path.GetRelativePath(tempRoot, fullRoot);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to clean automatic-forget fixture outside the temporary folder.");
        if (Directory.Exists(fullRoot)) Directory.Delete(fullRoot, recursive: true);
    }
}

await RunAutomaticForgetFailureScenario();

const string rolledBackUnverified = """
    {
      "Success": false,
      "TransactionPath": "C:\\qa\\transaction",
      "TransactionState": "rolledback",
      "Errors": ["VLT save was not verified"],
      "Stages": [{"Stage":"VLT","Status":"RecoveryRequired","TerminationConfirmed":true}]
    }
    """;
const string trueRecovery = """
    {
      "Success": false,
      "TransactionPath": "C:\\qa\\transaction",
      "TransactionState": "recovery-required",
      "Errors": ["Rollback could not be confirmed"],
      "Stages": [{"Stage":"VLT","Status":"RecoveryRequired","TerminationConfirmed":false}]
    }
    """;
const string unknownState = """
    {
      "Success": false,
      "TransactionPath": "C:\\qa\\transaction",
      "TransactionState": "unknown",
      "Errors": ["Transaction state could not be read"],
      "Stages": [{"Stage":"VLT","Status":"RecoveryRequired","TerminationConfirmed":true}]
    }
    """;

var rollbackOutcome = Parse(rolledBackUnverified);
Check(rollbackOutcome.TransactionState == "rolledback", "rolled-back state is preserved");
Check(!rollbackOutcome.RecoveryRequired, "unverified stage with completed rollback is not manual recovery");

var recoveryOutcome = Parse(trueRecovery);
Check(recoveryOutcome.RecoveryRequired, "recovery-required transaction remains fail-closed");

var unknownOutcome = Parse(unknownState);
Check(unknownOutcome.RecoveryRequired, "unknown transaction plus recovery stage remains fail-closed");

async Task RunManagerActionsSmoke(string cliPath, string gamePath, string transactionPath, string qaSettingsPath)
{
    GuiSettings.UseQaFile(qaSettingsPath);
    var readOnly = new ReadOnlyAnalysisService(cliPath);
    var actions = new InstallOperationService(cliPath);
    async Task<ModManagerEntry> ReadEntry() => (await readOnly.GetManagedModsAsync(gamePath, CancellationToken.None))
        .Single(item => string.Equals(item.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase));

    var installed = await ReadEntry();
    Check(installed.State == "installed" && installed.CanDisable && installed.CanRemove,
        "manager service reads the installed row and its allowed actions");

    var disable = await actions.RunManagedModActionAsync("disable", gamePath, transactionPath);
    Check(disable.Success && disable.State == "disabled", "manager service disables through the CLI");
    var disabled = await ReadEntry();
    Check(disabled.State == "disabled" && disabled.CanEnable && !disabled.CanDisable,
        "a confirmed disable refreshes into the disabled state");

    var enable = await actions.RunManagedModActionAsync("enable", gamePath, transactionPath);
    Check(enable.Success && enable.State == "installed", "manager service enables through the CLI");

    var remove = await actions.RunManagedModActionAsync("remove", gamePath, transactionPath);
    Check(remove.Success && remove.State == "rolledback", "manager service removes and rolls back through the CLI");
    Check(!File.Exists(Path.Combine(gamePath, "CARS", "QA", "GEOMETRY.BIN")),
        "remove restores the disposable game asset");
    var rolledBack = await ReadEntry();
    Check(rolledBack.State == "rolledback" && rolledBack.CanEnable && !rolledBack.CanRemove,
        "the refreshed rolled-back row exposes only the supported re-enable action");
    var forget = await actions.RunManagedModActionAsync("forget", gamePath, transactionPath);
    Check(forget.Success && !Directory.Exists(transactionPath),
        "forget permanently removes rolled-back mod history from the manager list");
    Check((await readOnly.GetManagedModsAsync(gamePath, CancellationToken.None))
        .All(item => !string.Equals(item.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase)),
        "forgotten mod no longer appears in the refreshed manager list");
    Check(!string.IsNullOrWhiteSpace(disable.OperationLogPath) && File.Exists(disable.OperationLogPath)
        && File.Exists(enable.OperationLogPath) && File.Exists(remove.OperationLogPath)
        && File.Exists(forget.OperationLogPath),
        "each manager mutation persists its own operation log");
}

async Task RunManagerRecoverSmoke(string cliPath, string gamePath, string transactionPath, string qaSettingsPath)
{
    GuiSettings.UseQaFile(qaSettingsPath);
    var readOnly = new ReadOnlyAnalysisService(cliPath);
    var actions = new InstallOperationService(cliPath);
    var before = (await readOnly.GetManagedModsAsync(gamePath, CancellationToken.None))
        .Single(item => string.Equals(item.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase));
    Check(before.IsRecovery && before.CanRunRecovery,
        "manager service only offers recover for a backend-recoverable row");

    var recovery = await actions.RunManagedModActionAsync("recover", gamePath, transactionPath);
    Check(recovery.Success && !recovery.RecoveryRequired && recovery.State == "rolledback",
        "manager service executes and confirms backend recovery");
    Check(!File.Exists(Path.Combine(gamePath, "CARS", "QA", "GEOMETRY.BIN")),
        "manager recovery restores the disposable game asset");
    var after = (await readOnly.GetManagedModsAsync(gamePath, CancellationToken.None))
        .Single(item => string.Equals(item.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase));
    Check(!after.IsRecovery && after.State == "rolledback",
        "the refreshed recovered row leaves the recovery view");
    Check(!string.IsNullOrWhiteSpace(recovery.OperationLogPath) && File.Exists(recovery.OperationLogPath),
        "recovery action persists its own operation log");
}

async Task RunManagerLegacyRollbackSmoke(string cliPath, string gamePath, string transactionPath, string qaSettingsPath)
{
    GuiSettings.UseQaFile(qaSettingsPath);
    var modMetadata = Path.Combine(transactionPath, "mod.json");
    var hiddenMetadata = modMetadata + ".qa-backup";
    var transactionMetadata = Path.Combine(transactionPath, "transaction.json");
    var hiddenTransactionMetadata = transactionMetadata + ".qa-backup";
    if (!File.Exists(modMetadata)) throw new FileNotFoundException("Legacy rollback fixture requires a managed mod.json.", modMetadata);
    if (!File.Exists(transactionMetadata)) throw new FileNotFoundException("Legacy rollback fixture requires transaction.json.", transactionMetadata);
    var testPassed = false;
    try
    {
        File.Move(transactionMetadata, hiddenTransactionMetadata);
        var transactionNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(hiddenTransactionMetadata))?.AsObject()
            ?? throw new InvalidDataException("Could not load transaction.json for the legacy fixture.");
        transactionNode["State"] = "legacy";
        File.WriteAllText(transactionMetadata, transactionNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(modMetadata, hiddenMetadata);
        var readOnly = new ReadOnlyAnalysisService(cliPath);
        var actions = new InstallOperationService(cliPath);
        var before = (await readOnly.GetManagedModsAsync(gamePath, CancellationToken.None))
            .Single(item => string.Equals(item.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase));
        Check(!before.HasMetadata && !before.IsRecovery && before.State == "legacy" && before.CanRemove,
            "metadata-free legacy history with backups exposes the safe rollback action");
        Check(before.BackendSupportedActions?.Contains("rollback", StringComparer.OrdinalIgnoreCase) == true
            && before.RemoveCommand == "rollback",
            "legacy history capability contract matches the actual rollback CLI verb");
        Check(ManagedModsPolicy.Filter([before], ManagedModsView.History).Count == 1,
            "metadata-free transaction is classified as legacy history");

        var rollback = await actions.RunManagedModActionAsync("rollback", gamePath, transactionPath);
        Check(rollback.Success && rollback.State == "rolledback",
            "legacy rollback uses the transaction-only backend command");
        Check(!File.Exists(Path.Combine(gamePath, "CARS", "QA", "GEOMETRY.BIN")),
            "legacy rollback restores the disposable game asset");
        var after = (await readOnly.GetManagedModsAsync(gamePath, CancellationToken.None))
            .Single(item => string.Equals(item.TransactionPath, transactionPath, StringComparison.OrdinalIgnoreCase));
        Check(!after.HasMetadata && after.State == "rolledback" && !after.CanRemove,
            "rolled-back legacy history becomes read-only");
        Check(!string.IsNullOrWhiteSpace(rollback.OperationLogPath) && File.Exists(rollback.OperationLogPath),
            "legacy rollback persists its operation log");
        testPassed = true;
    }
    finally
    {
        if (testPassed)
        {
            TryDeleteQaFile(hiddenMetadata);
            TryDeleteQaFile(hiddenTransactionMetadata);
        }
        else
        {
            if (File.Exists(hiddenMetadata) && !File.Exists(modMetadata)) File.Move(hiddenMetadata, modMetadata);
            if (File.Exists(hiddenTransactionMetadata) && !File.Exists(transactionMetadata))
                File.Move(hiddenTransactionMetadata, transactionMetadata);
        }
    }
}

void TryDeleteQaFile(string path)
{
    if (File.Exists(path)) File.Delete(path);
}

if (args.Length > 0 && args[0] is "--manager-actions" or "--manager-recover")
{
    if (args.Length != 5)
        throw new ArgumentException("Expected: <mode> <cli> <game> <transaction> <qa-settings-file>");
    if (args[0] == "--manager-actions")
        await RunManagerActionsSmoke(args[1], args[2], args[3], args[4]);
    else
        await RunManagerRecoverSmoke(args[1], args[2], args[3], args[4]);
    Console.WriteLine(string.Join(Environment.NewLine, checks.Select(check => $"PASS {check}")));
    Console.WriteLine("ALL CHECKS PASSED");
    return;
}

if (args.Length > 0 && args[0] == "--manager-legacy-rollback")
{
    if (args.Length != 5)
        throw new ArgumentException("Expected: --manager-legacy-rollback <cli> <game> <transaction> <qa-settings-file>");
    await RunManagerLegacyRollbackSmoke(args[1], args[2], args[3], args[4]);
    Console.WriteLine(string.Join(Environment.NewLine, checks.Select(check => $"PASS {check}")));
    Console.WriteLine("ALL CHECKS PASSED");
    return;
}

var settingsPath = Path.Combine(Path.GetTempPath(), $"nfsmw-settings-regression-{Guid.NewGuid():N}.json");
try
{
    GuiSettings.UseQaFile(settingsPath);
    new GuiSettings { Language = "en", GamePath = "C:\\qa\\game-v1" }.Save();
    new GuiSettings { Language = "ru", GamePath = "C:\\qa\\game-v2" }.Save();
    Check(GuiSettings.Load().Language == "ru" && GuiSettings.Load().GamePath == "C:\\qa\\game-v2",
        "atomic settings save writes the latest complete version");
    File.WriteAllText(settingsPath, "{ interrupted");
    var recoveredSettings = GuiSettings.Load();
    Check(recoveredSettings.Language == "en" && recoveredSettings.GamePath == "C:\\qa\\game-v1",
        "settings load falls back to the previous complete backup after corruption");
}
finally
{
    TryDeleteQaFile(settingsPath);
    TryDeleteQaFile(settingsPath + ".bak");
}

var installedMod = Entry("installed", "installed");
var disabledMod = Entry("disabled", "disabled");
var awaitingMod = Entry("awaiting", "awaiting-profile-save");
var rolledBackMod = Entry("rolledback", "rolledback");
var recoverableMod = Entry("recoverable", "recovery-required", status: "требует восстановления", canRecover: true);
var blockedRecoveryMod = Entry("blocked", "recovery-required", status: "повреждена транзакция", canRecover: false);
var legacyMod = Entry("legacy", "legacy", hasMetadata: false, status: "старая запись");
var driftedMod = installedMod with { HasFileDrift = true, Status = "требует внимания" };
var managerEntries = new[] { installedMod, disabledMod, awaitingMod, rolledBackMod, recoverableMod, blockedRecoveryMod, legacyMod };

Check(ManagedModsPolicy.Filter(managerEntries, ManagedModsView.Managed).SequenceEqual([installedMod, disabledMod, awaitingMod]),
    "My mods contains installed, disabled and paused installs only");
Check(ManagedModsPolicy.Filter(managerEntries, ManagedModsView.Recovery).Count == 2,
    "recovery view includes recoverable and blocked recovery rows");
Check(ManagedModsPolicy.Filter(managerEntries, ManagedModsView.History).SequenceEqual([rolledBackMod, legacyMod]),
    "History includes removed mods and records from older versions");
Check(driftedMod.Health == ManagedModHealth.Drifted && !driftedMod.IsRecovery
    && !driftedMod.CanDisable && !driftedMod.CanRemove && !driftedMod.CanEnable
    && ManagedModsPolicy.Filter([driftedMod], ManagedModsView.Managed).Count == 1
    && ManagedModsPolicy.Filter([driftedMod], ManagedModsView.Recovery).Count == 0,
    "file drift stays visible as a warning, not a false recovery state, and blocks file-changing actions");
var disabledDriftedMod = disabledMod with { HasFileDrift = true, BackendCanEnable = true };
Check(disabledDriftedMod.Health == ManagedModHealth.Drifted
    && !disabledDriftedMod.CanEnable && !disabledDriftedMod.CanRemove,
    "backend Enable capability cannot override the safety block when file drift exists");
var driftContract = ParseManagedModEntry("""
    {"Id":"drift","Name":"Drifted mod","Status":"изменён другим модом","State":"installed",
     "HasMetadata":true,"HasFileDrift":true,"CanEnable":true,"CanRecover":false,"RestorableFiles":4,
     "Health":"drifted","HealthReasons":["changed-by-other-mod"],"SupportedActions":[]}
    """);
Check(driftContract.Health == ManagedModHealth.Drifted
    && driftContract.HealthReasons.Single() == "changed-by-other-mod"
    && driftContract.BackendSupportedActions is { Count: 0 }
    && !driftContract.CanEnable && !driftContract.CanRemove,
    "typed drift reason and empty backend action contract parse without enabling a writer");
var unreadableContract = ParseManagedModEntry("""
    {"Id":"broken","Name":"Unreadable transaction","Status":"повреждена транзакция",
     "State":"recovery-required","HasMetadata":false,"CanRecover":false,"RestorableFiles":4,
     "Health":"unreadable","HealthReasons":["transaction-data-unreadable"],"SupportedActions":[]}
    """);
Check(unreadableContract.Health == ManagedModHealth.Unreadable && unreadableContract.IsRecovery
    && !unreadableContract.CanRunRecovery && !unreadableContract.CanForget && !unreadableContract.CanRemove,
    "unreadable transaction stays protected from purge when recovery is unavailable");
var restrictedActionsMod = installedMod with { BackendSupportedActions = ["remove"] };
Check(restrictedActionsMod.CanRemove && !restrictedActionsMod.CanDisable,
    "typed backend action list narrows the UI to explicitly supported operations");
var pausedActionsMod = awaitingMod with { BackendSupportedActions = ["continue", "recover"] };
Check(pausedActionsMod.CanContinue && pausedActionsMod.CanRemove && pausedActionsMod.RemoveCommand == "recover"
    && !(awaitingMod with { BackendSupportedActions = ["continue", "remove"] }).CanRemove,
    "paused-install rollback gates on the actual recover command, not the UI label Remove");
var metadataFreePausedMod = Entry("legacy-paused", "awaiting-profile-save", hasMetadata: false) with
{
    BackendSupportedActions = ["recover"]
};
Check(metadataFreePausedMod.CanRemove && metadataFreePausedMod.RemoveCommand == "recover",
    "metadata-free paused installation uses the supported recover command for rollback");
var legacyRollbackMod = legacyMod with { BackendSupportedActions = ["rollback"] };
Check(legacyRollbackMod.CanRemove && legacyRollbackMod.RemoveCommand == "rollback"
    && !(legacyMod with { BackendSupportedActions = ["remove"] }).CanRemove,
    "metadata-free history removal gates on rollback, not the UI label Remove");
var emptyRolledBackMod = Entry("empty-rolledback", "rolledback", restorableFiles: 0) with
{
    HealthCode = "no-changes",
    BackendSupportedActions = ["forget"]
};
Check(emptyRolledBackMod.CanForget && !emptyRolledBackMod.CanRemove,
    "a no-file rolled-back record can be forgotten without exposing a file rollback");
var emptyInstalledMod = Entry("empty-installed", "installed", restorableFiles: 0) with
{
    HealthCode = "no-changes",
    BackendSupportedActions = ["remove"]
};
Check(emptyInstalledMod.CanRemove && !emptyInstalledMod.CanDisable && !emptyInstalledMod.CanEnable,
    "empty installs only offer the explicitly supported history transition");
var duplicatePromptOne = new InstallQuestionInfo("q-one", "one.end", "combobox", "Select Option", ["Red", "Blue"], true);
var duplicatePromptTwo = new InstallQuestionInfo("q-two", "two.end", "combobox", "Select Option", ["Classic", "Modern"], true);
var duplicatePromptAnswers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    [duplicatePromptOne.Id] = "Red",
    [duplicatePromptTwo.Id] = "Modern"
};
Check(duplicatePromptAnswers.Count == 2
    && duplicatePromptAnswers[duplicatePromptOne.Id] == "Red"
    && duplicatePromptAnswers[duplicatePromptTwo.Id] == "Modern",
    "answers to questions with identical prompt text remain independent by ID");
var requiredCheckboxQuestion = new InstallQuestionInfo("required-checkbox", "config.end", "checkbox",
    "Enable option", [], true);
var checkboxNoAnswer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    [requiredCheckboxQuestion.Id] = "No"
};
Check(MainForm.HasValidRequiredInstallAnswer(requiredCheckboxQuestion,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), checkboxNoAnswer),
    "required checkboxes accept the explicit unchecked No answer");
Check(!MainForm.HasValidRequiredInstallAnswer(requiredCheckboxQuestion,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
    "required checkboxes fail validation only when no Yes/No answer exists");
var requiredChoiceQuestion = new InstallQuestionInfo("required-choice", "config.end", "combobox",
    "Select option", ["One", "Two"], true);
Check(!MainForm.HasValidRequiredInstallAnswer(requiredChoiceQuestion,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
    "required choice questions still reject missing answers");
var requiredNoticeQuestion = new InstallQuestionInfo("required-notice", "config.end", "notice",
    "Information", [], true);
Check(MainForm.HasValidRequiredInstallAnswer(requiredNoticeQuestion,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
    "required informational notices do not block installation without an answer control");
Check(MainForm.MeasureWizardPromptHeight("Выберите вариант", 320) == 34,
    "short wizard prompts keep the compact baseline height");
Check(MainForm.MeasureWizardPromptHeight("Выберите вариант", 560, 168)
        >= MainForm.ScaleLayoutValue(34, 168),
    "short wizard prompts retain a DPI-scaled minimum height at 175 percent");
var longWizardPrompt = string.Concat(Enumerable.Repeat(
    "Выберите вариант и проверьте, как этот параметр влияет на установку мода. ", 5));
Check(MainForm.MeasureWizardPromptHeight(longWizardPrompt, 320) > 34,
    "long wizard prompts receive enough height to wrap instead of hiding their ending");
Check(MainForm.MeasureWizardPromptHeight(longWizardPrompt, 260)
    >= MainForm.MeasureWizardPromptHeight(longWizardPrompt, 900),
    "narrow wizard layouts reserve at least as much prompt height as wide layouts");
Check(MainForm.MeasureWizardOptionHeight("Continue safely", 732) == 42,
    "short wizard options keep the compact button height");
Check(MainForm.MeasureWizardOptionHeight("Continue safely", 1281, 168)
        >= MainForm.ScaleLayoutValue(42, 168),
    "short wizard choices retain a DPI-scaled minimum button height at 175 percent");
var longWizardOption = string.Concat(Enumerable.Repeat(
    "Keep all selected settings unchanged and preserve a recoverable copy. ", 6));
var narrowWizardOptionHeight = MainForm.MeasureWizardOptionHeight(longWizardOption, 732);
Check(narrowWizardOptionHeight > 42,
    "long wizard options receive enough button height to wrap instead of being ellipsized");
Check(narrowWizardOptionHeight >= MainForm.MeasureWizardOptionHeight(longWizardOption, 1128),
    "narrow wizard options reserve at least as much height as wide options");
var shortSummaryHeight = TextLayout.MeasureWrappedHeight("Mod installed", Theme.Font(15), 420, 2);
var longSummary = string.Concat(Enumerable.Repeat(
    "Backend finished the transaction and preserved a recoverable copy of every changed file. ", 8));
var narrowSummaryHeight = TextLayout.MeasureWrappedHeight(longSummary, Theme.Font(15), 240, 2);
Check(narrowSummaryHeight > shortSummaryHeight,
    "long operation summaries reserve enough height to wrap instead of clipping");
Check(narrowSummaryHeight >= TextLayout.MeasureWrappedHeight(longSummary, Theme.Font(15), 800, 2),
    "narrow operation summaries reserve at least as much height as wide summaries");
Check(ActionButton.FocusOutlineColor(primary: true) == Theme.OnAmber
    && ActionButton.FocusOutlineColor(primary: true) != Theme.Amber,
    "primary amber buttons use a contrasting dark keyboard-focus outline");
Check(ActionButton.FocusOutlineColor(primary: false) == Theme.Amber,
    "secondary buttons retain the amber keyboard-focus outline");

static double RelativeLuminance(Color color)
{
    static double Linear(byte channel)
    {
        var srgb = channel / 255d;
        return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
    }

    return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
}

var contrastTestTheme = Theme.Dark;
try
{
    using var button = new ActionButton { Primary = true, Size = new Size(180, 42), Text = "Install", CenterText = true };
    using var bitmap = new Bitmap(button.Width, button.Height);
    const BindingFlags paintState = BindingFlags.Instance | BindingFlags.NonPublic;
    var emphasis = typeof(ActionButton).GetField("current", paintState)!;
    var pressed = typeof(ActionButton).GetField("down", paintState)!;
    foreach (var dark in new[] { false, true })
    {
        Theme.SetDark(dark);
        foreach (var (state, current, down) in new[]
        {
            ("normal", 0d, false), ("hover", 0.5d, false), ("pressed", 0d, true)
        })
        {
            emphasis.SetValue(button, current);
            pressed.SetValue(button, down);
            button.DrawToBitmap(bitmap, button.ClientRectangle);
            var fill = RelativeLuminance(bitmap.GetPixel(16, button.Height / 2));
            var ink = RelativeLuminance(Theme.OnAmber);
            var contrast = (Math.Max(fill, ink) + 0.05) / (Math.Min(fill, ink) + 0.05);
            Check(contrast >= 4.5, $"{(dark ? "dark" : "light")} primary button {state} contrast: {contrast:F2}:1 (minimum 4.5:1)");
        }
    }
}
finally
{
    Theme.SetDark(contrastTestTheme);
}

using (var layoutPanel = new NonFocusablePanel())
    Check(!layoutPanel.TabStop && !layoutPanel.CanSelect,
        "layout panels do not add invisible keyboard-focus stops");
using (var card = new Card())
    Check(!card.TabStop && !card.CanSelect, "visual cards do not add invisible keyboard-focus stops");
using (var rows = new NonFocusableFlowLayoutPanel())
    Check(!rows.TabStop && !rows.CanSelect, "mod-list row containers do not add invisible keyboard-focus stops");
Check(MainForm.ShouldReflowForWindowSizeMessage(false, FormWindowState.Normal)
    && MainForm.ShouldReflowForWindowSizeMessage(false, FormWindowState.Maximized),
    "maximize and restore size messages trigger immediate layout reflow");
Check(!MainForm.ShouldReflowForWindowSizeMessage(true, FormWindowState.Normal)
    && !MainForm.ShouldReflowForWindowSizeMessage(false, FormWindowState.Minimized),
    "interactive drags defer reflow until size-move ends and minimize skips layout work");
Check(MainForm.ShouldReflowMeasuredPage(true, false, false),
    "a DPI change forces measured-page reflow even when page width and scroll state are unchanged");
Check(!MainForm.ShouldReflowMeasuredPage(false, false, false)
    && MainForm.ShouldReflowMeasuredPage(false, true, false)
    && MainForm.ShouldReflowMeasuredPage(false, false, true),
    "ordinary measured-page reflow remains limited to overflow or width changes");

var modsReflowSettings = Path.Combine(Path.GetTempPath(), $"nfsmw-mods-reflow-{Guid.NewGuid():N}.json");
try
{
    GuiSettings.UseQaFile(modsReflowSettings);
    new GuiSettings { RememberGame = false, RememberMod = false }.Save();
    using var form = new MainForm();
    var flags = BindingFlags.Instance | BindingFlags.NonPublic;
    void SetFormField(string name, object value) => typeof(MainForm).GetField(name, flags)!.SetValue(form, value);
    Control ReadPage() => (Control)typeof(MainForm).GetField("_page", flags)!.GetValue(form)!;
    var fakeGamePath = Path.Combine(Path.GetTempPath(), $"nfsmw-mods-reflow-game-{Guid.NewGuid():N}");
    SetFormField("_gamePath", fakeGamePath);
    SetFormField("_pendingGamePath", fakeGamePath + Path.DirectorySeparatorChar);
    SetFormField("_pendingTransactionPath", Path.Combine(Path.GetTempPath(), "qa-pending-transaction"));
    var pendingForGame = typeof(MainForm).GetMethod("HasPendingForGame", flags)!;
    Check((bool)pendingForGame.Invoke(form, [fakeGamePath])!
        && !(bool)pendingForGame.Invoke(form, [fakeGamePath + "-other"])!,
        "pending continuation belongs only to the game selected for that transaction");
    SetFormField("_modsLoadedForGamePath", fakeGamePath);
    SetFormField("_managedMods", Enumerable.Range(0, 40).Select(index =>
        Entry($"reflow-{index}", "installed")).ToArray());
    SetFormField("_currentPage", "mods");
    _ = form.Handle;
    form.Show();
    Application.DoEvents();
    typeof(MainForm).GetMethod("RenderPage", flags)!.Invoke(form, [false]);
    var oldPage = ReadPage();
    var oldViewport = (ScrollableControl)oldPage.Controls.Find("mods-list-viewport", true).Single();
    oldViewport.AutoScrollPosition = new Point(0, 500);
    var oldScroll = Math.Max(0, -oldViewport.AutoScrollPosition.Y);
    Check(oldScroll > 0, "Mods reflow fixture exercises a non-zero list scroll position");
    var sidebar = (Control)typeof(MainForm).GetField("_sidebar", flags)!.GetValue(form)!;
    var oldNav = sidebar.Controls["nav-home"];
    var oldLogo = sidebar.Controls["brand-logo"];
    SetFormField("_english", true);
    typeof(MainForm).GetMethod("BuildNavigation", flags)!.Invoke(form, []);
    Check(ReferenceEquals(oldNav, sidebar.Controls["nav-home"])
        && ReferenceEquals(oldLogo, sidebar.Controls["brand-logo"])
        && oldNav is { Text: "Home", AccessibleName: "Home", IsDisposed: false },
        "rebuilding navigation updates the existing button and keeps the loaded logo");
    SetFormField("_english", false);
    var host = (Control)typeof(MainForm).GetField("_host", flags)!.GetValue(form)!;
    var oldPageVisibleDuringReplacement = false;
    host.ControlAdded += (_, args) =>
    {
        if (!ReferenceEquals(args.Control, oldPage))
            oldPageVisibleDuringReplacement = oldPage.Visible && !oldPage.IsDisposed && !args.Control!.Visible;
    };
    typeof(MainForm).GetMethod("ReflowMeasuredPageAfterResize", flags)!.Invoke(form, [true]);
    Check(oldPageVisibleDuringReplacement,
        "the old page stays visible when a hidden replacement is added");
    var newPage = ReadPage();
    Check(!ReferenceEquals(oldPage, newPage) && oldPage.IsDisposed,
        "a forced DPI reflow rebuilds cached Mods rows instead of leaving old controls on screen");
    var newViewport = (ScrollableControl)newPage.Controls.Find("mods-list-viewport", true).Single();
    Check(Math.Max(0, -newViewport.AutoScrollPosition.Y) == oldScroll
        && newPage.Controls.Find("mods-list-rows", true).Single().Controls.Count == 40
        && !(bool)typeof(MainForm).GetField("_modsLoading", flags)!.GetValue(form)!,
        "Mods reflow retains scroll position and cached entries without requesting a backend reload");

    var rows = newPage.Controls.Find("mods-list-rows", true).Single();
    Control AnchorRow() => rows.Controls.Cast<Control>().Last(row => row.Top <= -newViewport.AutoScrollPosition.Y);
    var edited = rows.Controls[rows.Controls.GetChildIndex(AnchorRow()) + 1];
    var editedEntry = (ModManagerEntry)edited.Tag!;
    var editedButton = edited.Controls.OfType<ActionButton>().First();
    Check(editedButton.Focus(), "the Mods fixture focuses an action inside the scrolled list");
    var anchorEntry = (ModManagerEntry)AnchorRow().Tag!;
    var unaffected = rows.Controls[rows.Controls.GetChildIndex(edited) + 1];
    var updateMods = typeof(MainForm).GetMethod("UpdateModsPage", flags)!;
    void RefreshView() => updateMods.Invoke(form, []);
    SetFormField("_modsLoading", true);
    RefreshView();
    Check(ReferenceEquals(newPage, ReadPage()) && rows.Controls.Count == 40 && !editedButton.Enabled,
        "a Mods refresh keeps the previous rows visible and pauses their file actions");

    var refreshed = rows.Controls.Cast<Control>().Skip(1).Select(row =>
    {
        var entry = (ModManagerEntry)row.Tag!;
        return entry with
        {
            State = entry.TransactionPath == editedEntry.TransactionPath ? "disabled" : entry.State,
            RecoveryIssues = new List<string>(entry.RecoveryIssues)
        };
    }).ToArray();
    SetFormField("_managedMods", refreshed);
    SetFormField("_modsLoading", false);
    RefreshView();
    var replacement = rows.Controls.Cast<Control>().Single(row => ((ModManagerEntry)row.Tag!).TransactionPath == editedEntry.TransactionPath);
    Check(edited.IsDisposed && !unaffected.IsDisposed && rows.Controls.Contains(unaffected)
        && ((ModManagerEntry)replacement.Tag!).State == "disabled",
        "a changed mod gets a fresh row while an unchanged mod reuses its row after reordering");
    Check(((ModManagerEntry)AnchorRow().Tag!).TransactionPath == anchorEntry.TransactionPath
        && replacement.Controls.OfType<ActionButton>().Any(button => button.Focused),
        "the Mods refresh preserves the visible anchor and restores focus to the same transaction");

    var nextIndex = rows.Controls.GetChildIndex(replacement);
    SetFormField("_managedMods", refreshed.Where(entry => entry.TransactionPath != editedEntry.TransactionPath).ToArray());
    RefreshView();
    Check(replacement.IsDisposed && rows.Controls[nextIndex].Controls.OfType<ActionButton>().Any(button => button.Focused),
        "forgetting a focused mod moves focus to the adjacent row");

    var refreshButton = newPage.Controls.Find("mods-refresh", true).Single();
    Check(refreshButton.Focus(), "the Mods fixture can focus Refresh");
    SetFormField("_modsLoading", true);
    RefreshView();
    SetFormField("_modsLoading", false);
    RefreshView();
    Check(refreshButton.Focused, "the Refresh button regains focus when manual refresh completes");
}
finally
{
    TryDeleteQaFile(modsReflowSettings);
    TryDeleteQaFile(modsReflowSettings + ".bak");
}

Check(MainForm.ScaleLayoutValue(100, 96) == 100
    && MainForm.ScaleLayoutValue(100, 120) == 125
    && MainForm.ScaleLayoutValue(100, 168) == 175
    && MainForm.ScaleLayoutValue(100, 192) == 200,
    "logical UI metrics convert to device pixels at common monitor DPI values");
Exception? dialogKeyboardFailure = null;
var dialogKeyboardThread = new Thread(() =>
{
    var dialogSettings = Path.Combine(Path.GetTempPath(), $"nfsmw-dialog-keyboard-{Guid.NewGuid():N}.json");
    try
    {
        GuiSettings.UseQaFile(dialogSettings);
        new GuiSettings { RememberGame = false, RememberMod = false }.Save();
        using var form = new MainForm();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainForm).GetField("_lastOperation", flags)!.SetValue(form,
            new InstallOperationOutcome(false, false, false, "QA-only transaction", ["QA ONLY"],
                [], [], [], 2, true, false, "QA-only operation details", "", "rolledback"));
        form.Show();
        var handled = false;
        Exception? callbackFailure = null;
        using var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(candidate =>
                candidate.Controls.Find("operation-details-log", true).Length > 0);
            if (dialog is null) return;
            timer.Stop();
            try
            {
                if (dialog.CancelButton is not Control { Name: "close-operation-details" })
                    throw new InvalidOperationException("operation details has no Close cancellation action");
                handled = (bool)typeof(Form).GetMethod("ProcessDialogKey", flags)!
                    .Invoke(dialog, [Keys.Escape])!;
            }
            catch (Exception ex) { callbackFailure = ex; }
            finally { if (!dialog.IsDisposed) dialog.Close(); }
        };
        timer.Start();
        typeof(MainForm).GetMethod("ShowOperationDetails", flags)!.Invoke(form, null);
        if (callbackFailure is not null) throw callbackFailure;
        if (!handled) throw new InvalidOperationException("operation details did not handle Escape");

        var reducedBefore = Motion.ForceReduced;
        try
        {
            Motion.ForceReduced = true;
            using var confirmTimer = new System.Windows.Forms.Timer { Interval = 50 };
            var confirmationHandled = false;
            confirmTimer.Tick += (_, _) =>
            {
                var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(candidate =>
                    candidate.Controls.Find("confirm-operation", true).Length > 0);
                if (dialog is null) return;
                confirmTimer.Stop();
                try
                {
                    var button = dialog.Controls.Find("confirm-operation", true).Single();
                    Check(button is ActionButton { Primary: true, Destructive: true }
                        && dialog.ActiveControl?.Name == "confirm-cancel",
                        "permanent deletion has a danger action and initial focus on Cancel");
                    Check(dialog.Opacity == 1, "reduced motion displays confirmation at full opacity immediately");
                    confirmationHandled = (bool)typeof(Form).GetMethod("ProcessDialogKey", flags)!
                        .Invoke(dialog, [Keys.Escape])!;
                }
                catch (Exception ex) { callbackFailure = ex; }
                finally { if (!dialog.IsDisposed) dialog.Close(); }
            };
            confirmTimer.Start();
            var confirmed = (bool)typeof(MainForm).GetMethod("ShowOperationConfirmation", flags)!.Invoke(form,
                ["QA confirmation", "QA permanent deletion", "Delete from list", "triangle-alert",
                    "QA mod", @"C:\QA\game", true, true])!;
            if (callbackFailure is not null) throw callbackFailure;
            Check(confirmationHandled && !confirmed, "Escape closes the confirmation without accepting the dangerous action");

            using var busy = new StatusGlyph { Spinning = true };
            using var decoration = new StatusGlyph { IconName = "package" };
            using var activity = new InstallActivityRail { Size = new Size(280, 6) };
            form.Controls.AddRange([busy, decoration, activity]);
            _ = busy.Handle;
            _ = decoration.Handle;
            var glyphTimer = typeof(StatusGlyph).GetField("timer", flags)!;
            Check(glyphTimer.GetValue(busy) is null,
                "reduced motion has no spinner timer on a visible busy status");
            var activityTimer = (System.Windows.Forms.Timer)typeof(InstallActivityRail).GetField("timer", flags)!.GetValue(activity)!;
            Check(!activityTimer.Enabled, "reduced motion keeps the install activity rail static");
            Control RenderTransition(bool animate)
            {
                typeof(MainForm).GetMethod("RenderPage", flags)!.Invoke(form, [animate]);
                return (Control)typeof(MainForm).GetField("_page", flags)!.GetValue(form)!;
            }
            Check(!RenderTransition(true).Controls.OfType<TransitionLayer>().Any(),
                "reduced motion skips a requested page transition");
            Motion.ForceReduced = false;
            var shouldFade = !Motion.Reduced;
            using var opening = new DarkDialog { AnimateOpening = true, ShowInTaskbar = false };
            var initialOpacity = 1d;
            var settled = false;
            var fadeClock = Stopwatch.StartNew();
            using var settleTimer = new System.Windows.Forms.Timer { Interval = 40 };
            opening.Shown += (_, _) => initialOpacity = opening.Opacity;
            settleTimer.Tick += (_, _) =>
            {
                if (!opening.Visible || (opening.Opacity < 1 && fadeClock.ElapsedMilliseconds < 3000)) return;
                settled = opening.Opacity == 1;
                settleTimer.Stop();
                opening.Close();
            };
            settleTimer.Start();
            opening.ShowDialog(form);
            Check(shouldFade == (initialOpacity < 1) && settled,
                "dialog entry follows Windows motion and settles at full opacity");
            var layer = RenderTransition(true).Controls.OfType<TransitionLayer>().SingleOrDefault();
            Check((layer is null) == Motion.Reduced, "a requested transition follows the Windows motion setting");
            var instantPage = RenderTransition(false);
            Check((layer is null || layer.IsDisposed) && !instantPage.Controls.OfType<TransitionLayer>().Any(),
                "an immediate screen change disposes an interrupted transition");
            Check(glyphTimer.GetValue(decoration) is null,
                "visible decorative glyphs never start a motion timer");
            busy.Hide();
            busy.Show();
            Check(Motion.Reduced || glyphTimer.GetValue(busy) is System.Windows.Forms.Timer { Enabled: true },
                "a visible busy glyph starts its timer when motion is enabled");
            busy.Hide();
            Check(glyphTimer.GetValue(busy) is null,
                "hiding a busy glyph stops and releases the timer");
            activity.Hide();
            activity.Show();
            Check(Motion.Reduced || activityTimer.Enabled, "the visible install activity rail runs with Windows motion enabled");
            activity.Hide();
            Check(!activityTimer.Enabled, "hiding the install activity rail stops its timer");
        }
        finally { Motion.ForceReduced = reducedBefore; }
    }
    catch (Exception ex) { dialogKeyboardFailure = ex; }
    finally
    {
        TryDeleteQaFile(dialogSettings);
        TryDeleteQaFile(dialogSettings + ".bak");
    }
});
dialogKeyboardThread.SetApartmentState(ApartmentState.STA);
dialogKeyboardThread.Start();
dialogKeyboardThread.Join();
Check(dialogKeyboardFailure is null,
    "the native operation-details dialog routes Escape to Close and exits its modal loop: "
        + (dialogKeyboardFailure?.Message ?? "confirmed"));

var fontAt100 = Theme.FontForDpi(14, 96);
var fontAt175 = Theme.FontForDpi(14, 168);
Check(Math.Abs(fontAt100.Size - 14) < 0.01f && Math.Abs(fontAt175.Size - 24.5f) < 0.01f,
    "pixel-based UI fonts scale with device DPI instead of staying at their 96-DPI size");
Check(TextLayout.MeasureWrappedHeight("Readable at every scale", fontAt175, 980, 4, 168)
        >= MainForm.ScaleLayoutValue(TextLayout.MeasureWrappedHeight("Readable at every scale", fontAt100, 560), 168),
    "wrapped text measurement scales fonts and padding with the DPI-aware bounds");
Check(MainForm.ResolveLayoutDpi(168, 96) == 168,
    "new child layout inherits the main form DPI before the child handle is created");
Check(MainForm.RightAlignedLeft(1600, 198, 24, 168) == 1211,
    "right-aligned controls preserve their logical width and margin at 175 percent DPI");
Check(MainForm.AvailableDeviceWidth(1600, 78, 32, 168) == 1407,
    "content widths preserve scaled left and right insets at 175 percent DPI");
Check(MainForm.MeasureOperationConfirmationButtonWidth("OK", 168)
        == MainForm.ScaleLayoutValue(172, 168),
    "confirmation buttons retain their DPI-scaled minimum width");
var cancelButtonWidth175 = MainForm.ScaleLayoutValue(250, 168);
var cancelButtonTextWidth175 = new[] { "Отменить установку", "Cancel installation" }
    .Max(text => TextRenderer.MeasureText(text, fontAt175).Width + MainForm.ScaleLayoutValue(58, 168));
Check(cancelButtonWidth175 >= cancelButtonTextWidth175,
    "progress-cancellation label fits the DPI-scaled button in Russian and English at 175 percent");
var scrollbarDpis = new[] { 96, 120, 144, 168 };
Check(scrollbarDpis.All(dpi => MainForm.PageContentWidth(2000, dpi)
        == 2000 - SystemInformation.GetVerticalScrollBarWidthForDpi(dpi)),
    "scrollable page reserves the per-monitor scrollbar width at 100/125/150/175 percent DPI");
var longTransactionPath = "C:\\QA\\" + string.Join("\\",
    Enumerable.Repeat("segment-" + new string('x', 36), 5)) + "\\transaction.json";
var rawResultMessage = "[1/2] Binary CLI completed: " + longTransactionPath;
foreach (var dpi in scrollbarDpis)
{
    var font = Theme.FontForDpi(11, dpi);
    var width = MainForm.ScaleLayoutValue(260, dpi);
    foreach (var (name, text) in new[]
    {
        ("Windows path", longTransactionPath),
        ("UNC path with spaces", @"\\server\mods with spaces\" + longTransactionPath[6..]),
        ("URL", "https://example.invalid/" + new string('x', 280) + "/result.json"),
        ("mixed summary", rawResultMessage + Environment.NewLine + "Готово / Completed"),
        ("unbroken filename", new string('x', 280) + ".json")
    })
    {
        using var label = new Label { Text = text, Font = font, UseMnemonic = false, UseCompatibleTextRendering = false };
        var preferred = label.GetPreferredSize(new Size(width, 0));
        Check(preferred.Width <= width && TextLayout.MeasureWrappedHeight(text, font, width, 2, dpi)
                == preferred.Height + MainForm.ScaleLayoutValue(2, dpi),
            $"{name} measurement matches native Label wrapping at {dpi} DPI");
    }
}
Check(TextLayout.MeasureWrappedHeight(longTransactionPath, Theme.Font(11), 260, 2)
        > TextLayout.MeasureWrappedHeight(longTransactionPath, Theme.Font(11), 1000, 2),
    "long paths wrap according to available width instead of fixed separator breaks");

var resultLayoutSettings = Path.Combine(Path.GetTempPath(), $"nfsmw-result-layout-{Guid.NewGuid():N}.json");
try
{
    GuiSettings.UseQaFile(resultLayoutSettings);
    new GuiSettings { RememberGame = false, RememberMod = false, Language = "en" }.Save();
    using var form = new MainForm();
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    void SetResultField(string name, object value) => typeof(MainForm).GetField(name, flags)!.SetValue(form, value);
    Control Render()
    {
        typeof(MainForm).GetMethod("RenderPage", flags)!.Invoke(form, [false]);
        return (Control)typeof(MainForm).GetField("_page", flags)!.GetValue(form)!;
    }

    Render();
    form.Show();
    Application.DoEvents();
    var firstRun = (Control)typeof(MainForm).GetField("_page", flags)!.GetValue(form)!;
    var updateHome = typeof(MainForm).GetMethod("UpdateHomePage", flags)!;
    var originalGameCard = firstRun.Controls.Find("home-game-card", true).Single();
    Check(form.Controls.Find("home-language", true).SingleOrDefault()?.Visible == true
        && originalGameCard.Controls.OfType<Label>().Any(label => label.Visible && label.Text.Contains("speed.exe"))
        && firstRun.Controls.Find("home-components", true).SingleOrDefault()?.Visible == true,
        "Home gives first-time players a language switch, the game marker and optional component setup");
    Check(firstRun.Controls.Find("game", true).Single() is ActionButton { Primary: true, Visible: true }
        && !firstRun.Controls.Find("launch", true).Single().Visible
        && !firstRun.Controls.Find("pick-mod", true).Single().Visible
        && !firstRun.Controls.Find("latest-details", true).Single().Visible,
        "first-run Home shows one next action and no empty result or unavailable actions");
    SetResultField("_gamePath", resultLayoutSettings);
    updateHome.Invoke(form, [false]);
    Check(ReferenceEquals(firstRun, typeof(MainForm).GetField("_page", flags)!.GetValue(form))
        && ReferenceEquals(originalGameCard, firstRun.Controls.Find("home-game-card", true).Single())
        && originalGameCard.Controls.OfType<Label>()
            .Any(label => label.Visible && label.ForeColor == Theme.Red && label.Text.Contains("speed.exe")),
        "Home updates its original card when the selected folder lacks speed.exe");
    var homeFixture = Path.Combine(Path.GetTempPath(), "mwmm-home-cards-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(homeFixture);
    var fixtureGame = Path.Combine(homeFixture, "speed.exe");
    var fixtureMod = Path.Combine(homeFixture, "second.zip");
    try
    {
        File.WriteAllText(fixtureGame, "");
        File.WriteAllText(fixtureMod, "");
        var archiveDrop = new DataObject();
        archiveDrop.SetFileDropList(new System.Collections.Specialized.StringCollection { fixtureMod });
        Check(MainForm.DroppedMod(archiveDrop) == fixtureMod, "Explorer file drops accept a single mod archive");
        var gameDrop = new DataObject();
        gameDrop.SetFileDropList(new System.Collections.Specialized.StringCollection { homeFixture });
        Check(MainForm.DroppedMod(gameDrop) is null, "Explorer drops reject the game folder as a mod source");
        var multiple = new DataObject();
        multiple.SetFileDropList(new System.Collections.Specialized.StringCollection { fixtureMod, fixtureGame });
        Check(MainForm.DroppedMod(multiple) is null, "dropping several files cannot silently select just one");
        SetResultField("_gamePath", homeFixture);
        updateHome.Invoke(form, [false]);
        Check(firstRun.Controls.Find("pick-mod", true).Single().Visible
            && firstRun.Controls.Find("pick-folder", true).Single().Visible
            && firstRun.Controls.Find("home-recommended", true).Single().Visible,
            "a selected game offers archive, folder and recommended fixes directly");
        var scripts = Path.Combine(homeFixture, "scripts");
        Directory.CreateDirectory(scripts);
        var wide = Path.Combine(scripts, "NFSMostWanted.WidescreenFix.asi");
        var mw = Path.Combine(homeFixture, "MWFixes.asi");
        var versioned = Path.Combine(scripts, "MWFixes-v1.0.2.asi");
        var disabledFile = Path.Combine(scripts, "MWFixes.asi.disabled");
        var fusion = Path.Combine(scripts, "NFSMostWanted.FusionFix.asi");
        var loader = Path.Combine(homeFixture, "dinput8.dll");
        var fixesCard = firstRun.Controls.Find("home-fixes", true).Single();
        try
        {
            File.WriteAllText(loader, "local loader");
            File.WriteAllText(wide, "different widescreen version");
            File.WriteAllText(disabledFile, "disabled plugin");
            updateHome.Invoke(form, [false]);
            Check(fixesCard.Visible && fixesCard.Controls.OfType<Label>().Any(l => l.Text.Contains("MWFixes")),
                "Home suggests only MWFixes when a custom widescreen plugin is present");
            File.WriteAllText(mw, "different version");
            updateHome.Invoke(form, [false]);
            Check(!fixesCard.Visible, "Home hides recommendations when both fixes are installed manually");
            File.Move(mw, versioned);
            updateHome.Invoke(form, [false]);
            Check(!fixesCard.Visible, "a version suffix does not make MWFixes eligible for another download");
            File.Move(versioned, mw);
            File.Delete(loader);
            updateHome.Invoke(form, [false]);
            Check(fixesCard.Visible, "a missing loader still needs attention");
            File.WriteAllText(loader, "loader");
            File.Delete(wide);
            updateHome.Invoke(form, [false]);
            Check(fixesCard.Visible && fixesCard.Controls.OfType<Label>().Any(l => l.Text.Contains("Widescreen Fix")),
                "removing one plugin restores its recommendation");
            File.Delete(mw);
            File.WriteAllText(fusion, "fusion");
            updateHome.Invoke(form, [false]);
            Check(!fixesCard.Visible, "Home recognizes Fusion Fix instead of recommending duplicates");
        }
        finally
        {
            foreach (var file in new[] { wide, mw, fusion, loader, versioned, disabledFile }) File.Delete(file);
            Directory.Delete(scripts);
            updateHome.Invoke(form, [false]);
        }
        SetResultField("_modPath", homeFixture + Path.DirectorySeparatorChar);
        typeof(MainForm).GetMethod("RequestReadOnlyAnalysis", flags)!.Invoke(form, null);
        Check(firstRun.Controls.Find("home-analysis-status", true).Single().Text.Contains("game folder")
            && !firstRun.Controls.Find("install", true).Single().Visible,
            "selecting the game itself as a mod stops before analysis and explains the mistake");
        SetResultField("_modPath", fixtureMod);
        var analysisState = typeof(MainForm).GetNestedType("HomeAnalysisState", BindingFlags.NonPublic)!;
        var install = firstRun.Controls.Find("install", true).Single();
        var status = firstRun.Controls.Find("home-analysis-status", true).Single();
        SetResultField("_analysisState", Enum.Parse(analysisState, "Running"));
        updateHome.Invoke(form, [false]);
        Check(!install.Enabled && !install.Visible && status.Visible && status.Text.Contains("Checking"),
            "Home keeps installation unavailable while the current archive is being checked");
        SetResultField("_analysis", ResultFor("current result") with { PlannedFileCount = 2 });
        SetResultField("_analysisState", Enum.Parse(analysisState, "Ready"));
        updateHome.Invoke(form, [true]);
        Check(ReferenceEquals(status, firstRun.Controls.Find("home-analysis-status", true).Single())
            && ReferenceEquals(install, firstRun.Controls.Find("install", true).Single())
            && status.Text.Contains("Files: 2") && install.Enabled && install.Visible,
            "a completed check updates the existing Home status and enables its existing install button");
        var replace = firstRun.Controls.Find("replace-conflicts", true).Single();
        Check(!replace.Visible, "a clean mod does not ask the player to overwrite files");
        SetResultField("_analysis", ResultFor("ED package") with
        {
            RegisteredCarName = "Nissan GT-R (R35)", BinaryScriptCount = 1, VltScriptCount = 1
        });
        updateHome.Invoke(form, [false]);
        Check(install.Visible && status.Text.Contains("Nissan GT-R (R35)") && !replace.Visible,
            "a supported Ed add-on offers automatic registration by car name");
        SetResultField("_analysisState", Enum.Parse(analysisState, "Blocked"));
        SetResultField("_analysis", ResultFor("conflict") with
        {
            Blocked = true, Conflicts = [@"Existing file differs: scripts\test.ini (use --replace only when intentional)"]
        });
        updateHome.Invoke(form, [false]);
        Check(replace.Visible && !install.Visible && !status.Text.Contains("--replace"),
            "conflicting files require an explicit choice with a player-facing explanation");
        SetResultField("_analysis", ResultFor("missing texture loader") with
        {
            Blocked = true, Conflicts = ["TexWizard 1.2 for Most Wanted is required. Install TexWizard_MW.zip first."]
        });
        updateHome.Invoke(form, [false]);
        var wizardSetup = firstRun.Controls.Find("get-component", true).Single();
        Check(wizardSetup.Visible && wizardSetup.Text.Contains("TexWizard") && !install.Visible && !replace.Visible,
            "SunSet offers the pinned Most Wanted texture loader before the mod");
        SetResultField("_analysis", ResultFor("unregistered car") with
        {
            Blocked = true, RequiresEdRegistration = true,
            Conflicts = ["Ed The Car Dealer registration is required for this car and cannot be verified by MWMM. Installation is blocked."]
        });
        updateHome.Invoke(form, [false]);
        Check(!wizardSetup.Visible && !install.Visible && !replace.Visible && status.Text.Contains("Ed The Car Dealer"),
            "unverified car registration has an explicit reason and no install action");
        SetResultField("_analysis", ResultFor("missing component") with
        {
            Blocked = true, Conflicts = ["Binary is required by this package but was not found. The game was not changed."]
        });
        updateHome.Invoke(form, [false]);
        Check(!replace.Visible && firstRun.Controls.Find("get-component", true).Single().Visible,
            "a missing tool leads straight to setup without offering file replacement");
        Check(firstRun.Controls.Find("get-component", true).Single().Text == "Download and set up"
            && status.Text.Contains("Binary") && !status.Text.Contains("VltEd"),
            "the one-click setup names only the required tool and states that it downloads it");
        var sourceCard = firstRun.Controls.Find("home-mod-card", true).Single();
        var firstAction = sourceCard.Controls.Find("pick-mod", true).Single();
        var folderAction = sourceCard.Controls.Find("pick-folder", true).Single();
        Check(sourceCard.Controls.OfType<Label>().Where(label => label.Visible)
            .All(label => !label.Bounds.IntersectsWith(firstAction.Bounds) && !label.Bounds.IntersectsWith(folderAction.Bounds)),
            "paths stay clear of both archive and folder actions, including when pickers wrap below the path");
        SetResultField("_modsLoadedForGamePath", homeFixture);
        SetResultField("_gameMatches13", true);
        SetResultField("_managedMods", new[] { Entry("Widescreen Fix", "disabled") });
        ((ActionButton)firstRun.Controls.Find("home-recommended", true).Single()).PerformClick();
        var fixes = (Control)typeof(MainForm).GetField("_page", flags)!.GetValue(form)!;
        Check(fixes.Controls.Find("mods-recommended", true).Single() is ActionButton { Text: "Back to mods", Visible: true }
            && !fixes.Controls.Find("mods-filter-managed", true).Single().Visible,
            "the Home shortcut opens the catalog inside Mods with the library filters hidden");
        Check(fixes.Controls.Find("widescreen-fix-install", true).Single() is ActionButton { Text: "Enable", Enabled: true },
            "a disabled recommended fix can be enabled without downloading another copy");
        SetResultField("_managedMods", new[] { Entry("Widescreen Fix", "installed") with { HasFileDrift = true } });
        Check(Render().Controls.Find("widescreen-fix-install", true).Single().Text == "Manage mod",
            "a damaged fix opens management rather than installing over existing files");
        SetResultField("_managedMods", Array.Empty<ModManagerEntry>());
        SetResultField("_gameMatches13", false);
        Check(!Render().Controls.Find("mwfixes-install", true).Single().Enabled,
            "an unrecognized game build disables downloads before fetching a fix");
        SetResultField("_modsView", ManagedModsView.Managed);
        var adapterFile = Path.Combine(homeFixture, "NFSMWHUDAdapter.asi");
        var wideFile = Path.Combine(homeFixture, "NFSMostWanted.WidescreenFix.asi");
        try
        {
            File.WriteAllText(adapterFile, "test");
            File.WriteAllText(wideFile, "test");
            var externalLoader = Path.Combine(homeFixture, "dinput8.dll");
            File.WriteAllText(externalLoader, "test");
            try
            {
                SetResultField("_gameMatches13", true);
                SetResultField("_modsView", ManagedModsView.Recommended);
                var catalog = Render();
                Check(catalog.Controls.Find("widescreen-fix-detected", true).Length == 1
                    && catalog.Controls.Find("widescreen-fix-install", true).Length == 0,
                    "a manually installed fix gets a badge instead of a second install action");
            }
            finally
            {
                File.Delete(externalLoader);
                SetResultField("_modsView", ManagedModsView.Managed);
            }
            Check(Render().Controls.Find("mods-list-notice", true).Single().Text.Contains("HUD Adapter"),
                "My mods warns for an already installed HUD pair");
            File.Delete(adapterFile);
            Check(!Render().Controls.Find("mods-list-notice", true).Single().Text.Contains("HUD Adapter"),
                "My mods clears the HUD warning after the adapter is removed");
        }
        finally { File.Delete(adapterFile); File.Delete(wideFile); }
    }
    finally
    {
        File.Delete(fixtureGame);
        File.Delete(fixtureMod);
        Directory.Delete(homeFixture);
    }

    var outcome = new InstallOperationOutcome(false, false, false, longTransactionPath,
        [rawResultMessage], [], [], [new("Binary", "Cancelled", "", [], true)],
        2, true, false, rawResultMessage, "", "rolledback");
    var wizardStep = typeof(MainForm).GetNestedType("InstallWizardStep", BindingFlags.NonPublic)!;
    SetResultField("_currentPage", "install");
    SetResultField("_installWizardStep", Enum.Parse(wizardStep, "Review"));
    SetResultField("_wizardAnalysis", ResultFor("review") with
    {
        PlannedFileCount = 3, NewFileCount = 1, Replacements = [@"scripts\config.ini"]
    });
    var review = Render();
    var reviewLabels = review.Controls.OfType<Card>().Single().Controls.OfType<Label>().Select(label => label.Text).ToArray();
    Check(reviewLabels.Any(text => text.Contains("New files: 1") && text.Contains("Files to replace: 1")
        && text.Contains("Already in game: 1")) && reviewLabels.Contains(@"scripts\config.ini"),
        "review distinguishes new, existing and replaced files and shows replacement paths");
    SetResultField("_wizardAnalysis", ResultFor("loader") with { LoaderChoiceAvailable = true, ReplaceConflictingFiles = true });
    var loaderOption = (DarkCheckBox)Render().Controls.Find("replace-loader", true).Single();
    Check(!loaderOption.Checked && loaderOption.Text.Contains("dinput8.dll"),
        "general replacement never selects loader replacement");
    loaderOption.Checked = true;
    Check(((DarkCheckBox)Render().Controls.Find("replace-loader", true).Single()).Checked,
        "explicit loader choice survives rendering the current review again");
    SetResultField("_wizardAnalysis", new ReadOnlyAnalysisResult("QA", 1, 0, 0, 0, [], 0, 1, 0,
        true, false, false, ["Multiple different files target the same path: scripts/sample.ini"], [], []));
    var blockedReview = Render();
    Check(!blockedReview.Controls.Find("wizard-review-next", true).Single().Enabled
        && blockedReview.Controls.Find("wizard-analysis-details", true).Single().Enabled
        && blockedReview.Controls.OfType<Card>().Single().Controls.OfType<Label>()
            .Any(label => label.Text.Contains("several variants") && label.Text.Contains("choose one variant folder")),
        "blocked Review explains the conflict and keeps Details available");

    const string noProfiles = "New Installation (No Profiles)";
    SetResultField("_wizardAnalysis", ResultFor("profile setup") with
    {
        QuestionCount = 1,
        Questions = [new("install-mode", "Setup.end", "combobox", "Please choose what to do.",
            ["New Installation", noProfiles], true)]
    });
    SetResultField("_installWizardStep", MainForm.InstallWizardStep.Parameters);
    var optionsPage = Render();
    var riskyChoice = (ActionButton)optionsPage.Controls.Find("install-question-0-option-1", true).Single();
    Check(riskyChoice.Text.Contains("existing saves") && riskyChoice.WrapText,
        "No Profiles warns about existing saves before the player selects it");
    riskyChoice.PerformClick();
    var sentAnswers = (Dictionary<string, string>)typeof(MainForm).GetMethod("BuildInstallAnswers", flags)!.Invoke(form, null)!;
    Check(sentAnswers["install-mode"] == noProfiles && sentAnswers["__mwmm_skip_profile_save"] == "true",
        "the save warning never changes the answer sent to the installer");

    SetResultField("_lastOperation", outcome);
    SetResultField("_installWizardStep", Enum.Parse(wizardStep, "Result"));
    var page = Render();
    var stepLabels = page.Controls.OfType<Label>().ToArray();
    Check(stepLabels.Any(label => label.Text == "Cancelled" && label.ForeColor == Theme.Amber)
        && !stepLabels.Any(label => label.Text.Contains("Parameters") || label.Text == "✓  Install"),
        "cancelled installation states the outcome and skips a parameter step without parameters");
    var labels = page.Controls.OfType<Card>().Single().Controls.OfType<Label>().ToArray();
    Check(labels.Any(label => label.Text.Contains("undid the changes"))
        && !labels.Any(label => label.Text.Contains(longTransactionPath) || label.Text.Contains(rawResultMessage)),
        "Result explains a confirmed rollback without putting log lines and paths in the status card");
    var details = (string)typeof(MainForm).GetMethod("GetOperationDetailsText", flags)!.Invoke(form, null)!;
    Check(details.Contains("Transaction (rolledback): " + longTransactionPath)
        && details.Contains("Binary: Cancelled") && details.Contains(rawResultMessage),
        "Details retains the original transaction path, stage status and raw operation log");

    SetResultField("_wizardHasParameters", true);
    SetResultField("_lastOperation", outcome with { Success = true, CancellationRequested = false });
    Check(Render().Controls.OfType<Label>().Any(label => label.Text == "✓  Install" && label.ForeColor == Theme.Green),
        "successful installation marks the install step complete");
    SetResultField("_lastOperation", outcome with { AwaitingProfileSave = true, CancellationRequested = false });
    var paused = Render();
    Check(paused.Controls.OfType<Label>().Any(label => label.Text == "Paused" && label.ForeColor == Theme.Amber)
        && paused.Controls.Find("wizard-resume", true).Single().Enabled,
        "profile-save pause offers Continue and leaves the install step incomplete");
    SetResultField("_lastOperation", outcome with { CancellationRequested = false, RecoveryRequired = true });
    Check(Render().Controls.OfType<Label>().Any(label => label.Text == "Failed" && label.ForeColor == Theme.Red),
        "failed installation leaves the install step incomplete");
    SetResultField("_wizardGamePath", Path.GetDirectoryName(resultLayoutSettings)!);
    Check(Render().Controls.Find("wizard-result-mods", true).Length == 0,
        "the result avoids linking to a different selected game's library");
    SetResultField("_gamePath", Path.GetDirectoryName(resultLayoutSettings)!);
    Check(Render().Controls.Find("wizard-result-mods", true).Single() is ActionButton
        { Primary: true, Text: "Open Recovery" },
        "recovery offers a direct link to the matching game's recovery view");

    SetResultField("_lastOperation", outcome with { Success = true, CancellationRequested = false });
    SetResultField("_animateInstallSuccess", true);
    StatusGlyph FindResultGlyph(Control result) => result.Controls.OfType<Card>().Single().Controls.OfType<StatusGlyph>().Single();
    Check(FindResultGlyph(Render()).Success && !FindResultGlyph(Render()).Success,
        "a new successful outcome requests one animation and a subsequent render keeps the check static");

    SetResultField("_currentPage", "mods");
    SetResultField("_modsLoadedForGamePath", Path.GetDirectoryName(resultLayoutSettings)!);
    SetResultField("_managedMods", new[] { driftContract });
    form.MinimumSize = Size.Empty;
    form.ClientSize = new Size(MainForm.ScaleLayoutValue(870, form.DeviceDpi), form.ClientSize.Height);
    var modPage = Render();
    var row = modPage.Controls.Find("managed-mod-row-0", true).Single();
    var state = row.Controls.OfType<StateBadge>().Single();
    var rowAction = row.Controls.Find("mods-action-0", true).OfType<ActionButton>().Single();
    Check(state.Text == "Files changed" && rowAction.Text == "Details" && rowAction.Top >= state.Bottom,
        "a narrow mod row keeps its warning and details-only action visible on separate lines");
    Check(row.Controls.Find("mods-remove-0", true).Length == 0,
        "no direct removal is offered while the installed files have drifted");
    SetResultField("_managedMods", new[] { Entry("normal", "installed") });
    var normal = Render().Controls.Find("managed-mod-row-0", true).Single();
    var remove = normal.Controls.Find("mods-remove-0", true).Single();
    var rowName = normal.Controls.OfType<WrappedModTitle>().Single();
    Check(normal.Controls.OfType<Label>().Where(label => label.Visible && label != rowName)
        .All(label => !rowName.Bounds.IntersectsWith(label.Bounds)), "the title leaves space for the date and count on a narrow row");
    Check(remove.Visible && remove.Left > normal.Controls.Find("mods-action-0", true).Single().Right
        && remove.Right < normal.Controls.Find("mods-more-0", true).Single().Left,
        "a narrow mod row makes removal visible beside disable and details");
}
finally
{
    TryDeleteQaFile(resultLayoutSettings);
    TryDeleteQaFile(resultLayoutSettings + ".bak");
}
var shortCheckboxHeight = DarkCheckBox.MeasureRequiredHeight("Dark theme", Theme.Font(), 520);
Check(shortCheckboxHeight == 32, "short checkbox labels keep the compact baseline height");
Check(DarkCheckBox.MeasureRequiredHeight("Dark theme", fontAt175, 910, 168)
        >= MainForm.ScaleLayoutValue(32, 168),
    "short checkbox labels retain their DPI-scaled minimum height at 175 percent");
var longCheckboxLabel = string.Concat(Enumerable.Repeat(
    "Enable automatic removal from the manager list after a successful rollback. ", 7));
var narrowCheckboxHeight = DarkCheckBox.MeasureRequiredHeight(longCheckboxLabel, Theme.Font(), 260);
Check(narrowCheckboxHeight > shortCheckboxHeight,
    "long checkbox labels receive enough height to wrap instead of truncating");
Check(narrowCheckboxHeight >= DarkCheckBox.MeasureRequiredHeight(longCheckboxLabel, Theme.Font(), 800),
    "narrow checkbox labels reserve at least as much height as wide labels");
var sharedThemeFont = Theme.Font();
var confirmButtonWidth = MainForm.MeasureOperationConfirmationButtonWidth("Установить");
Check(confirmButtonWidth >= 172, "confirmation button measurement keeps its minimum width");
Check(MainForm.GetManagerCloseWaitingMessage(english: false)
        == "Окно закроется, когда завершится текущее действие."
    && MainForm.GetManagerCloseWaitingMessage(english: true)
        == "The window will close when the current action finishes.",
    "closing during a manager action clearly says it will continue without interruption");
Check(sharedThemeFont.Height > 0 && TextRenderer.MeasureText("Главная", sharedThemeFont).Width > 0,
    "confirmation button measurement leaves the shared theme font usable");
var pickerRoot = Path.Combine(Path.GetTempPath(), $"mwmm-picker-regression-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(pickerRoot);
    var archivePath = Path.Combine(pickerRoot, "mod.zip");
    File.WriteAllText(archivePath, "fixture");
    Check(ManagedModsPolicy.GetFolderPickerInitialPath(pickerRoot) == pickerRoot,
        "folder picker keeps the selected mod directory");
    Check(ManagedModsPolicy.GetFolderPickerInitialPath(archivePath) == pickerRoot,
        "folder picker opens beside a previously selected archive");
}
finally
{
    if (Directory.Exists(pickerRoot)) Directory.Delete(pickerRoot, recursive: true);
}
Check(installedMod.CanDisable && installedMod.CanRemove,
    "installed mod exposes disable and remove actions");
Check(disabledMod.CanEnable && disabledMod.CanRemove,
    "disabled mod exposes enable and remove actions");
Check(awaitingMod.CanContinue && awaitingMod.CanRemove && !awaitingMod.CanDisable,
    "awaiting-profile-save exposes continue and safe rollback only");
Check(ManagedModsPolicy.ShouldKeepPendingContinuation(false, true, false, "awaiting-profile-save"),
    "an initially paused installation keeps its Continue shortcut");
Check(ManagedModsPolicy.ShouldKeepPendingContinuation(true, false, false, "awaiting-profile-save"),
    "a failed Continue keeps its pending path while the backend still reports profile-save state");
Check(ManagedModsPolicy.ShouldKeepPendingContinuation(true, false, false, "unknown")
    && !ManagedModsPolicy.ShouldKeepPendingContinuation(true, false, false, "unknown", succeeded: true),
    "an unconfirmed backend failure preserves the pending continuation");
Check(!ManagedModsPolicy.CanAdvanceInstallReview(true, true)
    && ManagedModsPolicy.CanAdvanceInstallReview(true, false)
    && !ManagedModsPolicy.CanAdvanceInstallReview(false, false),
    "blocked install or upgrade preflight cannot advance past the wizard review page");
var russianRunningGameMessage = "Игра уже запущена (speed.exe, PID 123). Закрой её перед изменением модов.";
Check(ManagedModsPolicy.LocalizeBackendMessage(russianRunningGameMessage, true)
    == "The game is already running (speed.exe, PID 123). Close it before changing mods.",
    "Russian game-process guard message is localized in English UI");
Check(!ManagedModsPolicy.ShouldKeepPendingContinuation(true, false, true, "awaiting-profile-save"),
    "a recovery-required outcome does not expose an unsafe Continue shortcut");
Check(!ManagedModsPolicy.ShouldKeepPendingContinuation(true, false, false, "rolledback"),
    "a confirmed terminal rollback clears the pending Continue shortcut");
Check(ManagedModsPolicy.ShouldAutoForgetAfterRemoval(true, true, "recover", awaitingMod.State),
    "automatic history removal includes a confirmed rollback of a paused installation");
Check(!ManagedModsPolicy.ShouldAutoForgetAfterRemoval(true, false, "recover", awaitingMod.State),
    "automatic history removal never runs after a failed rollback");
Check(!ManagedModsPolicy.ShouldAutoForgetAfterRemoval(true, true, "recover", recoverableMod.State),
    "automatic history removal preserves recoverable transaction evidence");
Check(!ManagedModsPolicy.ShouldAutoForgetAfterRemoval(false, true, "remove", installedMod.State),
    "automatic history removal respects the disabled setting");
Check(rolledBackMod.CanEnable && !rolledBackMod.CanRemove,
    "rolled-back managed mod can be re-enabled but is not redundantly removed");
Check(!(rolledBackMod with { BackendCanEnable = false }).CanEnable,
    "UI does not offer Enable when backend validation rejects the saved after-state");
var blockedEnableMod = rolledBackMod with
{
    BackendCanEnable = false,
    EnableIssues = ["saved mod state is missing: CARS\\TEST\\FILE.BIN"]
};
Check(!blockedEnableMod.CanEnable && blockedEnableMod.CanForget && !blockedEnableMod.IsRecovery,
    "missing re-enable data hides Enable but still allows explicit history removal");
Check(rolledBackMod.CanForget,
    "rolled-back managed mod exposes permanent history removal");
Check(recoverableMod.CanRunRecovery && !blockedRecoveryMod.CanRunRecovery,
    "recovery action is available only when backend CanRecover is true");
Check(!legacyMod.CanDisable && !legacyMod.CanEnable && legacyMod.CanRemove,
    "legacy history permits rollback only when restorable backup data exists");
Check(!Entry("legacy-empty", "legacy", hasMetadata: false, restorableFiles: 0).CanRemove,
    "legacy history without restorable files remains read-only");

foreach (var resultPath in args)
{
    using var json = JsonDocument.Parse(File.ReadAllText(resultPath));
    var actualRoot = json.RootElement;
    var actual = Parse(actualRoot.GetRawText());
    var vltStage = actualRoot.GetProperty("Stages").EnumerateArray()
        .Single(stage => stage.GetProperty("Stage").GetString() == "VLT");
    Check(vltStage.GetProperty("Status").GetString() == "RecoveryRequired",
        $"{Path.GetFileName(resultPath)} exercises the unverified VLT status");
    if (actual.TransactionState.Equals("recovery-required", StringComparison.OrdinalIgnoreCase))
    {
        Check(!vltStage.GetProperty("TerminationConfirmed").GetBoolean(),
            $"{Path.GetFileName(resultPath)} preserves unconfirmed external-writer termination");
        Check(actual.RecoveryRequired,
            $"{Path.GetFileName(resultPath)} preserves the real recovery-required state");
    }
    else
    {
        Check(vltStage.GetProperty("TerminationConfirmed").GetBoolean(),
            $"{Path.GetFileName(resultPath)} confirms fake-host termination");
        Check(actual.TransactionState.Equals("rolledback", StringComparison.OrdinalIgnoreCase),
            $"{Path.GetFileName(resultPath)} reports rolledback in CLI JSON");
        Check(!actual.RecoveryRequired,
            $"{Path.GetFileName(resultPath)} does not request manual recovery after rollback");
    }
}

Console.WriteLine(string.Join(Environment.NewLine, checks.Select(check => $"PASS {check}")));
Console.WriteLine("ALL CHECKS PASSED");
