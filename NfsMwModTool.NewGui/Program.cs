using System.Diagnostics;
using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Motion.ForceReduced = args.Contains("--reduced-motion", StringComparer.OrdinalIgnoreCase);
        const string qaSettingsPrefix = "--qa-settings-file=";
        var qaSettingsArgument = args.FirstOrDefault(argument =>
            argument.StartsWith(qaSettingsPrefix, StringComparison.OrdinalIgnoreCase));
        if (qaSettingsArgument is not null)
        {
            var qaPath = qaSettingsArgument[qaSettingsPrefix.Length..];
            GuiSettings.UseQaFile(qaPath);
            if (Environment.GetEnvironmentVariable("MWMM_QA_SAVES_ROOT") == null)
                Environment.SetEnvironmentVariable("MWMM_QA_SAVES_ROOT", Path.GetFullPath(qaPath) + ".saves");
        }
        using var instance = new Mutex(false, @"Local\NfsMwModTool.NewGui");
        bool acquired;
        try { acquired = instance.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
        {
            ShowLaunchError(GuiSettings.Load());
            return 1;
        }

        try
        {
            if (CliLocator.MissingPackageFile is { } missing)
            {
                ShowLaunchError(GuiSettings.Load(), missing);
                return 1;
            }
            Environment.SetEnvironmentVariable("MWMM_COMPONENTS_DIR", GuiSettings.ComponentsDirectory);
            Application.Run(new MainForm());
            return 0;
        }
        finally { instance.ReleaseMutex(); }
    }

    private static void ShowLaunchError(GuiSettings settings, string? missingFile = null)
    {
        var english = string.Equals(settings.Language, "en", StringComparison.OrdinalIgnoreCase);
        Theme.SetDark(settings.DarkTheme);
        using var dialog = new DarkDialog
        {
            Text = english ? "Launch error" : "Ошибка запуска",
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowIcon = false,
            BackColor = Theme.Bg,
            ForeColor = Theme.Text
        };
        int Scale(int value) => Theme.ScaleForDpi(value, dialog.DeviceDpi);
        var message = missingFile != null
            ? CliLocator.RepairMessage(missingFile, english)
            : english ? "Most Wanted Mod Manager is already running" : "Most Wanted Mod Manager уже запущен";
        var font = Theme.FontForDpi(16, dialog.DeviceDpi, FontStyle.Bold);
        var width = Math.Min(Scale(480), Screen.FromControl(dialog).WorkingArea.Width - Scale(32));
        var textWidth = width - Scale(92);
        var height = Math.Max(Scale(44), TextLayout.MeasureWrappedHeight(message, font, textWidth, 6, dialog.DeviceDpi));
        dialog.ClientSize = new Size(width, height + Scale(102));
        var close = new ActionButton
        {
            Text = english ? "Close" : "Закрыть", DialogResult = DialogResult.OK,
            Primary = true, CenterText = true, DpiScaledLayout = true,
            Bounds = new Rectangle(width - Scale(144), height + Scale(42), Scale(124), Scale(40))
        };
        Theme.BindFontForDpi(close);
        dialog.Controls.AddRange([
            new StatusGlyph
            {
                IconName = "triangle-alert", Ink = Theme.Amber, DpiScaledLayout = true,
                Location = new Point(Scale(16), Scale(20) + (height - Scale(44)) / 2)
            },
            new Label
            {
                Text = message, Font = font, TextAlign = ContentAlignment.MiddleLeft,
                Bounds = new Rectangle(Scale(72), Scale(20), textWidth, height)
            },
            close
        ]);
        dialog.AcceptButton = close;
        dialog.CancelButton = close;
        dialog.ShowDialog();
    }
}

internal sealed record PendingDependency(string TransactionPath, string OriginalModPath);

internal sealed class GuiSettings
{
    public string GamePath { get; set; } = "";
    public string ModPath { get; set; } = "";
    public string Language { get; set; } = "ru";
    public bool RememberGame { get; set; } = true;
    public bool RememberMod { get; set; } = true;
    public bool ShowWarnings { get; set; } = true;
    public bool AutoForgetAfterRemoval { get; set; }
    public bool DarkTheme { get; set; } = true;
    public bool ReducedMotion { get; set; }
    public string PendingGamePath { get; set; } = "";
    public string PendingTransactionPath { get; set; } = "";
    public string PendingModPath { get; set; } = "";
    public Dictionary<string, PendingDependency> PendingDependencies { get; set; } = [];
    public string LastOperationLogPath { get; set; } = "";
    public string LastOperationTransactionPath { get; set; } = "";

    private static string? _qaFilePath;

    private static string FilePath => _qaFilePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NfsMwModTool.NewGui", "settings.json");

    public static string OperationLogsDirectory => Path.Combine(
        Path.GetDirectoryName(FilePath)!, "operation-logs");

    public static string ComponentsDirectory => Path.Combine(Path.GetDirectoryName(FilePath)!, "components");
    public static string RecommendedDownloadsDirectory => Path.Combine(Path.GetDirectoryName(FilePath)!, "recommended-downloads");

    public static void UseQaFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A QA settings file path is required.", nameof(path));

        var fullPath = Path.GetFullPath(path);
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var relativePath = Path.GetRelativePath(temporaryRoot, fullPath);
        if (Path.IsPathRooted(relativePath)
            || relativePath == "."
            || relativePath == ".."
            || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The QA settings file must be a .json file under the temporary directory.", nameof(path));
        }

