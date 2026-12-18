using System.Diagnostics;
using System.Net.Http;

namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private static readonly Lazy<IReadOnlyList<RecommendedMod>> RecommendedCatalog = new(RecommendedMods.Load);
    private CancellationTokenSource? _recommendedCancellation;
    private string? _recommendedActiveId;
    private string _recommendedMessage = "";

    private void BuildRecommendedMods(Panel panel, int width, bool hasGame)
    {
        var dpi = DeviceDpi;
        var copyWidth = AvailableDeviceWidth(width, 20, 20, dpi);
        var textFont = Theme.FontForDpi(14, dpi);
        var y = 0;
        var hasFusionFix = hasGame && HasGamePlugin(_gamePath, "NFSMostWanted.FusionFix.asi");
        if (!hasGame)
        {
            var card = MakeCard(y, 105, width, yInDevicePixels: true, parent: panel);
            card.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            LabelAt(card, T("Сначала выберите папку игры.", "Choose the game folder first."),
                20, 15, copyWidth, 29, 15, Theme.Text, widthInDevicePixels: true);
            ButtonAt(card, "recommended-choose-game", T("Выбрать папку игры", "Choose game folder"),
                20, 48, 212, () => BeginInvoke(ChooseGame), primary: true);
            y = card.Bottom + ScaleLayoutValue(12, dpi);
        }
        else if (hasFusionFix)
        {
            var text = T("Fusion Fix уже исправляет экран и вылеты. Оба фикса ниже можно пропустить.",
                "Fusion Fix already includes widescreen and crash fixes. You can skip both fixes below.");
            var height = TextLayout.MeasureWrappedHeight(text, textFont, copyWidth, 10, dpi);
            var notice = MakeCard(y, height + ScaleLayoutValue(24, dpi), width, yInDevicePixels: true, heightInDevicePixels: true, parent: panel);
            notice.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            LabelAt(notice, text, 20, 12, copyWidth, height, 14, Theme.Text,
                widthInDevicePixels: true, heightInDevicePixels: true);
            y = notice.Bottom + ScaleLayoutValue(12, dpi);
        }

        var waiting = hasGame && (_modsLoading || _gameCheck is not null);
        var paused = hasGame && HasPendingForGame(_gamePath);
        var inventoryReady = string.Equals(_modsLoadedForGamePath, NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase)
            && _modsLoadError.Length == 0;
        var messageText = _recommendedMessage.Length > 0 ? _recommendedMessage : _modsStatusMessage;
        if (paused && !_managerOperationRunning)
            messageText = T("Сначала завершите приостановленную установку на главной.",
                "Finish the paused installation on Home first.");
        else if (hasGame && !hasFusionFix && !_managerOperationRunning)
        {
            if (waiting) messageText = T("Проверяем игру и установленные моды…", "Checking your game and installed mods…");
            else if (_gameMatches13 == false)
                messageText = T("Для этих исправлений нужна версия 1.3. Проверьте выбранную папку игры на главной.",
                    "These fixes require version 1.3. Check your game folder on Home.");
            else if (!inventoryReady)
                messageText = T("Откройте «Мои моды» и обновите список перед скачиванием.", "Refresh My mods before downloading fixes.");
        }
        if (messageText.Length > 0)
        {
            var height = TextLayout.MeasureWrappedHeight(messageText, textFont, copyWidth, 10, dpi);
            var message = LabelAt(panel, messageText, 8, y, copyWidth, height, 14, Theme.Text,
                yInDevicePixels: true, widthInDevicePixels: true, heightInDevicePixels: true);
            message.Name = "recommended-status";
            y += height + ScaleLayoutValue(8, dpi);
        }

        foreach (var mod in RecommendedCatalog.Value)
        {
            var title = T(mod.TitleRu, mod.TitleEn);
            var description = T(mod.DescriptionRu, mod.DescriptionEn);
            var descriptionHeight = TextLayout.MeasureWrappedHeight(description, textFont, copyWidth, 5, dpi);
            var actionsY = ScaleLayoutValue(57, dpi) + descriptionHeight;
            var card = MakeCard(y, actionsY + ScaleLayoutValue(60, dpi), width,
                yInDevicePixels: true, heightInDevicePixels: true, parent: panel);
            // Width already reserves the scrollbar gutter in the shared tab viewport.
            card.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card.Name = "recommended-" + mod.Id;
            card.AccessibleName = title;
            var heading = LabelAt(card, title, 20, 15, copyWidth, 30, 20, Theme.Text, bold: true, widthInDevicePixels: true);
            LabelAt(card, description, 20, 51, copyWidth, descriptionHeight, 14, Theme.Muted,
                widthInDevicePixels: true, heightInDevicePixels: true);
            var author = new LinkLabel
            {
                Name = mod.Id + "-author",
                Text = $"{mod.Name} · {mod.Author}",
                AccessibleName = T($"Страница автора {mod.Name}", $"Author’s page for {mod.Name}"),
                Bounds = new Rectangle(ScaleLayoutValue(20, dpi), actionsY + ScaleLayoutValue(10, dpi),
                    DeviceWidth(card, 20, 236), ScaleLayoutValue(34, dpi)),
                LinkColor = Theme.Muted,
                ActiveLinkColor = Theme.Text,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Font = Theme.FontForDpi(13, dpi),
                AutoEllipsis = true
            };
            Theme.BindFontForDpi(author, 13);
            author.LinkClicked += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(mod.AuthorUrl) { UseShellExecute = true })?.Dispose(); }
                catch (System.ComponentModel.Win32Exception)
                {
                    SetRecommendedMessage(T("Не удалось открыть страницу автора.", "Could not open the author’s page."));
                }
            };
            card.Controls.Add(author);

            var entry = inventoryReady ? _managedMods.FirstOrDefault(item => MatchesDependency(item, mod)) : null;
            var plugin = hasGame && HasGamePlugin(_gamePath, mod.Plugin);
            // A player can install another copy while the managed one is disabled.
            if (plugin && entry?.State == "disabled") entry = null;
            var incomplete = entry?.IsFileDrift == true || entry?.IsRecovery == true
                || (plugin && !File.Exists(Path.Combine(_gamePath, "dinput8.dll")))
                || (!plugin && entry?.State == "installed");
            var canDownload = hasGame && !paused && !waiting && inventoryReady && _gameMatches13 != false
                && !plugin && !hasFusionFix && entry is null;
            var working = _recommendedActiveId == mod.Id;
            var cancelling = _recommendedCancellation?.IsCancellationRequested == true;
            var disabled = entry?.State == "disabled";
            var canEnable = entry is { State: "disabled", CanEnable: true } && !hasFusionFix && !incomplete;
            if (plugin && entry is null && !incomplete && !working && !waiting)
            {
                var found = T("Уже в игре", "Already in game");
                var badge = new StateBadge
                {
                    Name = mod.Id + "-detected", Text = found, AccessibleName = found,
                    Indicator = Theme.Green, BackColor = Theme.Surface,
                    Font = Theme.FontForDpi(13, dpi, FontStyle.Bold)
                };
                var badgeWidth = TextRenderer.MeasureText(found, badge.Font).Width + ScaleLayoutValue(32, dpi);
                badge.SetBounds(width - badgeWidth - ScaleLayoutValue(20, dpi), actionsY + ScaleLayoutValue(7, dpi),
                    badgeWidth, ScaleLayoutValue(28, dpi));
                card.Controls.Add(badge);
                y = card.Bottom + ScaleLayoutValue(12, dpi);
                continue;
            }
            if (entry is not null && !working && width >= ScaleLayoutValue(500, dpi))
            {
                var status = incomplete ? T("Нужна проверка", "Check files")
                    : disabled ? T("Отключён", "Disabled") : GetManagedModStatus(entry);
                var badge = new StateBadge
                {
                    Text = status, AccessibleName = status, BackColor = Theme.Surface,
                    Indicator = incomplete ? Theme.Amber : GetManagedModStateColor(entry),
                    Font = Theme.FontForDpi(13, dpi, FontStyle.Bold)
                };
                var badgeWidth = Math.Min(ScaleLayoutValue(182, dpi), TextRenderer.MeasureText(status, badge.Font).Width + ScaleLayoutValue(30, dpi));
                badge.SetBounds(width - badgeWidth - ScaleLayoutValue(20, dpi), ScaleLayoutValue(16, dpi),
                    badgeWidth, ScaleLayoutValue(28, dpi));
                heading.Width = badge.Left - ScaleLayoutValue(36, dpi);
                card.Controls.Add(badge);
            }
            var label = working ? T("Отменить", "Cancel")
                : entry?.IsRecovery == true ? T("К восстановлению", "Open Recovery")
                : canEnable ? T("Включить", "Enable")
                : entry is not null ? T("Управление модом", "Manage mod")
                : incomplete ? T("Нет загрузчика ASI", "ASI loader missing")
                : plugin ? T("Уже в игре", "Already installed")
                : hasFusionFix ? T("Уже есть в Fusion Fix", "Included in Fusion Fix")
                : T("Скачать и установить", "Download and install");
            ButtonAt(card, mod.Id + "-install", label, 0, actionsY, 204, () =>
            {
                if (working)
                {
                    _recommendedCancellation?.Cancel();
                    SetRecommendedMessage(T("Отменяю установку…", "Cancelling installation…"));
                }
                else if (entry is not null)
                {
                    if (entry.IsRecovery) SelectModsView(ManagedModsView.Recovery);
                    else QueueManagedRowAction(entry, canEnable ? "enable" : "details", label);
                }
                else
                {
                    _ = InstallRecommendedModAsync(mod);
                }
            }, primary: !working && canDownload,
                enabled: working ? !cancelling : !_managerOperationRunning && !waiting
                    && (canDownload || entry is not null && !(paused && canEnable)),
                centerText: true, rightAligned: true, rightMargin: 20, yInDevicePixels: true);
            y = card.Bottom + ScaleLayoutValue(12, dpi);
        }
    }

    private static bool HasGamePlugin(string game, string name)
    {
        if (string.IsNullOrWhiteSpace(game)) return false;
        var scripts = Path.Combine(game, "scripts");
        bool Present(string file) => File.Exists(Path.Combine(scripts, file)) || File.Exists(Path.Combine(game, file));
        if (Present(name)) return true;
        if (name == WidescreenPlugin && (Present("NFSMW.WidescreenFix.asi") || Present("NFSMWWidescreenFix.asi")))
            return true;
        if (name is not (WidescreenPlugin or "MWFixes.asi")) return false;

        // Accept a version suffix on a known plugin, never an INI, disabled file or subfolder.
        var stem = Path.GetFileNameWithoutExtension(name);
        foreach (var directory in new[] { scripts, game })
        {
            if (!Directory.Exists(directory)) continue;
            try
            {
                foreach (var candidate in Directory.EnumerateFiles(directory, stem + "*.asi"))
                {
                    var basename = Path.GetFileNameWithoutExtension(candidate);
                    if (!basename.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
                    var suffix = basename[stem.Length..].TrimStart(' ', '-', '_', '.');
                    suffix = suffix.TrimStart('v', 'V');
                    if (suffix.Length > 0 && char.IsAsciiDigit(suffix[0])
                        && suffix.All(c => char.IsAsciiDigit(c) || c == '.')) return true;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine(error);
            }
        }
        return false;
    }

    private void SetRecommendedMessage(string message)
    {
        _recommendedMessage = message;
        if (!IsDisposed && _currentPage == "home" && _recommendedActiveId != null)
            UpdateHomePage();
        if (!IsDisposed && _currentPage == "mods" && _modsView == ManagedModsView.Recommended)
            UpdateModsPage();
    }

    private async Task InstallRecommendedModAsync(RecommendedMod mod)
    {
        var game = _gamePath.Trim();
        var fromHome = _currentPage == "home";
        if (_installOperationRunning || _managerOperationRunning || !File.Exists(Path.Combine(game, "speed.exe"))
            || HasPendingForGame(game) || HasGamePlugin(game, mod.Plugin)
            || mod != RecommendedMods.TexWizard && mod != RecommendedMods.Unlimiter && HasGamePlugin(game, "NFSMostWanted.FusionFix.asi")) return;

        var installed = false;
        (string Archive, ReadOnlyAnalysisResult Plan)? review = null;
        ToolPackage[] tools = [];
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _recommendedCancellation = cancellation;
        _recommendedActiveId = mod.Id;
        _modsStatusMessage = "";
        _managerOperationRunning = true;
        BuildNavigation();
        SetRecommendedMessage(T($"Скачиваю {mod.Name}…", $"Downloading {mod.Name}…"));
        try
        {
            var archive = await RecommendedMods.DownloadAsync(mod, GuiSettings.RecommendedDownloadsDirectory, token);
            SetRecommendedMessage(T($"Проверяю совместимость {mod.Name}…", $"Checking {mod.Name} compatibility…"));
            archive = await Task.Run(() => RecommendedMods.PrepareInstallArchive(mod, archive, token), token);
            await Task.WhenAll(_analysisQueue.Completion, _modsRefreshTask);
            var plan = await _analysisService.AnalyzeAsync(game, archive, replaceConflictingFiles: false, token);
            if (!plan.MatchesVersion13)
            {
                _recommendedMessage = T("Для этого исправления нужна Most Wanted (2005) версии 1.3. Проверьте выбранную папку игры.",
                    "This fix needs Most Wanted (2005) version 1.3. Check the game folder you selected.");
                return;
            }
            if (mod == RecommendedMods.Unlimiter)
            {
                // Keep the selected mod and its replacement permission out of the dependency review.
                tools = ToolPackage.Required(plan.Conflicts);
                if (tools.Length != 0) return;
                if (plan.Blocked && !plan.RequiresExplicitUpgrade && plan.Conflicts.Count > 0 && plan.Conflicts.All(IsReplacementConflict))
                {
                    var message = T("Некоторые файлы Unlimiter отличаются от установленных. Перед установкой вы сможете проверить список.",
                        "Some Unlimiter files differ from installed files. You can review the list before installing.");
                    if (!ShowOperationConfirmation(T("Разрешить замену с копией?", "Allow replacement with a backup?"),
                            message, T("Разрешить замену", "Allow replacement"), "triangle-alert", mod.Name, game))
                    {
                        _recommendedMessage = "";
                        return;
                    }
                    plan = await _analysisService.AnalyzeAsync(game, archive, replaceConflictingFiles: true, token);
                }
                token.ThrowIfCancellationRequested();
                if (CanReviewUnlimiter(plan))
                    review = (archive, plan);
                else
                    _recommendedMessage = plan.Blocked ? GetAnalysisBlockedSummary(plan)
                        : T("Не удалось проверить параметры Unlimiter. Проверьте «Мои моды». Установка не началась.",
                            "Could not verify the Unlimiter options. Check My mods. Installation hasn’t started.");
                return;
            }
            if (plan.Blocked || plan.RequiresExplicitUpgrade || plan.BinaryScriptCount > 0 || plan.VltScriptCount > 0
                || plan.QuestionCount > 0)
            {
                Trace.WriteLine(string.Join(Environment.NewLine, plan.Conflicts));
                _recommendedMessage = RecommendedInstallIssue(plan.Conflicts);
                return;
            }

            if (plan.HasHudConflict && !ShowOperationConfirmation(
                    T("Возможен конфликт модов", "Possible mod conflict"), HudConflictWarning,
                    T("Всё равно установить", "Install anyway"), "triangle-alert", mod.Name, game))
            {
                _recommendedMessage = "";
                return;
            }
            SetRecommendedMessage(T($"Устанавливаю {mod.Name}…", $"Installing {mod.Name}…"));
            var result = await _installOperationService.InstallAsync(game, archive,
                replaceConflicts: false, upgrade: false, guided: false,
                new Dictionary<string, string>(), token, plan);
            RecordOperation(mod.Name, result);
            Trace.WriteLine(result.Details);
            installed = result.Success;
            _recommendedMessage = result.Success
                ? T($"Готово. {mod.Name} установлен. Его можно удалить в «Моих модах».",
                    $"Done. {mod.Name} is installed. You can remove it in My mods.")
                : result.RecoveryRequired
                    ? T("Установка прервалась. Откройте вкладку «Восстановление».",
                        "Installation was interrupted. Open the Recovery tab.")
                    : result.CancellationRequested
                        ? T("Установка отменена.", "Installation cancelled.")
                        : RecommendedInstallIssue(result.Errors);
            _modsLoadedForGamePath = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _recommendedMessage = T("Установка отменена.", "Installation cancelled.");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            Trace.WriteLine(error);
            _recommendedMessage = T("Не удалось скачать проверенный архив. Попробуйте ещё раз или откройте страницу автора.",
                "Could not download the verified archive. Try again or open the author’s page.");
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            _recommendedMessage = RecommendedInstallIssue([error.Message]);
        }
        finally
        {
            _recommendedCancellation = null;
            _recommendedActiveId = null;
            _managerOperationRunning = false;
            BuildNavigation();
            if (_closeAfterManagerOperation)
            {
                _closeAfterManagerOperation = false;
                Close();
            }
            else if (!IsDisposed)
            {
                if (fromHome)
                {
                    UpdateHomePage();
                    if (review is { } dependency)
                        OpenInstallReview(dependency.Archive, dependency.Plan);
                    else if (tools.Length > 0) ShowComponents(false, tools);
                    else if (!installed && !token.IsCancellationRequested && _recommendedMessage.Length > 0)
                        MessageBox.Show(this, _recommendedMessage, mod.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _recommendedMessage = "";
                }
                if (review == null && tools.Length == 0)
                {
                    RequestReadOnlyAnalysis();
                    if (_modsLoadedForGamePath.Length == 0)
                        await RefreshManagedModsAsync(force: true);
                    else if (_currentPage == "mods") UpdateModsPage();
                    else UpdateHomePage();
                }
            }
        }
    }

    internal static bool CanReviewUnlimiter(ReadOnlyAnalysisResult plan) =>
        plan is { MatchesVersion13: true, Blocked: false, RequiresExplicitUpgrade: false,
            BinaryScriptCount: > 0, VltScriptCount: > 0, Conflicts.Count: 0 }
        && plan.Questions.Any(question => question.Required && question.Options.Any(option => SkipsProfileSave(question, option)));

    private string RecommendedInstallIssue(IReadOnlyList<string> errors)
    {
        if (errors.Any(error => error.Contains("game is running", StringComparison.OrdinalIgnoreCase)
            || error.Contains("close the game", StringComparison.OrdinalIgnoreCase)))
            return T("Закройте игру и попробуйте ещё раз.", "Close the game and try again.");
        if (errors.Any(error => error.Contains("Existing file differs", StringComparison.OrdinalIgnoreCase)
            || error.Contains("active installation", StringComparison.OrdinalIgnoreCase)))
            return T("В папке игры уже есть файлы этого мода. Проверьте «Мои моды» перед повторной установкой.",
                "The game folder already has files for this mod. Check My mods before trying again.");
        if (errors.Any(error => error.Contains("recovery", StringComparison.OrdinalIgnoreCase)))
            return T("Сначала завершите восстановление во вкладке «Восстановление».",
                "Finish restoring the game files in the Recovery tab first.");
        return T("Не удалось установить исправление. Проверьте папку игры и попробуйте ещё раз.",
            "Could not install the fix. Check the game folder and try again.");
    }
}
