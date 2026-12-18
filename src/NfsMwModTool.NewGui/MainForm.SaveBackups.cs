namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private string ManagedActionDetails(ManagedModActionOutcome action)
    {
        var details = action.Details;
        if (action.RetainedFiles is { Count: > 0 } files)
            details = T("Файл настроек остался в папке игры.", "The settings file was kept in the game folder.")
                + Environment.NewLine + string.Join(Environment.NewLine, files)
                + Environment.NewLine + Environment.NewLine + details;
        if (action.SavePathChange is not { } paths) return details;
        return T("Игра использует другую папку. Прежние сохранения остались на месте.",
                "The game now uses a different folder. Your existing saves have not moved.")
            + Environment.NewLine + T("Прежняя папка: ", "Previous folder: ") + paths.Previous
            + Environment.NewLine + T("Текущая папка: ", "Current folder: ") + paths.Current
            + Environment.NewLine + Environment.NewLine + details;
    }

    private void ShowSaveBackups(bool animateOpening)
    {
        var previousFocus = _page is null ? null : FindFocusedControl(_page);
        var gamePath = _gamePath;
        var title = T("Копии сохранений", "Save backups");
        using var dialog = CreateStyledDialog(title, 720, 488, animateOpening);
        dialog.Name = "save-backups";
        int S(int value) => ScaleLayoutValue(value, DeviceDpi);
        var footer = Math.Max(S(278), dialog.ClientSize.Height - S(60));
        if (footer + S(60) > dialog.ClientSize.Height)
        {
            dialog.AutoScroll = true;
            dialog.AutoScrollMinSize = new Size(0, footer + S(60));
        }

        var glyph = Glyph(dialog, "gamepad-2", 16, 14, Theme.Amber);
        var createText = T("Создать копию", "Back up now");
        var create = ButtonAt(dialog, "save-backups-create", createText, 0, 15, 186, null,
            icon: "package", enabled: false, rightAligned: true, rightMargin: 20);
        LabelAt(dialog, title, 66, 18, create.Left - S(74), 36, 23, Theme.Text, bold: true, widthInDevicePixels: true);
        LabelAt(dialog, T("Сохранения", "Saves"), 20, 60, 96, 22, 13, Theme.Muted);
        LabelAt(dialog, T("Копии", "Backups"), 20, 82, 96, 22, 13, Theme.Muted);
        var pathWidth = DeviceWidth(dialog, 122, 20);
        var saves = LabelAt(dialog, "", 122, 60, pathWidth, 22, 13, widthInDevicePixels: true);
        var copies = LabelAt(dialog, "", 122, 82, pathWidth, 22, 13, widthInDevicePixels: true);
        saves.Name = "save-backups-save-path";
        copies.Name = "save-backups-backup-path";
        saves.AutoEllipsis = copies.AutoEllipsis = true;

        var card = AddDialogCard(dialog, S(108), footer - S(120));
        var columns = new NonFocusablePanel
        {
            BackColor = Theme.Surface, Bounds = Rectangle.Inflate(card.ClientRectangle, -S(6), -S(6))
        };
        card.Controls.Add(columns);
        var split = columns.Width * 63 / 100;
        columns.Controls.Add(new NonFocusablePanel
        {
            BackColor = Theme.Line, Bounds = new Rectangle(split, S(8), S(1), columns.Height - S(16))
        });
        var history = AddList("save-backups-list", T("История копий", "Backup history"), S(6), split - S(18), 50);
        var profiles = AddList("save-backups-profile", T("Что восстановить", "Restore from backup"),
            split + S(12), columns.Width - split - S(18), 34);
        var empty = LabelAt(card, "", 0, 0, 1, size: 16, color: Theme.Muted);
        empty.Name = "save-backups-empty";
        empty.Bounds = columns.Bounds;
        empty.TextAlign = ContentAlignment.MiddleCenter;
        empty.Visible = false;
        var unavailable = LabelAt(columns, "", 0, 0, 1, color: Theme.Warning);
        unavailable.Name = "save-backups-unavailable";
        unavailable.Bounds = profiles.Bounds;
        unavailable.TextAlign = ContentAlignment.MiddleCenter;
        var close = ButtonAt(dialog, "save-backups-close", T("Закрыть", "Close"), 0, footer, 126, dialog.Close,
            centerText: true, rightAligned: true, rightMargin: 222, yInDevicePixels: true);
        var restore = ButtonAt(dialog, "save-backups-restore", T("Восстановить…", "Restore…"), 0, footer, 192, null,
            primary: true, icon: "rotate-ccw", enabled: false, rightAligned: true, rightMargin: 20, yInDevicePixels: true);
        var message = LabelAt(dialog, "", 20, footer, close.Left - S(32), 42, 14, Theme.Muted,
            yInDevicePixels: true, widthInDevicePixels: true);
        message.Name = "save-backups-message";
        message.TextAlign = ContentAlignment.MiddleLeft;
        message.LiveSetting = System.Windows.Forms.Automation.AutomationLiveSetting.Polite;

        ListBox AddList(string name, string caption, int x, int w, int height)
        {
            LabelAt(columns, caption, x + S(8), 7, w - S(16), 26, 16, Theme.Text, bold: true,
                xInDevicePixels: true, widthInDevicePixels: true);
            var rowHeight = S(height);
            var visibleRows = Math.Max(1, (columns.Height - S(44)) / rowHeight);
            var list = new ListBox
            {
                Name = name, AccessibleName = caption, BorderStyle = BorderStyle.None, IntegralHeight = false,
                BackColor = Theme.Surface, ForeColor = Theme.Text, Font = Theme.FontForDpi(14, DeviceDpi),
                Bounds = new Rectangle(x, S(38), w, visibleRows * rowHeight),
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = rowHeight
            };
            Theme.BindFontForDpi(list);
            list.HandleCreated += (_, _) =>
            {
                if (!SystemInformation.HighContrast) WindowChrome.StyleScrollbars(list.Handle, Theme.Dark);
            };
            list.DpiChangedAfterParent += (_, _) => list.ItemHeight = ScaleLayoutValue(height, list.DeviceDpi);
            list.DrawItem += (_, e) =>
            {
                if (e.Index < 0 || e.Index >= list.Items.Count) return;
                var selected = (e.State & DrawItemState.Selected) != 0;
                var bounds = e.Bounds;
                using var fill = new SolidBrush(selected ? Theme.Selected : Theme.Surface);
                e.Graphics.FillRectangle(fill, bounds);
                var lines = ((string)list.Items[e.Index]!).Split('\n', 2);
                var inset = ScaleLayoutValue(10, list.DeviceDpi);
                var text = Rectangle.Inflate(bounds, -inset, 0);
                const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
                if (lines.Length == 2)
                {
                    text.Height /= 2;
                    text.Y += inset / 4;
                    TextRenderer.DrawText(e.Graphics, lines[0], Theme.FontForDpi(14, list.DeviceDpi, FontStyle.Bold),
                        text, selected ? Theme.Amber : Theme.Text, flags);
                    text.Y += text.Height - inset / 2;
                }
                TextRenderer.DrawText(e.Graphics, lines[^1], list.Font, text,
                    lines.Length == 2 ? Theme.Muted : selected ? Theme.Amber : Theme.Text, flags);
                if ((e.State & DrawItemState.Focus) != 0)
                {
                    using var pen = new Pen(Theme.Amber, ScaleLayoutValue(2, list.DeviceDpi));
                    e.Graphics.DrawRectangle(pen, Rectangle.Inflate(bounds, -2, -2));
                }
            };
            columns.Controls.Add(list);
            return list;
        }

        IReadOnlyList<SaveBackupInfo> backups = [];
        RestoreWarning? interrupted = null;
        SaveBackupInfo? selectedBackup = null;
        string? pending = null;
        var retry = false;

        string LocalTime(SaveBackupInfo item) =>
            item.CreatedUtc.ToLocalTime().ToString(T("dd.MM.yyyy  HH:mm:ss", "yyyy-MM-dd  HH:mm:ss"));

        string BackupTitle(SaveBackupInfo item)
        {
            var time = item.CreatedUtc == default ? "" : LocalTime(item) + "   ·   ";
            if (!item.Valid) return time + T("Копия повреждена", "Damaged backup");
            var n = item.Profiles.Count;
            var noun = n % 100 is >= 11 and <= 14 ? "профилей" : (n % 10) switch
            {
                1 => "профиль", 2 or 3 or 4 => "профиля", _ => "профилей"
            };
            return time + n + " " + T(noun, n == 1 ? "profile" : "profiles");
        }

        string Reason(SaveBackupInfo item)
        {
            if (item.Valid && item.Id == interrupted?.BackupId)
                return T("До прерванного восстановления", "Before the interrupted restore");
            var reason = item.Reason switch
            {
                "install" => T("Перед установкой", "Before installation"),
                "upgrade" => T("Перед обновлением", "Before upgrade"),
                "resume" => T("Перед продолжением установки", "Before resuming installation"),
                "enable" => T("Перед включением", "Before enabling"),
                "recover" => T("Перед откатом установки", "Before rolling back installation"),
                "disable" => T("Перед отключением", "Before disabling"),
                "remove" => T("Перед удалением", "Before removal"),
                "restore" => T("Перед восстановлением", "Before restore"),
                "manual" => T("Ручная копия", "Manual backup"),
                _ => T("Резервная копия", "Backup")
            };
            return string.IsNullOrWhiteSpace(item.ModName) ? reason : reason + " · " + item.ModName.ReplaceLineEndings(" ");
        }

        void UpdateProfiles()
        {
            var item = history.SelectedIndex < 0 ? null : backups[history.SelectedIndex];
            restore.Enabled = item is { Valid: true, Profiles.Count: > 0 };
            // Recreating the list handle can repeat the selection event for the same backup.
            if (item == selectedBackup) return;
            selectedBackup = item;
            profiles.Items.Clear();
            if (item is { Valid: true, Profiles.Count: > 0 })
            {
                profiles.Items.Add(T("Все профили", "All profiles"));
                foreach (var name in item.Profiles) profiles.Items.Add(name);
                var affected = interrupted?.Profiles is [var nameToRestore] ? profiles.Items.IndexOf(nameToRestore) : -1;
                profiles.SelectedIndex = Math.Max(0, affected);
            }
            profiles.Visible = profiles.Items.Count > 0;
            unavailable.Visible = profiles.Items.Count == 0;
            unavailable.Text = item is { Valid: false }
                ? T("Копия повреждена. Выберите другую.", "This backup is damaged. Choose another one.")
                : item != null ? T("В копии нет профилей.", "No profiles in this backup.") : "";
        }

        string ErrorText(string code) => code switch
        {
            "game-running" => T("Закройте игру и повторите попытку.", "Close the game and try again."),
            "missing" => T("Сохранения или копия не найдены. Проверьте папку сохранений.",
                "Saves or backup not found. Check your save folder."),
            "changed" => T("Файлы изменились. Обновите список и проверьте выбор.",
                "Files have changed. Refresh the list and check your selection."),
            "partial" => T("Восстановление прервалось. Проверьте профили перед запуском игры.",
                "Restore interrupted. Check your profiles before starting the game."),
            "refresh" => T("Изменения сохранены. Обновите список копий.",
                "Changes saved. Refresh the backup list."),
            "damaged" => T("Копия не прошла проверку. Обновите список и выберите другую.",
                "Backup verification failed. Refresh the list and choose another backup."),
            "unsafe" => T("Небезопасный путь. Проверьте папки сохранений и копий.",
                "Unsafe path. Check the save and backup folders."),
            "busy" => T("Идёт другая операция. Дождитесь её завершения.", "Another operation is in progress. Wait for it to finish."),
            _ => T("Не удалось выполнить операцию. Повторите попытку.", "The operation failed. Please try again.")
        };

        async Task RunAsync(string command, string? id = null, string? profile = null)
        {
            if (pending != null || dialog.IsDisposed) return;
            pending = command;
            create.Enabled = restore.Enabled = history.Enabled = profiles.Enabled = false;
            close.Enabled = command == "saves";
            glyph.ShowStatus("loader-circle", Theme.Amber, spinning: true, success: false);
            message.ForeColor = Theme.Muted;
            message.Text = command switch
            {
                "saves" => T("Загружаю список копий…", "Loading backups…"),
                "backup-saves" => T("Создаю копию сохранений…", "Backing up saves…"),
                _ => T("Восстанавливаю сохранения…", "Restoring saves…")
            };

            SaveBackupResult result;
            try
            {
                result = await _installOperationService.RunSaveCommandAsync(gamePath, command, id, profile);
            }
            catch (Exception)
            {
                result = new SaveBackupResult("", "", [], false, "failed");
            }
            if (dialog.IsDisposed) return;

            saves.Text = result.SavePath;
            copies.Text = result.BackupPath;
            backups = result.Backups;
            interrupted = result.InterruptedRestore;
            history.BeginUpdate();
            history.Items.Clear();
            var original = backups.ToList().FindIndex(item => item.Valid && item.Id == interrupted?.BackupId);
            foreach (var item in backups) history.Items.Add(BackupTitle(item) + "\n" + Reason(item));
            if (backups.Count > 0) history.SelectedIndex = Math.Max(0, original);
            history.EndUpdate();
            columns.Visible = backups.Count > 0;
            empty.Visible = backups.Count == 0;
            retry = result.Error != null && backups.Count == 0;
            empty.Text = retry ? T("Список копий недоступен", "Backup list unavailable")
                : T("Для этой папки ещё нет копий.", "No backups for this folder yet.");
            create.Primary = backups.Count == 0;
            create.Name = retry ? "save-backups-retry" : "save-backups-create";
            create.IconName = retry ? "rotate-ccw" : "package";
            SetButtonText(create, retry ? T("Обновить список", "Refresh list") : createText);

            var failed = result.Error != null || interrupted != null;
            message.ForeColor = failed ? Theme.Warning : result.Changed ? Theme.Green : Theme.Muted;
            message.Text = result.Error != null ? ErrorText(result.Error) : command switch
            {
                _ when interrupted != null => T("Восстановление прервано.\nВыберите копию и повторите.",
                    "Restore interrupted.\nChoose a backup and retry."),
                "saves" when backups.Count == 0 => T("Копию можно создать вручную или при установке мода.",
                    "Back up now or when you install a mod."),
                "saves" => T("Выберите копию и профили.", "Choose a backup and profiles."),
                "backup-saves" when result.Changed => T("Копия сохранений создана.", "Saves backed up."),
                "backup-saves" when backups.Count == 0 => T("Нет сохранений для копирования.", "No saves to back up."),
                "backup-saves" => T("Новых сохранений для копирования нет.", "No new saves to back up."),
                _ when result.Changed => T("Сохранения восстановлены.", "Saves restored."),
                _ => T("Выбранные файлы уже совпадают с копией.", "The selected files already match this backup.")
            };
            glyph.ShowStatus(failed ? "triangle-alert" : result.Changed ? "circle-check" : "gamepad-2",
                message.ForeColor, spinning: false, success: !failed && result.Changed);
            pending = null;
            create.Enabled = close.Enabled = history.Enabled = profiles.Enabled = true;
            UpdateProfiles();
            if (backups.Count > 0) history.Focus();
            else create.Focus();
        }

        bool ConfirmRestore(SaveBackupInfo item, string? profile, bool animate)
        {
            var caption = T("Восстановить сохранения?", "Restore saves?");
            using var confirm = CreateStyledDialog(caption, 620, 300, animate);
            confirm.Name = "save-backups-confirm-dialog";
            var scope = profile == null
                ? T($"Все профили из копии ({item.Profiles.Count})", $"All profiles in the backup ({item.Profiles.Count})")
                : T($"Только профиль «{profile}»", $"Only profile “{profile}”");
            var body = T("Восстановление заменит текущий прогресс только в выбранных профилях. Его можно вернуть из резервной копии. MWMM создаст её перед заменой, если нужно.",
                "This will replace your progress only in the selected profiles. You can get your current progress back from a backup. MWMM will create one first if needed.");
            var warning = item.CompatibilityWarning switch
            {
                null => T("Совместимость с модами не проверена. Если профиль не откроется, верните моды, с которыми вы играли.",
                    "Mod compatibility wasn’t checked. If the profile won’t load, use the mods you had when you made this backup."),
                { Length: > 0 } => T("Набор модов отличается. Профиль может не открыться. Верните те же моды и версии, что были при создании копии.",
                    "Your mods have changed. The profile may not load. Use the same mods and versions you had when you made this backup."),
                _ => ""
            };
            if (interrupted != null)
                warning = T("Восстановление прервано. Часть файлов могла измениться. Проверьте копию и выбранные профили.",
                    "The interrupted restore may have changed some files. Check the backup and selected profiles.")
                    + (warning.Length == 0 ? "" : "\n" + warning);
            var textWidth = DeviceWidth(confirm, 56, 56);
            var details = scope + "\n" + T("Копия от ", "Backup from ") + LocalTime(item) + "\n\n" + body;
            var font = Theme.FontForDpi(15, DeviceDpi);
            var height = TextLayout.MeasureWrappedHeight(details, font, textWidth, 8, DeviceDpi);
            var warningHeight = warning.Length == 0 ? 0 : TextLayout.MeasureWrappedHeight(warning, font, textWidth, 8, DeviceDpi);
            var names = string.Join(", ", (item.CompatibilityWarning ?? []).Select(name => name.ReplaceLineEndings(" ")));
            var scrollNames = TextRenderer.MeasureText(names, font, Size.Empty, TextFormatFlags.NoPrefix).Width > textWidth;
            var namesHeight = names.Length == 0 ? 0 : scrollNames ? S(72) : font.Height + S(6);
            var panel = AddDialogCard(confirm, S(16), height + warningHeight + namesHeight + S(80), Theme.Amber);
            var bottom = panel.Bottom + S(16);
            confirm.ClientSize = new Size(confirm.ClientSize.Width, bottom + S(60));
            LabelAt(panel, caption, 36, 16, textWidth, 34, 22, Theme.Text, bold: true, widthInDevicePixels: true);
            LabelAt(panel, details, 36, 58, textWidth, height, 15, Theme.Text,
                widthInDevicePixels: true, heightInDevicePixels: true).Name = "save-backups-confirm-message";
            if (warningHeight > 0)
                LabelAt(panel, warning, 36, S(58) + height, textWidth, warningHeight, 15, Theme.Warning,
                    widthInDevicePixels: true, heightInDevicePixels: true, yInDevicePixels: true).Name = "save-backups-warning";
            var namesTop = S(58) + height + warningHeight;
            if (scrollNames)
            {
                var mods = new DarkLogBox
                {
                    Name = "save-backups-mods", AccessibleName = T("Различия в модах", "Mod differences"),
                    Bounds = new Rectangle(S(36), namesTop, textWidth, namesHeight),
                    Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                    BackColor = Theme.Raised, ForeColor = Theme.Text, Font = font, Text = names
                };
                Theme.BindFontForDpi(mods, 15);
                panel.Controls.Add(mods);
            }
            else if (namesHeight > 0)
                LabelAt(panel, names, 36, namesTop, textWidth, namesHeight, 15, Theme.Text,
                    widthInDevicePixels: true, heightInDevicePixels: true, yInDevicePixels: true).Name = "save-backups-mods";
            var cancel = ButtonAt(confirm, "save-backups-cancel", T("Отмена", "Cancel"), 0, bottom, 132,
                confirm.Close, centerText: true, rightAligned: true, rightMargin: 222, yInDevicePixels: true);
            var accepted = false;
            ButtonAt(confirm, "save-backups-confirm", T("Восстановить", "Restore"), 0, bottom, 192,
                () => { accepted = true; confirm.Close(); }, primary: true, icon: "rotate-ccw",
                rightAligned: true, rightMargin: 20, yInDevicePixels: true);
            confirm.CancelButton = cancel;
            confirm.ActiveControl = cancel;
            confirm.ShowDialog(dialog);
            return accepted;
        }

        history.SelectedIndexChanged += (_, _) =>
        {
            if (pending == null) UpdateProfiles();
        };
        create.Click += async (_, _) => await RunAsync(retry ? "saves" : "backup-saves");
        restore.Click += (_, args) =>
        {
            if (pending != null || selectedBackup is not { Valid: true } item || profiles.SelectedIndex < 0) return;
            var profile = profiles.SelectedIndex == 0 ? null : item.Profiles[profiles.SelectedIndex - 1];
            dialog.BeginInvoke(async () =>
            {
                if (pending != null || dialog.IsDisposed || !dialog.Enabled) return;
                if (ConfirmRestore(item, profile, args is MouseEventArgs))
                    await RunAsync("restore-saves", item.Id, profile);
            });
        };
        dialog.AcceptButton = restore;
        dialog.CancelButton = close;
        dialog.FormClosing += (_, args) =>
        {
            if (pending is "backup-saves" or "restore-saves") args.Cancel = true;
        };
        dialog.Shown += async (_, _) => await RunAsync("saves");
        dialog.ShowDialog(this);
        if (previousFocus is { CanSelect: true }) previousFocus.Focus();
    }
}