        _qaFilePath = fullPath;
    }

    public static GuiSettings Load()
    {
        return TryReadSettings(FilePath)
            ?? TryReadSettings(FilePath + ".bak")
            ?? new GuiSettings();
    }

    public void Save()
    {
        var temporary = FilePath + $".tmp-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (!File.Exists(FilePath))
            {
                File.Move(temporary, FilePath);
                return;
            }

            var currentIsValid = TryReadSettings(FilePath) is not null;
            var backup = currentIsValid ? FilePath + ".bak" : null;
            if (backup is not null && File.Exists(backup)) File.Delete(backup);
            File.Replace(temporary, FilePath, backup, ignoreMetadataErrors: true);
        }
        catch
        {
            // Settings are a convenience; installation must not fail because they cannot be saved.
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch { }
        }
    }

    private static GuiSettings? TryReadSettings(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<GuiSettings>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }
}

internal sealed record ManagedModItem(string TransactionPath, string State, string Status, bool HasMetadata,
    int RestorableFiles, bool IsRecovery, bool CanRecover, string RecoveryDetails);

internal sealed class LegacyMainForm : Form
{
    private const int AwaitingProfileSaveExitCode = 10;
    private readonly TextBox _gamePath = new();
    private readonly TextBox _modPath = new();
    private readonly PictureBox _logo = new();
    private readonly Button _install = new();
    private readonly Button _launchGame = new();
    private readonly Button _details = new();
    private readonly Button _modManager = new();
    private readonly CheckBox _darkTheme = new();
    private readonly CheckBox _replaceExisting = new();
    private readonly Label _status = new();
    private readonly Label _pipeline = new();
    private readonly CheckedListBox _stages = new();
    private readonly GroupBox _questionsBox = new();
    private readonly FlowLayoutPanel _questions = new();
    private readonly RichTextBox _log = new();
    private JsonDocument? _report;
    private JsonDocument? _plan;
    private bool _hasScriptStages;
    private bool _planBlocked;
    private bool _requiresExplicitUpgrade;
    private string _lastDetailedLog = "";
    private CancellationTokenSource? _analysisCancellation;
    private GuiSettings _settings = new();
    private bool _analysisRunning;

