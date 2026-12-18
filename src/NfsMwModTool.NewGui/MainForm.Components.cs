using System.Diagnostics;

namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private void ShowComponents(bool animateOpening, ToolPackage[] required)
    {
        var forMod = required.Length != 0;
        var tools = forMod ? required : ToolPackage.All;
        var previousFocus = _page is null ? null : FindFocusedControl(_page);
        var title = T("Программы для модов", "Mod tools");
        using var dialog = CreateStyledDialog(title, 660, 202 + tools.Length * 90, animateOpening);
        dialog.Name = "component-setup";
        int S(int value) => ScaleLayoutValue(value, DeviceDpi);
        var scroll = new NonFocusablePanel
        {
            AutoScroll = true, BackColor = Theme.Bg,
            Bounds = new Rectangle(DpiPoint(20, 12),
                new Size(DeviceWidth(dialog, 20, 20), dialog.ClientSize.Height - S(86)))
        };
        var contentHeight = S(116 + tools.Length * 90);
        var content = new NonFocusablePanel
        {
            BackColor = Theme.Bg,
            Size = new Size(contentHeight > scroll.Height ? PageContentWidth(scroll) : scroll.Width, contentHeight)
        };
        dialog.Controls.Add(scroll);
        scroll.Controls.Add(content);
        LabelAt(content, forMod ? T("Подготовка к установке", "Preparing your mod") : title,
            0, 0, content.Width, 38, 25, Theme.Text, bold: true, widthInDevicePixels: true);
        var message = LabelAt(content, "", 0, 43, content.Width, 56, 14, Theme.Muted, widthInDevicePixels: true);
        message.Name = "components-message";
        var footerTop = dialog.ClientSize.Height - S(60);
        var done = ButtonAt(dialog, "components-done", T("Готово", "Done"), 0, footerTop, 132,
            null, centerText: true, rightAligned: true, rightMargin: 20, yInDevicePixels: true);
        var start = ButtonAt(dialog, "components-setup", "", 0, footerTop, 225, null,
            primary: true, icon: "download", rightAligned: true, rightMargin: 164, yInDevicePixels: true);
        var browser = ButtonAt(dialog, "components-browser", T("Через браузер", "Use browser"),
            20, footerTop, 156, null, centerText: true, yInDevicePixels: true);
        var rows = new Dictionary<ToolPackage, (StatusGlyph Glyph, Label State, Panel Bar, ActionButton Options)>();
        ComponentStatus? status = null;
        ToolPackage? current = null;
        ToolPackage? failed = null;
        CancellationTokenSource? active = null;
        var imported = false;
        var completed = false;
        var committing = false;
        var waiting = false;
        var percent = 0;
        var checking = true;
        var incompletePackage = false;
        for (var i = 0; i < tools.Length; i++) AddRow(tools[i], 104 + i * 90);

        void AddRow(ToolPackage tool, int top)
        {
            var card = new Card
            {
                Name = tool.Kind + "-card", Location = DpiPoint(0, top),
                Size = new Size(content.Width, S(80)), DpiScaledLayout = true
            };
            content.Controls.Add(card);
            var glyph = Glyph(card, "loader-circle", 12, 18);
            var nameWidth = DeviceWidth(card, 65, 257);
            LabelAt(card, tool.Name, 65, 14, nameWidth, 26, 17, Theme.Text, bold: true, widthInDevicePixels: true);
            var mb = (tool.Length / 1_000_000d).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            LabelAt(card, $"{tool.Source}  ·  " + T(mb.Replace('.', ',') + " МБ", mb + " MB"),
                65, 44, nameWidth, 23, 13, Theme.Muted, widthInDevicePixels: true);
            var state = LabelAt(card, "", card.Width - S(254), 19, 182, 40, 14, Theme.Muted, xInDevicePixels: true);
            state.Name = tool.Kind + "-status";
            state.TextAlign = ContentAlignment.MiddleRight;
            var bar = new NonFocusablePanel { BackColor = Theme.PrimaryFill, Visible = false };
            card.Controls.Add(bar);
            var options = ButtonAt(card, tool.Kind + "-download-options", "", 0, 19, 42, null,
                icon: "ellipsis", rightAligned: true, rightMargin: 16);
            options.AccessibleName = T($"Действия с {tool.Name}", $"Actions for {tool.Name}");
            var menu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                Font = Theme.FontForDpi(14, DeviceDpi),
                ForeColor = Theme.Text,
                Renderer = new ToolStripProfessionalRenderer(new ComponentMenuColors()) { RoundedEdges = false }
            };
            menu.Items.Add(T("Скачать и настроить", "Download and set up"), null,
                async (_, _) => await SetupAsync([tool], replace: true)).Name = tool.Kind + "-download";
            menu.Items.Add(T("Выбрать архив…", "Select archive…"), null,
                async (_, _) => await SelectArchiveAsync(tool)).Name = tool.Kind + "-archive";
            menu.Items.Add(T("Скачать в браузере", "Download in browser"), null,
                async (_, _) => await SetupAsync([tool], fromBrowser: true, replace: true));
            menu.Items.Add(T("Открыть страницу автора", "Open author’s page"), null, (_, _) => OpenPage(tool.AuthorUrl))
                .Name = "open-component-author";
            options.ContextMenuStrip = menu;
            options.Disposed += (_, _) => menu.Dispose();
            options.Click += (_, _) => menu.Show(options, new Point(options.Width, options.Height), ToolStripDropDownDirection.BelowLeft);
            rows.Add(tool, (glyph, state, bar, options));
        }

        bool OpenPage(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
                return true;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                message.Text = T("Не удалось открыть браузер. Выберите архив в меню «…».",
                    "Could not open your browser. Choose an archive from the … menu.");
                return false;
            }
        }

        ToolPackage[] Missing() => tools.Where(tool => status is null || !tool.Ready(status)).ToArray();

        void RefreshRows()
        {
            if (dialog.IsDisposed) return;
            var busy = active != null || checking;
            var missing = Missing();
            foreach (var (tool, row) in rows)
            {
                var running = current == tool;
                var ready = status != null && tool.Ready(status);
                row.Options.Enabled = !busy && !incompletePackage;
                var progress = running && !committing && !waiting;
                row.Bar.Visible = progress && percent > 0;
                if (progress)
                    row.Bar.SetBounds(S(12), S(76), (content.Width - S(24)) * percent / 100, S(3));
                var (text, icon, ink) = running || checking
                    ? (checking ? T("Проверяю…", "Checking…")
                        : committing ? T("Подключаю…", "Setting up…")
                        : waiting ? T("Жду архив…", "Waiting for file…")
                        : T($"Скачиваю · {percent}%", $"Downloading · {percent}%"), "loader-circle", Theme.Amber)
                    : incompletePackage ? (T("Не проверено", "Not checked"), "triangle-alert", Theme.Warning)
                    : ready ? (T("Подключено", "Ready"), "circle-check", Theme.Green)
                    : failed == tool ? (T("Нужна проверка", "Setup failed"), "triangle-alert", Theme.Warning)
                    : (busy ? T("В очереди", "Queued") : T("Не подключено", "Not set up"), "package", Theme.Muted);
                row.State.Text = text;
                row.State.ForeColor = ink;
                row.Glyph.ShowStatus(icon, ink, running || checking, success: false);
            }

            start.Visible = !busy && (missing.Length > 0 || failed != null);
            SetButtonText(start, status == null ? T("Проверить снова", "Check again")
                : failed != null ? T("Повторить", "Retry")
                : missing.Length == 2 ? T("Скачать обе", "Download both") : T("Скачать и настроить", "Download and set up"));
            start.IconName = failed == null && status != null ? "download" : "rotate-ccw";
            browser.Visible = !busy && failed != null && browser.Right + S(6) < start.Left;
            done.Primary = !busy && status != null && missing.Length == 0 && failed == null;
            done.Enabled = !committing && active?.IsCancellationRequested != true;
            SetButtonText(done, busy ? T("Отмена", "Cancel") : done.Primary ? T("Готово", "Done") : T("Закрыть", "Close"));
        }

        void StopOrClose()
        {
            if (active == null) dialog.Close();
            else if (!committing)
            {
                active.Cancel();
                RefreshRows();
            }
        }

        async Task SelectArchiveAsync(ToolPackage tool)
        {
            if (active != null || dialog.IsDisposed) return;
            using var picker = new OpenFileDialog
            {
                Title = T($"Выберите архив {tool.Name}", $"Select the {tool.Name} archive"),
                Filter = T("Архивы (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar", "Archives (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar"),
                CheckFileExists = true
            };
            if (picker.ShowDialog(dialog) == DialogResult.OK)
                await SetupAsync([tool], replace: true, archive: picker.FileName);
        }

        bool PackageReady()
        {
            var missing = CliLocator.MissingPackageFile;
            incompletePackage = missing != null;
            if (missing == null) return true;
            status = null;
            failed = null;
            message.ForeColor = Theme.Warning;
            message.Text = CliLocator.RepairMessage(missing, _english);
            return false;
        }

        async Task SetupAsync(ToolPackage[] requested, bool fromBrowser = false, bool replace = false, string? archive = null)
        {
            if (active != null || dialog.IsDisposed) return;
            using var operation = new CancellationTokenSource();
            active = operation;
            failed = null;
            message.ForeColor = Theme.Muted;
            message.AccessibleDescription = null;
            checking = status == null;
            message.Text = T("Проверяю, что уже установлено…", "Checking which tools are ready…");
            RefreshRows();
            try
            {
                if (!PackageReady()) return;
                if (checking) status = await _analysisService.GetComponentsAsync(_gamePath, cancellationToken: operation.Token);
                checking = false;
                foreach (var tool in requested)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (!replace && tool.Ready(status!)) continue;
                    if (!PackageReady()) return;
                    current = tool;
                    waiting = fromBrowser;
                    percent = 0;
                    message.Text = archive != null ? T("Распаковываю выбранный архив…", "Unpacking the selected archive…")
                        : T("Менеджер сам скачает и распакует программы. Файлы игры останутся без изменений.",
                        "The manager will download and unpack the tools. Your game files will stay unchanged.");
                    RefreshRows();
                    string? temporary = null;
                    try
                    {
                        var path = archive;
                        if (path == null)
                        {
                            byte[] data;
                            if (fromBrowser)
                            {
                                if (!OpenPage(tool.DownloadUrl)) { failed = tool; return; }
                                message.Text = T("Сохраните архив в «Загрузки». Мы найдём его автоматически. Для другой папки нажмите «Отмена», затем «…».",
                                    "Save the file in Downloads. We’ll find it automatically. For another folder, choose Cancel, then …");
                                data = await ToolDownloads.WaitForBrowserAsync(tool, operation.Token);
                            }
                            else
                            {
                                var progress = new Progress<int>(value =>
                                {
                                    if (active != operation || current != tool || committing || dialog.IsDisposed) return;
                                    percent = value;
                                    RefreshRows();
                                });
                                data = await ToolDownloads.FetchAsync(tool, progress, operation.Token);
                            }
                            temporary = Path.Combine(Path.GetTempPath(), $"MWMM-{Guid.NewGuid():N}{Path.GetExtension(tool.FileName)}");
                            await File.WriteAllBytesAsync(temporary, data, operation.Token);
                            path = temporary;
                        }

                        operation.Token.ThrowIfCancellationRequested();
                        committing = true;
                        RefreshRows();
                        // The importer gets an immutable, rechecked archive for the entire extraction.
                        await using var verified = temporary == null ? null : File.OpenRead(temporary);
                        if (verified != null && !await ToolDownloads.MatchesAsync(verified, tool, operation.Token))
                            throw new InvalidDataException("Archive changed before extraction.");
                        if (!PackageReady()) return;
                        status = await _analysisService.GetComponentsAsync(_gamePath, tool.Kind, path);
                        if (!tool.Ready(status)) throw new InvalidOperationException("Component was not activated.");
                        imported = true;
                        current = null;
                    }
                    finally
                    {
                        committing = waiting = false;
                        if (temporary != null)
                        {
                            try { File.Delete(temporary); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex); }
                        }
                    }
                }
                if (forMod && Missing().Length == 0)
                {
                    completed = true;
                    dialog.Close();
                    return;
                }
                message.Text = Missing().Length == 0
                    ? T("Всё готово. Эти программы можно использовать для других модов.",
                        "All set. These tools are ready for other mods too.")
                    : T("Скачайте нужные программы сейчас или вернитесь к ним при установке мода. Уже есть архив? Нажмите «…».",
                        "Download the tools now or when a mod needs them. Already have an archive? Choose …");
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                message.Text = T("Загрузка отменена. Уже подключённые программы сохранены.",
                    "Download cancelled. Tools already set up are still available.");
            }
            catch (Exception error)
            {
                if (!PackageReady()) return;
                failed = current;
                message.ForeColor = Theme.Warning;
                message.AccessibleDescription = error.GetType().Name;
                message.Text = failed == null
                    ? T("Не удалось проверить программы. Повторите проверку.", "Could not check tools. Try again.")
                    : error is InvalidDataException
                        ? T($"Архив {failed.Name} не прошёл проверку. Скачайте его заново с сайта автора.",
                            $"{failed.Name} failed verification. Download a fresh copy from the author.")
                        : T($"Не удалось подключить {failed.Name}. Повторите попытку или выберите скачанный архив в меню «…».",
                            $"Could not set up {failed.Name}. Retry or select a downloaded archive from the … menu.");
            }
            finally
            {
                active = null;
                current = null;
                checking = false;
                RefreshRows();
            }
        }

        done.Click += (_, _) => StopOrClose();
        start.Click += async (_, _) =>
        {
            if (status == null) await SetupAsync([]);
            else if (failed != null && !forMod) await SetupAsync([failed], replace: true);
            else await SetupAsync(Missing());
        };
        browser.Click += async (_, _) =>
        {
            if (failed is { } tool) await SetupAsync([tool], fromBrowser: true, replace: true);
        };
        message.Text = T("Проверяю, что уже установлено…", "Checking which tools are ready…");
        RefreshRows();
        dialog.CancelButton = done;
        dialog.FormClosing += (_, args) =>
        {
            if (active == null || completed) return;
            args.Cancel = true;
            StopOrClose();
        };
        dialog.Shown += async (_, _) => await SetupAsync(required);
        dialog.ShowDialog(this);
        if ((completed || imported) && !IsDisposed && !Disposing) RequestReadOnlyAnalysis();
        if (previousFocus is { CanSelect: true }) previousFocus.Focus();
    }

    private sealed class ComponentMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Raised;
        public override Color MenuBorder => Theme.Line;
        public override Color MenuItemSelected => Theme.Selected;
        public override Color MenuItemBorder => Theme.Selected;
    }

    private static void SetButtonText(ActionButton button, string text)
    {
        button.Text = button.AccessibleName = text;
        button.Invalidate();
    }
}
