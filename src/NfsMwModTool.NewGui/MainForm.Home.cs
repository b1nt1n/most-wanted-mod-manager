namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private bool? _gameMatches13;
    private CancellationTokenSource? _gameCheck;
    private bool _waitingForDependencyMods;

    private void CheckSelectedGame()
    {
        _gameCheck?.Cancel();
        _gameMatches13 = null;
        if (!Directory.Exists(_gamePath) || !File.Exists(Path.Combine(_gamePath, "speed.exe"))) return;
        _gameCheck = new CancellationTokenSource();
        _ = CheckVersionAsync(_gamePath, _gameCheck);
    }

    private async Task CheckVersionAsync(string folder, CancellationTokenSource request)
    {
        try
        {
            var matches = await _analysisService.MatchesVersion13Async(folder, request.Token);
            if (request == _gameCheck) _gameMatches13 = matches;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.WriteLine(error);
            if (request == _gameCheck) _gameMatches13 = false;
        }
        finally
        {
            if (request == _gameCheck)
            {
                _gameCheck = null;
                if (!IsDisposed && !Disposing)
                {
                    UpdateHomePage();
                    if (_currentPage == "mods" && _modsView == ManagedModsView.Recommended) UpdateModsPage();
                }
            }
            request.Dispose();
        }
    }

    private void UpdateHomePage(bool animateSuccess = false)
    {
        if (_currentPage == "home" && _page is { IsDisposed: false, Tag: Action<bool> update })
        {
            _page.Controls.OfType<TransitionLayer>().FirstOrDefault()?.Dispose();
            update(animateSuccess);
        }
    }

    private void OpenModTools() => OpenModTools(false);

    private void OpenModTools(bool downloadRequired)
    {
        var animate = _pointerAction;
        var selected = _analysis;
        var game = _gamePath;
        var source = _modPath;
        bool CanContinue() => !IsDisposed && !Disposing && Enabled && !_installOperationRunning && !_managerOperationRunning
            && (!downloadRequired || _currentPage == "home" && selected != null && ReferenceEquals(_analysis, selected)
                && _gamePath == game && _modPath == source && !HasPendingForGame(game));
        BeginInvoke(async () =>
        {
            if (!CanContinue() || _waitingForDependencyMods) return;
            var required = downloadRequired ? ToolPackage.Required(selected!.Conflicts) : [];
            if (downloadRequired && required.Length == 0)
            {
                var folder = NormalizeGamePath(game);
                if (_modsLoading || !string.Equals(_modsLoadedForGamePath, folder, StringComparison.OrdinalIgnoreCase))
                {
                    _waitingForDependencyMods = true;
                    UpdateHomePage();
                    try
                    {
                        await (_modsLoading ? _modsRefreshTask : RefreshManagedModsAsync());
                    }
                    finally
                    {
                        _waitingForDependencyMods = false;
                        if (!IsDisposed && !Disposing) UpdateHomePage();
                    }
                    if (!CanContinue() || _modsLoading || _modsLoadError.Length != 0
                        || !string.Equals(_modsLoadedForGamePath, folder, StringComparison.OrdinalIgnoreCase)) return;
                }
                HomeDependency(selected!.Conflicts)?.Run();
                return;
            }
            ShowComponents(animate, required);
        });
    }

    private void OpenMods(ManagedModsView view)
    {
        _modsView = view;
        _modsStatusMessage = "";
        Navigate("mods");
    }

    private int GarageHeight(int width) =>
        width >= ScaleLayoutValue(600, DeviceDpi) && width < ScaleLayoutValue(850, DeviceDpi) ? 188 : 242;

    private void BuildHomePage()
    {
        var page = _page ?? throw new InvalidOperationException("The Home page is not available.");
        var dpi = LayoutDpi(page);
        int S(int value) => ScaleLayoutValue(value, dpi);
        var width = PageContentWidth(page);
        var tips = CreatePageToolTip(page);
        var garageHeight = GarageHeight(width);
        var garage = new GarageBanner { Name = "home-game-card", Size = new Size(width, S(garageHeight)) };
        page.Controls.Add(garage);
        var compact = width < S(600);
        var shortBanner = garageHeight == 188;
        var actionsTop = shortBanner ? 132 : 171;
        var ink = Theme.Dark ? Color.White : Theme.Text;
        var lineWidth = Math.Min(DeviceWidth(garage, 28, 20), Math.Max(S(258), width * 46 / 100));
        var series = LabelAt(garage, "", 64, 25, DeviceWidth(garage, 64, 12), 22, 12, ink,
            bold: true, widthInDevicePixels: true);
        series.TextAlign = ContentAlignment.MiddleLeft;
        const FontStyle titleStyle = FontStyle.Bold | FontStyle.Italic;
        var size = compact || shortBanner ? 36 : 56;
        while (size > 28 && TextRenderer.MeasureText("Most Wanted", Theme.FontForDpi(size, dpi, titleStyle)).Width > lineWidth)
            size -= 2;
        var gameTitle = new Label
        {
            Text = "Most Wanted", ForeColor = ink, BackColor = Color.Transparent,
            Font = Theme.FontForDpi(size, dpi, titleStyle), TextAlign = ContentAlignment.MiddleLeft,
            Bounds = new Rectangle(S(22), series.Bottom, lineWidth + S(6), S(shortBanner ? 46 : compact ? 52 : 76))
        };
        Theme.BindFontForDpi(gameTitle, size, titleStyle);
        garage.Controls.Add(gameTitle);
        var pathColor = Theme.Dark ? Color.FromArgb(228, 227, 226) : Color.FromArgb(69, 74, 84);
        var path = LabelAt(garage, "", 28, shortBanner ? 94 : compact ? 101 : 124, lineWidth, shortBanner ? 36 : 44, 14,
            pathColor, widthInDevicePixels: true);
        var launch = ButtonAt(garage, "launch", T("Запустить игру", "Launch game"), 28, compact ? 140 : actionsTop,
            174, LaunchGame, icon: "play");
        var gameButton = ButtonAt(garage, "game", "", 28, 171, 224, () => BeginInvoke(ChooseGame), icon: "folder-open");

        bool UpdateGarage()
        {
            var selected = !string.IsNullOrWhiteSpace(_gamePath);
            var valid = Directory.Exists(_gamePath) && File.Exists(Path.Combine(_gamePath, "speed.exe"));
            var version = _analysis?.MatchesVersion13 ?? _gameMatches13;
            const string seriesName = "NEED FOR SPEED   /   2005";
            var caption = seriesName;
            if (valid && version.HasValue)
                caption += version.Value ? "   /   1.3" : T("   /   Версия неизвестна", "   /   Unknown version");
            series.Text = TextRenderer.MeasureText(caption, series.Font).Width <= series.Width
                ? caption : seriesName + "   /   ?";
            tips.SetToolTip(series, caption);
            path.Text = valid ? FitHomePath(_gamePath, path.Font, path.Width)
                : selected ? T("Здесь нет speed.exe. Выберите папку игры.", "Missing speed.exe. Select the game folder.")
                : T("Выберите папку игры с файлом speed.exe.", "Select the game folder containing speed.exe.");
            path.Height = S(valid ? 28 : shortBanner ? 36 : 44);
            path.ForeColor = selected && !valid ? Theme.Red : pathColor;
            path.AccessibleName = valid ? _gamePath : path.Text;
            tips.SetToolTip(path, selected ? _gamePath : path.Text);
            launch.Visible = valid;
            launch.Enabled = gameButton.Enabled = !_managerOperationRunning;
            gameButton.Primary = !valid;
            gameButton.Left = valid && !compact ? launch.Right + S(10) : S(28);
            gameButton.Top = valid && compact ? launch.Bottom + S(6) : S(actionsTop);
            gameButton.Width = S(valid ? compact ? 174 : 152 : 224);
            SetButtonText(gameButton, valid ? T("Папка игры", "Game folder") : T("Выбрать папку игры", "Choose game folder"));
            return valid;
        }

        if (ShowingQuickInstall)
        {
            UpdateGarage();
            gameButton.Enabled = false;
            launch.Enabled = !_installOperationRunning && _lastOperation is { Success: true, RecoveryRequired: false };
            if (_installOperationRunning) BuildWizardProgressPage();
            else BuildWizardResultPage();
            return;
        }

        var help = MakeCard(garageHeight + 20, 200, width);
        help.Name = "game-setup-help";
        var copyWidth = DeviceWidth(help, 72, 24);
        Glyph(help, "folder-open", 16, 16, Theme.Muted);
        LabelAt(help, T("Где найти папку игры?", "Where is the game folder?"), 72, 18, copyWidth, 30,
            18, Theme.Text, bold: true, widthInDevicePixels: true);
        var hint = T("Нажмите правой кнопкой на ярлык игры и выберите «Расположение файла». Скопируйте адрес открывшейся папки и вставьте его в поле «Папка» при выборе игры.",
            "Right-click the game shortcut and select Open file location. Copy the folder address and paste it into the Folder field when choosing the game.");
        var hintHeight = TextLayout.MeasureWrappedHeight(hint, Theme.FontForDpi(15, dpi), copyWidth, 4, dpi);
        var instructions = LabelAt(help, hint, 72, 54, copyWidth, hintHeight, 15, Theme.Muted,
            widthInDevicePixels: true, heightInDevicePixels: true);
        var divider = instructions.Bottom + S(20);
        help.Controls.Add(new NonFocusablePanel { BackColor = Theme.Line, Bounds = new Rectangle(S(22), divider, width - S(44), S(1)) });
        var toolsY = divider + S(18);
        var toolsCopyWidth = compact ? copyWidth : DeviceWidth(help, 72, 210);
        var toolsHint = T("Если моду понадобятся дополнительные программы, здесь их можно скачать и настроить в один клик.",
            "If a mod needs extra tools, you can download and set them up in one click.");
        var toolsHeight = TextLayout.MeasureWrappedHeight(toolsHint, Theme.FontForDpi(14, dpi), toolsCopyWidth, 4, dpi);
        var tools = Glyph(help, "settings", 16, 0, Theme.Muted);
        tools.Top = toolsY;
        LabelAt(help, T("Программы для модов", "Optional tools"), 72, toolsY, toolsCopyWidth, 28, 17,
            Theme.Text, bold: true, widthInDevicePixels: true, yInDevicePixels: true);
        LabelAt(help, toolsHint, 72, toolsY + S(34), toolsCopyWidth, toolsHeight, 14, Theme.Muted,
            widthInDevicePixels: true, heightInDevicePixels: true, yInDevicePixels: true);
        var toolsButtonY = compact ? toolsY + toolsHeight + S(44) : toolsY + (toolsHeight - S(8)) / 2;
        ButtonAt(help, "home-components", T("Настроить", "Set up tools"), 72, toolsButtonY, 158,
            OpenModTools, centerText: true, rightAligned: !compact, rightMargin: 22, yInDevicePixels: true);
        help.Height = toolsY + S(compact ? 106 : 56) + toolsHeight;

        var source = BuildModSource(page, tips, width);
        source.Top = garage.Bottom + S(20);
        var fixes = MakeCard(0, 94, width);
        fixes.Name = "home-fixes";
        Glyph(fixes, "circle-check", 20, 24, Theme.Amber);
        var fixesWidth = DeviceWidth(fixes, 80, compact ? 24 : 202);
        LabelAt(fixes, T("Исправления для игры", "Game fixes"), 80, 20, fixesWidth, 26, 17, Theme.Text,
            bold: true, widthInDevicePixels: true);
        var fixesHint = LabelAt(fixes, "", 80, 49, fixesWidth, 24,
            14, Theme.Muted, widthInDevicePixels: true, heightInDevicePixels: true);
        var viewFixes = ButtonAt(fixes, "home-recommended", T("Посмотреть", "View fixes"), 80, 26, 158,
            () => OpenMods(ManagedModsView.Recommended), icon: "arrow-right", rightAligned: !compact, rightMargin: 22);
        bool UpdateFixes()
        {
            if (HasGamePlugin(_gamePath, "NFSMostWanted.FusionFix.asi")) return false;
            var wide = HasGamePlugin(_gamePath, WidescreenPlugin);
            var crashes = HasGamePlugin(_gamePath, "MWFixes.asi");
            var missingLoader = (wide || crashes) && !File.Exists(Path.Combine(_gamePath, "dinput8.dll"));
            if (wide && crashes && !missingLoader) return false;
            fixesHint.Text = missingLoader
                ? T("Файлы исправлений найдены. Проверьте загрузчик dinput8.dll.", "Fixes found. Check the dinput8.dll loader.")
                : wide ? T("MWFixes помогает предотвратить вылеты игры.", "MWFixes helps prevent game crashes.")
                : crashes ? T("Widescreen Fix исправляет изображение на широком экране.", "Widescreen Fix corrects the picture on wide screens.")
                : T("Широкий экран и исправление вылетов", "Widescreen support and crash fixes");
            fixesHint.Height = TextLayout.MeasureWrappedHeight(fixesHint.Text, fixesHint.Font, fixesWidth, 4, dpi);
            if (compact) viewFixes.Top = fixesHint.Bottom + S(12);
            fixes.Height = Math.Max(S(94), Math.Max(fixesHint.Bottom, viewFixes.Bottom) + S(18));
            return true;
        }

        var latest = new NonFocusablePanel { Name = "home-latest-card", Width = width, BackColor = Theme.Bg };
        page.Controls.Add(latest);
        var latestHeading = LabelAt(latest, T("Установка на паузе", "Installation paused"), 0, 0,
            width, 26, 17, Theme.Text, bold: true, widthInDevicePixels: true);
        var latestSummary = LabelAt(latest, T("Запустите игру, сохраните каждый профиль и закройте игру.",
            "Launch the game, save each profile, then close the game."), 0, 30,
            DeviceWidth(latest, 0, compact ? 0 : 260), 24, 15, Theme.Amber, widthInDevicePixels: true);
        latestSummary.Height = TextLayout.MeasureWrappedHeight(latestSummary.Text, latestSummary.Font, latestSummary.Width, 4, dpi);
        var latestDetails = ButtonAt(latest, "latest-details", "", 0, 0, 242, () =>
        {
            if (HasPendingForGame(_gamePath)) StartResumeWizard();
            else ShowOperationDetails();
        }, icon: "info");

        void Update(bool animateSuccess)
        {
            page.SuspendLayout();
            try
            {
                var valid = UpdateGarage();
                var pending = HasPendingForGame(_gamePath);

                help.Visible = !valid;
                source.Visible = valid && !pending;
                if (source.Tag is Action<bool> refresh) refresh(animateSuccess);
                var showFixes = valid && !pending && UpdateFixes();
                fixes.Visible = showFixes;
                fixes.Top = source.Bottom + S(16);
                var showLatest = pending || _lastOperation is not null || !string.IsNullOrWhiteSpace(LastOperationLogPath);
                latest.Visible = showLatest;
                if (!showLatest) return;
                latest.Top = (!valid ? help.Bottom : pending ? garage.Bottom : showFixes ? fixes.Bottom : source.Bottom) + S(pending ? 20 : 8);
                latestHeading.Visible = latestSummary.Visible = pending;
                latestDetails.Primary = pending;
                latestDetails.NavigationItem = !pending;
                latestDetails.IconName = pending ? "arrow-right" : "info";
                SetButtonText(latestDetails, pending ? T("Продолжить установку", "Continue installation")
                    : T("Отчёт о прошлой операции", "Previous operation report"));
                latestDetails.Width = Math.Min(width, TextRenderer.MeasureText(latestDetails.Text, latestDetails.Font).Width + S(64));
                latestDetails.Left = pending && !compact ? width - latestDetails.Width : 0;
                latestDetails.Top = !pending ? 0 : compact ? latestSummary.Bottom + S(10) : (latestSummary.Bottom - latestDetails.Height) / 2;
                latest.Height = pending ? Math.Max(latestSummary.Bottom, latestDetails.Bottom) : latestDetails.Height;
                tips.SetToolTip(latestDetails, !pending && _lastOperation is { } operation ? GetOperationSummary(operation) : null);
            }
            finally { page.ResumeLayout(true); }
        }

        page.Tag = (Action<bool>)Update;
        Update(false);
    }

    private static string FitHomePath(string path, Font font, int width)
    {
        bool Fits(string text) => TextRenderer.MeasureText(text, font, Size.Empty,
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width <= width;
        if (Fits(path)) return path;

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var shortPath = Path.GetPathRoot(path) + "…\\" + name;
        if (Fits(shortPath)) return shortPath;
        if (Fits(name)) return name;

        // Keep the extension and the distinctive end of very long file names.
        var start = 0;
        var end = name.Length;
        while (start < end)
        {
            var mid = (start + end) / 2;
            if (Fits("…" + name[mid..])) end = mid;
            else start = mid + 1;
        }
        if (start < name.Length && char.IsLowSurrogate(name[start])) start++;
        return "…" + name[start..];
    }

    private ModSourceCard BuildModSource(Control page, ToolTip tips, int width)
    {
        var dpi = LayoutDpi(page);
        int S(int value) => ScaleLayoutValue(value, dpi);
        var card = new ModSourceCard
        {
            Name = "home-mod-card", DpiScaledLayout = true,
            Size = new Size(width, S(240)),
            AllowDrop = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
        };
        page.Controls.Add(card);
        var inset = S(width < S(600) ? 16 : 26);
        var inner = Math.Max(1, width - 2 * inset);
        var icon = Glyph(card, "package", 0, 0, Theme.Amber, emphasized: true);
        var title = LabelAt(card, "", 0, 0, inner, 34, width < S(550) ? 19 : 23, Theme.Text, bold: true, widthInDevicePixels: true);
        var location = LabelAt(card, "", 0, 0, inner, 24, 14, Theme.Muted, widthInDevicePixels: true);
        title.AutoEllipsis = true;
        var archive = ButtonAt(card, "pick-mod", T("Выбрать архив", "Choose archive"), 0, 0, 188,
            () => BeginInvoke(() => ChooseMod(true)), primary: true, icon: "package");
        var folder = ButtonAt(card, "pick-folder", T("Выбрать папку", "Choose folder"), 0, 0, 188,
            () => BeginInvoke(() => ChooseMod(false)), icon: "folder-open");
        var clear = ButtonAt(card, "clear-source", "", 0, 30, 42, () => SelectModSource(""),
            icon: "x", rightAligned: true, rightMargin: 18);
        clear.NavigationItem = true;
        clear.AccessibleName = T("Убрать выбранный мод", "Clear mod selection");
        tips.SetToolTip(clear, clear.AccessibleName);

        var separator = new NonFocusablePanel { BackColor = Theme.Line, Bounds = new Rectangle(inset, 0, inner, S(1)) };
        var footerLine = new NonFocusablePanel { BackColor = Theme.Line, Bounds = separator.Bounds };
        card.Controls.AddRange([separator, footerLine]);
        var glyph = Glyph(card, "info", 0, 0, Theme.Muted);
        glyph.Left = inset - S(6);
        var status = LabelAt(card, "", 0, 0, 1, 44, 15, Theme.Text, widthInDevicePixels: true);
        status.Left = glyph.Right + S(10);
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.Name = "home-analysis-status";
        var details = ButtonAt(card, "analysis-details", "", 0, 0, 156, ShowAnalysisDetails);
        details.NavigationItem = true;
        var hint = LabelAt(card, "", 0, 0, inner, 42, 14, Theme.Muted, widthInDevicePixels: true);
        hint.TextAlign = ContentAlignment.MiddleLeft;
        var install = ButtonAt(card, "install", "", 0, 0, 186, StartInstallWizard, primary: true, icon: "arrow-right");
        var setup = ButtonAt(card, "get-component", T("Скачать и настроить", "Download and set up"), 0, 0, 222,
            () =>
            {
                if (_recommendedCancellation is null) OpenModTools(true);
                else
                {
                    _recommendedCancellation.Cancel();
                    SetRecommendedMessage(T("Отменяю установку…", "Cancelling installation…"));
                }
            }, primary: true, icon: "download");
        var recover = ButtonAt(card, "open-recovery", T("Восстановление", "Recovery"), 0, 0, 190,
            () => OpenMods(ManagedModsView.Recovery), primary: true, icon: "rotate-ccw");
        var retry = ButtonAt(card, "retry-check", T("Проверить снова", "Check again"), 0, 0, 190,
            RequestReadOnlyAnalysis, primary: true, icon: "rotate-ccw");
        var replaceText = T("Разрешить замену файлов с резервной копией", "Allow file replacement with a backup");
        var replace = new DarkCheckBox
        {
            Name = "replace-conflicts", AccessibleName = replaceText, Text = replaceText,
            Font = Theme.FontForDpi(14, dpi), ForeColor = Theme.Text, DpiScaledLayout = true,
            Left = inset, Width = inner
        };
        replace.CheckedChanged += (_, _) =>
        {
            if (replace.Checked == _replaceConflictingFiles) return;
            _replaceConflictingFiles = replace.Checked;
            AnalyzeSelection();
        };
        card.Controls.Add(replace);

        void Highlight(bool active)
        {
            card.Dragging = active;
            card.Invalidate();
        }

        card.DragEnter += (_, e) =>
        {
            if (!e.AllowedEffect.HasFlag(DragDropEffects.Copy) || DroppedMod(e.Data) is null) return;
            e.Effect = DragDropEffects.Copy;
            Highlight(true);
        };
        card.DragLeave += (_, _) => Highlight(false);
        card.DragDrop += (_, e) =>
        {
            Highlight(false);
            if (DroppedMod(e.Data) is { } file) SelectModSource(file);
        };

        int ButtonWidth(ActionButton button) => Math.Min(inner, TextRenderer.MeasureText(button.Text, button.Font).Width + S(64));

        void LayoutPickers(int top, bool centered)
        {
            var gap = S(10);
            var buttonWidth = centered ? Math.Min(inner, Math.Max(S(188), Math.Max(ButtonWidth(archive), ButtonWidth(folder)))) : 0;
            var archiveWidth = centered ? buttonWidth : ButtonWidth(archive);
            var folderWidth = centered ? buttonWidth : ButtonWidth(folder);
            var total = archiveWidth + gap + folderWidth;
            var stack = total > inner;
            var left = stack ? inset : centered ? (width - total) / 2 : width - inset - total;
            archive.SetBounds(left, top, stack ? inner : archiveWidth, S(44));
            folder.SetBounds(stack ? inset : archive.Right + gap, stack ? archive.Bottom + gap : top,
                stack ? inner : folderWidth, S(44));
        }

        void Update(bool animate)
        {
            var empty = string.IsNullOrWhiteSpace(_modPath);
            var exists = Directory.Exists(_modPath) || File.Exists(_modPath);
            var conflicts = _analysis?.Conflicts ?? [];
            var noFiles = conflicts.Any(issue => issue.StartsWith("The package contains no installable", StringComparison.OrdinalIgnoreCase));
            var failed = _analysisState == HomeAnalysisState.Error;
            var manager = _isManagerArchive && exists;
            var chooseAgain = !exists || manager || noFiles || _analysisState == HomeAnalysisState.WrongFolder;
            var ready = exists && _analysisState == HomeAnalysisState.Ready && _analysis is { Blocked: false }
                && !_managerOperationRunning && !_installOperationRunning;
            var requiredTools = ToolPackage.Required(conflicts);
            var dependency = requiredTools.Length == 0 ? HomeDependency(conflicts) : null;
            var working = _recommendedActiveId != null;
            var toolsMissing = !chooseAgain && (requiredTools.Length > 0 || dependency != null);
            var needsRecovery = !chooseAgain && !toolsMissing && conflicts.Any(IsRecoveryConflict);
            var canReplace = !chooseAgain && !failed && !toolsMissing && !needsRecovery
                && (_replaceConflictingFiles || conflicts.Count > 0 && conflicts.All(IsReplacementConflict));
            var tryAgain = !chooseAgain && !toolsMissing && !needsRecovery && !canReplace
                && (failed || _analysisState == HomeAnalysisState.Blocked);
            var showDetails = _analysis is not null || failed;
            var action = ready ? install : toolsMissing ? setup : needsRecovery ? recover : tryAgain ? retry : null;
            card.SuspendLayout();
            try
            {
                card.Empty = empty;
                clear.Visible = !empty;
                clear.Enabled = archive.Enabled = folder.Enabled = !_managerOperationRunning;
                separator.Visible = glyph.Visible = status.Visible = !empty;
                details.Visible = !empty && showDetails;
                setup.Visible = !empty && toolsMissing;
                setup.Enabled = working ? _recommendedCancellation?.IsCancellationRequested == false
                    : !_managerOperationRunning && !_waitingForDependencyMods;
                setup.IconName = working ? "x" : dependency?.Icon ?? "download";
                SetButtonText(setup, working ? T("Отменить", "Cancel")
                    : dependency?.Label ?? T("Скачать и настроить", "Download and set up"));
                recover.Visible = !empty && needsRecovery;
                retry.Visible = !empty && tryAgain;
                install.Visible = install.Enabled = ready;
                replace.Checked = _replaceConflictingFiles;
                replace.Visible = canReplace;
                hint.Visible = (ready && !canReplace) || toolsMissing;
                footerLine.Visible = !empty && (action is not null || canReplace || chooseAgain);

                archive.Primary = empty || chooseAgain;
                SetButtonText(archive, empty ? T("Выбрать архив", "Choose archive")
                    : chooseAgain ? T("Выбрать другой архив", "Choose another archive") : T("Другой архив", "New archive"));
                SetButtonText(folder, empty || chooseAgain ? T("Выбрать папку", "Choose folder") : T("Другая папка", "New folder"));
                var headerPickers = !empty && !ready && !chooseAgain;
                archive.Visible = folder.Visible = empty || chooseAgain || headerPickers;
                var iconsOnly = headerPickers && width - ButtonWidth(archive) - ButtonWidth(folder) < S(400);
                tips.SetToolTip(archive, iconsOnly ? archive.Text : null);
                tips.SetToolTip(folder, iconsOnly ? folder.Text : null);
                if (iconsOnly) archive.Text = folder.Text = "";
                icon.Visible = !iconsOnly || width >= S(460);
                icon.Emphasized = !empty;
                icon.Invalidate();
                if (empty)
                {
                    icon.Location = new Point((width - icon.Width) / 2, S(18));
                    title.TextAlign = location.TextAlign = ContentAlignment.MiddleCenter;
                    title.Text = T("Перетащите мод сюда", "Drop your mod here");
                    location.Text = T("Архив ZIP, 7Z, RAR или распакованная папка", "A ZIP, 7Z or RAR archive, or an extracted folder");
                    title.SetBounds(inset, icon.Bottom + S(1), inner, S(34));
                    location.SetBounds(inset, title.Bottom + S(4), inner,
                        TextLayout.MeasureWrappedHeight(location.Text, location.Font, inner, 4, dpi));
                    tips.SetToolTip(title, null);
                    tips.SetToolTip(location, null);
                    location.AccessibleName = location.Text;
                    LayoutPickers(location.Bottom + S(21), centered: true);
                    card.Height = Math.Max(S(240), folder.Bottom + S(26));
                    return;
                }

                icon.Location = new Point(inset - S(6), S(21));
                if (headerPickers)
                {
                    var folderWidth = iconsOnly ? S(42) : ButtonWidth(folder);
                    var archiveWidth = iconsOnly ? S(42) : ButtonWidth(archive);
                    folder.SetBounds(clear.Left - S(8) - folderWidth, clear.Top, folderWidth, clear.Height);
                    archive.SetBounds(folder.Left - S(8) - archiveWidth, clear.Top, archiveWidth, clear.Height);
                }
                var textLeft = iconsOnly && width < S(460) ? inset : icon.Right + S(12);
                var textWidth = Math.Max(1, (headerPickers ? archive.Left : clear.Left) - textLeft - S(12));
                title.SetBounds(textLeft, S(21), textWidth, S(34));
                location.SetBounds(textLeft, title.Bottom + S(2), textWidth, S(24));
                title.TextAlign = location.TextAlign = ContentAlignment.MiddleLeft;
                title.Text = _analysis is { RegisteredCarName.Length: > 0 } registration
                    ? registration.RegisteredCarName : GetDisplayName(_modPath);
                location.Text = FitHomePath(_modPath, location.Font, location.Width);
                location.AccessibleName = _modPath;
                tips.SetToolTip(title, title.Text);
                tips.SetToolTip(location, _modPath);

                var appearance = GetAnalysisStatus(exists);
                if (working)
                    appearance = (_recommendedMessage, "loader-circle", Theme.Amber, true);
                else if (dependency != null)
                    appearance.Text = dependency.Status;
                if (manager)
                    appearance.Text = T("Это архив менеджера. Выберите архив скачанного мода.",
                        "This is the mod manager archive. Choose the archive of the mod you downloaded.");
                else if (exists && noFiles)
                    appearance.Text = T("Файлы мода не найдены. Выберите архив или папку с файлами мода.",
                        "No mod files found. Choose a mod archive or a folder containing the mod files.");
                else if (ready && _analysis is { Replacements.Count: > 0 } result)
                    appearance.Text += T($" · Новых: {result.NewFileCount} · На замену: {result.Replacements.Count}",
                        $" · New: {result.NewFileCount} · To replace: {result.Replacements.Count}");

                details.IconName = ready ? "arrow-right" : "info";
                SetButtonText(details, ready ? T("Что изменится", "What will change") : T("Подробности", "Details"));
                details.Width = ButtonWidth(details);
                details.Left = width - inset - details.Width;
                var stackDetails = showDetails && details.Left - status.Left < S(240);
                separator.Top = location.Bottom + S(16);
                status.Text = appearance.Text;
                status.ForeColor = appearance.Color;
                status.Top = separator.Bottom + S(10);
                status.Width = Math.Max(1, (!showDetails || stackDetails ? width - inset : details.Left - S(12)) - status.Left);
                status.Height = Math.Max(S(44), TextLayout.MeasureWrappedHeight(status.Text, status.Font, status.Width, 6, dpi));
                tips.SetToolTip(status, status.Text);
                glyph.Top = status.Top + (status.Height - glyph.Height) / 2;
                glyph.ShowStatus(appearance.Icon, appearance.Color, appearance.Spinning,
                    animate && ready && appearance.Icon == "circle-check");
                details.Top = stackDetails ? status.Bottom : status.Top + (status.Height - details.Height) / 2;
                var bottom = stackDetails ? details.Bottom : status.Bottom;
                footerLine.Top = bottom + S(10);
                var footerTop = footerLine.Bottom + S(15);
                if (chooseAgain)
                {
                    LayoutPickers(footerTop, centered: false);
                    bottom = folder.Bottom;
                }
                else if (action is not null || canReplace)
                {
                    SetButtonText(install, UseQuickInstall(_analysis)
                        ? T("Установить мод", "Install mod") : T("К установке", "Review install"));
                    var actionWidth = action is null ? 0 : ButtonWidth(action);
                    var stack = action is not null && (ready || toolsMissing) && inner - actionWidth < S(280);
                    var copyWidth = stack || action is null ? inner : inner - actionWidth - S(16);
                    if (canReplace)
                    {
                        replace.SetBounds(inset, footerTop, copyWidth, Math.Max(S(44),
                            DarkCheckBox.MeasureRequiredHeight(replaceText, replace.Font, copyWidth, dpi)));
                        bottom = replace.Bottom;
                    }
                    else if (ready || toolsMissing)
                    {
                        var sources = string.Join(T(" и ", " and "), requiredTools.Select(tool => tool.Source));
                        hint.Text = dependency != null
                            ? dependency.Hint
                            : toolsMissing
                            ? T($"Загрузим с {sources}. Распаковывать ничего не нужно.", $"We’ll download from {sources} and unpack automatically.")
                            : _analysis!.Replacements.Count > 0 || _analysis.PlannedDatabaseFileCount > 0
                            ? T("Перед заменой менеджер сохранит копии файлов.", "The manager will back up files before replacing them.")
                            : T("Удалить мод можно в разделе «Моды».", "You can remove this mod in Mods.");
                        hint.SetBounds(inset, footerTop, copyWidth, Math.Max(S(44),
                            TextLayout.MeasureWrappedHeight(hint.Text, hint.Font, copyWidth, 4, dpi)));
                        bottom = hint.Bottom;
                    }
                    if (action is not null)
                    {
                        var actionTop = stack ? bottom + S(10) : footerTop + Math.Max(0, (bottom - footerTop - S(44)) / 2);
                        action.SetBounds(stack ? inset : width - inset - actionWidth, actionTop, stack ? inner : actionWidth, S(44));
                        bottom = Math.Max(bottom, action.Bottom);
                    }
                }
                card.Height = Math.Max(S(240), bottom + S(20));
            }
            finally
            {
                card.ResumeLayout(true);
                card.Invalidate();
            }
        }

        card.Tag = (Action<bool>)Update;
        return card;
    }

    internal static string? DroppedMod(IDataObject? data)
    {
        if (data is not ITypedDataObject typed || !typed.TryGetData(DataFormats.FileDrop, out string[]? files)
            || files is not [var path]) return null;
        if (Directory.Exists(path)) return File.Exists(Path.Combine(path, "speed.exe")) ? null : path;
        return File.Exists(path) && Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".7z" or ".rar" ? path : null;
    }

    private static bool IsReplacementConflict(string issue) =>
        issue.StartsWith("Existing file differs:", StringComparison.OrdinalIgnoreCase);

    private static bool IsRecoveryConflict(string issue) =>
        issue.Contains("requires recovery", StringComparison.OrdinalIgnoreCase)
        || issue.Contains("recover it before installing", StringComparison.OrdinalIgnoreCase);
}