    public LegacyMainForm()
    {
        Text = "NFS Most Wanted Mod Installer";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(990, 805);
        Size = new Size(1170, 910);
        BackColor = Color.FromArgb(245, 246, 248);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(24) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 12) };
        _logo.Size = new Size(160, 68);
        _logo.SizeMode = PictureBoxSizeMode.Zoom;
        _logo.Image = LoadLogo();
        _logo.Margin = new Padding(0, 0, 14, 0);
        header.Controls.Add(_logo);
        var title = new Label { Text = "Установка мода", AutoSize = true, Font = new Font("Segoe UI", 20, FontStyle.Bold), ForeColor = Color.FromArgb(28, 32, 38), Margin = new Padding(0, 18, 0, 16) };
        header.Controls.Add(title);
        root.Controls.Add(header, 0, 0);

        var paths = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 2, AutoSize = true };
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        AddPathRow(paths, 0, "Папка игры", _gamePath, "Выбрать", BrowseGame);
        AddPathRow(paths, 1, "Мод или архив", _modPath, "Выбрать", BrowseMod);
        root.Controls.Add(paths, 0, 1);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 16, 0, 8) };
        _status.Text = "Ожидаю выбор игры и мода";
        _status.AutoSize = true;
        _status.Margin = new Padding(0, 8, 0, 0);
        actions.Controls.Add(_status);
        _darkTheme.Text = "Тёмная тема";
        _darkTheme.AutoSize = true;
        _darkTheme.Margin = new Padding(20, 5, 0, 0);
        actions.Controls.Add(_darkTheme);
        _replaceExisting.Text = "Заменять изменённые файлы";
        _replaceExisting.AutoSize = true;
        _replaceExisting.Margin = new Padding(20, 5, 0, 0);
        actions.Controls.Add(_replaceExisting);
        root.Controls.Add(actions, 0, 2);

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, AutoSize = false };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        root.Controls.Add(content, 0, 3);

        _pipeline.Text = "Этапы установки: —";
        _pipeline.AutoSize = true;
        _pipeline.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        content.Controls.Add(_pipeline, 0, 0);

        var stageBox = new GroupBox { Text = "Что установить", Dock = DockStyle.Fill, Padding = new Padding(12) };
        _stages.Dock = DockStyle.Fill;
        _stages.CheckOnClick = true;
        stageBox.Controls.Add(_stages);
        content.Controls.Add(stageBox, 0, 1);

        _questionsBox.Text = "Вопросы мода";
        _questionsBox.Dock = DockStyle.Fill;
        _questionsBox.Padding = new Padding(8);
        _questions.Dock = DockStyle.Fill;
        _questions.FlowDirection = FlowDirection.TopDown;
        _questions.WrapContents = false;
        _questions.AutoScroll = true;
        _questionsBox.Controls.Add(_questions);
        content.Controls.Add(_questionsBox, 1, 1);

        var logBox = new GroupBox { Text = "Журнал", Dock = DockStyle.Fill, Padding = new Padding(8) };
        _log.Dock = DockStyle.Fill;
        _log.ReadOnly = true;
        _log.BackColor = Color.White;
        _log.Font = new Font("Consolas", 9);
        logBox.Controls.Add(_log);
        content.Controls.Add(logBox, 0, 2);
        content.SetColumnSpan(logBox, 2);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        _details.Text = "Подробный лог";
        _details.AutoSize = true;
        _details.Enabled = false;
        _details.Click += (_, _) => ShowDetailedLog();
        footer.Controls.Add(_details);
        _install.Text = "Установить";
        _install.AutoSize = true;
        _install.Enabled = false;
        _install.Click += async (_, _) => await InstallAsync();
        footer.Controls.Add(_install);
        _modManager.Text = "Установленные моды";
        _modManager.AutoSize = true;
        _modManager.Click += async (_, _) => await ShowModManagerAsync();
        footer.Controls.Add(_modManager);
        _launchGame.Text = "Запустить игру";
        _launchGame.AutoSize = true;
        _launchGame.Click += (_, _) => LaunchGame();
        footer.Controls.Add(_launchGame);
        root.Controls.Add(footer, 0, 4);

        _settings = GuiSettings.Load();
        if (Directory.Exists(_settings.GamePath)) _gamePath.Text = _settings.GamePath;
        if (Directory.Exists(_settings.ModPath) || File.Exists(_settings.ModPath)) _modPath.Text = _settings.ModPath;
        _darkTheme.Checked = _settings.DarkTheme;
        _darkTheme.CheckedChanged += (_, _) =>
        {
            _settings.DarkTheme = _darkTheme.Checked;
            ApplyTheme();
        };
        _gamePath.TextChanged += (_, _) => ScheduleAutoAnalyze();
        _modPath.TextChanged += (_, _) => ScheduleAutoAnalyze();
        _replaceExisting.CheckedChanged += (_, _) =>
        {
            if (HasValidInputs()) ScheduleAutoAnalyze();
        };
        FormClosing += (_, _) =>
        {
            _settings.GamePath = _gamePath.Text.Trim();
            _settings.ModPath = _modPath.Text.Trim();
            _settings.DarkTheme = _darkTheme.Checked;
            _settings.Save();
            _analysisCancellation?.Cancel();
            _report?.Dispose();
            _plan?.Dispose();
            _logo.Image?.Dispose();
        };
        ApplyTheme();
        if (HasValidInputs()) ScheduleAutoAnalyze();
    }

    private static Image? LoadLogo() => UiAssets.LoadBitmap("logo-light.png");

    private void AddPathRow(TableLayoutPanel panel, int row, string label, TextBox textBox, string buttonText, EventHandler click)
    {
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 7, 8, 8) }, 0, row);
        textBox.Dock = DockStyle.Fill;
        textBox.Margin = new Padding(0, 0, 8, 8);
        panel.Controls.Add(textBox, 1, row);
        var button = new Button { Text = buttonText, AutoSize = true, Height = 28 };
        button.Click += click;
        panel.Controls.Add(button, 2, row);
    }

    private void BrowseGame(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog { Description = "Выбери корневую папку Need for Speed Most Wanted" };
        if (dialog.ShowDialog(this) == DialogResult.OK) _gamePath.Text = dialog.SelectedPath;
    }

    private void BrowseMod(object? sender, EventArgs e)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Выбрать папку мода", null, (_, _) =>
        {
            using var folder = new FolderBrowserDialog { Description = "Выбери распакованную папку мода" };
            if (folder.ShowDialog(this) == DialogResult.OK) _modPath.Text = folder.SelectedPath;
        });
        menu.Items.Add("Выбрать архив мода (.zip/.rar/.7z)", null, (_, _) =>
        {
            using var file = new OpenFileDialog
            {
                Title = "Выбери архив мода",
                Filter = "Архивы модов|*.zip;*.rar;*.7z|Все файлы|*.*",
                CheckFileExists = true
            };
            if (file.ShowDialog(this) == DialogResult.OK) _modPath.Text = file.FileName;
        });
        if (sender is Control control) menu.Show(control, new Point(0, control.Height));
    }

    private async Task AnalyzeAsync()
    {
        if (_analysisRunning) return;
        if (!Directory.Exists(_gamePath.Text) || (!Directory.Exists(_modPath.Text) && !File.Exists(_modPath.Text)))
        {
            MessageBox.Show(this, "Сначала выбери существующую папку игры и папку или архив мода.", "Нет входных данных", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!File.Exists(Path.Combine(_gamePath.Text, "speed.exe")))
        {
            MessageBox.Show(this, "В поле «Папка игры» должна быть корневая папка NFSMW со speed.exe. Сейчас выбрана папка мода или вложенная папка.", "Неверная папка игры", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            SetBusy(false, "Укажи корневую папку игры");
            return;
        }
        SetBusy(true, "Анализирую...");
        _analysisRunning = true;
        try
        {
            var result = await RunCliAsync("inspect", "--mod", _modPath.Text, "--json");
            if (result.ExitCode != 0) throw new InvalidOperationException(result.Output);
            _report?.Dispose();
            _report = JsonDocument.Parse(result.Output);
            var root = _report.RootElement;
            var planArguments = new List<string> { "plan", "--game", _gamePath.Text, "--mod", _modPath.Text, "--json" };
            if (_replaceExisting.Checked) planArguments.Add("--replace");
            var planResult = await RunCliAsync(planArguments.ToArray());
            _plan?.Dispose();
            _plan = JsonDocument.Parse(planResult.Output);
            _planBlocked = _plan.RootElement.GetProperty("Blocked").GetBoolean();
            _requiresExplicitUpgrade = _plan.RootElement.TryGetProperty("RequiresExplicitUpgrade", out var upgradeElement)
                && upgradeElement.GetBoolean();
            var pipeline = root.GetProperty("Pipeline").GetString() ?? "unknown";
            _pipeline.Text = $"Этапы установки: {TranslatePipeline(pipeline)}";
            _stages.Items.Clear();
            var binary = root.GetProperty("BinaryScripts").GetArrayLength() > 0;
            var vlt = root.GetProperty("VltScripts").GetArrayLength() > 0;
            _hasScriptStages = binary || vlt;
            var safeFiles = _plan.RootElement.TryGetProperty("Files", out var planFiles)
                ? planFiles.GetArrayLength()
                : 0;
            _stages.Items.Add(safeFiles > 0
                ? $"Обычные файлы и ресурсы ({safeFiles})"
                : "Обычных файлов нет — установка через скрипты", safeFiles > 0);
            if (binary) _stages.Items.Add($"Binary-патч ({root.GetProperty("BinaryScripts").GetArrayLength()} script(s))", true);
            if (vlt) _stages.Items.Add($"VLT-патч ({root.GetProperty("VltScripts").GetArrayLength()} script(s))", true);
            var questions = root.GetProperty("Questions");
            RenderQuestions(questions);
            _lastDetailedLog = result.Output + Environment.NewLine + "--- PLAN ---" + Environment.NewLine + planResult.Output;
            _details.Enabled = true;
            _log.Text = BuildAnalysisSummary(root, _plan.RootElement);
            _install.Enabled = _requiresExplicitUpgrade || (!_planBlocked || _replaceExisting.Checked);
            _install.Text = _requiresExplicitUpgrade ? "Переустановить / обновить" : _hasScriptStages ? "Установить автоматически" : "Установить";
            _settings.GamePath = _gamePath.Text.Trim();
            _settings.ModPath = _modPath.Text.Trim();
            _settings.Save();
            SetBusy(false, _requiresExplicitUpgrade ? "Мод уже установлен — сначала откати существующую установку" : _planBlocked ? "Найдены конфликты" : "Готово к установке");
        }
        catch (Exception ex)
        {
            _log.Text = ex.Message;
            _planBlocked = true;
            SetBusy(false, "Ошибка анализа");
            MessageBox.Show(this, ex.Message, "Ошибка анализа", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _analysisRunning = false;
        }
    }

    private void RenderQuestions(JsonElement questions)
    {
        _questions.Controls.Clear();
        _questionsBox.Visible = questions.GetArrayLength() > 0;
        foreach (var question in questions.EnumerateArray())
        {
            var prompt = question.GetProperty("Prompt").GetString() ?? "Параметр мода";
            var kind = question.GetProperty("Kind").GetString() ?? "combobox";
            var options = question.GetProperty("Options").EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
            var width = Math.Max(450, _questions.ClientSize.Width - 24);
            var promptHeight = Math.Max(28, TextRenderer.MeasureText(prompt, Font, new Size(width - 20, 0), TextFormatFlags.WordBreak).Height + 8);
            var isNotice = kind == "notice";
            var group = new GroupBox { Text = isNotice ? "Важно" : "Параметр мода", Width = width, Height = promptHeight + (isNotice ? 16 : kind == "checkbox" ? 42 : 70), Padding = new Padding(8), Margin = new Padding(0, 0, 0, 8) };
            var promptLabel = new Label { Text = prompt, AutoSize = false, Left = 10, Top = 20, Width = width - 20, Height = promptHeight, TextAlign = ContentAlignment.MiddleLeft };
            group.Controls.Add(promptLabel);
            if (isNotice)
            {
                promptLabel.Tag = "warning";
                promptLabel.ForeColor = Color.FromArgb(120, 75, 0);
            }
            else if (kind == "checkbox")
            {
                var check = new CheckBox { Text = "Включить", AutoSize = true, Location = new Point(10, 20 + promptHeight + 2), CheckState = CheckState.Unchecked };
                group.Controls.Add(check);
            }
            else
            {
                var combo = new ComboBox { Width = width - 20, Location = new Point(10, 20 + promptHeight + 2), DropDownStyle = ComboBoxStyle.DropDownList };
                combo.Items.Add("— выбери вариант —");
                combo.Items.AddRange(options.Cast<object>().ToArray());
                combo.SelectedIndex = 0;
                group.Controls.Add(combo);
            }
            _questions.Controls.Add(group);
        }
        ApplyTheme();
    }

    private async Task InstallAsync()
    {
        if (_report is null) return;
        var answers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (GroupBox group in _questions.Controls.OfType<GroupBox>())
        {
            var prompt = group.Controls.OfType<Label>().FirstOrDefault()?.Text;
            if (string.IsNullOrWhiteSpace(prompt)) continue;
            var combo = group.Controls.OfType<ComboBox>().FirstOrDefault();
            if (combo is not null)
            {
                if (combo.SelectedIndex <= 0)
                {
                    MessageBox.Show(this, $"Выбери вариант для вопроса:\n{prompt}", "Не выбран вариант", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                answers[prompt] = combo.SelectedItem?.ToString() ?? "";
                continue;
            }
            var check = group.Controls.OfType<CheckBox>().FirstOrDefault();
            if (check is not null) answers[prompt] = check.Checked ? "Yes" : "No";
        }
        var confirmation = _requiresExplicitUpgrade
            ? "Существующая установка будет откатана, затем мод установится заново с новой транзакцией. Продолжить?"
            : "Установить мод в выбранную игру? Будет создан бэкап.";
        var answer = MessageBox.Show(this, confirmation, "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        SetBusy(true, "Устанавливаю...");
        _settings.GamePath = _gamePath.Text.Trim();
        _settings.ModPath = _modPath.Text.Trim();
        _settings.Save();
        var answersPath = Path.Combine(Path.GetTempPath(), $"nfsmw-answers-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(answersPath, JsonSerializer.Serialize(answers));
            var args = new List<string> { _requiresExplicitUpgrade ? "upgrade" : "install", "--game", _gamePath.Text, "--mod", _modPath.Text, "--apply" };
            if (_replaceExisting.Checked) args.Add("--replace");
            if (_hasScriptStages) args.AddRange(["--guided", "--answers-file", answersPath]);
            var result = await RunCliAsync(args.ToArray());
            _lastDetailedLog = result.Output;
            _details.Enabled = true;
            var awaitingProfileSave = result.ExitCode == AwaitingProfileSaveExitCode
                || result.Output.Contains("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
                || result.Output.Contains("save profiles before continuing", StringComparison.OrdinalIgnoreCase);
            _log.Text = BuildShortInstallLog(result.Output, result.ExitCode == 0 || awaitingProfileSave, awaitingProfileSave);
            var hasWarnings = result.Output.Contains("warning", StringComparison.OrdinalIgnoreCase);
            SetBusy(false, result.ExitCode != 0
                ? awaitingProfileSave ? "Ожидает сохранения профилей" : "Установка остановлена"
                : hasWarnings ? "Завершено с предупреждениями" : "Установка завершена");
            if (awaitingProfileSave)
            {
                _install.Enabled = false;
                _install.Text = "Ожидает сохранения профилей";
                MessageBox.Show(this,
                    "Первая фаза Unlimiter завершена. Запусти игру и сохрани каждый профиль один раз, затем закрой игру и открой «Установленные моды» → «Продолжить установку».",
                    "Сохрани профили", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (result.ExitCode != 0)
                MessageBox.Show(this, BuildShortInstallLog(result.Output, false), "Установка остановлена", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            _log.Text = ex.Message;
            SetBusy(false, "Ошибка установки");
        }
        finally
        {
            if (File.Exists(answersPath)) File.Delete(answersPath);
        }
    }

    private bool HasValidInputs() => Directory.Exists(_gamePath.Text)
        && File.Exists(Path.Combine(_gamePath.Text, "speed.exe"))
        && (Directory.Exists(_modPath.Text) || File.Exists(_modPath.Text));

    private async void ScheduleAutoAnalyze()
    {
        _analysisCancellation?.Cancel();
        if (!HasValidInputs() || _analysisRunning) return;
        var cancellation = new CancellationTokenSource();
        _analysisCancellation = cancellation;
        try
        {
            await Task.Delay(450, cancellation.Token);
            if (!cancellation.IsCancellationRequested) await AnalyzeAsync();
        }
        catch (OperationCanceledException)
        {
            // Expected when the user is still editing or choosing a path.
        }
        finally { }
    }

    private static string BuildAnalysisSummary(JsonElement root, JsonElement plan)
    {
        var entries = root.GetProperty("Entries").GetArrayLength();
        var binary = root.GetProperty("BinaryScripts").GetArrayLength();
        var vlt = root.GetProperty("VltScripts").GetArrayLength();
        var questions = root.GetProperty("Questions").GetArrayLength();
        var safeFiles = plan.TryGetProperty("Files", out var filesElement) ? filesElement.GetArrayLength() : 0;
        var warnings = root.TryGetProperty("Warnings", out var warningElement)
            ? warningElement.GetArrayLength()
            : 0;
        var types = root.TryGetProperty("Types", out var typeElement)
            ? string.Join(", ", typeElement.EnumerateArray().Select(x => TranslateModType(x.GetString() ?? "")))
            : "не определены";
        var lines = new List<string>
        {
            "Мод распознан.",
            $"Файлов внутри: {entries}",
            $"Типы мода: {types}",
            safeFiles > 0 ? $"Обычных файлов для копирования: {safeFiles}" : "Обычных файлов нет — мод устанавливается через скрипты",
            $"Этапы установки: {(binary > 0 ? "Binary " : "")}{(vlt > 0 ? "VLT" : "обычные файлы")}".Trim(),
            $"Вопросов для пользователя: {questions}"
        };
        if (plan.TryGetProperty("Files", out var files))
        {
            var fileList = files.EnumerateArray().ToList();
            var count = (string status) => fileList.Count(x => string.Equals(x.GetProperty("Status").GetString(), status, StringComparison.OrdinalIgnoreCase));
            lines.Add($"Предпросмотр: новых {count("new")}, без изменений {count("same")}, замен {count("replace")}, конфликтов {count("conflict")}");
        }
        if (plan.TryGetProperty("Conflicts", out var conflicts) && conflicts.GetArrayLength() > 0)
        {
            lines.Add($"Конфликтов и недостающих зависимостей: {conflicts.GetArrayLength()}");
            lines.Add($"Причина: {conflicts[0].GetString()}");
        }
        if (plan.TryGetProperty("RequiresExplicitUpgrade", out var upgrade) && upgrade.GetBoolean())
            lines.Add("Действие: открой «Установленные моды» и откати существующую установку перед повторной установкой.");
        if (plan.TryGetProperty("DatabaseFiles", out var databaseFiles) && databaseFiles.GetArrayLength() > 0)
            lines.Add($"Базы игры для бэкапа: {databaseFiles.GetArrayLength()}");
        if (warnings > 0) lines.Add($"Предупреждений: {warnings} (подробности в журнале)");
        lines.Add(plan.TryGetProperty("RequiresExplicitUpgrade", out var upgradeRequired) && upgradeRequired.GetBoolean()
            ? "Сначала откати существующую установку в менеджере модов."
            : questions > 0 ? "Настрой параметры справа." : "Можно устанавливать.");
        return string.Join(Environment.NewLine, lines);
    }

    private static string TranslateModType(string type) => type switch
    {
        "Cars" => "машины",
        "ASI" => "ASI/плагины",
        "Audio" => "звук",
        "Graphics" => "графика",
        "HUD" => "HUD",
        "Gameplay/config" => "геймплей/настройки",
        "Binary" => "Binary",
        "VLT" => "VLT",
        _ => type
    };

    private static string TranslatePipeline(string pipeline) => pipeline switch
    {
        "Binary + VLT" => "обычные файлы + Binary + VLT",
        "Binary" => "обычные файлы + Binary",
        "VLT" => "обычные файлы + VLT",
        "assets/files only" => "обычные файлы",
        _ => pipeline
    };

    private static string BuildShortInstallLog(string raw, bool success, bool awaitingProfileSave = false)
    {
        var lines = raw.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        var result = new List<string>
        {
            awaitingProfileSave
                ? "Первая фаза завершена — ожидается сохранение профилей."
                : success ? "Установка завершена." : "Установка не завершена."
        };
        var stages = lines.Where(x => x.TrimStart().StartsWith("[1/2]", StringComparison.Ordinal)
                || x.TrimStart().StartsWith("[2/2]", StringComparison.Ordinal)
                || x.Contains("Binary CLI completed", StringComparison.OrdinalIgnoreCase)
                || x.Contains("Applied ", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (stages.Count > 0)
        {
            result.Add("");
            result.AddRange(stages);
        }

        var warning = lines.Any(x => x.Contains("warning", StringComparison.OrdinalIgnoreCase)
            || x.Contains("however", StringComparison.OrdinalIgnoreCase)
            || x.Contains("errors has been detected", StringComparison.OrdinalIgnoreCase));
        if (warning) result.Add("Есть предупреждение — открой «Подробный лог» для проверки.");

        var transaction = lines.FirstOrDefault(x => x.TrimStart().StartsWith("Transaction:", StringComparison.OrdinalIgnoreCase));
        if (transaction is not null) result.Add(transaction.Trim());
        if (awaitingProfileSave)
            result.Add("Сохрани профили в игре, закрой её и выбери «Продолжить установку» в менеджере.");
        else if (!success)
        {
            var error = lines.FirstOrDefault(x => x.Contains("Error:", StringComparison.OrdinalIgnoreCase)
                || x.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || x.Contains("не найден", StringComparison.OrdinalIgnoreCase));
            if (error is not null) result.Add($"Причина: {error.Trim()}");
            result.Add("Изменения откатены, если установка успела начаться.");
        }
        result.Add("");
        result.Add("Подробный технический вывод доступен по кнопке «Подробный лог».");
        return string.Join(Environment.NewLine, result);
    }

    private void ShowDetailedLog()
    {
        using var dialog = new Form
        {
            Text = "Подробный журнал установки",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(980, 680),
            MinimumSize = new Size(700, 450),
            BackColor = BackColor
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var details = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            WordWrap = false,
            Font = new Font("Consolas", 9),
            Text = _lastDetailedLog
        };
        layout.Controls.Add(details, 0, 0);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        var close = new Button { Text = "Закрыть", AutoSize = true };
        close.Click += (_, _) => dialog.Close();
        var copy = new Button { Text = "Копировать", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(details.Text);
        buttons.Controls.Add(close);
        buttons.Controls.Add(copy);
        layout.Controls.Add(buttons, 0, 1);
        dialog.Controls.Add(layout);
        ThemeControl(dialog);
        ThemeControl(details);
        dialog.ShowDialog(this);
    }

    private void LaunchGame()
    {
        var gamePath = _gamePath.Text.Trim();
        if (!Directory.Exists(gamePath))
        {
            MessageBox.Show(this, "Папка игры не найдена. Укажи существующую папку NFSMW.",
                "Не удалось запустить игру", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var executable = Path.Combine(gamePath, "speed.exe");
        if (!File.Exists(executable))
        {
            MessageBox.Show(this, "speed.exe не найден.",
                "Не удалось запустить игру", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            if (Process.GetProcessesByName("speed").Length > 0)
            {
                MessageBox.Show(this, "speed.exe уже запущен. Сначала закрой игру или используй уже открытое окно.",
                    "Игра уже запущена", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = gamePath,
                UseShellExecute = true
            });
            _status.Text = "Игра запущена";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Не удалось запустить speed.exe:\n{ex.Message}",
                "Ошибка запуска игры", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ShowModManagerAsync()
    {
        if (!Directory.Exists(_gamePath.Text))
        {
            MessageBox.Show(this, "Сначала укажи папку игры.", "Нет папки игры", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var dialog = new Form
        {
            Text = "Установленные моды",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(980, 600),
            MinimumSize = new Size(760, 450),
            BackColor = BackColor
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var info = new Label
        {
            Text = $"Игра: {_gamePath.Text}{Environment.NewLine}Статусы: установлен · отключен · ожидает сохранения профилей · изменён другим модом · требует восстановления · старая запись",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        layout.Controls.Add(info, 0, 0);
        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
            MultiSelect = false
        };
        list.Columns.Add("Мод", 300);
        list.Columns.Add("Статус", 150);
        list.Columns.Add("Установлен", 150);
        list.Columns.Add("Файлы", 80);
        list.Columns.Add("Базы", 80);
        layout.Controls.Add(list, 0, 1);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        var close = new Button { Text = "Закрыть", AutoSize = true };
        close.Click += (_, _) => dialog.Close();
        var rollback = new Button { Text = "Удалить и откатить", AutoSize = true, Enabled = false };
        var disable = new Button { Text = "Отключить", AutoSize = true, Enabled = false };
        var enable = new Button { Text = "Включить", AutoSize = true, Enabled = false };
        var resume = new Button { Text = "Продолжить установку", AutoSize = true, Enabled = false };
        var recover = new Button { Text = "Восстановить", AutoSize = true, Enabled = false };
        var refresh = new Button { Text = "Обновить", AutoSize = true };
        var viewLabel = new Label { Text = "Показать:", AutoSize = true, Margin = new Padding(0, 8, 4, 0) };
        var view = new ComboBox { Width = 190, DropDownStyle = ComboBoxStyle.DropDownList };
        view.Items.AddRange(["Управляемые моды", "Требуют восстановления", "Старая история"]);
        view.SelectedIndex = 0;
        var status = new Label { AutoSize = true, Margin = new Padding(0, 8, 16, 0) };
        footer.Controls.Add(close);
        footer.Controls.Add(rollback);
        footer.Controls.Add(disable);
        footer.Controls.Add(enable);
        footer.Controls.Add(resume);
        footer.Controls.Add(recover);
        footer.Controls.Add(refresh);
        footer.Controls.Add(view);
        footer.Controls.Add(viewLabel);
        footer.Controls.Add(status);
        layout.Controls.Add(footer, 0, 2);
        dialog.Controls.Add(layout);

        list.SelectedIndexChanged += (_, _) => UpdateActions();
        refresh.Click += async (_, _) => await RefreshAsync();
        view.SelectedIndexChanged += async (_, _) => await RefreshAsync();
        rollback.Click += async (_, _) => await RollbackSelectedAsync();
        disable.Click += async (_, _) => await ChangeStateAsync(false);
        enable.Click += async (_, _) => await ChangeStateAsync(true);
        resume.Click += async (_, _) => await ResumeSelectedAsync();
        recover.Click += async (_, _) => await RecoverSelectedAsync();

        void UpdateActions()
        {
            rollback.Enabled = false;
            disable.Enabled = false;
            enable.Enabled = false;
            resume.Enabled = false;
            recover.Enabled = false;
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not ManagedModItem selected) return;
            rollback.Enabled = !selected.IsRecovery && selected.RestorableFiles > 0;
            resume.Enabled = !selected.IsRecovery && selected.HasMetadata
                && string.Equals(selected.State, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase);
            disable.Enabled = !selected.IsRecovery && selected.HasMetadata && selected.RestorableFiles > 0
                && !string.Equals(selected.State, "disabled", StringComparison.OrdinalIgnoreCase);
            enable.Enabled = !selected.IsRecovery && selected.HasMetadata
                && selected.RestorableFiles > 0
                && (string.Equals(selected.State, "disabled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(selected.State, "rolledback", StringComparison.OrdinalIgnoreCase));
            recover.Enabled = selected.IsRecovery && selected.CanRecover;
            if (selected.IsRecovery && !selected.CanRecover)
                status.Text = "Автовосстановление заблокировано: " + selected.RecoveryDetails;
        }

        async Task RefreshAsync()
        {
            status.Text = "Загружаю...";
            rollback.Enabled = false;
            resume.Enabled = false;
            recover.Enabled = false;
            var result = await RunCliAsync("mods", "--game", _gamePath.Text, "--json");
            if (result.ExitCode != 0)
            {
                status.Text = "Не удалось прочитать список";
                return;
            }
            using var report = JsonDocument.Parse(result.Output);
            list.Items.Clear();
            foreach (var mod in report.RootElement.EnumerateArray())
            {
                var hasMetadata = mod.TryGetProperty("HasMetadata", out var metadata) && metadata.GetBoolean();
                var statusText = mod.GetProperty("Status").GetString() ?? "неизвестно";
                var isRecovery = statusText.Contains("восстанов", StringComparison.OrdinalIgnoreCase)
                    || statusText.Contains("поврежд", StringComparison.OrdinalIgnoreCase);
                if ((view.SelectedIndex == 0 && (!hasMetadata || isRecovery))
                    || (view.SelectedIndex == 1 && !isRecovery)
                    || (view.SelectedIndex == 2 && (hasMetadata || isRecovery))) continue;
                var item = new ListViewItem(mod.GetProperty("Name").GetString() ?? "Без названия")
                {
                    Tag = new ManagedModItem(
                        mod.GetProperty("TransactionPath").GetString() ?? "",
                        mod.TryGetProperty("State", out var state) ? state.GetString() ?? "legacy" : "legacy",
                        statusText,
                        hasMetadata,
                        mod.TryGetProperty("RestorableFiles", out var restorable) ? restorable.GetInt32() : 0,
                        isRecovery,
                        mod.TryGetProperty("CanRecover", out var canRecover) && canRecover.GetBoolean(),
                        mod.TryGetProperty("RecoveryIssues", out var issues)
                            ? string.Join("; ", issues.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
                            : "неизвестная причина")
                };
                item.SubItems.Add(statusText);
                item.SubItems.Add(mod.GetProperty("InstalledUtc").GetDateTimeOffset().ToLocalTime().ToString("g"));
                item.SubItems.Add(mod.GetProperty("DirectFiles").GetInt32().ToString());
                item.SubItems.Add(mod.GetProperty("DatabaseFiles").GetInt32().ToString());
                list.Items.Add(item);
            }
            // Do not preselect the first row after loading. Destructive actions
            // must require an explicit user selection.
            list.SelectedItems.Clear();
            list.FocusedItem = null;
            status.Text = list.Items.Count == 0
                ? (view.SelectedIndex == 0 ? "Управляемых модов не найдено"
                    : view.SelectedIndex == 1 ? "Незавершённых транзакций не найдено" : "Старая история пуста")
                : $"Модов: {list.Items.Count}";
            UpdateActions();
        }

        async Task ChangeStateAsync(bool enableMod)
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not ManagedModItem selected) return;
            var name = list.SelectedItems[0].Text;
            var action = enableMod ? "включить" : "отключить";
            if (MessageBox.Show(dialog, $"{action.ToUpperInvariant()} мод «{name}»?", "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            status.Text = enableMod ? "Включаю..." : "Отключаю...";
            disable.Enabled = false;
            enable.Enabled = false;
            var command = enableMod ? "enable" : "disable";
            var result = await RunCliAsync(command, "--game", _gamePath.Text, "--transaction", selected.TransactionPath, "--json");
            if (result.ExitCode != 0)
            {
                status.Text = "Операция остановлена";
                MessageBox.Show(dialog, result.Output, "Не удалось изменить состояние", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                UpdateActions();
                return;
            }
            _lastDetailedLog = result.Output;
            _details.Enabled = true;
            await RefreshAsync();
            status.Text = enableMod ? "Мод включён" : "Мод отключён";
        }

        async Task ResumeSelectedAsync()
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not ManagedModItem selected) return;
            var name = list.SelectedItems[0].Text;
            if (MessageBox.Show(dialog,
                    $"Убедись, что профиль(и) мода «{name}» уже сохранены в игре. Продолжить вторую фазу установки?",
                    "Продолжить установку", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            status.Text = "Продолжаю установку...";
            resume.Enabled = false;
            var result = await RunCliAsync("resume", "--game", _gamePath.Text, "--transaction", selected.TransactionPath, "--json");
            _lastDetailedLog = result.Output;
            _details.Enabled = true;
            if (result.ExitCode != 0)
            {
                status.Text = "Продолжение остановлено — открой подробный лог";
                MessageBox.Show(dialog, result.Output, "Не удалось продолжить установку", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                UpdateActions();
                return;
            }
            await RefreshAsync();
            status.Text = "Установка завершена";
        }

        async Task RollbackSelectedAsync()
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not ManagedModItem selected) return;
            var transactionPath = selected.TransactionPath;
            var name = list.SelectedItems[0].Text;
            if (MessageBox.Show(dialog, $"Удалить мод «{name}» и восстановить файлы до его установки?", "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
            status.Text = "Откатываю...";
            rollback.Enabled = false;
            var command = string.Equals(selected.State, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
                ? "recover"
                : "remove";
            var result = await RunCliAsync(command, "--game", _gamePath.Text, "--transaction", transactionPath, "--json");
            if (result.ExitCode != 0)
            {
                status.Text = "Откат остановлен — открой подробный лог";
                _lastDetailedLog = result.Output;
                _details.Enabled = true;
                return;
            }
            _lastDetailedLog = result.Output;
            _details.Enabled = true;
            await RefreshAsync();
            status.Text = "Мод удалён, бэкап восстановлен";
        }

        async Task RecoverSelectedAsync()
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not ManagedModItem selected) return;
            if (!selected.CanRecover)
            {
                MessageBox.Show(dialog,
                    "Автоматическое восстановление заблокировано, потому что transaction metadata или backup не прошли проверку.\n\n"
                    + selected.RecoveryDetails,
                    "Нужна ручная проверка", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var name = list.SelectedItems[0].Text;
            if (MessageBox.Show(dialog, $"Восстановить незавершённую операцию «{name}»?", "Подтверждение восстановления",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            status.Text = "Восстанавливаю...";
            recover.Enabled = false;
            var result = await RunCliAsync("recover", "--game", _gamePath.Text, "--transaction", selected.TransactionPath, "--json");
            _lastDetailedLog = result.Output;
            _details.Enabled = true;
            if (result.ExitCode != 0)
            {
                status.Text = "Восстановление остановлено — нужна ручная проверка";
                MessageBox.Show(dialog, result.Output, "Не удалось восстановить", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                UpdateActions();
                return;
            }
            await RefreshAsync();
            status.Text = "Незавершённая операция восстановлена";
        }

        ThemeControl(dialog);
        await RefreshAsync();
        dialog.ShowDialog(this);
    }

    private void ApplyTheme()
    {
        BackColor = _darkTheme.Checked ? Color.FromArgb(24, 27, 32) : Color.FromArgb(245, 246, 248);
        ForeColor = _darkTheme.Checked ? Color.FromArgb(240, 243, 247) : Color.FromArgb(28, 32, 38);
        foreach (Control control in Controls) ThemeControl(control);
    }

    private void ThemeControl(Control control)
    {
        var dark = _darkTheme.Checked;
        var background = dark ? Color.FromArgb(24, 27, 32) : Color.FromArgb(245, 246, 248);
        var surface = dark ? Color.FromArgb(32, 37, 44) : Color.White;
        var input = dark ? Color.FromArgb(43, 49, 58) : Color.White;
        var foreground = dark ? Color.FromArgb(240, 243, 247) : Color.FromArgb(28, 32, 38);
        control.ForeColor = control.Tag as string == "warning"
            ? (dark ? Color.FromArgb(255, 196, 92) : Color.FromArgb(120, 75, 0))
            : foreground;
        control.BackColor = control switch
        {
            TextBoxBase or ComboBox or ListBox or CheckedListBox or RichTextBox => input,
            Button => surface,
            GroupBox or Panel or FlowLayoutPanel or TableLayoutPanel => surface,
            _ => background
        };
        foreach (Control child in control.Controls) ThemeControl(child);
    }

    private async Task<(int ExitCode, string Output)> RunCliAsync(params string[] arguments)
    {
        var cli = CliLocator.Resolve();
        var start = new ProcessStartInfo(cli) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить backend NfsMwModTool.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stdout + Environment.NewLine + stderr);
    }

    private void SetBusy(bool busy, string status)
    {
        _install.Enabled = !busy && _report is not null && (_requiresExplicitUpgrade || !_planBlocked || _replaceExisting.Checked);
        _modManager.Enabled = !busy;
        if (_report is not null) _install.Text = _requiresExplicitUpgrade ? "Переустановить / обновить" : _hasScriptStages ? "Установить автоматически" : "Установить";
        _status.Text = status;
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
    }
}
