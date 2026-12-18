using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private const int ChangePreviewWidth = 440;

    private void ShowChangePreview(ReadOnlyAnalysisResult? analysis, string log)
    {
        var origin = FindFocusedControl(this);
        var originName = origin?.Name;
        // Capture only our own client controls, before the modal dialog disables them.
        using var backdrop = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(backdrop)) graphics.Clear(BackColor);
        foreach (var child in Controls.Cast<Control>().Reverse())
            if (child.Visible && child.Width > 0 && child.Height > 0)
                child.DrawToBitmap(backdrop, child.Bounds);
        using (var graphics = Graphics.FromImage(backdrop))
        using (var shade = new SolidBrush(Color.FromArgb(117, 6, 9, 13)))
        {
            graphics.FillRectangle(shade, ClientRectangle);
            var edge = ClientSize.Width - ScaleLayoutValue(ChangePreviewWidth, DeviceDpi);
            var depth = ScaleLayoutValue(64, DeviceDpi);
            var shadow = new Rectangle(edge - depth, 0, depth, ClientSize.Height);
            using var fade = new LinearGradientBrush(shadow,
                Color.FromArgb(0, 8, 10, 16), Color.FromArgb(28, 8, 10, 16), 0f);
            graphics.FillRectangle(fade, shadow);
        }

        using var dialog = new DarkDialog
        {
            Name = "change-preview",
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Bounds = RectangleToScreen(ClientRectangle),
            BackgroundImage = backdrop,
            BackgroundImageLayout = ImageLayout.Stretch,
            BackColor = Theme.Bg,
            AnimateOpening = _pointerAction && !Motion.Reduced
        };
        BuildChangePreview(dialog, analysis, log);
        dialog.ShowDialog(this);
        if (origin is { CanFocus: true }) origin.Focus();
        else if (!string.IsNullOrEmpty(originName)) _page?.Controls.Find(originName, true).FirstOrDefault()?.Focus();
    }

    private void BuildChangePreview(DarkDialog dialog, ReadOnlyAnalysisResult? analysis, string log)
    {
        var sheet = new NonFocusablePanel { Name = "change-preview-panel", BackColor = Theme.Surface };
        dialog.Controls.Add(sheet);
        sheet.Paint += (_, e) =>
        {
            using var edge = new Pen(Theme.Line);
            e.Graphics.DrawLine(edge, 0, 0, 0, sheet.Height);
        };
        dialog.Text = T("Что изменится", "What will change");
        var title = LabelAt(sheet, dialog.Text, 0, 0, 1, size: 23, bold: true);
        var close = ButtonAt(sheet, "change-preview-close", "", 0, 0, 38, dialog.Close, icon: "x");
        close.AccessibleName = T("Закрыть", "Close");
        close.NavigationItem = true;
        var scroll = new NonFocusablePanel { Name = "change-preview-body", AutoScroll = true, BackColor = Theme.Surface };
        var content = new NonFocusablePanel { BackColor = Theme.Surface };
        sheet.Controls.Add(scroll);
        scroll.Controls.Add(content);
        var rows = new List<(Panel Line, Label Heading, Label Body)>();
        foreach (var section in ChangePreviewSections(analysis))
        {
            var line = new NonFocusablePanel { BackColor = Theme.Line };
            content.Controls.Add(line);
            var heading = LabelAt(content, section.Heading, 0, 0, 1, size: 16, color: section.Ink, bold: true);
            var body = LabelAt(content, section.Body, 0, 0, 1, color: Theme.Muted);
            rows.Add((line, heading, body));
        }
        var details = ButtonAt(sheet, "change-preview-details", T("Технические подробности", "Technical details"),
            0, 0, 1, ShowLog, centerText: true);
        var done = ButtonAt(sheet, "change-preview-done", T("Понятно", "Got it"),
            0, 0, 1, dialog.Close, primary: true, centerText: true);
        dialog.CancelButton = close;
        dialog.ActiveControl = done;
        dialog.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && e.X < sheet.Left) dialog.Close(); };

        void ShowLog()
        {
            using var report = CreateStyledDialog(T("Подробности проверки", "Analysis details"), 760, 490);
            int S(int value) => ScaleLayoutValue(value, DeviceDpi);
            var footerY = report.ClientSize.Height - S(58);
            AddDetailsLogCard(report, S(16), footerY - S(28),
                T("Результат анализа", "Analysis result"), "analysis-details-log", log);
            AddDetailsFooter(report, footerY, log, "copy-analysis-details", "close-analysis-details");
            report.ShowDialog(dialog);
        }

        var timer = new System.Windows.Forms.Timer { Interval = 15 };
        var clock = new Stopwatch();
        void LayoutSheet()
        {
            timer.Stop();
            var dpi = dialog.IsHandleCreated ? dialog.DeviceDpi : DeviceDpi;
            int S(int value) => ScaleLayoutValue(value, dpi);
            var width = Math.Min(dialog.ClientSize.Width, S(ChangePreviewWidth));
            var inset = S(32);
            var inner = Math.Max(1, width - 2 * inset);
            sheet.SetBounds(dialog.ClientSize.Width - width, 0, width, dialog.ClientSize.Height);
            title.SetBounds(inset, S(26), inner - S(46), S(40));
            close.SetBounds(width - inset - S(38), S(27), S(38), S(38));
            done.SetBounds(inset, sheet.Height - S(70), inner, S(44));
            details.SetBounds(inset, done.Top - S(50), inner, S(40));
            scroll.SetBounds(1, S(86), width - 1, Math.Max(1, details.Top - S(102)));
            scroll.AutoScrollPosition = Point.Empty;
            content.SuspendLayout();
            content.SetBounds(inset - 1, 0, inner, 1);
            var available = new Size(inner, 0);
            var top = 0;
            foreach (var (line, heading, body) in rows)
            {
                line.SetBounds(0, top, inner, 1);
                heading.SetBounds(0, top + S(18), inner, heading.GetPreferredSize(available).Height + S(2));
                body.SetBounds(0, heading.Bottom + S(6), inner, body.GetPreferredSize(available).Height + S(2));
                top = body.Bottom + S(18);
            }
            content.Height = top;
            content.ResumeLayout(true);
        }

        LayoutSheet();
        dialog.ClientSizeChanged += (_, _) => LayoutSheet();
        dialog.DpiChanged += (_, _) => dialog.BeginInvoke(LayoutSheet);
        dialog.Load += (_, _) =>
        {
            LayoutSheet();
            if (dialog.AnimateOpening && !Motion.Reduced) sheet.Left += ScaleLayoutValue(36, dialog.DeviceDpi);
        };
        dialog.Shown += (_, _) =>
        {
            if (sheet.Right <= dialog.ClientSize.Width) return;
            clock.Restart();
            timer.Start();
        };
        timer.Tick += (_, _) =>
        {
            var t = Motion.Reduced ? 1 : Math.Min(1, clock.Elapsed.TotalMilliseconds / 200);
            var offset = ScaleLayoutValue(36, dialog.DeviceDpi) * (1 - Motion.Ease(t));
            sheet.Left = dialog.ClientSize.Width - sheet.Width + (int)Math.Round(offset);
            if (t >= 1) timer.Stop();
        };
        dialog.Disposed += (_, _) => timer.Dispose();
        foreach (var button in new[] { close, details, done })
            button.PreviewKeyDown += (_, e) =>
            {
                if (timer.Enabled) { timer.Stop(); sheet.Left = dialog.ClientSize.Width - sheet.Width; }
                if (e.KeyCode is Keys.Up or Keys.Down) e.IsInputKey = true;
            };
        dialog.KeyPreview = true;
        dialog.KeyDown += (_, e) =>
        {
            var y = -scroll.AutoScrollPosition.Y;
            int? target = e.KeyCode switch
            {
                Keys.Down => y + ScaleLayoutValue(32, dialog.DeviceDpi),
                Keys.Up => y - ScaleLayoutValue(32, dialog.DeviceDpi),
                Keys.PageDown => y + scroll.ClientSize.Height,
                Keys.PageUp => y - scroll.ClientSize.Height,
                Keys.Home => 0,
                Keys.End => content.Height,
                _ => null
            };
            if (target is null) return;
            scroll.AutoScrollPosition = new Point(0, Math.Max(0, target.Value));
            e.SuppressKeyPress = true;
        };
    }

    private IEnumerable<(string Heading, string Body, Color Ink)> ChangePreviewSections(ReadOnlyAnalysisResult? analysis)
    {
        if (analysis is null)
        {
            yield return (T("Не удалось проверить мод", "Could not check this mod"),
                T("Проверьте выбранную папку или архив и повторите попытку. Файлы игры не изменились.",
                    "Check the selected folder or archive and try again. No game files have changed."), Theme.Red);
            yield break;
        }

        string ListPreview(IReadOnlyList<string> lines, int limit, bool messages = false)
        {
            var preview = lines.Take(limit);
            if (messages) preview = preview.Select(DisplayBackendMessage);
            if (lines.Count > limit)
                preview = preview.Append(T($"Показано {limit} из {lines.Count}. См. технические подробности.",
                    $"Showing {limit} of {lines.Count}. See technical details."));
            return string.Join(Environment.NewLine, preview);
        }

        if (analysis.Blocked)
            yield return (T("Установка недоступна", "Installation blocked"),
                analysis.Conflicts.Count > 0 && analysis.Conflicts.All(IsReplacementConflict)
                    ? T("Сверьте файлы ниже. Если нужны версии из мода, разрешите замену с резервной копией на главной.",
                        "Review the files below. To use the mod's versions, allow replacement with a backup on Home.")
                    : GetAnalysisBlockedSummary(analysis), Theme.Amber);
        if (analysis.Conflicts.Count > 0)
            yield return (T($"Конфликты · {analysis.Conflicts.Count}", $"Conflicts · {analysis.Conflicts.Count}"),
                ListPreview(analysis.Conflicts, 3, messages: true), Theme.Red);
        if (analysis.RequiresExplicitUpgrade && !analysis.Blocked)
            yield return (T("Обновление мода", "Mod update"),
                T("Сначала менеджер удалит предыдущую версию мода.", "The manager will remove the previous version first."), Theme.Text);
        if (analysis.Replacements.Count > 0)
            yield return (T($"Замена с резервной копией · {analysis.Replacements.Count}", $"Replace with backup · {analysis.Replacements.Count}"),
                ListPreview(analysis.Replacements, 6), Theme.Text);
        if (analysis.NewFileCount > 0)
            yield return (T($"Новые файлы · {analysis.NewFileCount}", $"New files · {analysis.NewFileCount}"),
                analysis.NewFiles.Count > 0 ? ListPreview(analysis.NewFiles, 6) :
                T("При установке менеджер добавит эти файлы в папку игры.",
                    "These files will be added to the game folder during installation."), Theme.Text);
        if (analysis.LoaderChoiceAvailable)
            yield return (T("Загрузчик модов", "Mod loader"), analysis.ReplaceLoader
                ? T("Заменим dinput8.dll с резервной копией.", "Back up and replace dinput8.dll.")
                : T("Оставим текущий dinput8.dll.", "Keep your current dinput8.dll."), analysis.ReplaceLoader ? Theme.Amber : Theme.Text);
        var kept = analysis.PlannedFileCount - analysis.NewFileCount - analysis.Replacements.Count
            - (analysis.LoaderChoiceAvailable ? 1 : 0);
        if (!analysis.Blocked && kept > 0)
            yield return (T($"Уже в игре · {kept}", $"Already in the game · {kept}"),
                T("Менеджер пропустит эти файлы.", "The manager will skip these files."), Theme.Text);
        var backup = analysis.PlannedDatabaseFileCount;
        if (backup > 0 || analysis.BinaryScriptCount + analysis.VltScriptCount > 0)
        {
            var heading = backup > 0
                ? T($"Файлы данных для резервной копии · {backup}", $"Game data files to back up · {backup}")
                : T("Данные игры", "Game data");
            var description = backup > 0
                ? T("Перед запуском скриптов менеджер сохранит копии файлов игры, которые могут измениться.",
                    "The manager will back up game files that may change before running the mod's scripts.")
                : T("Скрипты мода могут изменить данные игры.", "The mod's scripts may change game data.");
            if (analysis.QuestionCount > 0)
                description += " " + T("Изменения зависят от выбранных параметров.", "Changes depend on the options you choose.");
            yield return (heading, description, Theme.Text);
        }
        if (analysis.RegisteredCarName.Length > 0 && !analysis.Blocked)
            yield return (analysis.RegisteredCarName, T("Добавим машину, её название и эмблемы. Условия открытия в карьере задаёт автор мода.",
                "Adds the car, its name and logos. The mod author sets when it unlocks in Career."), Theme.Text);
        if (analysis.Replacements.Contains(@"scripts\TexWizard.json", StringComparer.OrdinalIgnoreCase))
            yield return ("TexWizard", T("Добавим текстуры SunSet, сохранив подключённые наборы.",
                "SunSet textures will be added alongside your current packs."), Theme.Muted);
        if (_showWarnings && analysis.Warnings.Count > 0)
            yield return (T($"Предупреждения · {analysis.Warnings.Count}", $"Warnings · {analysis.Warnings.Count}"),
                ListPreview(analysis.Warnings, 2, messages: true), Theme.Amber);
        if (analysis.Blocked) yield break;
        var undo = T("Откройте «Моды» → «Мои моды» и нажмите «Удалить» у этого мода.",
            "Open Mods → My mods and choose Remove next to this mod.");
        if (analysis.Replacements.Count > 0 || backup > 0)
            undo += " " + T("Менеджер восстановит изменённые файлы из резервной копии.",
                "The manager will restore changed files from backup.");
        else if (analysis.NewFileCount > 0)
            undo += " " + T("Менеджер уберёт добавленные файлы.", "The manager will remove the added files.");
        yield return (T("Как вернуть файлы", "How to undo changes"), undo, Theme.Text);
    }
}
