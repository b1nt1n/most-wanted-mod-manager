namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private string? _highlightTransaction;
    private readonly Dictionary<ManagedModsView, (string? TransactionPath, double Offset, int Pixels)> _modsPositions = [];
    private readonly Dictionary<ManagedModsView, (string Path, string Action)> _modsFocus = [];
    private int _recommendedScroll;
    private ManagedModsView _lastListView = ManagedModsView.Managed;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && _currentPage == "mods" && _modsView == ManagedModsView.Recommended
            && !_managerOperationRunning)
        {
            SelectModsView(_lastListView);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private const string HudAdapterPlugin = "NFSMWHUDAdapter.asi";
    private const string WidescreenPlugin = "NFSMostWanted.WidescreenFix.asi";

    internal static bool HasHudConflictOnEnable(ModManagerEntry entry)
    {
        var saved = Path.Combine(entry.TransactionPath, "after");
        var addsAdapter = HasGamePlugin(saved, HudAdapterPlugin);
        var addsWidescreen = HasGamePlugin(saved, WidescreenPlugin);
        return addsAdapter && (addsWidescreen || HasGamePlugin(entry.GamePath, WidescreenPlugin))
            || addsWidescreen && HasGamePlugin(entry.GamePath, HudAdapterPlugin);
    }

    private string CarSaveWarning(string command, ModManagerEntry entry, bool forgetBackups)
    {
        if (command is not ("disable" or "remove" or "rollback")
            || entry.RestorableFiles == 0 || !InstallOperationService.HasCarFiles(entry)) return "";

        var advice = command == "disable"
            ? T("Снова включите мод.", "Enable the mod again.")
            : forgetBackups || !entry.HasMetadata
                ? T("Установите ту же версию мода.", "Reinstall the same version of the mod.")
                : T("Верните мод из «Истории».", "Restore the mod from History.");
        return T("\n\nБез этой машины игра может назвать профиль повреждённым. Не перезаписывайте его, чтобы не потерять прогресс. ",
            "\n\nWithout this car, the game may report your profile as damaged. Don’t overwrite it or you could lose your progress. ") + advice;
    }

    private void UpdateModsPage()
    {
        if (IsDisposed || Disposing || _currentPage != "mods") return;
        if (_page?.Tag is Action update)
        {
            _page.Controls.OfType<TransitionLayer>().FirstOrDefault()?.Dispose();
            update();
        }
        else RenderPage(animate: false);
    }

    private void BuildModsPage()
    {
        var folderAtCreation = _gamePath;
        var gameFolder = Path.GetFileName(Path.TrimEndingDirectorySeparator(_gamePath));
        var hasSelectedFolder = !string.IsNullOrWhiteSpace(_gamePath);
        var gameCaption = !hasSelectedFolder ? T("Выберите игру, чтобы открыть её моды.", "Choose a game to see its mods.")
            : string.IsNullOrEmpty(gameFolder) ? _gamePath : gameFolder;
        var modsTitle = T("Моды", "Mods");
        var catalogTitle = T("Рекомендуемые", "Recommended");
        var backLabel = T("Назад к модам", "Back to mods");
        var (title, subtitle, tip) = Header(modsTitle, gameCaption, hasSelectedFolder ? _gamePath : null);
        var page = _page!;
        var dpi = DeviceDpi;
        int S(int value) => ScaleLayoutValue(value, dpi);
        var pageWidth = PageContentWidth(page);
        var buttonFont = Theme.FontForDpi(14, dpi);
        var catalogWidth = Math.Max(TextRenderer.MeasureText(catalogTitle, buttonFont).Width,
            TextRenderer.MeasureText(backLabel, buttonFont).Width) + S(68);
        var catalog = ButtonAt(page, "mods-recommended", catalogTitle, pageWidth - catalogWidth, 1, catalogWidth,
            () => SelectModsView(_modsView == ManagedModsView.Recommended ? _lastListView : ManagedModsView.Recommended),
            icon: "star", xInDevicePixels: true, widthInDevicePixels: true);
        var smallHeader = pageWidth < S(690);
        ActionButton HeaderAction(string id, string caption, string icon, int right, Action click)
        {
            var width = smallHeader ? S(42) : TextRenderer.MeasureText(caption, buttonFont).Width + S(64);
            var button = ButtonAt(page, id, smallHeader ? "" : caption, right - width, 1, width,
                click, icon: icon, xInDevicePixels: true, widthInDevicePixels: true);
            button.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            button.AccessibleName = caption;
            tip.SetToolTip(button, caption);
            return button;
        }
        var refresh = HeaderAction("mods-refresh", T("Обновить", "Refresh"), "rotate-ccw",
            catalog.Left - S(8), () => _ = RefreshManagedModsAsync());
        var actionDetails = HeaderAction("mods-last-action-details", T("Отчёт", "Report"), "info",
            refresh.Left - S(8), ShowManagedActionDetails);
        tip.SetToolTip(actionDetails, T("Отчёт о последнем действии", "Last action report"));
        title.Width = Math.Max(1, actionDetails.Left - S(12));
        bool MatchesGame() => hasSelectedFolder && string.Equals(_modsLoadedForGamePath,
            NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase);
        var tabs = new[]
        {
            ("managed", T("Мои моды", "My mods"), ManagedModsView.Managed),
            ("recovery", T("Восстановление", "Recovery"), ManagedModsView.Recovery),
            ("history", T("История", "History"), ManagedModsView.History)
        };
        // Reserve space for three digits even before the inventory arrives.
        var widths = tabs.Select(t => TextRenderer.MeasureText(t.Item2 + " · 888", buttonFont).Width + S(30)).ToArray();
        const int toolbarHeight = 48;
        var toolbar = new NonFocusablePanel
        {
            Name = "mods-filters", BackColor = Theme.Bg,
            Bounds = new Rectangle(0, S(86), pageWidth, S(toolbarHeight))
        };
        page.Controls.Add(toolbar);
        var filters = new List<(ActionButton Button, string Label, ManagedModsView View)>();
        var x = 0;
        var fit = Math.Min(1d, (double)pageWidth / widths.Sum());
        for (var i = 0; i < tabs.Length; i++)
        {
            var (id, caption, view) = tabs[i];
            var width = (int)(widths[i] * fit);
            var button = ButtonAt(toolbar, "mods-filter-" + id, caption, x, 0,
                width, () => SelectModsView(view), centerText: true, xInDevicePixels: true, widthInDevicePixels: true);
            button.TabItem = true;
            button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            filters.Add((button, caption, view));
            x += width;
        }
        toolbar.Controls.Add(new NonFocusablePanel
        {
            BackColor = Theme.Line, Bounds = new Rectangle(0, S(44), pageWidth, S(1))
        });
        var marker = new TabMarker();
        toolbar.Controls.Add(marker);
        marker.BringToFront();
        var other = new NonFocusablePanel
        {
            Name = "mods-additional-content", BackColor = Theme.Bg, AutoScroll = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        page.Controls.Add(other);

        void ShowOtherContent(bool recommended)
        {
            var width = PageContentWidth(other.Width, dpi);
            other.SuspendLayout();
            try
            {
                other.AutoScrollPosition = Point.Empty;
                foreach (var child in other.Controls.Cast<Control>().ToArray()) child.Dispose();
                if (recommended)
                    BuildRecommendedMods(other, width, hasSelectedFolder && File.Exists(Path.Combine(_gamePath, "speed.exe")));
                else
                {
                    var noGame = MakeCard(0, 108, width, parent: other);
                    LabelAt(noGame, T("Выберите папку игры, чтобы увидеть свои моды.", "Choose the game folder to see your mods."),
                        20, 16, DeviceWidth(noGame, 20, 20), 35, 15, Theme.Text, widthInDevicePixels: true);
                    ButtonAt(noGame, "mods-choose-game", T("Выбрать папку игры", "Choose game folder"), 20, 53, 212,
                        () => BeginInvoke(ChooseGame), primary: true);
                }
            }
            finally { other.ResumeLayout(true); }
        }

        const int noticeTop = 86 + toolbarHeight + 8;
        var notice = LabelAt(page, "", 4, noticeTop, pageWidth - S(8), 30, 14, Theme.Text, widthInDevicePixels: true);
        notice.Name = "mods-list-notice";
        var rowWidth = pageWidth;
        var (statusX, actionsX) = GetModColumnStarts(rowWidth, dpi);
        var headings = new[]
        {
            LabelAt(page, T("Мод", "Mod"), 64, 0, 80, 24, 13, Theme.Muted, bold: true),
            LabelAt(page, T("Состояние", "Status"), statusX, 0, 130, 24, 13, Theme.Muted,
                bold: true, xInDevicePixels: true),
            LabelAt(page, T("Действия", "Actions"), actionsX, 0, 100, 24, 13, Theme.Muted,
                bold: true, xInDevicePixels: true)
        };
        var viewport = new NonFocusablePanel
        {
            Name = "mods-list-viewport",
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            AutoScroll = true,
            BackColor = Theme.Bg
        };
        page.Controls.Add(viewport);
        var rows = new NonFocusableFlowLayoutPanel
        {
            Name = "mods-list-rows",
            Size = new Size(rowWidth, S(20)),
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = false,
            BackColor = Theme.Bg,
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        viewport.Controls.Add(rows);

        void ResizeRows()
        {
            if (rows.IsDisposed || viewport.IsDisposed) return;
            rows.Width = Math.Min(pageWidth, viewport.ClientSize.Width);
            foreach (Control row in rows.Controls)
                row.Width = rows.Width;
            rows.Height = Math.Max(1, rows.Controls.Cast<Control>().Sum(row => row.Height + row.Margin.Vertical));
        }
        viewport.Resize += (_, _) => ResizeRows();

        (string? Path, int Index, string Action)? pendingFocus = null;
        Control? displacedFocus = null;
        var previousView = _modsView;
        var ready = false;
        other.Scroll += (_, _) =>
        {
            if (_modsView == ManagedModsView.Recommended)
                _recommendedScroll = Math.Max(0, -other.AutoScrollPosition.Y);
        };

        void Update()
        {
            if (!string.Equals(folderAtCreation, _gamePath, StringComparison.OrdinalIgnoreCase))
            {
                RenderPage();
                return;
            }
            var changing = ready && previousView != _modsView;
            if (ready && previousView == ManagedModsView.Recommended)
                _recommendedScroll = Math.Max(0, -other.AutoScrollPosition.Y);
            else if (ready && CaptureModsScrollAnchor() is { } position)
                _modsPositions[previousView] = position;
            previousView = _modsView;
            ready = true;
            var recommended = _modsView == ManagedModsView.Recommended;
            if (!recommended) _lastListView = _modsView;
            var useRows = hasSelectedFolder && !recommended;
            var focused = FindFocusedControl(page);
            if (changing)
            {
                pendingFocus = null;
                displacedFocus = null;
            }
            else if (focused is ActionButton { Parent.Tag: ModManagerEntry entry } button)
            {
                pendingFocus = (entry.TransactionPath, rows.Controls.GetChildIndex(button.Parent!),
                    button.Name[..button.Name.LastIndexOf('-')]);
            }
            else if (ReferenceEquals(focused, refresh))
                pendingFocus = (null, -1, "");
            else if (!ReferenceEquals(focused, displacedFocus))
                pendingFocus = null;

            var busy = _modsLoading || _managerOperationRunning;
            var matchesGame = MatchesGame();
            var showCounts = matchesGame && string.IsNullOrWhiteSpace(_modsLoadError);
            var visible = useRows && showCounts ? ManagedModsPolicy.Filter(_managedMods, _modsView) : [];
            var hasDetails = !busy && _lastManagerAction is not null && string.Equals(
                NormalizeGamePath(_lastManagerActionGamePath), NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase);
            var noticeText = _managerOperationRunning ? _modsStatusMessage
                : _modsLoading && visible.Count > 0 ? T("Проверяю файлы модов…", "Checking mod files…")
                : _modsStatusMessage;
            var hudConflict = !busy && showCounts && _modsView == ManagedModsView.Managed && noticeText.Length == 0
                && HasGamePlugin(_gamePath, HudAdapterPlugin) && HasGamePlugin(_gamePath, WidescreenPlugin);
            if (hudConflict)
                noticeText = T("Приборы обрезаны? Отключите HUD Adapter и оставьте Widescreen Fix.",
                    "Gauges cut off? Disable HUD Adapter and keep Widescreen Fix.");
            notice.Height = TextLayout.MeasureWrappedHeight(noticeText, notice.Font, notice.Width, 6, dpi);
            var listTop = noticeTop + (noticeText.Length > 0 ? (int)Math.Ceiling(notice.Height * 96d / dpi) + 6 : 4);
            var showHeadings = visible.Count > 0 && !UsesCompactModRows(rowWidth, dpi);

            page.SuspendLayout();
            rows.SuspendLayout();
            try
            {
                title.Text = recommended ? catalogTitle : modsTitle;
                subtitle.Text = recommended
                    ? T("Основные исправления для Most Wanted (2005), версия 1.3.",
                        "Essential fixes for Most Wanted (2005), version 1.3.") : gameCaption;
                tip.SetToolTip(title, TextRenderer.MeasureText(title.Text, title.Font).Width > title.Width ? title.Text : null);
                tip.SetToolTip(subtitle, !recommended && hasSelectedFolder ? _gamePath : null);
                catalog.Enabled = !_managerOperationRunning;
                catalog.IconName = recommended ? "arrow-left" : "star";
                catalog.Primary = !recommended;
                SetButtonText(catalog, recommended ? backLabel : catalogTitle);
                toolbar.Visible = !recommended;
                foreach (var filter in filters)
                {
                    var label = showCounts
                        ? $"{filter.Label} · {ManagedModsPolicy.Filter(_managedMods, filter.View).Count}" : filter.Label;
                    if (filter.Button.Text != label) SetButtonText(filter.Button, label);
                    filter.Button.Enabled = !_managerOperationRunning;
                    filter.Button.Selected = filter.View == _modsView;
                    if (filter.Button.Selected && (changing || !marker.HasPosition))
                        marker.MoveTo(filter.Button, changing && _pointerAction);
                }
                refresh.Visible = useRows;
                refresh.Enabled = !busy;
                actionDetails.Visible = useRows && hasDetails;
                notice.Text = noticeText;
                notice.ForeColor = hudConflict ? Theme.Warning : Theme.Text;
                notice.Visible = useRows && noticeText.Length > 0;
                tip.SetToolTip(notice, noticeText);
                foreach (var heading in headings)
                {
                    heading.Top = S(listTop);
                    heading.Visible = showHeadings;
                }
                if (showHeadings) listTop += 30;

                viewport.Visible = useRows;
                other.Visible = !useRows;
                if (!useRows)
                {
                    var focusName = focused?.Name;
                    var top = S(recommended ? 94 : 94 + toolbarHeight + 12);
                    other.SetBounds(page.AutoScrollPosition.X, top + page.AutoScrollPosition.Y,
                        pageWidth, Math.Max(S(120), page.Height - top - S(4)));
                    ShowOtherContent(recommended);
                    if (recommended) other.AutoScrollPosition = new Point(0, _recommendedScroll);
                    if (!changing && focused is { IsDisposed: true } && !string.IsNullOrEmpty(focusName))
                        other.Controls.Find(focusName, true).FirstOrDefault()?.Focus();
                    return;
                }
                // Top is relative to the outer page's display rectangle even when it is scrolled.
                viewport.SetBounds(page.AutoScrollPosition.X, S(listTop) + page.AutoScrollPosition.Y,
                    page.Width, Math.Max(S(120), page.Height - S(listTop + 4)));
                ReconcileModRows(rows, visible, tip, busy);
                if (visible.Count == 0) AddEmptyModsMessage(rows, matchesGame);
                ResizeRows();
            }
            finally
            {
                rows.ResumeLayout(true);
                page.ResumeLayout(true);
            }

            if (busy)
                displacedFocus = FindFocusedControl(page);
            else if (pendingFocus is { } place)
            {
                var destination = refresh;
                if (place.Path is not null)
                {
                    var row = FindModRow(rows, place.Path)
                        ?? rows.Controls.Cast<Control>().ElementAtOrDefault(Math.Min(place.Index, rows.Controls.Count - 1));
                    var actions = row?.Controls.OfType<ActionButton>().Where(button => button.CanFocus).ToArray() ?? [];
                    destination = actions.FirstOrDefault(button =>
                        button.Name.StartsWith(place.Action + "-", StringComparison.Ordinal))
                        ?? actions.FirstOrDefault() ?? refresh;
                }
                if (ContainsFocus && !destination.Focused) destination.Focus();
                pendingFocus = null;
                displacedFocus = null;
            }
            RestoreModsScrollAnchor(viewport, rows, _modsPositions.GetValueOrDefault(_modsView));
            if (changing && !_pointerAction && !busy && ContainsFocus && _modsFocus.TryGetValue(_modsView, out var saved))
                FindModRow(rows, saved.Path)?.Controls.OfType<ActionButton>().FirstOrDefault(button =>
                    button.CanFocus && button.Name.StartsWith(saved.Action, StringComparison.Ordinal))?.Focus();
            if (!busy && _highlightTransaction is { } changed && FindModRow(rows, changed) is Card rowToHighlight)
            {
                _highlightTransaction = null;
                rowToHighlight.HighlightChange();
            }
        }

        page.Tag = (Action)Update;
        Update();
        if (hasSelectedFolder && !_modsLoading && !_managerOperationRunning && IsHandleCreated && !MatchesGame())
        {
            BeginInvoke(() =>
            {
                if (ReferenceEquals(_page, page) && !IsDisposed && !Disposing)
                    _ = RefreshManagedModsAsync();
            });
        }
    }

    private void ReconcileModRows(FlowLayoutPanel rows, IReadOnlyList<ModManagerEntry> entries,
        ToolTip toolTip, bool busy)
    {
        var previous = rows.Controls.Cast<Control>().ToArray();
        var byTransaction = previous.Where(row => row.Tag is ModManagerEntry)
            .ToLookup(row => ((ModManagerEntry)row.Tag!).TransactionPath, StringComparer.OrdinalIgnoreCase);
        var retained = new HashSet<Control>();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var row = byTransaction[entry.TransactionPath].FirstOrDefault(control => !retained.Contains(control)
                && ((ModManagerEntry)control.Tag!).HasSameDetailsAs(entry));
            if (row is null)
            {
                row = CreateManagedModRow(rows.Width, entry, i, toolTip);
                var view = _modsView;
                foreach (var action in row.Controls.OfType<ActionButton>())
                {
                    var prefix = action.Name[..(action.Name.LastIndexOf('-') + 1)];
                    action.GotFocus += (_, _) =>
                    {
                        if (_modsView == view && !_modsLoading && !_managerOperationRunning)
                            _modsFocus[view] = (entry.TransactionPath, prefix);
                    };
                }
                rows.Controls.Add(row);
            }
            row.Name = $"managed-mod-row-{i}";
            foreach (var button in row.Controls.OfType<ActionButton>())
            {
                button.Name = button.Name[..(button.Name.LastIndexOf('-') + 1)] + i;
                button.Enabled = !busy;
            }
            retained.Add(row);
            if (rows.Controls.GetChildIndex(row) != i) rows.Controls.SetChildIndex(row, i);
        }
        foreach (var row in previous)
        {
            if (!retained.Contains(row)) row.Dispose();
        }
    }

    private void AddEmptyModsMessage(FlowLayoutPanel rows, bool matchesGame)
    {
        if (_managerOperationRunning)
            AddModsStateCard(rows, T("Выполняю действие с модом…", "Running the mod action…"),
                _modsStatusMessage, rows.Width, "loader-circle", Theme.Amber);
        else if (_modsLoading || !matchesGame)
            AddModsStateCard(rows, T("Проверяю файлы модов…", "Checking mod files…"),
                T("Проверяю файлы и резервные копии. Большая история установок требует больше времени.",
                    "Checking files and backups. A large installation history takes longer to verify."),
                rows.Width, "loader-circle", Theme.Amber);
        else if (!string.IsNullOrWhiteSpace(_modsLoadError))
            AddModsStateCard(rows, T("Не удалось загрузить список модов", "Could not load the mod list"),
                DisplayBackendMessage(_modsLoadError), rows.Width, "triangle-alert", Theme.Amber);
        else
        {
            var (title, details, icon, color) = _modsView switch
            {
                ManagedModsView.Managed => (T("Здесь будут ваши моды", "Your mods will appear here"),
                    T("Выберите архив на главной или откройте «Рекомендуемые» для базовых исправлений.",
                        "Choose a mod on Home or open Recommended for game fixes."),
                    "package", Theme.Muted),
                ManagedModsView.Recovery => (T("Восстановление не требуется", "No recovery is required"),
                    T("В этой папке игры нет операций, требующих восстановления.", "There are no operations to recover in this game folder."),
                    "circle-check", Theme.Green),
                _ => (T("История пуста", "No history yet"),
                    T("Здесь появятся удалённые моды, если вы сохраняете их резервные копии.",
                        "Removed mods appear here when you keep their backups."),
                    "package", Theme.Muted)
            };
            AddModsStateCard(rows, title, details, rows.Width, icon, color);
        }
    }

    private static Control? FindModRow(Control rows, string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : rows.Controls.Cast<Control>().FirstOrDefault(
            row => row.Tag is ModManagerEntry entry && string.Equals(entry.TransactionPath, path, StringComparison.OrdinalIgnoreCase));

    private static void RestoreModsScrollAnchor(ScrollableControl viewport, Control rows,
        (string? TransactionPath, double Offset, int Pixels) anchor)
    {
        var row = FindModRow(rows, anchor.TransactionPath);
        var top = row is null ? anchor.Pixels : row.Top + (int)Math.Round(anchor.Offset * row.Height);
        viewport.AutoScrollPosition = new Point(0, Math.Max(0, top));
    }
}
