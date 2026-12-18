using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm : Form
{
    private enum HomeAnalysisState { Idle, WrongFolder, Running, Ready, Blocked, Error }

    private const int SidebarWidth = 208;
    private const int HeaderHeight = 48;
    private const int ContentInset = 32;
    private const int PageTopInset = 12;
    private const int PageBottomInset = 16;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int WmSize = 0x0005;
    private const int WmDpiChanged = 0x02E0;

    private readonly GuiSettings _settings = GuiSettings.Load();
    private readonly bool _motionForcedAtStartup = Motion.ForceReduced;
    private readonly NonFocusablePanel _sidebar = new();
    private readonly NonFocusablePanel _workspace = new();
    private readonly Panel _host = new() { TabStop = false };
    private readonly BreadcrumbLabel _breadcrumb = new();
    private readonly ActionButton _languageShortcut;
    private readonly ActionButton _themeShortcut;
    private readonly List<ActionButton> _navigation = [];
    private readonly ReadOnlyAnalysisService _analysisService = new();
    private readonly ModAnalysisQueue _analysisQueue;
    private readonly InstallOperationService _installOperationService = new();
    private readonly ManagedModsService _managedModsService = new();
    private readonly System.Windows.Forms.Timer _layoutReflowTimer = new() { Interval = 180 };

    private string _currentPage = "home";
    private string _gamePath = "";
    private string _modPath = "";
    private bool _english;
    private bool _rememberGame;
    private bool _rememberMod;
    private bool _showWarnings;
    private bool _autoForgetAfterRemoval;
    private bool _replaceConflictingFiles;
    private bool _pointerAction;
    private bool _animateInstallSuccess;
    private int _lastRenderedWizardStep = -1;
    private Panel? _page;
    private int _renderedPageWidth = -1;
    private bool _isInteractiveSizeMove;
    private bool _dpiReflowPending;
    private (string? TransactionPath, double Offset, int Pixels)? _modsDpiScrollAnchor;
    private ReadOnlyAnalysisResult? _analysis;
    private HomeAnalysisState _analysisState;
    private string _analysisError = "";
    private InstallWizardStep _installWizardStep;
    private readonly Dictionary<string, string> _installAnswers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _installCheckboxAnswers = new(StringComparer.OrdinalIgnoreCase);
    private string _wizardGamePath = "";
    private string _wizardModPath = "";
    private string _pendingGamePath = "";
    private string _pendingModPath = "";
    private bool _wizardIsUpgrade;
    private bool _wizardHasParameters;
    private string _wizardValidationError = "";
    private InstallOperationOutcome? _lastOperation;
    private string _lastOperationModName = "";
    private string _pendingTransactionPath = "";
    private CancellationTokenSource? _installCancellation;
    private bool _installOperationRunning;
    private bool _installCancellationRequested;
    private bool _closeAfterInstallOperation;
    private int _installOperationId;
    private bool _managerOperationRunning;
    private bool _closeAfterManagerOperation;
    private ManagedModsView _modsView = ManagedModsView.Managed;
    private bool _modsLoading;
    private Task _modsRefreshTask = Task.CompletedTask;
    private string _modsLoadedForGamePath = "";
    private string _modsLoadError = "";
    private string _modsStatusMessage = "";
    private int _modsRefreshRequestId;
    private IReadOnlyList<ModManagerEntry> _managedMods = [];
    private ManagedModActionOutcome? _lastManagerAction;
    private string _lastManagerActionGamePath = "";

    public MainForm()
    {
        _analysisQueue = new ModAnalysisQueue(_analysisService.AnalyzeAsync);
        Text = "Most Wanted Mod Manager";
        Opacity = 0;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = WindowSizeForDpi(1100, 740);
        Size = WindowSizeForDpi(1280, 800);
        KeyPreview = true;

        _english = string.Equals(_settings.Language, "en", StringComparison.OrdinalIgnoreCase);
        _rememberGame = _settings.RememberGame;
        _rememberMod = _settings.RememberMod;
        _showWarnings = _settings.ShowWarnings;
        _autoForgetAfterRemoval = _settings.AutoForgetAfterRemoval;
        _gamePath = _rememberGame ? _settings.GamePath : "";
        _modPath = _rememberMod ? _settings.ModPath : "";
        _pendingGamePath = _settings.PendingGamePath;
        _pendingTransactionPath = _settings.PendingTransactionPath;
        _pendingModPath = _settings.PendingModPath;
        _pendingDependencies = new(_settings.PendingDependencies ?? [], StringComparer.OrdinalIgnoreCase);
        Motion.ForceReduced = _motionForcedAtStartup || _settings.ReducedMotion;
        Theme.SetDark(_settings.DarkTheme);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.FontForDpi(14, DeviceDpi);
        Theme.BindFontForDpi(this);
        using (var stream = UiAssets.Open("app.ico"))
        {
            if (stream != null)
            {
                using var icon = new Icon(stream);
                Icon = (Icon)icon.Clone();
            }
        }

        _sidebar.BackColor = Theme.Side;
        _workspace.BackColor = Theme.Bg;
        _host.BackColor = Theme.Bg;
        _breadcrumb.BackColor = Theme.Bg;
        _breadcrumb.Font = Theme.FontForDpi(13, DeviceDpi);
        _breadcrumb.ForeColor = Theme.Muted;
        _breadcrumb.TextAlign = ContentAlignment.MiddleLeft;

        Controls.AddRange([_sidebar, _breadcrumb, _workspace]);
        _languageShortcut = ButtonAt(this, "home-language", "", 0, 0, 124,
            () => SetLanguage(!_english), icon: "languages", rightAligned: true);
        _languageShortcut.BringToFront();
        _themeShortcut = ButtonAt(this, "home-theme", "", 0, 0, 158,
            () => SetAppearance(!Theme.Dark), rightAligned: true);
        _themeShortcut.BringToFront();
        _workspace.Controls.Add(_host);
        _layoutReflowTimer.Tick += (_, _) =>
        {
            _layoutReflowTimer.Stop();
            ReflowMeasuredPageAfterResize();
        };
        Resize += (_, _) =>
        {
            LayoutShell();
            if (!_isInteractiveSizeMove) ScheduleMeasuredPageReflow();
        };
        FormClosing += (_, e) =>
        {
            if (_installOperationRunning)
            {
                e.Cancel = true;
                _closeAfterInstallOperation = true;
                RequestInstallCancellation();
                return;
            }
            if (_managerOperationRunning)
            {
                e.Cancel = true;
                _closeAfterManagerOperation = true;
                _recommendedCancellation?.Cancel();
                _modsStatusMessage = GetManagerCloseWaitingMessage(_english);
                UpdateModsPage();
                return;
            }
            _layoutReflowTimer.Stop();
            _layoutReflowTimer.Dispose();
            _analysisQueue.Cancel();
            _archiveCheck?.Cancel();
            _gameCheck?.Cancel();
            SaveSettings();
        };
        var hasShown = false;
        Shown += (_, _) =>
        {
            _layoutReflowTimer.Stop();
            LayoutShell();
            ReflowMeasuredPageAfterResize(force: _dpiReflowPending);
            if (!string.IsNullOrWhiteSpace(_modPath)) RequestReadOnlyAnalysis();
            WindowChrome.PaintBeforeShowing(this);
            Opacity = 1;
            hasShown = true;
            CheckSelectedGame();
            if (_currentPage == "home") _ = RefreshManagedModsAsync();
        };
        Activated += (_, _) =>
        {
            if (hasShown && _currentPage == "home" && !_installOperationRunning) _ = RefreshManagedModsAsync();
        };
        LayoutShell();
        BuildNavigation();
        RenderPage(animate: false);
    }

    // Composite the sidebar, header and page together, including native child windows.
    protected override CreateParams CreateParams
    {
        get
        {
            var style = base.CreateParams;
            style.ExStyle |= 0x02000000; // WS_EX_COMPOSITED
            return style;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WindowChrome.Apply(Handle, Theme.Dark);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _layoutReflowTimer.Stop();
        if (IsDisposed || Disposing || !IsHandleCreated) return;

        BeginInvoke(new Action(() =>
        {
            if (IsDisposed || Disposing) return;
            try
            {
                Font = Theme.FontForDpi(14, DeviceDpi);
                MinimumSize = WindowSizeForDpi(1100, 740);
                BuildNavigation();
                LayoutShell();
                ReflowMeasuredPageAfterResize(force: true);
            }
            finally
            {
                _dpiReflowPending = false;
                _modsDpiScrollAnchor = null;
            }
        }));
    }

    private string T(string ru, string en) => _english ? en : ru;

    internal static string GetManagerCloseWaitingMessage(bool english) => english
        ? "The window will close when the current action finishes."
        : "Окно закроется, когда завершится текущее действие.";

    private void LayoutShell()
    {
        var sidebarWidth = ScaleLayoutValue(SidebarWidth, DeviceDpi);
        var headerHeight = ScaleLayoutValue(HeaderHeight, DeviceDpi);
        var home = _currentPage == "home" || ShowingQuickInstall;
        _breadcrumb.Font = Theme.FontForDpi(home ? 22 : 13, DeviceDpi, home ? FontStyle.Bold : FontStyle.Regular);
        _breadcrumb.ForeColor = home ? Theme.Text : Theme.Muted;
        _sidebar.SetBounds(0, 0, sidebarWidth, ClientSize.Height);
        _workspace.SetBounds(sidebarWidth, headerHeight, ClientSize.Width - sidebarWidth,
            ClientSize.Height - headerHeight);
        _host.SetBounds(0, 0, _workspace.ClientSize.Width, _workspace.ClientSize.Height);
        var bounds = PageBounds();
        var headerWidth = PageContentWidth(bounds.Width, DeviceDpi);
        var languageWidth = ScaleLayoutValue(140, DeviceDpi);
        var themeWidth = ScaleLayoutValue(174, DeviceDpi);
        var gap = ScaleLayoutValue(8, DeviceDpi);
        _breadcrumb.SetBounds(sidebarWidth + bounds.Left, 0,
            Math.Max(0, headerWidth - (home ? languageWidth + themeWidth + 2 * gap : 0)), headerHeight);
        _languageShortcut.SetBounds(sidebarWidth + bounds.Left + headerWidth - languageWidth,
            ScaleLayoutValue(9, DeviceDpi), languageWidth, ScaleLayoutValue(36, DeviceDpi));
        _themeShortcut.SetBounds(_languageShortcut.Left - themeWidth - gap, _languageShortcut.Top,
            themeWidth, _languageShortcut.Height);
        if (_page is { IsDisposed: false }) _page.Bounds = bounds;
    }

    private Rectangle PageBounds()
    {
        var contentInset = ScaleLayoutValue(ContentInset, DeviceDpi);
        var width = Math.Clamp(_host.ClientSize.Width - contentInset * 2, 0, ScaleLayoutValue(1160, DeviceDpi));
        return new Rectangle((_host.ClientSize.Width - width) / 2, ScaleLayoutValue(PageTopInset, DeviceDpi), width,
            Math.Max(0, _host.ClientSize.Height - ScaleLayoutValue(PageTopInset + PageBottomInset, DeviceDpi)));
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmDpiChanged)
        {
            _modsDpiScrollAnchor = CaptureModsScrollAnchor();
            _dpiReflowPending = true;
            _layoutReflowTimer.Stop();
        }
        if (m.Msg == WmEnterSizeMove) _isInteractiveSizeMove = true;
        var finishedInteractiveResize = m.Msg == WmExitSizeMove;
        var sizeMessage = m.Msg == WmSize;
        base.WndProc(ref m);

        if (finishedInteractiveResize)
        {
            _isInteractiveSizeMove = false;
            _layoutReflowTimer.Stop();
            ReflowMeasuredPageAfterResize();
            return;
        }

        // Maximize/restore are WM_SIZE changes without WM_EXITSIZEMOVE. Rebuild
        // measured pages before the next frame so old right-anchored controls and
        // horizontal scrollbars are never left visible after the size settles.
        if (sizeMessage && ShouldReflowForWindowSizeMessage(_isInteractiveSizeMove, WindowState))
        {
            _layoutReflowTimer.Stop();
            ReflowMeasuredPageAfterResize();
        }
    }

    private bool CurrentPageUsesMeasuredTextLayout => _currentPage is "home" or "settings" or "install" or "mods";

    internal static bool ShouldReflowForWindowSizeMessage(bool interactiveSizeMove, FormWindowState windowState) =>
        !interactiveSizeMove && windowState != FormWindowState.Minimized;

    internal static bool ShouldReflowMeasuredPage(bool dpiChanged, bool horizontalScrollVisible, bool pageWidthChanged) =>
        dpiChanged || horizontalScrollVisible || pageWidthChanged;

    internal static int ScaleLayoutValue(int logicalValue, int deviceDpi) =>
        Theme.ScaleForDpi(logicalValue, deviceDpi);

    internal static int ResolveLayoutDpi(int formDeviceDpi, int controlDeviceDpi) =>
        formDeviceDpi > 0 ? formDeviceDpi : Math.Max(1, controlDeviceDpi);

    internal static int RightAlignedLeft(int parentWidth, int logicalWidth, int logicalRightMargin, int deviceDpi) =>
        parentWidth - ScaleLayoutValue(logicalWidth, deviceDpi) - ScaleLayoutValue(logicalRightMargin, deviceDpi);

    internal static int AvailableDeviceWidth(int parentWidth, int logicalLeft, int logicalRight, int deviceDpi) =>
        Math.Max(1, parentWidth - ScaleLayoutValue(logicalLeft, deviceDpi) - ScaleLayoutValue(logicalRight, deviceDpi));

    internal static int PageContentWidth(int pageWidth, int deviceDpi) =>
        Math.Max(1, pageWidth - SystemInformation.GetVerticalScrollBarWidthForDpi(deviceDpi));

    private int PageContentWidth(Control page) => PageContentWidth(page.Width, LayoutDpi(page));

    private void ScheduleMeasuredPageReflow()
    {
        if (_dpiReflowPending || !CurrentPageUsesMeasuredTextLayout || _installOperationRunning
            || _page is null || _page.IsDisposed)
            return;

        var pageWidthChanged = _page.Width != _renderedPageWidth;
        if (!_page.HorizontalScroll.Visible && !pageWidthChanged) return;

        _layoutReflowTimer.Stop();
        _layoutReflowTimer.Start();
    }

    private void ReflowMeasuredPageAfterResize(bool force = false)
    {
        if (IsDisposed || WindowState == FormWindowState.Minimized || _host.ClientSize.Width <= 0
            || _host.ClientSize.Height <= 0 || !CurrentPageUsesMeasuredTextLayout || _installOperationRunning
            || (_dpiReflowPending && !force)
            || _page is null || _page.IsDisposed)
            return;

        var pageWidthChanged = _page.Width != _renderedPageWidth;
        if (!ShouldReflowMeasuredPage(force, _page.HorizontalScroll.Visible, pageWidthChanged)) return;

        // Data and wizard answers remain in fields. Preserve the visible Mods
        // row as an anchor, including when its pixel height changes with DPI.
        var verticalScroll = Math.Max(0, -_page.AutoScrollPosition.Y);
        var modsScrollAnchor = _modsDpiScrollAnchor ?? CaptureModsScrollAnchor();
        var focusedControlName = FindFocusedControl(_page)?.Name;
        RenderPage(animate: false);
        if (verticalScroll > 0 && _page is { IsDisposed: false })
            _page.AutoScrollPosition = new Point(0, verticalScroll);
        if (modsScrollAnchor is { } anchor && _page is { IsDisposed: false })
        {
            var rebuiltViewport = _page.Controls.Find("mods-list-viewport", true)
                .OfType<ScrollableControl>().FirstOrDefault();
            var rebuiltRows = _page.Controls.Find("mods-list-rows", true).FirstOrDefault();
            if (rebuiltViewport is not null && rebuiltRows is not null)
                RestoreModsScrollAnchor(rebuiltViewport, rebuiltRows, anchor);
        }
        if (!string.IsNullOrWhiteSpace(focusedControlName) && _page is { IsDisposed: false })
            _page.Controls.Find(focusedControlName, searchAllChildren: true).FirstOrDefault()?.Focus();
    }

    private (string? TransactionPath, double Offset, int Pixels)? CaptureModsScrollAnchor()
    {
        if (_currentPage != "mods" || _page is null || _page.IsDisposed) return null;
        var viewport = _page.Controls.Find("mods-list-viewport", true)
            .OfType<ScrollableControl>().FirstOrDefault();
        if (viewport is null) return null;
        var rows = _page.Controls.Find("mods-list-rows", true).FirstOrDefault();
        var scroll = Math.Max(0, -viewport.AutoScrollPosition.Y);
        var anchor = rows?.Controls.Cast<Control>().LastOrDefault(row => row.Top <= scroll);
        return ((anchor?.Tag as ModManagerEntry)?.TransactionPath, anchor is null ? 0d
            : (scroll - anchor.Top) / (double)Math.Max(1, anchor.Height), scroll);
    }

    private static Control? FindFocusedControl(Control parent)
    {
        if (parent.Focused) return parent;
        foreach (Control child in parent.Controls)
        {
            var focused = FindFocusedControl(child);
            if (focused is not null) return focused;
        }
        return null;
    }

    private void BuildNavigation()
    {
        var labels = new[] { T("Главная", "Home"), T("Моды", "Mods"), T("Настройки", "Settings") };
        var ids = new[] { "home", "mods", "settings" };
        var icons = new[] { "house", "package", "settings" };
        if (_navigation.Count == 0)
        {
            _sidebar.Controls.Add(new BrandLogo
            {
                Name = "brand-logo",
                AccessibleName = "Most Wanted Mod Manager"
            });
            for (var i = 0; i < ids.Length; i++)
            {
                var id = ids[i];
                var button = ButtonAt(_sidebar, "nav-" + id, labels[i], 12, 128 + i * 48, SidebarWidth - 24,
                    () => Navigate(id), icon: icons[i], scaleBounds: true);
                button.NavigationItem = true;
                _navigation.Add(button);
            }
        }

        var dpi = LayoutDpi(_sidebar);
        int S(int value) => ScaleLayoutValue(value, dpi);
        _sidebar.Controls["brand-logo"]!.SetBounds(S(8), S(8), S(SidebarWidth - 16), S(104));
        for (var i = 0; i < _navigation.Count; i++)
        {
            var button = _navigation[i];
            button.SetBounds(S(12), S(128 + i * 48), S(SidebarWidth - 24), S(42));
            button.BackColor = Theme.Side;
            button.Font = Theme.FontForDpi(14, dpi);
            SetButtonText(button, labels[i]);
            var id = ids[i];
            button.Selected = _currentPage == id || (id == "home" && ShowingQuickInstall);
            button.Enabled = !_installOperationRunning && !_managerOperationRunning;
            _ = Icons.Get(icons[i], button.Selected ? Theme.Amber : Theme.Text, S(20));
        }
    }

    private void Navigate(string destination)
    {
        if (_installOperationRunning || _managerOperationRunning) return;
        if (destination == _currentPage)
        {
            if (destination == "mods" && _modsView == ManagedModsView.Recommended)
                SelectModsView(_lastListView);
            return;
        }
        _currentPage = destination;
        foreach (var button in _navigation)
            button.Selected = button.Name == "nav-" + destination;
        RenderPage(animate: _pointerAction);
        if (destination == "home") _ = RefreshManagedModsAsync();
    }

    private void RenderPage(bool animate = false)
    {
        var pageBeingRendered = _currentPage;
        var step = _currentPage == "install" ? (int)_installWizardStep : -1;
        var slideDirection = step < _lastRenderedWizardStep ? -1 : 1;
        _lastRenderedWizardStep = step;
        var previousPage = _page;
        var focusedControlName = previousPage is { IsDisposed: false }
            ? FindFocusedControl(previousPage)?.Name
            : null;
        SuspendLayout();
        _host.SuspendLayout();
        var nextPage = new NonFocusablePanel
        {
            BackColor = Theme.Bg,
            AutoScroll = true,
            Visible = false,
            Bounds = PageBounds()
        };
        try
        {
            _page = nextPage;
            _host.Controls.Add(nextPage);

            if (ShowingQuickInstall) BuildHomePage();
            else if (_currentPage == "install") BuildInstallWizardPage();
            else if (_currentPage == "mods") BuildModsPage();
            else if (_currentPage == "settings") BuildSettingsPage();
            else BuildHomePage();

            _languageShortcut.Visible = _themeShortcut.Visible = _currentPage == "home" || ShowingQuickInstall;
            _languageShortcut.Enabled = _themeShortcut.Enabled = !_installOperationRunning;
            _themeShortcut.IconName = Theme.Dark ? "sun" : "moon";
            SetButtonText(_themeShortcut, Theme.Dark ? T("Светлая тема", "Light theme") : T("Тёмная тема", "Dark theme"));
            SetButtonText(_languageShortcut, _english ? "Русский" : "English");
            _breadcrumb.Text = _currentPage == "home" || ShowingQuickInstall ? T("Установка модов", "Install mods") : "Most Wanted / " + (_currentPage switch
            {
                "mods" => T("Моды", "Mods"),
                "settings" => T("Настройки", "Settings"),
                "install" => T("Установка мода", "Mod installation"),
                _ => T("Главная", "Home")
            });

            LayoutShell();
            // Keep the previous page visible while the replacement and its images load.
            nextPage.BringToFront();
            nextPage.Visible = true;
        }
        catch
        {
            _page = previousPage;
            nextPage.Dispose();
            throw;
        }
        finally
        {
            _host.ResumeLayout(true);
            ResumeLayout(true);
        }
        previousPage?.Dispose();
        _renderedPageWidth = _page.Width;
        if (string.Equals(pageBeingRendered, _currentPage, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(focusedControlName))
            _page.Controls.Find(focusedControlName, searchAllChildren: true).FirstOrDefault()?.Focus();
        if (animate && !Motion.Reduced && Visible && _page.ClientSize is { Width: > 0, Height: > 0 })
            _ = new TransitionLayer(_page, slideDirection);
    }

    private void BuildInstallWizardPage()
    {
        switch (_installWizardStep)
        {
            case InstallWizardStep.Parameters:
                BuildWizardParametersPage();
                break;
            case InstallWizardStep.Progress:
                BuildWizardProgressPage();
                break;
            case InstallWizardStep.Result:
                BuildWizardResultPage();
                break;
            default:
                BuildWizardReviewPage();
                break;
        }
    }

    private void WizardHeader(string title, string subtitle)
    {
        Header(title, subtitle);
        var page = _page ?? throw new InvalidOperationException("The install wizard page is not available.");
        var steps = new (InstallWizardStep Step, string Label)[]
        {
            (InstallWizardStep.Review, T("Проверка", "Review")),
            (InstallWizardStep.Parameters, T("Параметры", "Parameters")),
            (InstallWizardStep.Progress, _wizardIsUpgrade ? T("Обновление", "Upgrade") : T("Установка", "Install")),
            (InstallWizardStep.Result, T("Результат", "Result"))
        };
        if (!_wizardHasParameters)
            steps = steps.Where(step => step.Step != InstallWizardStep.Parameters).ToArray();
        var headerWidth = PageContentWidth(page);
        var width = Math.Max(1, headerWidth / steps.Length);
        for (var i = 0; i < steps.Length; i++)
        {
            var (step, label) = steps[i];
            var passed = step < _installWizardStep;
            var ink = passed ? Theme.Green : step == _installWizardStep ? Theme.Amber : Theme.Muted;
            if (step == InstallWizardStep.Progress && passed
                && (_lastOperation is not { Success: true, RecoveryRequired: false, AwaitingProfileSave: false }
                    || HasPendingForGame(_wizardGamePath)))
            {
                passed = false;
                var pending = _lastOperation?.AwaitingProfileSave == true
                    || HasPendingForGame(_wizardGamePath);
                var cancelled = _lastOperation is { CancellationRequested: true, TimedOut: false, RecoveryRequired: false };
                ink = pending || cancelled ? Theme.Amber : Theme.Red;
                label = pending ? T("Пауза", "Paused") : cancelled ? T("Отменено", "Cancelled") : T("Ошибка", "Failed");
            }
            var active = step == _installWizardStep;
            var stepLabel = LabelAt(page, passed ? $"✓  {label}" : label, i * width, 103,
                Math.Max(1, width - ScaleLayoutValue(10, DeviceDpi)), 24, 14, ink,
                bold: active, xInDevicePixels: true, widthInDevicePixels: true);
            stepLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            page.Controls.Add(new NonFocusablePanel
            {
                BackColor = step <= _installWizardStep ? ink : Theme.Line,
                Location = new Point(i * width, ScaleLayoutValue(134, DeviceDpi)),
                Size = new Size(Math.Max(1, width - ScaleLayoutValue(8, DeviceDpi)), ScaleLayoutValue(active ? 4 : 3, DeviceDpi))
            });
        }
    }

    private void BuildWizardReviewPage()
    {
        var modName = string.IsNullOrWhiteSpace(_wizardModPath) ? T("Мод", "Mod") : WizardModName;
        WizardHeader(_wizardIsUpgrade ? T("Проверьте обновление", "Review update") : T("Проверьте установку", "Review installation"),
            T("Менеджер изменит файлы игры только после вашего подтверждения.",
                "The manager will change game files only after you confirm."));
        var page = _page ?? throw new InvalidOperationException("The install wizard page is not available.");
        var tips = CreatePageToolTip(page);
        var dpi = LayoutDpi(page);
        int S(int value) => ScaleLayoutValue(value, dpi);
        var cardWidth = PageContentWidth(page);
        var card = MakeCard(154, 240, cardWidth);
        var textWidth = DeviceWidth(card, 24, 24);
        var analysis = _wizardAnalysis;
        Glyph(card, "package", 16, 16, Theme.Amber);
        var heading = LabelAt(card, modName, 72, 22, DeviceWidth(card, 72, 24), 33, 21, Theme.Text, bold: true,
            widthInDevicePixels: true);
        heading.AutoEllipsis = true;
        tips.SetToolTip(heading, modName);

        var top = S(72);
        void PathRow(string caption, string value)
        {
            LabelAt(card, caption, 24, top, 144, 24, 14, Theme.Muted, yInDevicePixels: true);
            var text = LabelAt(card, value, 172, top, DeviceWidth(card, 172, 24), 24, 14, Theme.Text,
                widthInDevicePixels: true, yInDevicePixels: true);
            text.AutoEllipsis = true;
            tips.SetToolTip(text, value);
            top += S(32);
        }

        PathRow(T("Источник мода", "Mod source"), _wizardModPath);
        if (analysis is { RequiresExplicitUpgrade: true, ReplacingSource.Length: > 0 })
            PathRow(T("Прошлая версия", "Previous version"), analysis.ReplacingSource);
        PathRow(T("Папка игры", "Game folder"), _wizardGamePath);
        top += S(8);
        card.Controls.Add(new NonFocusablePanel { Bounds = new Rectangle(S(24), top, textWidth, S(1)), BackColor = Theme.Line });
        top += S(18);

        void Note(string text, Color ink, bool bold = false)
        {
            var size = bold ? 17 : 14;
            var font = Theme.FontForDpi(size, dpi, bold ? FontStyle.Bold : FontStyle.Regular);
            var height = TextLayout.MeasureWrappedHeight(text, font, textWidth, 5, dpi);
            LabelAt(card, text, 24, top, textWidth, height, size, ink, bold,
                widthInDevicePixels: true, heightInDevicePixels: true, yInDevicePixels: true);
            top += height + S(6);
        }

        if (analysis is null)
            Note(T("Вернитесь на главную и выберите мод ещё раз.", "Return home and select your mod again."), Theme.Red);
        else if (analysis.Blocked)
            Note(GetAnalysisBlockedSummary(analysis), Theme.Amber, bold: true);
        else
        {
            if (analysis.HasHudConflict) Note(HudConflictWarning, Theme.Warning, bold: true);
            Note(T("Что изменится", "What will change"), Theme.Text, bold: true);
            var changes = new List<string>();
            if (analysis.NewFileCount > 0)
                changes.Add(T($"Новых файлов: {analysis.NewFileCount}", $"New files: {analysis.NewFileCount}"));
            if (analysis.Replacements.Count > 0)
                changes.Add(T($"Файлов на замену: {analysis.Replacements.Count}", $"Files to replace: {analysis.Replacements.Count}"));
            var kept = analysis.PlannedFileCount - analysis.NewFileCount - analysis.Replacements.Count
                - (analysis.LoaderChoiceAvailable ? 1 : 0);
            if (kept > 0)
                changes.Add(T($"Уже в игре: {kept}", $"Already in game: {kept}"));
            if (changes.Count > 0) Note(string.Join("   ·   ", changes), Theme.Text);
            foreach (var target in analysis.Replacements.Take(3))
                Note(target, Theme.Amber);
            if (analysis.Replacements.Count > 3)
                Note(T("Полный список замен доступен в «Подробностях».", "See Details for the full list of replacements."), Theme.Muted);
            if (analysis.LoaderChoiceAvailable)
            {
                Note(T("В игре уже есть загрузчик модов. Оставьте его, если другие моды работают.",
                    "Your game already has a mod loader. Keep it if your other mods work."), Theme.Text);
                var caption = T("Заменить dinput8.dll версией из мода", "Replace dinput8.dll with the mod’s version");
                var choice = new DarkCheckBox
                {
                    Name = "replace-loader", Text = caption, AccessibleName = caption, Checked = analysis.ReplaceLoader,
                    DpiScaledLayout = true, Font = Theme.FontForDpi(14, dpi), ForeColor = Theme.Text,
                    Left = S(24), Top = top, Width = textWidth
                };
                choice.Height = Math.Max(S(36), DarkCheckBox.MeasureRequiredHeight(caption, choice.Font, textWidth, dpi));
                choice.CheckedChanged += (_, _) => _wizardAnalysis = analysis with { ReplaceLoader = choice.Checked };
                card.Controls.Add(choice);
                top = choice.Bottom + S(8);
            }
            if (analysis.RequiresExplicitUpgrade)
                Note(T("Менеджер сначала снимет предыдущую версию мода.", "The manager will remove the previous version first."), Theme.Muted);
            if (ReviewingUnlimiter)
                Note(T("Сначала установите Unlimiter. Если у вас есть сохранения, не выбирайте No Profiles. При паузе сохраните каждый профиль в игре и продолжите установку. Затем вернитесь к своему моду.",
                    "Install Unlimiter first. If you have saves, avoid No Profiles. If setup pauses, save each profile in the game and continue installation. Then return to your mod."), Theme.Amber);
            if (analysis.RegisteredCarName.Length > 0)
                Note(T($"Добавим {analysis.RegisteredCarName} в список машин и установим её настройки. Открывать Ed не нужно.",
                    $"We’ll add {analysis.RegisteredCarName} to the car list and install its settings. No need to open Ed."), Theme.Text);
            else if (analysis.BinaryScriptCount + analysis.VltScriptCount > 0)
                Note(T("Установщик также обработает данные игры. Итог зависит от выбранных параметров.",
                    "The installer also processes game data. The final changes depend on the options you choose."), Theme.Muted);
            if (analysis.Replacements.Contains(@"scripts\TexWizard.json", StringComparer.OrdinalIgnoreCase))
                Note(T("Добавим текстуры SunSet, сохранив подключённые наборы.", "SunSet textures will be added alongside your current packs."), Theme.Muted);
            if (_showWarnings && analysis.WarningCount > 0)
                Note(T($"Откройте «Подробности», чтобы проверить предупреждения ({analysis.WarningCount}).",
                    $"Open Details to review warnings ({analysis.WarningCount})."), Theme.Amber);
            Note(analysis.Replacements.Count > 0 || analysis.PlannedDatabaseFileCount > 0
                ? T("Менеджер сохранит копии заменяемых файлов. Чтобы вернуть их, удалите мод в разделе «Моды».",
                    "The manager backs up replaced files. Remove the mod in Mods to restore them.")
                : T("Отменить установку можно в разделе «Моды» → «Мои моды».",
                    "To undo the installation later, open Mods → My mods."), Theme.Muted);
        }
        card.Height = top + S(14);

        var footerY = card.Bottom + ScaleLayoutValue(16, DeviceDpi);
        ButtonAt(page, "wizard-home", ReviewingUnlimiter ? T("К своему моду", "Back to mod") : T("Назад", "Back"), 0, footerY, 176,
            ReturnHomeFromWizard, icon: "arrow-left", yInDevicePixels: true);
        if (_wizardAnalysis is not null)
            ButtonAt(page, "wizard-analysis-details", T("Подробности", "Details"), 188, footerY, 158,
                ShowAnalysisDetails, icon: "info", yInDevicePixels: true);
        var canContinue = ManagedModsPolicy.CanAdvanceInstallReview(_wizardAnalysis is not null, _wizardAnalysis?.Blocked ?? true);
        var hasQuestions = _wizardAnalysis?.Questions.Count > 0;
        var nextText = hasQuestions == true
            ? T("Параметры", "Parameters")
            : _wizardIsUpgrade ? T("Обновить мод", "Upgrade mod") : T("Установить мод", "Install mod");
        ButtonAt(page, "wizard-review-next", nextText, 0, footerY, _wizardIsUpgrade && hasQuestions != true ? 230 : 198,
            () =>
            {
                if (!canContinue) return;
                if (hasQuestions == true)
                {
                    if (!MoveWizard(WizardMove.EditParameters)) return;
                    _wizardValidationError = "";
                    RenderPage(animate: _pointerAction);
                }
                else
                {
                    QueueWizardConfirmation(resume: false);
                }
            }, primary: true, enabled: canContinue, icon: "arrow-right",
            rightAligned: true, rightMargin: 24, yInDevicePixels: true);
    }

    private void BuildWizardParametersPage()
    {
        WizardHeader(T("Параметры мода", "Mod parameters"),
            T("Выберите обязательные варианты. Флажки по умолчанию выключены.",
                "Choose required options. Checkboxes start unchecked."));
        var page = _page ?? throw new InvalidOperationException("The install wizard page is not available.");
        // Reserve room for the vertical scrollbar so the right-anchored footer
        // and question cards cannot create a second, horizontal scrollbar.
        var cardWidth = PageContentWidth(page);
        var questionToolTip = CreatePageToolTip(page);

        var dpi = DeviceDpi;
        var questionWidth = AvailableDeviceWidth(cardWidth, 22, 22, dpi);
        var y = ScaleLayoutValue(154, dpi);
        var questions = _wizardAnalysis?.Questions ?? [];
        Label? validationLabel = null;
        for (var questionIndex = 0; questionIndex < questions.Count; questionIndex++)
        {
            var question = questions[questionIndex];
            var kind = question.Kind.ToLowerInvariant();
            var isNotice = kind == "notice";
            var isCheckbox = kind == "checkbox";
            var optionCount = isNotice || isCheckbox ? 0 : question.Options.Count;
            var prompt = question.Required && !isNotice
                ? question.Prompt + "  *"
                : question.Prompt;
            var promptHeight = MeasureWizardPromptHeight(prompt, questionWidth, dpi);
            var promptExtraHeight = Math.Max(0, promptHeight - ScaleLayoutValue(34, dpi));
            var profileChoice = question.Options.Any(choice => SkipsProfileSave(question, choice));
            string OptionCaption(string option)
            {
                if (SkipsProfileSave(question, option))
                    return option + T(" · Только если нет профилей. Старые сохранения могут не загрузиться.",
                        " · Only if you have no profiles. Your existing saves may not load.");
                if (!profileChoice)
                    return option;
                return option + (option switch
                {
                    "New Installation" => T(" · Первая установка с сохранением профилей.", " · First install with existing profiles."),
                    "Continue Installation" => T(" · Только после паузы и сохранения профилей.", " · Only after pausing to save your profiles."),
                    "Upgrade / Dirty Installation" => T(" · Для обновления прежней версии.", " · For updating an older version."),
                    _ => ""
                });
            }
            int[] optionHeights = optionCount == 0
                ? []
                : question.Options
                    .Select(option => MeasureWizardOptionHeight(OptionCaption(option), questionWidth, dpi))
                    .ToArray();
            var optionStackHeight = optionHeights.Sum()
                + Math.Max(0, optionHeights.Length - 1) * ScaleLayoutValue(4, dpi);
            var choiceCardHeight = optionCount == 0 ? ScaleLayoutValue(112, dpi)
                : Math.Max(ScaleLayoutValue(112, dpi), ScaleLayoutValue(88, dpi) + optionStackHeight);
            var height = ScaleLayoutValue(isNotice ? 106 : isCheckbox ? 136 : 0, dpi)
                + (isNotice || isCheckbox ? 0 : choiceCardHeight) + promptExtraHeight;
            var card = MakeCard(y, height, cardWidth, yInDevicePixels: true, heightInDevicePixels: true);
            card.Name = $"install-question-card-{questionIndex}";
            card.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            y += height + ScaleLayoutValue(12, dpi);

            LabelAt(card, prompt, 22, 15, questionWidth, promptHeight, 16, Theme.Text, bold: true,
                widthInDevicePixels: true, heightInDevicePixels: true);
            if (!string.IsNullOrWhiteSpace(question.Source))
            {
                var sourceLabel = LabelAt(card, question.Source, 22,
                    ScaleLayoutValue(49, dpi) + promptExtraHeight, questionWidth, 18, 11, Theme.Muted,
                    widthInDevicePixels: true, yInDevicePixels: true);
                sourceLabel.AutoEllipsis = true;
                questionToolTip.SetToolTip(sourceLabel, question.Source);
            }

            var contentTop = ScaleLayoutValue(72, dpi) + promptExtraHeight;

            if (isNotice)
            {
                LabelAt(card, T("Информация от установщика; ответа не требуется.",
                    "Installer information; no answer is required."),
                    22, ScaleLayoutValue(69, dpi) + promptExtraHeight, questionWidth, 24, 12, Theme.Muted,
                    widthInDevicePixels: true, yInDevicePixels: true);
            }
            else if (isCheckbox)
            {
                var checkedValue = _installCheckboxAnswers.TryGetValue(question.Id, out var answer)
                    && answer.Equals("Yes", StringComparison.OrdinalIgnoreCase);
                var checkbox = new DarkCheckBox
                {
                    Name = $"install-question-{questionIndex}",
                    AccessibleName = question.Prompt,
                    Text = T("Включить параметр", "Enable option"),
                    Checked = checkedValue,
                    Location = new Point(ScaleLayoutValue(16, dpi), ScaleLayoutValue(77, dpi) + promptExtraHeight),
                    Size = new Size(AvailableDeviceWidth(card.ClientSize.Width, 16, 16, dpi), ScaleLayoutValue(32, dpi)),
                    Font = Theme.FontForDpi(14, dpi),
                    ForeColor = Theme.Text,
                    DpiScaledLayout = true,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
                };
                checkbox.CheckedChanged += (_, _) =>
                {
                    _installCheckboxAnswers[question.Id] = checkbox.Checked ? "Yes" : "No";
                    _wizardValidationError = "";
                    if (validationLabel is not null) validationLabel.Visible = false;
                };
                card.Controls.Add(checkbox);
                LabelAt(card, T("Снятый флажок означает «Нет».", "An unchecked box means “No”."),
                    53, ScaleLayoutValue(107, dpi) + promptExtraHeight,
                    AvailableDeviceWidth(card.ClientSize.Width, 53, 19, dpi), 18, 11, Theme.Muted,
                    widthInDevicePixels: true, yInDevicePixels: true);
            }
            else if (question.Options.Count == 0)
            {
                LabelAt(card, T("Для этого вопроса нет вариантов ответа.",
                    "There are no choices for this question."),
                    22, contentTop, questionWidth, 22, 12, Theme.Red,
                    widthInDevicePixels: true, yInDevicePixels: true);
            }
            else
            {
                var choices = new List<ActionButton>();
                var optionY = contentTop;
                for (var optionIndex = 0; optionIndex < question.Options.Count; optionIndex++)
                {
                    var option = question.Options[optionIndex];
                    var caption = OptionCaption(option);
                    ActionButton? choiceButton = null;
                    choiceButton = ButtonAt(card, $"install-question-{questionIndex}-option-{optionIndex}",
                        caption, 22, optionY, questionWidth,
                        () =>
                        {
                            _installAnswers[question.Id] = option;
                            _wizardValidationError = "";
                            if (validationLabel is not null) validationLabel.Visible = false;
                            foreach (var candidate in choices)
                                candidate.Selected = ReferenceEquals(candidate, choiceButton);
                        },
                        primary: false, centerText: false, yInDevicePixels: true,
                        widthInDevicePixels: true);
                    choiceButton.AccessibleRole = AccessibleRole.RadioButton;
                    choiceButton.AccessibleName = $"{question.Prompt} · {caption}";
                    choiceButton.WrapText = true;
                    choiceButton.Height = optionHeights[optionIndex];
                    questionToolTip.SetToolTip(choiceButton, caption);
                    choiceButton.Selected = _installAnswers.TryGetValue(question.Id, out var selected)
                        && string.Equals(selected, option, StringComparison.OrdinalIgnoreCase);
                    choices.Add(choiceButton);
                    optionY += choiceButton.Height + ScaleLayoutValue(4, dpi);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_wizardValidationError))
        {
            validationLabel = LabelAt(page, _wizardValidationError, 0, y + ScaleLayoutValue(4, dpi), cardWidth,
                26, 13, Theme.Red, widthInDevicePixels: true, yInDevicePixels: true);
            validationLabel.Name = "install-validation-error";
            validationLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        }

        var footerY = y + ScaleLayoutValue(38, dpi);
        ButtonAt(page, "wizard-parameters-back", T("Назад", "Back"), 0, footerY, 176,
            () =>
            {
                if (!MoveWizard(WizardMove.BackToReview)) return;
                _wizardValidationError = "";
                RenderPage(animate: _pointerAction);
            },
            icon: "arrow-left", yInDevicePixels: true);
        ButtonAt(page, "wizard-parameters-install", _wizardIsUpgrade
                ? T("Подтвердить обновление", "Review upgrade")
                : T("Установить мод", "Install mod"),
            0, footerY, 222, () => QueueWizardConfirmation(resume: false),
            primary: true, icon: "arrow-right", yInDevicePixels: true,
            rightAligned: true, rightMargin: 24);
    }

    internal static int MeasureWizardPromptHeight(string text, int width, int deviceDpi = 96)
    {
        var measured = TextRenderer.MeasureText(text, Theme.FontForDpi(16, deviceDpi, FontStyle.Bold),
            new Size(Math.Max(1, width), 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        return Math.Max(ScaleLayoutValue(34, deviceDpi), measured.Height + ScaleLayoutValue(4, deviceDpi));
    }

    internal static int MeasureWizardOptionHeight(string text, int buttonWidth, int deviceDpi = 96)
    {
        var measured = TextRenderer.MeasureText(text, Theme.FontForDpi(14, deviceDpi),
            new Size(Math.Max(1, buttonWidth - ScaleLayoutValue(28, deviceDpi)), 0),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        return Math.Max(ScaleLayoutValue(42, deviceDpi), measured.Height + ScaleLayoutValue(16, deviceDpi));
    }

    private static ToolTip CreatePageToolTip(Control page)
    {
        var toolTip = new ToolTip
        {
            AutoPopDelay = 10_000,
            InitialDelay = 500,
            ReshowDelay = 100,
            ShowAlways = true
        };
        page.Disposed += (_, _) => toolTip.Dispose();
        return toolTip;
    }

    private void BuildWizardProgressPage()
    {
        if (!ShowingQuickInstall)
            WizardHeader(_wizardIsUpgrade ? T("Обновление мода", "Upgrading mod") : T("Установка мода", "Installing mod"),
                WizardModName);
        var page = _page ?? throw new InvalidOperationException("The install wizard page is not available.");
        var cardWidth = PageContentWidth(page);
        var cardTop = ShowingQuickInstall ? GarageHeight(cardWidth) + 20 : 154;
        var card = MakeCard(cardTop, 148, cardWidth);
        Glyph(card, _installCancellationRequested ? "info" : "package",
            20, 24, Theme.Amber, emphasized: true);
        LabelAt(card, _installCancellationRequested
                ? T("Отменяем установку", "Cancelling installation")
                  : ShowingQuickInstall ? T("Устанавливаем мод", "Installing mod")
                  : T("Сохраняем копии и устанавливаем мод", "Backing up files and installing the mod"),
            96, 24, DeviceWidth(card, 96, 24), 34, 21, Theme.Text, bold: true,
            widthInDevicePixels: true);
        LabelAt(card, _installCancellationRequested
                ? T("Дождитесь, пока менеджер проверит итог и сообщит, удалось ли отменить изменения.",
                    "Wait for the manager to report whether it could undo the changes.")
                  : ShowingQuickInstall ? GetDisplayName(_wizardModPath)
                  : T("Дождитесь завершения установки, прежде чем запускать игру.",
                    "Wait for the installation to finish before starting the game."),
            96, 65, DeviceWidth(card, 96, 24), 48, 14, Theme.Muted,
            widthInDevicePixels: true);
        if (!_installCancellationRequested)
        {
            card.Controls.Add(new InstallActivityRail
            {
                Name = "install-activity",
                Location = DpiPoint(24, 117),
                Size = new Size(DeviceWidth(card, 24, 24), ScaleLayoutValue(6, DeviceDpi)),
                BackColor = Theme.Surface
            });
        }

        if (!_installCancellationRequested)
            ButtonAt(page, "wizard-cancel-operation", T("Отменить установку", "Cancel installation"),
                0, cardTop + 164, 250, RequestInstallCancellation, icon: "x", rightAligned: true, rightMargin: 24);
    }

    private void BuildWizardResultPage()
    {
        var operation = _lastOperation;
        var awaiting = operation?.AwaitingProfileSave == true || HasPendingForGame(_wizardGamePath);
        var gameOpenBlocker = operation?.Errors.Any(error => error.Contains("speed.exe", StringComparison.OrdinalIgnoreCase)) == true;
        var continuationError = awaiting && operation is { Success: false } && operation.Errors.Count > 0;
        var rolledBack = string.Equals(operation?.TransactionState, "rolledback", StringComparison.OrdinalIgnoreCase);
        var success = operation?.Success == true;
        var recovery = operation?.RecoveryRequired == true;
        var hasWarnings = operation?.Stages.Any(stage =>
            stage.Status.Equals("CompletedWithWarnings", StringComparison.OrdinalIgnoreCase)) == true;
        var cancelled = operation is { CancellationRequested: true, TimedOut: false, Success: false };
        var backupFailed = operation?.Errors.Any(error =>
            error.StartsWith("Could not back up game saves.", StringComparison.Ordinal)) == true;
        var title = backupFailed ? T("Не удалось сохранить прогресс", "Could not back up saves")
            : awaiting
            ? gameOpenBlocker ? T("Закройте игру", "Close the game")
                : continuationError ? T("Продолжение не завершено", "Continuation did not complete")
                : T("Ожидаем сохранения профилей", "Waiting for profile saves")
            : recovery ? T("Требуется восстановление", "Recovery required")
            : success ? hasWarnings ? T("Мод установлен с предупреждениями", "Mod installed with warnings")
                : _wizardIsUpgrade ? T("Мод обновлён", "Mod upgraded") : T("Мод установлен", "Mod installed")
            : cancelled ? T("Установка отменена", "Installation cancelled")
            : operation?.TimedOut == true ? T("Время установки истекло", "Installation timed out")
            : T("Установка не завершена", "Installation did not complete");

        if (!ShowingQuickInstall)
            WizardHeader(T("Результат установки", "Installation result"), WizardModName);
        var page = _page ?? throw new InvalidOperationException("The install wizard page is not available.");
        var canOpenMods = (recovery || success) && !string.IsNullOrWhiteSpace(_wizardGamePath)
            && string.Equals(NormalizeGamePath(_wizardGamePath), NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase);
        var returnToMod = ReviewingUnlimiter && !awaiting && !recovery;
        var canPlay = success && canOpenMods && !awaiting && !recovery && !hasWarnings && !returnToMod
            && File.Exists(Path.Combine(_gamePath, "speed.exe"));
        var mainText = backupFailed
            ? T("Установка остановлена. Закройте игру, проверьте доступ к сохранениям и свободное место на диске. Затем повторите попытку.",
                "Installation stopped. Close the game, check access to your saves and free disk space, then try again.")
            : awaiting
            ? gameOpenBlocker
                ? T("Закройте игру и нажмите «Продолжить установку».",
                    "Close the game, then choose Continue installation.")
                : continuationError ? DisplayBackendMessage(operation!.Errors[0])
                : T("Запустите игру, сохраните каждый профиль, закройте игру и продолжите установку.",
                    "Launch the game, save every profile, close the game, then continue the installation.")
            : recovery
                ? canOpenMods
                    ? T("Восстановите файлы игры перед повторной установкой.",
                        "Recover the game files before trying to install again.")
                    : T("Выберите папку этой игры на главной, затем откройте «Восстановление» в списке модов.",
                        "Select this game folder on Home, then open Recovery in the mod list.")
            : success
                ? returnToMod && !hasWarnings
                    ? T("Unlimiter установлен. Вернитесь на главную, чтобы проверить и установить выбранный мод.",
                        "Unlimiter is installed. Return Home to check and install your selected mod.")
                : hasWarnings
                    ? T("Откройте подробности, чтобы посмотреть предупреждения.", "Open Details to see the warnings.")
                    : canPlay ? T("Игра готова к запуску. Отключить или удалить мод можно в разделе «Моды».",
                        "You're ready to play. To disable or remove the mod, open Mods.")
                    : operation!.CopiedFiles.Count > 0
                        ? T($"Файлов скопировано: {operation.CopiedFiles.Count}. Игру можно запустить с главной.",
                            $"Files copied: {operation.CopiedFiles.Count}. You can launch the game from Home.")
                        : T("Игру можно запустить с главной.", "You can launch the game from Home.")
            : rolledBack
                ? T("Менеджер отменил изменения в папке игры. Подробности доступны в журнале.",
                    "The manager undid the changes in the game folder. Open Details for the operation log.")
            : cancelled
                ? T("Откройте подробности, чтобы проверить итог отмены.", "Open Details to check the cancellation outcome.")
            : T("Откройте подробности перед повторной установкой.", "Open Details before trying to install again.");
        if (operation?.SavePathChange != null)
            mainText += T("\nПапка сохранений изменилась. Оба пути указаны в «Подробностях».",
                "\nSave folder changed. Open Details to see both paths.");

        var cardWidth = PageContentWidth(page);
        var dpi = DeviceDpi;
        var nextIsSeparate = awaiting || canOpenMods;
        var contentWidth = AvailableDeviceWidth(cardWidth, 96, 24, dpi);
        var titleHeight = Math.Max(ScaleLayoutValue(34, dpi),
            TextLayout.MeasureWrappedHeight(title, Theme.FontForDpi(22, dpi, FontStyle.Bold), contentWidth, 6, dpi));
        var textTop = ScaleLayoutValue(24, dpi) + titleHeight;
        var mainTextHeight = Math.Max(ScaleLayoutValue(28, dpi),
            TextLayout.MeasureWrappedHeight(mainText, Theme.FontForDpi(16, dpi), contentWidth, 6, dpi));
        var buttonY = textTop + mainTextHeight + ScaleLayoutValue(16, dpi);
        var nextButtonY = buttonY + (nextIsSeparate && cardWidth < ScaleLayoutValue(644, dpi)
            ? ScaleLayoutValue(50, dpi) : 0);
        var card = MakeCard(ShowingQuickInstall ? GarageHeight(cardWidth) + 20 : 154, nextButtonY + ScaleLayoutValue(64, dpi),
            cardWidth, heightInDevicePixels: true);
        card.Accent = awaiting || recovery || cancelled || hasWarnings ? Theme.Amber : success ? Theme.Green : Theme.Red;
        Glyph(card, awaiting || cancelled ? "info" : recovery || hasWarnings ? "triangle-alert" : success ? "circle-check" : "circle-x",
            20, 20, card.Accent,
            success: _animateInstallSuccess && success && !awaiting && !recovery && !hasWarnings, emphasized: true);
        _animateInstallSuccess = false;
        LabelAt(card, title, 96, 24, contentWidth, titleHeight, 22, Theme.Text, bold: true,
            widthInDevicePixels: true, heightInDevicePixels: true);
        LabelAt(card, mainText, 96, textTop, contentWidth, mainTextHeight, 16, Theme.Muted,
            widthInDevicePixels: true, heightInDevicePixels: true, yInDevicePixels: true);

        var hasDetails = operation is not null || !string.IsNullOrWhiteSpace(LastOperationLogPath);
        if (canPlay && !ShowingQuickInstall)
            ButtonAt(card, "wizard-result-launch", T("Запустить игру", "Launch game"), 20, buttonY, 182,
                LaunchGame, primary: true, icon: "play", yInDevicePixels: true);
        else
            ButtonAt(card, "wizard-result-home", returnToMod ? T("К своему моду", "Back to mod")
                : ShowingQuickInstall ? T("Другой мод", "Another mod") : T("На главную", "Home"), 20, buttonY, 164,
                () =>
                {
                    if (ShowingQuickInstall && success && !awaiting && !recovery)
                    {
                        _modPath = "";
                        _analysis = null;
                        SaveSettings();
                    }
                    ReturnHomeFromWizard();
                }, primary: returnToMod || !nextIsSeparate && !hasDetails, icon: "house", yInDevicePixels: true);
        if (hasDetails || awaiting)
        {
            ButtonAt(card, "wizard-operation-details", T("Подробности", "Details"),
                nextIsSeparate ? (canPlay ? 214 : 196) : 0, buttonY, 170, ShowOperationDetails, primary: !nextIsSeparate,
                icon: "info", yInDevicePixels: true, rightAligned: !nextIsSeparate, rightMargin: 20);
        }
        if (awaiting)
        {
            ButtonAt(card, "wizard-resume", T("Продолжить установку", "Continue installation"), 0, nextButtonY, 240,
                () => QueueWizardConfirmation(resume: true), primary: true, icon: "arrow-right",
                yInDevicePixels: true, rightAligned: true, rightMargin: 20);
        }
        else if (canOpenMods)
        {
            ButtonAt(card, "wizard-result-mods", recovery ? T("К восстановлению", "Open Recovery")
                    : ShowingQuickInstall ? T("Открыть мои моды", "Open my mods") : T("К списку модов", "Open Mods"),
                0, nextButtonY, 202, () =>
                {
                    _modsView = recovery ? ManagedModsView.Recovery : ManagedModsView.Managed;
                    Navigate("mods");
                }, primary: !returnToMod && (ShowingQuickInstall || !canPlay), icon: recovery ? "rotate-ccw" : "package",
                yInDevicePixels: true, rightAligned: true, rightMargin: 20);
        }
    }

    private void StartInstallWizard()
    {
        if (_analysis != null) OpenInstallReview(_modPath, _analysis);
    }

    private bool ReviewingUnlimiter => !string.IsNullOrWhiteSpace(_wizardReturnModPath);

    private void OpenInstallReview(string source, ReadOnlyAnalysisResult plan)
    {
        if (_currentPage != "home" || _wizardConfirmationOpen || _installOperationRunning || _managerOperationRunning
            || HasPendingForGame(_gamePath)
            || !ManagedModsPolicy.CanAdvanceInstallReview(true, plan.Blocked)
            || !Directory.Exists(_gamePath) || !File.Exists(Path.Combine(_gamePath, "speed.exe"))
            || (!Directory.Exists(source) && !File.Exists(source))
            || !MoveWizard(WizardMove.OpenReview))
            return;

        _wizardGamePath = _gamePath.Trim();
        _wizardModPath = source.Trim();
        // Only the guided Unlimiter dependency opens a review for a different source.
        _wizardReturnModPath = string.Equals(_wizardModPath, _modPath, StringComparison.OrdinalIgnoreCase) ? "" : _modPath;
        _wizardAnalysis = plan;
        _wizardIsUpgrade = plan.RequiresExplicitUpgrade;
        _wizardHasParameters = plan.Questions.Count > 0;
        _installAnswers.Clear();
        _installCheckboxAnswers.Clear();
        foreach (var question in plan.Questions.Where(question =>
                     question.Kind.Equals("checkbox", StringComparison.OrdinalIgnoreCase)))
            _installCheckboxAnswers[question.Id] = "No";
        _wizardValidationError = "";
        _quickInstall = !ReviewingUnlimiter && UseQuickInstall(_wizardAnalysis);
        if (_quickInstall)
        {
            var confirmed = ConfirmWizardOperation(() => ShowOperationConfirmation(
                T("Установить мод?", "Install mod?"),
                T($"Файлов в плане: {_wizardAnalysis.PlannedFileCount}. Мод можно будет удалить в разделе «Мои моды».",
                    $"Files in the plan: {_wizardAnalysis.PlannedFileCount}. You can remove this mod under My mods."),
                T("Установить", "Install"), "package", GetDisplayName(_wizardModPath), _wizardGamePath,
                animateOpening: _pointerAction));
            if (!confirmed || !ReferenceEquals(_analysis, _wizardAnalysis) || IsDisposed || Disposing) return;
            _currentPage = "install";
            _ = RunInstallOperationAsync(resume: false);
            return;
        }
        _currentPage = "install";
        BuildNavigation();
        RenderPage(animate: _pointerAction);
    }

    internal static bool HasValidRequiredInstallAnswer(
        InstallQuestionInfo question,
        IReadOnlyDictionary<string, string> choiceAnswers,
        IReadOnlyDictionary<string, string> checkboxAnswers)
    {
        if (!question.Required || question.Kind.Equals("notice", StringComparison.OrdinalIgnoreCase))
            return true;

        if (question.Kind.Equals("checkbox", StringComparison.OrdinalIgnoreCase))
        {
            return checkboxAnswers.TryGetValue(question.Id, out var checkboxAnswer)
                && (checkboxAnswer.Equals("Yes", StringComparison.OrdinalIgnoreCase)
                    || checkboxAnswer.Equals("No", StringComparison.OrdinalIgnoreCase));
        }

        return question.Options.Count > 0
            && choiceAnswers.TryGetValue(question.Id, out var answer)
            && question.Options.Contains(answer, StringComparer.OrdinalIgnoreCase);
    }

    private int FindFirstInvalidRequiredInstallQuestion()
    {
        if (_wizardAnalysis is null) return -1;
        for (var index = 0; index < _wizardAnalysis.Questions.Count; index++)
        {
            if (!HasValidRequiredInstallAnswer(
                    _wizardAnalysis.Questions[index], _installAnswers, _installCheckboxAnswers))
                return index;
        }
        return -1;
    }

    private string? ValidateInstallAnswers()
    {
        if (_wizardAnalysis is null) return T("Проверка устарела. Вернитесь на главную и проверьте мод.",
            "The check is stale. Return Home and recheck the mod.");

        foreach (var question in _wizardAnalysis.Questions)
        {
            if (!HasValidRequiredInstallAnswer(question, _installAnswers, _installCheckboxAnswers))
            {
                return T($"Выберите вариант для параметра: {question.Prompt}",
                    $"Choose an option for: {question.Prompt}");
            }
        }
        return null;
    }

    private static bool SkipsProfileSave(InstallQuestionInfo question, string option) =>
        question.Prompt.Contains("choose what to do", StringComparison.OrdinalIgnoreCase)
        && option.Contains("No Profiles", StringComparison.OrdinalIgnoreCase);

    private Dictionary<string, string> BuildInstallAnswers()
    {
        var answers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_wizardAnalysis is null) return answers;
        var promptCounts = _wizardAnalysis.Questions
            .GroupBy(question => question.Prompt, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var question in _wizardAnalysis.Questions)
        {
            if (question.Kind.Equals("notice", StringComparison.OrdinalIgnoreCase)) continue;
            string? answer = null;
            if (question.Kind.Equals("checkbox", StringComparison.OrdinalIgnoreCase))
            {
                answer = _installCheckboxAnswers.TryGetValue(question.Id, out var checkboxAnswer)
                    ? checkboxAnswer
                    : "No";
            }
            else if (_installAnswers.TryGetValue(question.Id, out var choice))
            {
                answer = choice;
            }
            if (answer is null) continue;
            answers[question.Id] = answer;
            if (promptCounts[question.Prompt] == 1)
                answers.TryAdd(question.Prompt, answer);

            if (SkipsProfileSave(question, answer))
                answers["__mwmm_skip_profile_save"] = "true";
            if (question.Prompt.Contains("Install wheels with NFSC-Style UV mapping", StringComparison.OrdinalIgnoreCase)
                && answer.Equals("No", StringComparison.OrdinalIgnoreCase))
                answers["__mwmm_skip_optional_wheels"] = "true";
        }
        return answers;
    }

    private async Task ConfirmAndRunInstallAsync(bool? animateOpening = null)
    {
        if (_installOperationRunning || _managerOperationRunning || _currentPage != "install"
            || NextWizardStep(_installWizardStep, WizardMove.StartInstall, _wizardHasParameters,
                _wizardAnalysis is { Blocked: false }) is null) return;
        var validationError = ValidateInstallAnswers();
        if (validationError is not null)
        {
            var invalidQuestionIndex = FindFirstInvalidRequiredInstallQuestion();
            _wizardValidationError = validationError;
            RenderPage(animate: false);
            if (_page is { IsDisposed: false } && invalidQuestionIndex >= 0)
            {
                var questionCard = _page.Controls.Find(
                        $"install-question-card-{invalidQuestionIndex}", searchAllChildren: true)
                    .FirstOrDefault();
                var focusTarget = _page.Controls.Find(
                        $"install-question-{invalidQuestionIndex}-option-0", searchAllChildren: true)
                    .FirstOrDefault()
                    ?? _page.Controls.Find($"install-question-{invalidQuestionIndex}", searchAllChildren: true)
                        .FirstOrDefault()
                    ?? _page.Controls.Find($"install-question-card-{invalidQuestionIndex}", searchAllChildren: true)
                        .FirstOrDefault();
                if (questionCard is not null)
                    _page.AutoScrollPosition = new Point(0, Math.Max(0, questionCard.Top - 154));
                if (focusTarget is { CanFocus: true }) focusTarget.Focus();
            }
            return;
        }
        var message = _wizardIsUpgrade
            ? T("Менеджер откатит текущую установку и установит выбранную версию с резервной копией.",
                "The manager will undo the current installation and install the selected version with a backup.")
            : T("Менеджер установит мод и сохранит копии заменяемых файлов.",
                "The manager will install the mod and back up any files it replaces.");
        if (_wizardAnalysis!.LoaderChoiceAvailable)
            message += _wizardAnalysis.ReplaceLoader
                ? T("\n\nЗаменим загрузчик dinput8.dll с резервной копией. Это может повлиять на другие моды.",
                    "\n\nWe’ll back up and replace dinput8.dll. This may affect other mods.")
                : T("\n\nОставим текущий загрузчик dinput8.dll.", "\n\nWe’ll keep your current dinput8.dll.");
        if (_wizardAnalysis.Questions.Any(q => _installAnswers.TryGetValue(q.Id, out var value) && SkipsProfileSave(q, value)))
            message += T("\n\nВы выбрали No Profiles. Старые сохранения могут не открыться. Продолжайте, только если у вас нет профилей.",
                "\n\nYou chose No Profiles. Existing saves may not load. Continue only if you have no profiles.");
        if (!ConfirmWizardOperation(() => ShowOperationConfirmation(
                _wizardIsUpgrade ? T("Подтвердите обновление", "Confirm upgrade") : T("Подтвердите установку", "Confirm installation"),
                message,
                _wizardIsUpgrade ? T("Обновить", "Upgrade") : T("Установить", "Install"),
                "package", WizardModName, _wizardGamePath, animateOpening: animateOpening)))
            return;

        await RunInstallOperationAsync(resume: false);
    }

    private async Task ConfirmAndResumeAsync(bool? animateOpening = null)
    {
        if (_installOperationRunning || _managerOperationRunning || _installWizardStep != InstallWizardStep.Result
            || !HasPendingForGame(_wizardGamePath)) return;
        var transactionPath = _pendingTransactionPath;
        if (!ConfirmWizardOperation(() => ShowOperationConfirmation(
                T("Продолжить установку", "Continue installation"),
                T("Сохраните каждый профиль и закройте игру. Менеджер продолжит начатую установку.",
                    "Save every profile and close the game. The manager will continue the installation."),
                T("Продолжить", "Continue"), "arrow-right", GetDisplayName(_wizardModPath), _pendingGamePath,
                animateOpening: animateOpening)))
            return;
        if (!string.Equals(transactionPath, _pendingTransactionPath, StringComparison.OrdinalIgnoreCase)
            || !HasPendingForGame(_wizardGamePath)) return;

        _wizardGamePath = _pendingGamePath;
        if (_currentPage == "mods")
        {
            _lastManagerAction = null;
            _lastManagerActionGamePath = "";
        }
        _currentPage = "install";
        await RunInstallOperationAsync(resume: true);
    }

    private bool ShowOperationConfirmation(string title, string body, string confirmText, string icon,
        string? subject = null, string? gameFolder = null, bool destructive = false, bool? animateOpening = null)
    {
        var dpi = DeviceDpi;
        int S(int value) => ScaleLayoutValue(value, dpi);
        using var dialog = CreateStyledDialog(title, 620, 260, animateOpening);
        var textWidth = AvailableDeviceWidth(dialog.ClientSize.Width, 136, 36, dpi);
        var titleHeight = Math.Max(S(32), TextLayout.MeasureWrappedHeight(title,
            Theme.FontForDpi(22, dpi, FontStyle.Bold), textWidth, 4, dpi));
        var bodyY = S(18) + titleHeight + S(4);
        var bodyHeight = TextLayout.MeasureWrappedHeight(body, Theme.FontForDpi(15, dpi), textWidth, 4, dpi);
        var contextY = bodyY + bodyHeight + S(12);
        var hasSubject = !string.IsNullOrWhiteSpace(subject);
        var hasFolder = !string.IsNullOrWhiteSpace(gameFolder);
        var cardHeight = contextY + S((hasSubject ? 27 : 0) + (hasFolder ? 24 : 0) + 8);
        var footerY = S(32) + cardHeight;
        dialog.ClientSize = new Size(dialog.ClientSize.Width, footerY + S(62));
        var color = destructive ? Theme.Red : Theme.Amber;
        var card = AddDialogCard(dialog, S(16), cardHeight, color);
        Glyph(card, icon, 16, 16, color, emphasized: true);
        LabelAt(card, title, 96, 18, textWidth, titleHeight, 22, Theme.Text, bold: true,
            widthInDevicePixels: true, heightInDevicePixels: true);
        LabelAt(card, body, 96, bodyY, textWidth, bodyHeight, 15, Theme.Muted,
            widthInDevicePixels: true, heightInDevicePixels: true, yInDevicePixels: true);
        var hints = CreatePageToolTip(dialog);
        if (hasSubject)
        {
            var subjectLabel = LabelAt(card, subject!, 96, contextY, textWidth, 25, 15, Theme.Text, bold: true,
                widthInDevicePixels: true, yInDevicePixels: true);
            subjectLabel.AutoEllipsis = true;
            hints.SetToolTip(subjectLabel, subject);
            contextY += S(27);
        }
        if (hasFolder)
        {
            var folder = T($"Папка игры · {gameFolder}", $"Game folder · {gameFolder}");
            var folderLabel = LabelAt(card, folder, 96, contextY, textWidth, 24, 13, Theme.Muted,
                widthInDevicePixels: true, yInDevicePixels: true);
            folderLabel.AutoEllipsis = true;
            hints.SetToolTip(folderLabel, folder);
        }

        var cancelWidth = 148;
        var maxConfirmWidth = Math.Max(S(100), dialog.ClientSize.Width - S(48 + cancelWidth));
        var preferredConfirmWidth = MeasureOperationConfirmationButtonWidth(confirmText, dpi);
        var confirmWidth = Math.Min(maxConfirmWidth, preferredConfirmWidth);
        var confirmX = dialog.ClientSize.Width - S(20) - confirmWidth;
        var cancelX = confirmX - S(cancelWidth + 8);
        var confirmed = false;
        var cancelButton = ButtonAt(dialog, "confirm-cancel", T("Отмена", "Cancel"), cancelX, footerY, cancelWidth,
            dialog.Close, icon: "x", xInDevicePixels: true, yInDevicePixels: true);
        dialog.CancelButton = cancelButton;
        dialog.ActiveControl = cancelButton;
        var confirm = ButtonAt(dialog, "confirm-operation", confirmText, confirmX, footerY, confirmWidth,
            () => { confirmed = true; dialog.Close(); }, primary: true, icon: destructive ? "x" : "arrow-right",
            xInDevicePixels: true, widthInDevicePixels: true, yInDevicePixels: true);
        confirm.Destructive = destructive;
        confirm.WrapText = confirmWidth < preferredConfirmWidth;
        dialog.ShowDialog(this);
        return confirmed;
    }

    private DarkDialog CreateStyledDialog(string caption, int width, int height, bool? animateOpening = null)
    {
        var workingArea = Screen.FromControl(this).WorkingArea;
        var preferred = DpiSize(width, height);
        return new DarkDialog
        {
            Text = caption,
            ClientSize = new Size(Math.Min(preferred.Width, workingArea.Width - ScaleLayoutValue(24, DeviceDpi)),
                Math.Min(preferred.Height, workingArea.Height - ScaleLayoutValue(52, DeviceDpi))),
            BackColor = Theme.Bg,
            ForeColor = Theme.Text,
            Font = Theme.FontForDpi(14, DeviceDpi),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
            AnimateOpening = animateOpening ?? _pointerAction
        };
    }

    private Card AddDialogCard(DarkDialog dialog, int top, int height, Color accent = default)
    {
        var card = new Card
        {
            Location = new Point(ScaleLayoutValue(20, DeviceDpi), top),
            Size = new Size(DeviceWidth(dialog, 20, 20), height),
            DpiScaledLayout = true,
            Accent = accent
        };
        dialog.Controls.Add(card);
        return card;
    }

    private void AddDetailsLogCard(DarkDialog dialog, int top, int height, string title, string name, string text)
    {
        var card = AddDialogCard(dialog, top, height);
        LabelAt(card, title, 16, 10, DeviceWidth(card, 16, 16), 32, 17, Theme.Text, bold: true,
            widthInDevicePixels: true).AutoEllipsis = true;
        var log = new DarkLogBox
        {
            Name = name,
            AccessibleName = title,
            Location = DpiPoint(16, 46),
            Size = new Size(DeviceWidth(card, 16, 16), Math.Max(1, height - ScaleLayoutValue(62, DeviceDpi))),
            Multiline = true,
            ReadOnly = true,
            TabStop = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BackColor = Theme.Raised,
            ForeColor = Theme.Text,
            Font = Theme.FontForDpi(13, DeviceDpi),
            Text = text
        };
        Theme.BindFontForDpi(log, 13);
        card.Controls.Add(log);
        log.SelectionStart = 0;
        log.SelectionLength = 0;
    }

    private void AddDetailsFooter(DarkDialog dialog, int top, string text, string copyName, string closeName)
    {
        ButtonAt(dialog, copyName, T("Копировать", "Copy"), 0, top, 136, () => CopyDetailsToClipboard(text),
            yInDevicePixels: true, rightAligned: true, rightMargin: 148);
        var close = ButtonAt(dialog, closeName, T("Закрыть", "Close"), 0, top, 120,
            dialog.Close, yInDevicePixels: true, rightAligned: true, rightMargin: 20);
        dialog.CancelButton = close;
        dialog.ActiveControl = close;
    }

    private void ShowDetailsLogDialog(string caption, string title, string text, string logName, string copyName, string closeName)
    {
        using var dialog = CreateStyledDialog(caption, 760, 490);
        int S(int value) => ScaleLayoutValue(value, DeviceDpi);
        var footerY = dialog.ClientSize.Height - S(58);
        AddDetailsLogCard(dialog, S(16), footerY - S(28), title, logName, text);
        AddDetailsFooter(dialog, footerY, text, copyName, closeName);
        dialog.ShowDialog(this);
    }

    internal static int MeasureOperationConfirmationButtonWidth(string text, int deviceDpi = 96) =>
        Math.Max(ScaleLayoutValue(172, deviceDpi),
            TextRenderer.MeasureText(text, Theme.FontForDpi(14, deviceDpi)).Width
                + ScaleLayoutValue(82, deviceDpi));

    private async Task RunInstallOperationAsync(bool resume)
    {
        if (_installOperationRunning || _managerOperationRunning
            || !MoveWizard(resume ? WizardMove.ResumeInstall : WizardMove.StartInstall,
                resume ? HasPendingForGame(_wizardGamePath) : _wizardAnalysis is { Blocked: false })) return;
        _installOperationRunning = true;
        _installCancellationRequested = false;
        var cancellation = new CancellationTokenSource();
        _installCancellation = cancellation;
        var operationId = ++_installOperationId;
        var transactionToResume = resume ? _pendingTransactionPath : "";
        BuildNavigation();
        RenderPage(animate: false);

        try
        {
            // A pending Home check or Mods refresh may still own the game's mutex.
            _analysisQueue.Cancel();
            await Task.WhenAll(_analysisQueue.Completion, _modsRefreshTask);
            cancellation.Token.ThrowIfCancellationRequested();

            InstallOperationOutcome outcome;
            if (resume)
            {
                outcome = await _installOperationService.ResumeAsync(
                    _wizardGamePath, transactionToResume, cancellation.Token);
            }
            else
            {
                if (_wizardAnalysis is not { } analysis)
                    throw new InvalidOperationException("Проверка отсутствует; повторите проверку.");
                var guided = analysis.BinaryScriptCount > 0 || analysis.VltScriptCount > 0
                    || analysis.Questions.Count > 0;
                outcome = await _installOperationService.InstallAsync(
                    _wizardGamePath,
                    _wizardModPath,
                    analysis.ReplaceConflictingFiles,
                    _wizardIsUpgrade,
                    guided,
                    BuildInstallAnswers(),
                    cancellation.Token,
                    analysis);
            }

            if (operationId != _installOperationId || IsDisposed) return;
            var keepPendingContinuation = ManagedModsPolicy.ShouldKeepPendingContinuation(
                resume, outcome.AwaitingProfileSave, outcome.RecoveryRequired, outcome.TransactionState, outcome.Success);
            var game = NormalizeGamePath(_wizardGamePath);
            if (keepPendingContinuation)
            {
                _pendingGamePath = _wizardGamePath;
                _pendingModPath = _wizardModPath;
                _pendingTransactionPath = string.IsNullOrWhiteSpace(outcome.TransactionPath)
                    ? transactionToResume : outcome.TransactionPath;
                if (string.IsNullOrWhiteSpace(_pendingTransactionPath))
                {
                    outcome = outcome with
                    {
                        RecoveryRequired = true,
                        Errors = outcome.Errors.Append(T(
                            "Не удалось найти незавершённую установку. Проверьте вкладку «Восстановление».",
                            "The unfinished installation could not be found. Check the Recovery tab.")).ToArray()
                    };
                }
                else if (ReviewingUnlimiter)
                    _pendingDependencies[game] = new(NormalizeGamePath(_pendingTransactionPath), _wizardReturnModPath);
            }
            else if (HasPendingForGame(_wizardGamePath))
            {
                if (resume && ReviewingUnlimiter) _modPath = _wizardReturnModPath;
                _pendingDependencies.Remove(game);
                _pendingGamePath = "";
                _pendingTransactionPath = "";
                _pendingModPath = "";
            }
            RecordOperation(WizardModName, outcome);
            _modsLoadedForGamePath = "";
            _modsStatusMessage = "";
            _highlightTransaction = outcome.Success && !outcome.RecoveryRequired && !keepPendingContinuation
                ? outcome.TransactionPath : null;
            if (!keepPendingContinuation && !_closeAfterInstallOperation)
                RequestReadOnlyAnalysis();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            RecordOperation(WizardModName, new InstallOperationOutcome(false, false, false, "", [],
                [T("Установка отменена. Файлы игры остались прежними.",
                    "Installation cancelled. The game files are unchanged.")],
                [], [], -1, true, false, T("Установка не началась.", "Installation did not start."), ""));
        }
        catch (Exception ex)
        {
            RecordOperation(WizardModName, new InstallOperationOutcome(false, false, false, "", [], [ex.Message], [], [],
                -1, cancellation.IsCancellationRequested, false, ex.ToString(), ""));
        }
        finally
        {
            if (ReferenceEquals(_installCancellation, cancellation)) _installCancellation = null;
            cancellation.Dispose();
            _installOperationRunning = false;
            MoveWizard(WizardMove.ShowResult);
            BuildNavigation();
            if (_closeAfterInstallOperation && !IsDisposed)
            {
                _closeAfterInstallOperation = false;
                BeginInvoke(new Action(Close));
            }
            else if (!IsDisposed && _currentPage == "install")
            {
                _animateInstallSuccess = _lastOperation?.Success == true;
                RenderPage(animate: false);
            }
        }
    }

    private void RequestInstallCancellation()
    {
        if (!_installOperationRunning || _installCancellationRequested) return;
        _installCancellationRequested = true;
        _installCancellation?.Cancel();
        if (!IsDisposed && _currentPage == "install") RenderPage(animate: false);
    }

    private void ReturnHomeFromWizard()
    {
        if (_installOperationRunning) return;
        _currentPage = "home";
        BuildNavigation();
        RenderPage();
        // Successful setup already queued the original archive for analysis on the result page.
        if (!HasPendingForGame(_gamePath) && !(ReviewingUnlimiter
            && _installWizardStep == InstallWizardStep.Result && _lastOperation?.Success == true))
            RequestReadOnlyAnalysis();
        _ = RefreshManagedModsAsync();
    }

    private void StartResumeWizard()
    {
        if (!PreparePausedWizard()) return;
        _lastOperation = null;
        _currentPage = "install";
        BuildNavigation();
        RenderPage();
    }

    private void RecordOperation(string modName, InstallOperationOutcome outcome)
    {
        _lastOperation = outcome;
        _lastOperationModName = modName;
        _settings.LastOperationLogPath = outcome.OperationLogPath;
        _settings.LastOperationTransactionPath = outcome.TransactionPath;
        SaveSettings();
        // Recommended fixes finish on Home or Mods without a wizard result page.
        if (_currentPage != "install" && !_closeAfterManagerOperation && outcome.SavePathChange is { } paths)
            MessageBox.Show(this, InstallSavePathDetails(paths), modName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private string InstallSavePathDetails((string Previous, string Current) paths) =>
        T("Папка сохранений изменилась. Прежние сохранения остались на месте.",
            "Save folder changed. Your existing saves have not moved.")
        + Environment.NewLine + T("Прежняя папка: ", "Previous folder: ") + paths.Previous
        + Environment.NewLine + T("Текущая папка: ", "Current folder: ") + paths.Current;

    // Opening a paused installation from the inventory must not expose another transaction's log.
    private string LastOperationLogPath => _currentPage == "install" && _lastOperation is null
        && !string.Equals(_settings.LastOperationTransactionPath, _pendingTransactionPath, StringComparison.OrdinalIgnoreCase)
        ? "" : _settings.LastOperationLogPath;

    private string GetOperationDetailsText()
    {
        var details = _lastOperation?.Details ?? "";
        var logPath = LastOperationLogPath;
        if (string.IsNullOrWhiteSpace(details) && File.Exists(logPath))
        {
            try { details = File.ReadAllText(logPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { details = ex.Message; }
        }
        if (string.IsNullOrWhiteSpace(details))
            details = T("Подробный журнал ещё не сохранён.", "No detailed operation log has been saved yet.");
        if (_lastOperation is { } operation)
        {
            var summary = new List<string>();
            if (operation.SavePathChange is { } paths)
                summary.Add(InstallSavePathDetails(paths));
            if (!string.IsNullOrWhiteSpace(operation.TransactionPath))
                summary.Add(T($"Транзакция ({operation.TransactionState}): {operation.TransactionPath}",
                    $"Transaction ({operation.TransactionState}): {operation.TransactionPath}"));
            summary.AddRange(operation.Stages.Select(stage => $"{stage.Stage}: {stage.Status}"));
            summary.AddRange(operation.Errors.Select(DisplayBackendMessage));
            if (summary.Count > 0)
                details = string.Join(Environment.NewLine, summary) + Environment.NewLine + Environment.NewLine + details;
        }
        const int maxDisplayChars = 500_000;
        if (details.Length > maxDisplayChars)
            details = details[..maxDisplayChars] + Environment.NewLine + T("…журнал усечён в окне; полный файл сохранён отдельно.",
                "…display truncated; the full log is saved separately.");
        return string.IsNullOrWhiteSpace(logPath) ? details
            : details + Environment.NewLine + Environment.NewLine + T("Файл журнала: ", "Log file: ") + logPath;
    }

    private void ShowOperationDetails() =>
        ShowDetailsLogDialog(T("Подробности операции", "Operation details"),
            T("Журнал установки", "Installation log"), GetOperationDetailsText(),
            "operation-details-log", "copy-operation-details", "close-operation-details");

    private string GetOperationSummary(InstallOperationOutcome outcome)
    {
        if (outcome.AwaitingProfileSave && outcome.Errors.Any(error =>
                error.Contains("speed.exe", StringComparison.OrdinalIgnoreCase)))
            return T("Игра запущена — закройте её и продолжите установку", "The game is running — close it and continue installation");
        if (outcome.AwaitingProfileSave)
            return T("Ожидает сохранения профилей", "Waiting for profile saves");
        if (outcome.RecoveryRequired)
            return T("Требуется восстановление", "Recovery required");
        if (outcome.Success)
        {
            var suffix = outcome.Stages.Any(stage =>
                stage.Status.Equals("CompletedWithWarnings", StringComparison.OrdinalIgnoreCase))
                ? T("установлен с предупреждениями", "installed with warnings")
                : T("мод установлен", "installed");
            return $"{_lastOperationModName} · {suffix}";
        }
        if (outcome.TimedOut)
            return T("Время установки истекло", "Installation timed out");
        if (outcome.CancellationRequested)
            return T("Установка отменена", "Installation cancelled");
        return T("Операция не завершена", "Operation did not complete");
    }

    private void SelectModsView(ManagedModsView view)
    {
        if (_managerOperationRunning || view == _modsView) return;
        _modsView = view;
        _recommendedMessage = "";
        _modsStatusMessage = "";
        UpdateModsPage();
    }

    private Task RefreshManagedModsAsync(bool duringManagerAction = false, bool force = false)
    {
        if ((!force && _modsLoading) || _installOperationRunning || (_managerOperationRunning && !duringManagerAction)
            || string.IsNullOrWhiteSpace(_gamePath)) return Task.CompletedTask;

        var requestedGamePath = NormalizeGamePath(_gamePath);
        var requestId = ++_modsRefreshRequestId;
        _modsRefreshTask = LoadManagedModsAsync(_modsRefreshTask, requestedGamePath, requestId, duringManagerAction);
        return _modsRefreshTask;
    }

    private async Task LoadManagedModsAsync(Task previousRefresh, string requestedGamePath, int requestId,
        bool duringManagerAction)
    {
        _modsLoading = true;
        _modsLoadError = "";
        if (!duringManagerAction) _modsStatusMessage = "";
        UpdateModsPage();

        try
        {
            // Serialize access to the game directory. A failed report belongs to its own request.
            try { await previousRefresh; }
            catch (Exception error) { Trace.WriteLine(error); }
            await _analysisQueue.Completion;
            if (requestId != _modsRefreshRequestId || IsDisposed || _installOperationRunning
                || !string.Equals(requestedGamePath, NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase)) return;
            var entries = await _managedModsService.LoadAsync(requestedGamePath, CancellationToken.None).ConfigureAwait(true);
            if (requestId != _modsRefreshRequestId || IsDisposed || _installOperationRunning
                || !string.Equals(requestedGamePath, NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase)) return;
            _managedMods = entries;
            _modsLoadedForGamePath = requestedGamePath;
            var previousPending = (_pendingGamePath, _pendingTransactionPath, _pendingModPath);
            var pending = entries.FirstOrDefault(entry => entry.CanContinue);
            var continuationEnded = pending is null && HasPendingForGame(requestedGamePath);
            if (_pendingDependencies.TryGetValue(requestedGamePath, out var dependency)
                && !entries.Any(entry => string.Equals(NormalizeGamePath(entry.TransactionPath),
                    dependency.TransactionPath, StringComparison.OrdinalIgnoreCase)
                    && entry.State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)))
                _pendingDependencies.Remove(requestedGamePath);
            if (pending is not null)
            {
                _pendingGamePath = requestedGamePath;
                _pendingTransactionPath = pending.TransactionPath;
                _pendingModPath = pending.SourcePath;
            }
            else if (continuationEnded)
            {
                _pendingGamePath = "";
                _pendingTransactionPath = "";
                _pendingModPath = "";
            }
            if (continuationEnded && !_managerOperationRunning)
                RequestReadOnlyAnalysis();
            else if (previousPending != (_pendingGamePath, _pendingTransactionPath, _pendingModPath))
                UpdateHomePage();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or JsonException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            if (requestId != _modsRefreshRequestId || IsDisposed
                || !string.Equals(requestedGamePath, NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase)) return;
            _modsLoadError = ex.Message;
            _managedMods = [];
            _modsLoadedForGamePath = requestedGamePath;
        }
        finally
        {
            if (requestId == _modsRefreshRequestId)
            {
                _modsLoading = false;
                UpdateModsPage();
                if (!IsDisposed && !Disposing) UpdateHomePage();
            }
        }
    }

    private void AddModsStateCard(FlowLayoutPanel rows, string title, string details, int width, string icon, Color ink)
    {
        var card = new Card
        {
            Name = "mods-state-card",
            Size = new Size(Math.Max(ScaleLayoutValue(320, DeviceDpi), width), ScaleLayoutValue(112, DeviceDpi)),
            Margin = new Padding(0, 0, 0, ScaleLayoutValue(10, DeviceDpi)),
            DpiScaledLayout = true
        };
        Glyph(card, icon, 20, 22, ink, spinning: icon == "loader-circle", emphasized: true);
        var textWidth = DeviceWidth(card, 96, 24);
        LabelAt(card, title, 96, 19, textWidth, 30, 19, Theme.Text, bold: true,
            widthInDevicePixels: true).AutoEllipsis = true;
        LabelAt(card, details, 96, 55, textWidth, 42, 14, Theme.Muted,
            widthInDevicePixels: true).AutoEllipsis = true;
        rows.Controls.Add(card);
    }

    private static (int StatusX, int ActionsX) GetModColumnStarts(int rowWidth, int dpi)
    {
        var actionsX = rowWidth - ScaleLayoutValue(312, dpi);
        var left = ScaleLayoutValue(64, dpi);
        var statusX = left + Math.Max(0, (actionsX - left - ScaleLayoutValue(16, dpi)) * 54 / 100);
        return (statusX, actionsX);
    }

    private static bool UsesCompactModRows(int rowWidth, int dpi) => rowWidth < ScaleLayoutValue(708, dpi);

    private Card CreateManagedModRow(int width, ModManagerEntry entry, int index, ToolTip toolTip)
    {
        var dpi = DeviceDpi;
        var compact = UsesCompactModRows(width, dpi);
        var buttonY = compact ? 112 : 23;
        var card = new Card
        {
            Name = $"managed-mod-row-{index}",
            Tag = entry,
            Size = new Size(width, ScaleLayoutValue(compact ? 168 : 88, dpi)),
            Margin = new Padding(0, 0, 0, ScaleLayoutValue(8, DeviceDpi)),
            DpiScaledLayout = true
        };
        var hasHealthWarning = entry.IsRecovery || entry.IsFileDrift;
        var statusColor = GetManagedModStateColor(entry);
        Glyph(card, hasHealthWarning ? "triangle-alert" : "package", 12, 21,
            hasHealthWarning ? statusColor : Theme.Muted);
        var nameLabel = new WrappedModTitle
        {
            Text = entry.Name,
            Location = DpiPoint(64, 7),
            Size = DpiSize(120, 46),
            Font = Theme.FontForDpi(17, dpi, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            UseMnemonic = false
        };
        Theme.BindFontForDpi(nameLabel, 17, FontStyle.Bold);
        card.Controls.Add(nameLabel);
        var filesText = T($"{entry.InstalledUtc.ToLocalTime():d} · Файлов: {entry.DirectFiles}",
            $"{entry.InstalledUtc.ToLocalTime():d} · Files: {entry.DirectFiles}");
        var metaLabel = LabelAt(card, filesText, 64, 48, 120, 23, 13, Theme.Muted);
        var status = GetManagedModStatus(entry);
        var statusParts = status.Split(" · ", 2, StringSplitOptions.None);
        var badgeText = entry.IsFileDrift ? T("Файлы изменены", "Files changed")
            : entry.CanContinue ? T("Пауза для профилей", "Waiting for profiles") : statusParts[0];
        var reason = entry.IsFileDrift ? status : entry.IsRecovery ? GetManagedModHealthSecondaryLine(entry)
            : entry.StateChangeIssue.Length > 0 ? DisplayBackendMessage(entry.StateChangeIssue)
            : entry.EnableIssues.Contains("Another version of this mod is already installed.")
                ? T("Установлена другая версия", "Another version is installed")
            : entry.EnableIssues.Contains("Restoring this mod would leave all its files overridden by other installed mods.")
                ? T("Файлы заняты другими модами", "Overridden by other mods")
            : entry.EnableIssues.FirstOrDefault() is { } issue ? DisplayBackendMessage(issue)
            : entry.IsHistory && !entry.CanEnable && !entry.CanRemove
                ? T("Нет копии для возврата", "No restore copy available")
            : statusParts.Length > 1 ? statusParts[1] : "";
        var badge = new StateBadge
        {
            Text = badgeText,
            AccessibleName = badgeText,
            BackColor = Theme.Surface,
            Indicator = statusColor,
            Font = Theme.FontForDpi(13, dpi, FontStyle.Bold)
        };
        Theme.BindFontForDpi(badge, 13, FontStyle.Bold);
        card.Controls.Add(badge);
        var reasonLabel = LabelAt(card, reason, 0, 57, 120, 30, 12, Theme.Muted);
        reasonLabel.Visible = reason.Length > 0;
        foreach (var label in new[] { nameLabel, metaLabel, reasonLabel })
        {
            label.AutoEllipsis = !ReferenceEquals(label, nameLabel);
            label.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            if (label.Text.Length > 0) toolTip.SetToolTip(label, label.Text);
        }
        toolTip.SetToolTip(badge, hasHealthWarning && reason.Length > 0
            ? $"{badgeText}{Environment.NewLine}{reason}" : status);

        var badgeWidth = TextRenderer.MeasureText(badgeText, badge.Font).Width + ScaleLayoutValue(28, dpi);
        var inlineBadge = compact && reason.Length == 0 && badgeWidth + ScaleLayoutValue(396, dpi) <= width;
        if (inlineBadge)
        {
            buttonY = 76;
            card.Height = ScaleLayoutValue(132, dpi);
        }
        var nameWidth = TextRenderer.MeasureText(entry.Name, nameLabel.Font).Width;
        void LayoutLabels()
        {
            var (statusX, actionsX) = GetModColumnStarts(card.ClientSize.Width, dpi);
            nameLabel.Width = metaLabel.Width = compact ? DeviceWidth(card, 64, 20) : Math.Max(1, statusX - ScaleLayoutValue(80, dpi));
            var wraps = nameWidth > nameLabel.Width;
            nameLabel.Top = ScaleLayoutValue(wraps ? 7 : 13, dpi);
            nameLabel.Height = ScaleLayoutValue(wraps ? 46 : 32, dpi);
            metaLabel.Top = ScaleLayoutValue(wraps ? 55 : 46, dpi);
            if (compact)
            {
                badge.SetBounds(ScaleLayoutValue(64, dpi), ScaleLayoutValue(inlineBadge ? buttonY + 7 : 80, dpi),
                    Math.Min(badgeWidth, nameLabel.Width), ScaleLayoutValue(28, dpi));
                reasonLabel.Location = new Point(badge.Right + ScaleLayoutValue(8, dpi), ScaleLayoutValue(83, dpi));
                reasonLabel.Height = ScaleLayoutValue(24, dpi);
                reasonLabel.Width = Math.Max(1, card.ClientSize.Width - reasonLabel.Left - ScaleLayoutValue(20, dpi));
                return;
            }
            var statusWidth = Math.Max(1, actionsX - statusX - ScaleLayoutValue(18, dpi));
            badge.SetBounds(statusX, ScaleLayoutValue(reason.Length == 0 ? 30 : 17, dpi),
                Math.Min(badgeWidth, statusWidth), ScaleLayoutValue(28, dpi));
            reasonLabel.Left = statusX;
            reasonLabel.Width = statusWidth;
        }
        card.SizeChanged += (_, _) => LayoutLabels();
        LayoutLabels();

        var primary = GetPrimaryModAction(entry);
        var showRemove = entry.CanRemove && entry.RemoveCommand == "remove" && entry.RestorableFiles > 0;
        if (primary is not null)
        {
            ButtonAt(card, $"mods-action-{index}", primary.Value.Label,
                0, buttonY, showRemove ? 132 : 174,
                () => QueueManagedRowAction(entry, primary.Value.Command, primary.Value.Label),
                primary: primary.Value.Command is "recover" or "resume",
                centerText: showRemove,
                icon: showRemove ? "" : primary.Value.Command switch
                {
                    "resume" => "arrow-right",
                    "recover" => "rotate-ccw",
                    "details" => "info",
                    _ => "power"
                },
                enabled: !_modsLoading && !_managerOperationRunning, rightAligned: true,
                rightMargin: primary.Value.Command == "details" ? 20 : showRemove ? 180 : 76);
        }
        if (showRemove)
        {
            var label = T("Удалить", "Remove");
            var remove = ButtonAt(card, $"mods-remove-{index}", label, 0, buttonY, 98,
                () => QueueManagedRowAction(entry, "remove", label),
                enabled: !_modsLoading && !_managerOperationRunning, centerText: true, rightAligned: true, rightMargin: 72);
            remove.Destructive = true;
            remove.AccessibleName = T($"Удалить {entry.Name}", $"Remove {entry.Name}");
            toolTip.SetToolTip(remove, T("Удалить мод и восстановить файлы игры", "Remove this mod and restore the game files"));
        }
        if (primary?.Command != "details")
        {
            var actionsButton = ButtonAt(card, $"mods-more-{index}", primary is null && !showRemove ? T("Подробнее", "Details") : "",
                0, buttonY, primary is null && !showRemove ? 150 : 44,
                () => QueueManagedRowAction(entry, "details", ""),
                icon: "info", enabled: !_modsLoading && !_managerOperationRunning,
                rightAligned: true, rightMargin: 20);
            actionsButton.AccessibleName = T($"Подробнее о {entry.Name}", $"Details for {entry.Name}");
            toolTip.SetToolTip(actionsButton, actionsButton.AccessibleName);
        }
        return card;
    }

    private (string Command, string Label)? GetPrimaryModAction(ModManagerEntry entry)
    {
        if (entry.CanContinue) return ("resume", T("Продолжить", "Continue"));
        if (entry.CanRunRecovery) return ("recover", T("Восстановить", "Recover"));
        if (entry.IsFileDrift || entry.IsRecovery)
            return ("details", T("Подробнее", "Details"));
        if (entry.CanDisable) return ("disable", T("Отключить", "Disable"));
        if (entry.CanEnable) return ("enable", entry.State == "rolledback" ? T("Вернуть мод", "Restore mod") : T("Включить", "Enable"));
        return null;
    }

    private static Color GetManagedModStateColor(ModManagerEntry entry) =>
        entry.IsRecovery || entry.IsFileDrift ? Theme.Amber
        : entry.Health == ManagedModHealth.NoChanges ? Theme.Muted
        : entry.State.Equals("installed", StringComparison.OrdinalIgnoreCase) ? Theme.Green
        : entry.State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase) ? Theme.Amber
        : Theme.Muted;

    private string GetManagedModStatus(ModManagerEntry entry)
    {
        if (entry.Health == ManagedModHealth.Drifted)
            return GetManagedModHealthReason(entry);
        if (entry.Health == ManagedModHealth.Damaged)
            return entry.CanRunRecovery
                ? T("Нужно восстановление", "Recovery needed")
                : T("Восстановление недоступно", "Recovery unavailable");
        if (entry.Health == ManagedModHealth.Unreadable)
            return T("Не удалось прочитать данные установки", "Install data could not be read");
        if (entry.Health == ManagedModHealth.NoChanges)
            return T("Файлы игры не изменены", "No game files were changed");
        if (entry.Health == ManagedModHealth.Unknown)
            return T("Состояние не проверено", "State not verified");
        if (entry.StateChangeIssue.Length > 0)
            return T("Зависимость · см. подробности", "Dependency · see details");

        return entry.State.ToLowerInvariant() switch
        {
            "installed" => T("Установлен", "Installed"),
            "disabled" when entry.EnableIssues.Count > 0 => T("Отключён · включение недоступно", "Disabled · cannot be enabled"),
            "disabled" => T("Отключён", "Disabled"),
            "rolledback" when entry.EnableIssues.Count > 0 => T("Удалён · сохранённая версия недоступна", "Removed · saved version unavailable"),
            "rolledback" => T("Удалён", "Removed"),
            "awaiting-profile-save" => T("Ожидает сохранения профилей", "Waiting for profile saves"),
            "legacy" => T("Старая запись", "Legacy entry"),
            _ => entry.Status
        };
    }

    private string GetManagedModHealthReason(ModManagerEntry entry)
    {
        var code = entry.HealthReasons.FirstOrDefault() ?? "";
        return code switch
        {
            "file-missing" => T("Файл игры отсутствует", "A game file is missing"),
            "changed-by-other-mod" => T("Файл изменён другим модом", "A file was changed by another mod"),
            "file-changed" => T("Файл изменён после установки", "A file changed after installation"),
            "transaction-integrity" => T("Резервные данные не прошли проверку", "Backup data did not pass validation"),
            "unfinished-state-change" => T("Предыдущее действие не завершилось", "A previous action did not finish"),
            "transaction-metadata" => T("Данные установки повреждены", "Installation data is damaged"),
            "after-state-unavailable" => T("Невозможно проверить сохранённое состояние файлов", "The saved file state could not be verified"),
            "unknown-state" => T("Не удалось определить состояние установки", "The install state could not be determined"),
            "transaction-data-unreadable" => T("Не удалось прочитать запись установки", "The installation record could not be read"),
            _ => entry.IsFileDrift
                ? T("Файл отличается от сохранённой версии", "A file differs from the saved version")
                : T("Данные установки повреждены", "Installation data is damaged")
        };
    }

    private string GetManagedModHealthSecondaryLine(ModManagerEntry entry)
    {
        if (entry.IsFileDrift)
            return T("Изменения заблокированы · проверьте подробности", "File actions are paused · review details");
        if (entry.IsRecovery) return GetManagedModHealthReason(entry);
        return T("Безопасное действие недоступно · проверьте подробности", "No safe action is available · review details");
    }

    private void QueueManagedRowAction(ModManagerEntry entry, string command, string label)
    {
        var animate = _pointerAction;
        BeginInvoke(() =>
        {
            if (_modsLoading || _managerOperationRunning || _installOperationRunning) return;
            _ = command == "details" ? ShowManagedModDetailsAsync(entry, animate)
                : RunManagedModActionAsync(command, label, entry, animate);
        });
    }

    private async Task ShowManagedModDetailsAsync(ModManagerEntry entry, bool? animateOpening = null)
    {
        var requestedCommand = "";
        var animateConfirmation = false;
        var dpi = DeviceDpi;
        int S(int value) => ScaleLayoutValue(value, dpi);
        using var dialog = CreateStyledDialog(T("Подробности мода", "Mod details"), 760, 506, animateOpening);
        var info = AddDialogCard(dialog, S(16), S(150));
        var status = GetManagedModStatus(entry);
        var color = GetManagedModStateColor(entry);
        Glyph(info, entry.IsRecovery || entry.IsFileDrift ? "triangle-alert" : "package", 16, 18,
            color, emphasized: true);
        var nameWidth = DeviceWidth(info, 96, 20);
        var name = new WrappedModTitle
        {
            Text = entry.Name,
            Location = DpiPoint(96, 16),
            Size = new Size(nameWidth, S(52)),
            Font = Theme.FontForDpi(22, dpi, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            UseMnemonic = false
        };
        Theme.BindFontForDpi(name, 22, FontStyle.Bold);
        info.Controls.Add(name);
        var hints = CreatePageToolTip(dialog);
        hints.SetToolTip(name, entry.Name);
        var badge = new StateBadge
        {
            Text = status,
            AccessibleName = status,
            BackColor = Theme.Surface,
            Indicator = color,
            Font = Theme.FontForDpi(13, dpi, FontStyle.Bold),
            Location = DpiPoint(96, 73)
        };
        badge.Size = new Size(Math.Min(nameWidth, TextRenderer.MeasureText(status, badge.Font).Width + S(28)), S(28));
        Theme.BindFontForDpi(badge, 13, FontStyle.Bold);
        info.Controls.Add(badge);
        hints.SetToolTip(badge, status);
        var stats = T($"Файлов мода: {entry.DirectFiles} · Можно вернуть: {entry.RestorableFiles} · Добавлен: {entry.InstalledUtc.ToLocalTime():g}",
            $"Mod files: {entry.DirectFiles} · Restorable: {entry.RestorableFiles} · Added: {entry.InstalledUtc.ToLocalTime():g}");
        var statsLabel = LabelAt(info, stats, 96, 111, nameWidth, 25, 13, Theme.Muted, widthInDevicePixels: true);
        statsLabel.AutoEllipsis = true;
        hints.SetToolTip(statsLabel, stats);

        var detailLines = new List<string>();
        if (entry.Health is ManagedModHealth.Drifted or ManagedModHealth.Damaged
            or ManagedModHealth.Unreadable or ManagedModHealth.Unknown)
        {
            detailLines.Add(GetManagedModHealthReason(entry));
            detailLines.Add(GetManagedModHealthSecondaryLine(entry));
            detailLines.Add("");
        }
        detailLines.Add(T("Источник", "Source"));
        detailLines.Add(entry.SourcePath);
        detailLines.Add("");
        detailLines.Add(T("Резервные копии и журнал", "Backups and operation log"));
        detailLines.Add(entry.TransactionPath);
        if (entry.RecoveryIssues.Count > 0)
        {
            detailLines.Add("");
            detailLines.Add(T("Проблемы восстановления:", "Recovery issues:"));
            detailLines.AddRange(entry.RecoveryIssues.Select(issue => "• " + issue));
        }
        if (entry.StateChangeIssue.Length > 0)
        {
            detailLines.Add("");
            detailLines.Add(DisplayBackendMessage(entry.StateChangeIssue));
        }
        if (entry.EnableIssues.Count > 0)
        {
            detailLines.Add("");
            detailLines.Add(T("Почему нельзя включить:", "Why this mod cannot be enabled:"));
            detailLines.AddRange(entry.EnableIssues.Select(issue => "• " + DisplayBackendMessage(issue)));
        }
        var body = string.Join(Environment.NewLine, detailLines);
        var actions = new List<(string Command, string Label, string Icon, bool Primary, bool Destructive)>();
        if (entry.CanDisable) actions.Add(("disable", T("Отключить", "Disable"), "power", false, false));
        if (entry.CanEnable) actions.Add(("enable", entry.IsHistory ? T("Вернуть мод", "Restore mod")
            : T("Включить", "Enable"), "power", true, false));
        if (entry.CanContinue) actions.Add(("resume", T("Продолжить", "Continue"), "arrow-right", true, false));
        if (entry.CanRunRecovery) actions.Add(("recover", T("Восстановить", "Recover"), "rotate-ccw", true, false));
        if (entry.CanRemove)
            actions.Add((entry.RemoveCommand, entry.RestorableFiles == 0
                ? T("Убрать запись", "Retire entry") : T("Удалить мод", "Remove mod"), "rotate-ccw", false, true));
        if (entry.CanForget)
            actions.Add(("forget", T("Удалить из списка", "Remove from list"), "x", false, true));

        var footerWidth = DeviceWidth(dialog, 20, 20);
        var positioned = new List<(int X, int Y, int Width)>();
        var x = 0;
        var y = 0;
        foreach (var action in actions)
        {
            var width = Math.Min(footerWidth, Math.Max(S(132),
                TextRenderer.MeasureText(action.Label, Theme.FontForDpi(14, dpi)).Width + S(64)));
            if (x > 0 && x + width > footerWidth)
            {
                x = 0;
                y += S(50);
            }
            positioned.Add((S(20) + x, y, width));
            x += width + S(8);
        }
        var finalRow = y + (x + S(264) > footerWidth ? S(50) : 0);
        var contentHeight = Math.Max(dialog.ClientSize.Height, S(392) + finalRow);
        if (contentHeight > dialog.ClientSize.Height)
        {
            dialog.AutoScroll = true;
            dialog.AutoScrollMinSize = new Size(0, contentHeight);
        }
        var footerY = contentHeight - S(58) - finalRow;
        var detailsY = info.Bottom + S(12);
        AddDetailsLogCard(dialog, detailsY, footerY - detailsY - S(12),
            T("Сведения об установке", "Installation details"), "managed-mod-details-log", body);

        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var (left, top, width) = positioned[i];
            var button = ButtonAt(dialog, "managed-detail-action-" + action.Command, action.Label, left, footerY + top,
                width, () =>
                {
                    requestedCommand = action.Command;
                    animateConfirmation = _pointerAction;
                    dialog.Close();
                }, primary: action.Primary, icon: action.Icon, xInDevicePixels: true,
                yInDevicePixels: true, widthInDevicePixels: true);
            button.Destructive = action.Destructive;
        }
        var copyText = string.Join(Environment.NewLine, entry.Name, status, stats, "", body);
        AddDetailsFooter(dialog, footerY + finalRow, copyText, "copy-managed-mod-details", "close-managed-mod-details");
        dialog.ShowDialog(this);

        if (!string.IsNullOrWhiteSpace(requestedCommand))
        {
            await Task.Yield();
            var label = requestedCommand switch
            {
                "disable" => T("Отключить", "Disable"),
            "enable" => entry.IsHistory ? T("Вернуть мод", "Restore mod") : T("Включить", "Enable"),
                "resume" => T("Продолжить установку", "Continue installation"),
                "recover" => T("Восстановить", "Recover"),
                "forget" => T("Удалить из списка", "Remove from list"),
                _ => T("Удалить и восстановить файлы", "Remove and restore files")
            };
            await RunManagedModActionAsync(requestedCommand, label, entry, animateConfirmation);
        }
    }

    private async Task RunManagedModActionAsync(string command, string label, ModManagerEntry entry,
        bool? animateConfirmation = null)
    {
        if (_installOperationRunning || _managerOperationRunning) return;
        if (command == "resume")
        {
            if (!entry.CanContinue || string.IsNullOrWhiteSpace(entry.TransactionPath)) return;
            _pendingGamePath = _gamePath;
            _pendingTransactionPath = entry.TransactionPath;
            _pendingModPath = entry.SourcePath;
            if (!PreparePausedWizard()) return;
            SaveSettings();
            await ConfirmAndResumeAsync(animateConfirmation);
            return;
        }
        var body = command switch
        {
            "enable" when entry.IsHistory => T("Менеджер вернёт сохранённую версию мода в папку игры.",
                "The manager will restore the saved version of this mod to the game folder."),
            "remove" when entry.RestorableFiles == 0 =>
                T("Менеджер отметит установку как удалённую. Все файлы игры сохранятся.",
                    "The manager will mark this installation as removed and keep all game files."),
            "disable" => T("Менеджер отключит мод. Вы сможете включить его снова.",
                "The manager will disable the mod. You can enable it again."),
            "enable" => T("Менеджер включит выбранный мод.", "The manager will enable the selected mod."),
            "recover" when entry.State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
                => T("Менеджер откатит незавершённую установку и вернёт файлы игры из резервных копий.",
                    "The manager will roll back the unfinished installation and restore game files from backups."),
            "recover" => T("Менеджер попробует восстановить файлы игры по сохранённым данным.",
                "The manager will try to restore the game files using the saved data."),
            "forget" => T("Менеджер навсегда удалит запись, историю и резервные копии мода.",
                "The manager will permanently delete the mod entry, its history and backups."),
            _ => T("Менеджер удалит мод и вернёт предыдущие версии файлов. Общие файлы других модов останутся в игре.",
                "The manager will remove the mod and restore previous files. Shared files needed by other mods will stay in the game.")
        };
        var forgetBackups = ManagedModsPolicy.ShouldAutoForgetAfterRemoval(
            _autoForgetAfterRemoval, true, command, entry.State);
        if (forgetBackups)
            body += T(" Копии файлов мода будут удалены. Вернуть мод из истории будет нельзя.",
                " Mod backups will be deleted. You won't be able to restore this mod from History.");
        body += CarSaveWarning(command, entry, forgetBackups);
        if (command == "enable" && HasHudConflictOnEnable(entry))
            body += "\n\n" + HudConflictWarning;
        var title = $"{label}?";
        var icon = command switch
        {
            "disable" or "enable" => "power",
            "forget" => "triangle-alert",
            _ => "rotate-ccw"
        };
        if (!ShowOperationConfirmation(title, body, label, icon, entry.Name,
                _gamePath, destructive: command == "forget" || forgetBackups, animateOpening: animateConfirmation)) return;

        _managerOperationRunning = true;
        _closeAfterManagerOperation = false;
        _lastManagerAction = null;
        _lastManagerActionGamePath = "";
        var automaticForgetFailed = false;
        _modsStatusMessage = T($"Выполняю: {label}…", $"Running: {label}…");
        BuildNavigation();
        UpdateModsPage();
        UpdateHomePage();
        try
        {
            _lastManagerAction = await _managedModsService.ExecuteAsync(command, _gamePath, entry.TransactionPath)
                .ConfigureAwait(true);
            _lastManagerActionGamePath = _gamePath;
            var primaryAction = _lastManagerAction;
            var primaryActionSucceeded = primaryAction.Success;
            if (ManagedModsPolicy.ShouldAutoForgetAfterRemoval(
                _autoForgetAfterRemoval, primaryActionSucceeded, command, entry.State))
            {
                var forget = await _managedModsService.ExecuteAsync("forget", _gamePath, entry.TransactionPath)
                    .ConfigureAwait(true);
                if (forget.Success)
                {
                    var primaryLog = string.IsNullOrWhiteSpace(primaryAction.OperationLogPath)
                        ? ""
                        : Environment.NewLine + T("Журнал отката: ", "Rollback log: ") + primaryAction.OperationLogPath;
                    _lastManagerAction = forget with
                    {
                        SavePathChange = primaryAction.SavePathChange,
                        RetainedFiles = primaryAction.RetainedFiles,
                        Details = T("Результат отката файлов:", "File rollback result:")
                            + Environment.NewLine + primaryAction.Details + primaryLog
                            + Environment.NewLine + Environment.NewLine
                            + T("Результат удаления записи:", "History removal result:")
                            + Environment.NewLine + forget.Details
                    };
                }
                else
                {
                    automaticForgetFailed = true;
                    _lastManagerAction = ManagedModsPolicy.MergeAutomaticForgetFailure(
                        primaryAction,
                        forget,
                        T("Результат отката файлов:", "File rollback result:"),
                        T("Не удалось удалить запись:", "Could not remove the history entry:"),
                        T("Журнал удаления записи: ", "History-removal log: "));
                }
            }
            if (primaryActionSucceeded
                && !string.IsNullOrWhiteSpace(_pendingTransactionPath)
                && string.Equals(NormalizeGamePath(_pendingTransactionPath),
                    NormalizeGamePath(entry.TransactionPath), StringComparison.OrdinalIgnoreCase))
            {
                _pendingDependencies.Remove(NormalizeGamePath(_pendingGamePath));
                _pendingGamePath = "";
                _pendingTransactionPath = "";
                _pendingModPath = "";
                SaveSettings();
            }
            _recommendedMessage = "";
            _highlightTransaction = primaryActionSucceeded && animateConfirmation == true
                && !forgetBackups && command != "forget" ? entry.TransactionPath : null;
            _modsStatusMessage = automaticForgetFailed
                ? T("Файлы восстановлены, но запись осталась в списке. Подробности доступны в журнале.",
                    "Files were restored, but the history entry remains. See the details for the error.")
                : primaryAction.SavePathChange != null
                    ? T("Папка сохранений изменилась. Оба пути в разделе «Подробнее о действии».",
                        "Save folder changed. See Action details for both paths.")
                : primaryActionSucceeded && command == "remove" && !_autoForgetAfterRemoval
                    ? T("Мод удалён. Запись сохранена во вкладке «История».", "Mod removed. The record is in History.")
                : primaryActionSucceeded && command == "enable" && entry.IsHistory
                    ? T("Мод восстановлен. Откройте «Мои моды».", "Mod restored. Open My mods to manage it.")
                : _lastManagerAction.Success
                    ? T($"Действие завершено: {label}.", $"Action completed: {label}.")
                    : T($"Действие не подтверждено: {label}.", $"Action was not confirmed: {label}.");
            if (primaryAction.RetainedFiles is { Count: > 0 })
                _modsStatusMessage += T(" Настройки Xbox Rain Droplets оставлены в игре.",
                    " Xbox Rain Droplets settings were kept.");
            await RefreshManagedModsAsync(duringManagerAction: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _modsStatusMessage = T($"Не удалось выполнить действие: {ex.Message}", $"Action failed: {ex.Message}");
            await RefreshManagedModsAsync(duringManagerAction: true).ConfigureAwait(true);
        }
        finally
        {
            _managerOperationRunning = false;
            BuildNavigation();
            if (_closeAfterManagerOperation)
            {
                _closeAfterManagerOperation = false;
                Close();
            }
            else if (!IsDisposed)
            {
                RequestReadOnlyAnalysis();
                if (_currentPage == "home" && command == "enable" && _lastManagerAction?.Success != true)
                    MessageBox.Show(this, _modsStatusMessage, entry.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                UpdateModsPage();
            }
        }
    }

    private void ShowManagedActionDetails()
    {
        if (_lastManagerAction is null) return;
        var details = ManagedActionDetails(_lastManagerAction);
        if (!string.IsNullOrWhiteSpace(_lastManagerAction.OperationLogPath))
            details += Environment.NewLine + Environment.NewLine
                + T("Файл журнала: ", "Log file: ") + _lastManagerAction.OperationLogPath;
        ShowDetailsLogDialog(T("Подробности действия", "Action details"),
            T("Журнал действия с модом", "Mod action log"), details,
            "managed-action-details-log", "copy-managed-details", "close-managed-details");
    }

    private void BuildSettingsPage()
    {
        Header(T("Настройки", "Settings"), T("Изменения сохраняются автоматически.", "Changes are saved automatically."));
        var page = _page ?? throw new InvalidOperationException("The Settings page is not available.");
        var cardWidth = PageContentWidth(page);
        var dpi = LayoutDpi(page);
        int S(int value) => ScaleLayoutValue(value, dpi);
        var sideBySide = cardWidth >= S(716);
        var gap = S(16);
        var appearanceWidth = sideBySide ? (cardWidth - gap) / 2 : cardWidth;
        var appearance = MakeCard(94, 224, appearanceWidth);
        LabelAt(appearance, T("Общие", "General"), 24, 20,
            DeviceWidth(appearance, 24, 24), 28, 18, Theme.Text, bold: true, widthInDevicePixels: true);
        var section = appearance;
        var checkboxY = S(55);
        var checkBoxToolTip = CreatePageToolTip(page);
        DarkCheckBox AddSettingCheckbox(string name, string text, bool isChecked, Action<bool> onChanged, string? hint = null)
        {
            var checkboxWidth = DeviceWidth(section, 24, 24);
            var checkboxFont = Theme.FontForDpi(14, dpi);
            var height = DarkCheckBox.MeasureRequiredHeight(text, checkboxFont, checkboxWidth, dpi);
            var checkbox = new DarkCheckBox
            {
                Name = name,
                AccessibleName = text,
                AccessibleDescription = hint,
                Text = text,
                Checked = isChecked,
                Location = new Point(S(24), checkboxY),
                Size = new Size(checkboxWidth, height),
                Font = checkboxFont,
                ForeColor = Theme.Text,
                DpiScaledLayout = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            checkbox.CheckedChanged += (_, _) => onChanged(checkbox.Checked);
            section.Controls.Add(checkbox);
            checkBoxToolTip.SetToolTip(checkbox, hint ?? text);
            checkboxY += height;
            if (hint is not null)
            {
                var width = DeviceWidth(section, 55, 24);
                var hintHeight = TextLayout.MeasureWrappedHeight(hint, Theme.FontForDpi(14, dpi), width, 4, dpi);
                LabelAt(section, hint, 55, checkboxY, width, hintHeight, 14, Theme.Muted,
                    yInDevicePixels: true, widthInDevicePixels: true, heightInDevicePixels: true);
                checkboxY += hintHeight;
            }
            checkboxY += S(8);
            return checkbox;
        }

        AddSettingCheckbox("remember-game", T("Запоминать выбранную игру", "Remember selected game"),
            _rememberGame, isChecked =>
            {
                _rememberGame = isChecked;
                _settings.RememberGame = _rememberGame;
                _settings.GamePath = _rememberGame ? _gamePath : "";
                SaveSettings();
            });
        AddSettingCheckbox("remember-mod", T("Запоминать последний мод", "Remember last mod"),
            _rememberMod, isChecked =>
            {
                _rememberMod = isChecked;
                _settings.RememberMod = _rememberMod;
                _settings.ModPath = _rememberMod ? _modPath : "";
                SaveSettings();
            });
        var systemReduced = !Motion.ForceReduced && Motion.Reduced;
        var motionHint = _motionForcedAtStartup
            ? T("Анимации отключены для этого запуска.", "Animations are off for this session.")
            : systemReduced
                ? T("Анимации отключены в Windows.", "Animations are off in Windows.")
                : T("Отключает анимацию кнопок, вкладок и окон.", "Turns off animations for buttons, tabs and windows.");
        var motion = AddSettingCheckbox("reduced-motion", T("Меньше анимации", "Reduce motion"),
            Motion.Reduced, isChecked =>
            {
                _settings.ReducedMotion = isChecked;
                Motion.ForceReduced = _motionForcedAtStartup || isChecked;
                SaveSettings();
                if (!isChecked && Motion.Reduced) RenderPage(animate: false);
            }, motionHint);
        motion.Enabled = !_motionForcedAtStartup && !systemReduced;
        if (!motion.Enabled) motion.ForeColor = Theme.Muted;
        appearance.Height = checkboxY + S(12);
        var preferences = MakeCard(sideBySide ? appearance.Top : appearance.Bottom + gap, 224,
            sideBySide ? cardWidth - appearanceWidth - gap : cardWidth, yInDevicePixels: true);
        if (sideBySide) preferences.Left = appearanceWidth + gap;
        LabelAt(preferences, T("Установка и удаление", "Installation and removal"), 24, 20,
            DeviceWidth(preferences, 24, 24), 28, 18, Theme.Text, bold: true, widthInDevicePixels: true);
        section = preferences;
        checkboxY = S(55);
        AddSettingCheckbox("show-warnings", T("Показывать предупреждения", "Show warnings when checking mods"),
            _showWarnings, isChecked =>
            {
                _showWarnings = isChecked;
                _settings.ShowWarnings = _showWarnings;
                SaveSettings();
                RenderPage(animate: false);
            });
        AddSettingCheckbox("auto-forget-after-removal",
            T("Удалять резервные копии вместе с модом", "Delete backups when removing a mod"),
            _autoForgetAfterRemoval, isChecked =>
            {
                _autoForgetAfterRemoval = isChecked;
                _settings.AutoForgetAfterRemoval = _autoForgetAfterRemoval;
                SaveSettings();
            }, T("Вернуть мод из истории будет нельзя. Копии сохранений останутся.",
                "The mod will leave History. Your game save backups will be kept."));
        preferences.Height = checkboxY + S(12);
        if (sideBySide) appearance.Height = preferences.Height = Math.Max(appearance.Height, preferences.Height);
        var nextTop = Math.Max(appearance.Bottom, preferences.Bottom) + gap;
        var compact = cardWidth < S(560);
        void SettingsAction(string icon, string heading, string description, string id, string caption, Action click)
        {
            var card = MakeCard(nextTop, 96, cardWidth, yInDevicePixels: true);
            var width = DeviceWidth(card, 72, compact ? 24 : 228);
            var height = TextLayout.MeasureWrappedHeight(description, Theme.FontForDpi(14, dpi), width, 4, dpi);
            Glyph(card, icon, 16, 24, Theme.Amber);
            LabelAt(card, heading, 72, 18, width, 28, 18, Theme.Text, bold: true, widthInDevicePixels: true);
            var label = LabelAt(card, description, 72, 49, width, height, 14, Theme.Muted,
                widthInDevicePixels: true, heightInDevicePixels: true);
            card.Height = label.Bottom + S(compact ? 78 : 20);
            ButtonAt(card, id, caption, 72, compact ? label.Bottom + S(14) : (card.Height - S(42)) / 2, 180,
                click, icon: "arrow-right", rightAligned: !compact, rightMargin: 24, yInDevicePixels: true);
            nextTop = card.Bottom + gap;
        }

        SettingsAction("package", T("Программы для модов", "Mod tools"),
            T("Некоторым модам нужны Binary или NFS-VltEd.", "Some mods need Binary or NFS-VltEd."),
            "open-components", T("Управление", "Manage tools"), OpenModTools);
        var hasGame = !string.IsNullOrWhiteSpace(_gamePath) && File.Exists(Path.Combine(_gamePath, "speed.exe"));
        SettingsAction("gamepad-2", T("Сохранения игры", "Game saves"), hasGame
            ? T("Перед установкой мода менеджер сохраняет копию профилей и настроек машин.",
                "Before installing a mod, the manager backs up profiles and car presets.")
            : T("Выберите папку игры, чтобы создавать и восстанавливать копии профилей.",
                "Choose the game folder to back up and restore profiles."),
            "open-save-backups", hasGame ? T("Открыть копии", "View backups") : T("Выбрать игру", "Choose game"), () =>
            {
                var animate = _pointerAction;
                BeginInvoke(() =>
                {
                    if (IsDisposed || Disposing || !Enabled || _currentPage != "settings") return;
                    if (hasGame) ShowSaveBackups(animate);
                    else
                    {
                        ChooseGame();
                        RenderPage();
                    }
                });
            });
    }

    private void SetLanguage(bool english)
    {
        if (_english == english) return;
        _english = english;
        _settings.Language = _english ? "en" : "ru";
        SaveSettings();
        BuildNavigation();
        RenderPage();
    }

    private void ShowAnalysisDetails()
    {
        var analysis = _currentPage == "install" ? _wizardAnalysis : _analysis;
        var detailLines = new List<string>();
        if (analysis is null)
        {
            detailLines.Add(_analysisError);
        }
        else
        {
            detailLines.Add(T($"Источник: {analysis.Pipeline}", $"Source: {analysis.Pipeline}"));
            detailLines.Add(T($"Найдено файлов: {analysis.EntryCount}", $"Entries inspected: {analysis.EntryCount}"));
            detailLines.Add(T($"Файлов в плане: {analysis.PlannedFileCount}", $"Files in the plan: {analysis.PlannedFileCount}"));
            detailLines.Add(T($"Новых файлов: {analysis.NewFileCount}", $"New files: {analysis.NewFileCount}"));
            detailLines.Add(T($"Файлов данных для резервной копии: {analysis.PlannedDatabaseFileCount}", $"Game data files to back up: {analysis.PlannedDatabaseFileCount}"));
            detailLines.Add(T($"Binary-скриптов: {analysis.BinaryScriptCount}; VLT-скриптов: {analysis.VltScriptCount}",
                $"Binary scripts: {analysis.BinaryScriptCount}; VLT scripts: {analysis.VltScriptCount}"));
            detailLines.Add(T($"Вопросов установщика: {analysis.QuestionCount}", $"Installer questions: {analysis.QuestionCount}"));
            if (analysis.NewFiles.Count > 0)
            {
                detailLines.Add(T("Файлы для добавления", "Files to add"));
                detailLines.AddRange(analysis.NewFiles);
            }
            if (analysis.Replacements.Count > 0)
            {
                detailLines.Add(T("Файлы на замену", "Files to replace"));
                detailLines.AddRange(analysis.Replacements);
            }
            detailLines.Add(T(analysis.ReplaceConflictingFiles
                ? "Перед заменой файлов менеджер сохранит их копии."
                : "Замена файлов запрещена.",
                analysis.ReplaceConflictingFiles
                    ? "The manager will back up the files before replacing them."
                    : "File replacement is disabled."));
            detailLines.Add("");

            if (analysis.Conflicts.Count > 0)
            {
                detailLines.Add(T("Конфликты:", "Conflicts:"));
                var shownConflicts = analysis.Conflicts.Take(100).ToArray();
                detailLines.AddRange(shownConflicts.Select(x => "• " + DisplayBackendMessage(x)));
                if (shownConflicts.Length < analysis.Conflicts.Count)
                    detailLines.Add(T($"…и ещё {analysis.Conflicts.Count - shownConflicts.Length}", $"…and {analysis.Conflicts.Count - shownConflicts.Length} more"));
                detailLines.Add("");
            }
            if (_showWarnings && analysis.Warnings.Count > 0)
            {
                detailLines.Add(T("Предупреждения:", "Warnings:"));
                var shownWarnings = analysis.Warnings.Take(100).ToArray();
                detailLines.AddRange(shownWarnings.Select(x => "• " + x));
                if (shownWarnings.Length < analysis.Warnings.Count)
                    detailLines.Add(T($"…и ещё {analysis.Warnings.Count - shownWarnings.Length}", $"…and {analysis.Warnings.Count - shownWarnings.Length} more"));
                detailLines.Add("");
            }
            if (analysis.PlanSteps.Count > 0)
            {
                detailLines.Add(T("Шаги установки:", "Installation steps:"));
                var shownSteps = analysis.PlanSteps.Take(100).ToArray();
                detailLines.AddRange(shownSteps.Select(x => "• " + DisplayBackendMessage(x)));
                if (shownSteps.Length < analysis.PlanSteps.Count)
                    detailLines.Add(T($"…и ещё {analysis.PlanSteps.Count - shownSteps.Length}", $"…and {analysis.PlanSteps.Count - shownSteps.Length} more"));
                detailLines.Add("");
            }
            detailLines.Add(T("Это предварительная проверка. Файлы игры не изменялись.",
                "This was a dry-run analysis. No game files were changed."));
        }

        ShowChangePreview(analysis, string.Join(Environment.NewLine, detailLines));
    }

    private void CopyDetailsToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text ?? "");
        }
        catch (ExternalException ex)
        {
            MessageBox.Show(this,
                T($"Не удалось скопировать журнал: {ex.Message}", $"Could not copy the log: {ex.Message}"),
                T("Буфер обмена", "Clipboard"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string HudConflictWarning => T(
        "С HUD Adapter и Widescreen Fix часть приборов может уйти за край экрана. Рекомендуем оставить только Widescreen Fix.",
        "HUD Adapter and Widescreen Fix together may push gauges off screen. We recommend using only Widescreen Fix.");

    private (string Text, string Icon, Color Color, bool Spinning) GetAnalysisStatus(bool modSourceExists)
    {
        if (!modSourceExists)
            return (T("Архив или папка мода не найдены. Выберите мод заново.", "The mod is missing. Select its new location."), "circle-x", Theme.Red, false);

        return _analysisState switch
        {
            HomeAnalysisState.WrongFolder => (T("Это папка игры. Выберите скачанный архив или папку самого мода.",
                "This is the game folder. Choose the downloaded archive or extracted mod folder."), "triangle-alert", Theme.Amber, false),
            HomeAnalysisState.Running => (T("Проверяем файлы мода…", "Checking mod files…"), "loader-circle", Theme.Amber, true),
            HomeAnalysisState.Error => (T("Не удалось прочитать мод. Проверьте папку или архив и повторите попытку.",
                "Couldn't read the mod. Check the folder or archive and try again."), "circle-x", Theme.Red, false),
            HomeAnalysisState.Blocked =>
                (GetAnalysisBlockedSummary(_analysis), "triangle-alert", Theme.Amber, false),
            HomeAnalysisState.Ready when _analysis?.HasHudConflict == true =>
                (HudConflictWarning, "triangle-alert", Theme.Warning, false),
            HomeAnalysisState.Ready when _analysis?.RequiresEdRegistration == true =>
                (T("Требуется регистрация в Ed", "Ed registration required"), "triangle-alert", Theme.Amber, false),
            HomeAnalysisState.Ready when _analysis?.RequiresExplicitUpgrade == true =>
                (T("Готов к обновлению", "Ready to upgrade"), "circle-check", Theme.Green, false),
            HomeAnalysisState.Ready when _analysis is { RegisteredCarName.Length: > 0 } car =>
                (T($"{car.RegisteredCarName} · Добавим машину автоматически",
                    $"{car.RegisteredCarName} · Ready for automatic registration"), "circle-check", Theme.Green, false),
            HomeAnalysisState.Ready when _analysis is { } analysis =>
                (T($"Готов к установке · Файлов: {analysis.PlannedFileCount}",
                    $"Ready to install · Files: {analysis.PlannedFileCount}"), "circle-check", Theme.Green, false),
            _ => (T("Ожидаем проверки", "Waiting for the check"), "info", Theme.Muted, false)
        };
    }

    private string GetAnalysisBlockedSummary(ReadOnlyAnalysisResult? analysis)
    {
        var issues = analysis?.Conflicts ?? [];
        var missing = ToolPackage.Required(issues);
        if (missing.Length > 0)
        {
            var tools = string.Join(T(" и ", " and "), missing.Select(tool => tool.Name));
            return T(missing.Length == 1 ? $"Для этого мода нужен {tools}." : $"Для этого мода нужны {tools}.",
                $"This mod needs {tools}.");
        }
        var issue = issues.FirstOrDefault(line => !MissingUnlimiter(line) && !MissingLoader(line)
            && !MissingTexWizard(line) && !IsReplacementConflict(line)) ?? issues.FirstOrDefault() ?? "";
        if (issue.StartsWith("Ed The Car Dealer", StringComparison.Ordinal)
            || issue.StartsWith("Binary targets dinput8.dll", StringComparison.Ordinal)
            || issue.StartsWith("Car files already exist", StringComparison.Ordinal)
            || issue.StartsWith("TexWizard", StringComparison.Ordinal)
            || issue.StartsWith("SunSet", StringComparison.Ordinal)
            || issue.StartsWith("Install TexWizard", StringComparison.Ordinal))
            return DisplayBackendMessage(issue);
        if (issue.StartsWith(@"Existing file differs: scripts\TexWizard.json ", StringComparison.OrdinalIgnoreCase))
            return T("Разрешите обновить TexWizard, чтобы добавить текстуры SunSet. Другие наборы сохранятся.",
                "Allow the TexWizard update to add SunSet textures. Your other packs will be kept.");
        if (IsReplacementConflict(issue))
            return T("В игре уже есть другие версии файлов. Проверьте список перед заменой.",
                "Some files differ. Review the list before allowing replacements.");
        if (issue.Contains("multiple top-level", StringComparison.OrdinalIgnoreCase)
            || issue.Contains("Multiple different files", StringComparison.OrdinalIgnoreCase))
            return Directory.Exists(_currentPage == "install" ? _wizardModPath : _modPath)
                ? T("В папке несколько вариантов мода. Выберите вложенную папку одного варианта.",
                    "This folder has several variants. Choose one variant folder inside it.")
                : T("В архиве несколько вариантов мода. Распакуйте его и выберите папку одного варианта.",
                    "This archive has several variants. Extract it and choose one variant folder.");
        if (issue.StartsWith("The package contains no installable", StringComparison.Ordinal))
            return T("Установочные файлы не найдены. Проверьте, что выбрали сам мод, а не ссылку на скачивание.",
                "No installable files found. Select the mod itself, not a download shortcut.");
        if (issue.Contains("speed.exe", StringComparison.OrdinalIgnoreCase))
            return T("Закройте игру и повторите проверку.", "Close the game and check again.");
        if (MissingUnlimiter(issue))
            return T("Сначала установите или включите NFSMW Unlimiter.", "Install or enable NFSMW Unlimiter first.");
        if (MissingLoader(issue))
            return T("Моду нужен загрузчик ASI. Он входит в Widescreen Fix.",
                "This mod needs an ASI loader. Widescreen Fix includes one.");
        if (IsRecoveryConflict(issue))
            return T("Сначала завершите восстановление предыдущей установки.", "Recover the previous installation first.");
        if (issue.StartsWith("Managed file changed", StringComparison.Ordinal)
            || issue.StartsWith("Remove the dependent mod", StringComparison.Ordinal))
            return DisplayBackendMessage(issue);
        return T("Установка пока недоступна. Причина указана в «Подробностях».",
            "Installation is unavailable. Open Details to see why.");
    }

    private string DisplayBackendMessage(string message)
    {
        return ManagedModsPolicy.LocalizeBackendMessage(message, _english);
    }

    private void RequestReadOnlyAnalysis()
    {
        _replaceConflictingFiles = false;
        AnalyzeSelection();
    }

    private void AnalyzeSelection()
    {
        _archiveCheck?.Cancel();
        _isManagerArchive = false;
        _analysis = null;
        _analysisError = "";

        var game = _gamePath.Trim();
        var mod = _modPath.Trim();
        var hasGame = Directory.Exists(game) && File.Exists(Path.Combine(game, "speed.exe"));
        var hasMod = Directory.Exists(mod) || File.Exists(mod);
        var gameAsSource = hasGame && Directory.Exists(mod)
            && string.Equals(NormalizeGamePath(game), NormalizeGamePath(mod), StringComparison.OrdinalIgnoreCase);
        if (!hasGame || !hasMod || gameAsSource)
        {
            _analysisQueue.Cancel();
            _analysisState = gameAsSource ? HomeAnalysisState.WrongFolder : HomeAnalysisState.Idle;
            UpdateHomePage();
            return;
        }

        _analysisState = HomeAnalysisState.Running;
        UpdateHomePage();
        _analysisQueue.Start(game, mod, _replaceConflictingFiles, (result, error) =>
        {
            if (IsDisposed || Disposing) return;
            _analysis = result;
            if (error is not null)
            {
                _analysisError = error.Message;
                _analysisState = HomeAnalysisState.Error;
            }
            else
                _analysisState = result!.Blocked ? HomeAnalysisState.Blocked : HomeAnalysisState.Ready;

            if ((error is not null || result!.Conflicts.Any(issue =>
                    issue.StartsWith("The package contains no installable", StringComparison.OrdinalIgnoreCase)))
                && Path.GetExtension(mod).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                _ = InspectArchiveAsync(mod);
            UpdateHomePage(animateSuccess: _analysisState == HomeAnalysisState.Ready);
        });
    }

    private void ChooseGame()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = T("Выберите папку Most Wanted (2005), в которой лежит speed.exe",
                "Select the Most Wanted (2005) folder containing speed.exe"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            SelectedPath = Directory.Exists(_gamePath) ? _gamePath : ""
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _gamePath = dialog.SelectedPath;
        _highlightTransaction = null;
        _modsPositions.Clear();
        _modsFocus.Clear();
        _recommendedScroll = 0;
        _managedMods = [];
        _modsLoadedForGamePath = "";
        CheckSelectedGame();
        _recommendedMessage = "";
        _settings.GamePath = _rememberGame ? _gamePath : "";
        SaveSettings();
        RequestReadOnlyAnalysis();
        _ = RefreshManagedModsAsync(force: true);
    }

    private void ChooseMod(bool archive)
    {
        if (archive)
        {
            using var file = new OpenFileDialog
            {
                Title = T("Выберите архив мода", "Choose a mod archive"),
                Filter = T("Архивы модов (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar", "Mod archives (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar"),
                CheckFileExists = true,
                RestoreDirectory = true,
                InitialDirectory = ManagedModsPolicy.GetFolderPickerInitialPath(_modPath)
            };
            if (file.ShowDialog(this) == DialogResult.OK) SelectModSource(file.FileName);
            return;
        }

        using var folder = new FolderBrowserDialog
        {
            Description = T("Выберите распакованную папку мода", "Choose the extracted mod folder"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            SelectedPath = ManagedModsPolicy.GetFolderPickerInitialPath(_modPath)
        };
        if (folder.ShowDialog(this) == DialogResult.OK) SelectModSource(folder.SelectedPath);
    }

    private void SelectModSource(string path)
    {
        if (_currentPage != "home" || _installOperationRunning || _managerOperationRunning || HasPendingForGame(_gamePath))
            return;
        _modPath = path;
        SaveSettings();
        RequestReadOnlyAnalysis();
    }

    private void LaunchGame()
    {
        var gamePath = _gamePath.Trim();
        if (!Directory.Exists(gamePath)) return;
        var executable = Path.Combine(gamePath, "speed.exe");
        if (!File.Exists(executable))
        {
            MessageBox.Show(this, T("speed.exe не найден в выбранной папке игры.", "speed.exe was not found in the selected game folder."),
                T("Не удалось запустить игру", "Could not launch game"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            if (Process.GetProcessesByName("speed").Length > 0)
            {
                MessageBox.Show(this, T("Игра уже запущена.", "The game is already running."),
                    T("Игра уже запущена", "Game already running"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = executable, WorkingDirectory = gamePath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T($"Не удалось запустить игру:\n{ex.Message}", $"Could not launch the game:\n{ex.Message}"),
                T("Ошибка запуска", "Launch error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SaveSettings()
    {
        _settings.Language = _english ? "en" : "ru";
        _settings.RememberGame = _rememberGame;
        _settings.RememberMod = _rememberMod;
        _settings.ShowWarnings = _showWarnings;
        _settings.AutoForgetAfterRemoval = _autoForgetAfterRemoval;
        _settings.GamePath = _rememberGame ? _gamePath : "";
        _settings.ModPath = _rememberMod ? _modPath : "";
        _settings.DarkTheme = Theme.Dark;
        _settings.PendingGamePath = _pendingGamePath;
        _settings.PendingTransactionPath = _pendingTransactionPath;
        _settings.PendingModPath = _pendingModPath;
        _settings.PendingDependencies = _rememberGame && _rememberMod ? _pendingDependencies : [];
        _settings.Save();
    }

    private void SetAppearance(bool dark)
    {
        if (Theme.Dark == dark) return;
        WindowChrome.RepaintTogether(this, () =>
        {
            Theme.SetDark(dark);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            _sidebar.BackColor = Theme.Side;
            _workspace.BackColor = _host.BackColor = _breadcrumb.BackColor = Theme.Bg;
            _languageShortcut.BackColor = _themeShortcut.BackColor = Theme.Bg;
            BuildNavigation();
            RenderPage(animate: false);
            if (IsHandleCreated) WindowChrome.Apply(Handle, dark);
        });
        SaveSettings();
    }

    private string WizardModName => _wizardAnalysis is { RegisteredCarName.Length: > 0 } car
        ? car.RegisteredCarName : GetDisplayName(_wizardModPath);

    private static string GetDisplayName(string path)
    {
        if (Directory.Exists(path)) return Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return Path.GetFileNameWithoutExtension(path);
    }

    private bool HasPendingForGame(string gamePath) => !string.IsNullOrWhiteSpace(_pendingTransactionPath)
        && !string.IsNullOrWhiteSpace(gamePath)
        && string.Equals(NormalizeGamePath(gamePath), NormalizeGamePath(_pendingGamePath), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeGamePath(string path) => string.IsNullOrWhiteSpace(path)
        ? ""
        : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private (Label Title, Label Subtitle, ToolTip Tips) Header(string title, string subtitle, string? subtitleToolTip = null)
    {
        var page = _page ?? throw new InvalidOperationException("The current page is not available.");
        var contentWidth = PageContentWidth(page);
        var titleLabel = LabelAt(page, title, 0, 0, contentWidth, 44, 30, Theme.Text,
            bold: true, widthInDevicePixels: true);
        titleLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        titleLabel.AutoEllipsis = true;
        var toolTip = CreatePageToolTip(page);
        toolTip.SetToolTip(titleLabel, title);
        var subtitleLabel = LabelAt(page, subtitle, 0, 51, contentWidth, 42, 14, Theme.Muted,
            widthInDevicePixels: true);
        subtitleLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        if (!string.IsNullOrWhiteSpace(subtitleToolTip) && subtitleToolTip != subtitle)
            toolTip.SetToolTip(subtitleLabel, subtitleToolTip);
        return (titleLabel, subtitleLabel, toolTip);
    }

    private int LayoutDpi(Control child) => ResolveLayoutDpi(DeviceDpi, child.DeviceDpi);

    private Size DpiSize(int width, int height) =>
        new(ScaleLayoutValue(width, DeviceDpi), ScaleLayoutValue(height, DeviceDpi));

    private Size WindowSizeForDpi(int logicalWidth, int logicalHeight)
    {
        var screen = IsHandleCreated ? Screen.FromControl(this) : Screen.FromPoint(Cursor.Position);
        var margin = ScaleLayoutValue(24, DeviceDpi);
        return new Size(
            Math.Min(ScaleLayoutValue(logicalWidth, DeviceDpi), Math.Max(1, screen.WorkingArea.Width - margin)),
            Math.Min(ScaleLayoutValue(logicalHeight, DeviceDpi), Math.Max(1, screen.WorkingArea.Height - margin)));
    }

    private Point DpiPoint(int x, int y) =>
        new(ScaleLayoutValue(x, DeviceDpi), ScaleLayoutValue(y, DeviceDpi));

    private int DeviceWidth(Control parent, int logicalLeft, int logicalRight) =>
        AvailableDeviceWidth(parent.ClientSize.Width, logicalLeft, logicalRight, LayoutDpi(parent));

    private Card MakeCard(int y, int height, int? width = null, bool scaleBounds = true,
        bool yInDevicePixels = false, bool heightInDevicePixels = false, Panel? parent = null)
    {
        var page = parent ?? _page ?? throw new InvalidOperationException("The current page is not available.");
        var dpi = LayoutDpi(page);
        var cardY = yInDevicePixels ? y : scaleBounds ? ScaleLayoutValue(y, dpi) : y;
        var cardHeight = heightInDevicePixels ? height : scaleBounds ? ScaleLayoutValue(height, dpi) : height;
        var card = new Card
        {
            Location = new Point(0, cardY),
            Size = new Size(width ?? page.Width, cardHeight),
            Margin = new Padding(0, 0, 0, scaleBounds ? ScaleLayoutValue(10, dpi) : 10),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        card.DpiScaledLayout = scaleBounds;
        page.Controls.Add(card);
        return card;
    }

    private StatusGlyph Glyph(Control parent, string icon, int x, int y, Color? ink = null, bool spinning = false,
        bool success = false, bool scaleBounds = true, bool emphasized = false)
    {
        var dpi = LayoutDpi(parent);
        var size = emphasized ? 60 : 44;
        var glyphSize = scaleBounds ? ScaleLayoutValue(size, dpi) : size;
        var glyph = new StatusGlyph
        {
            Location = new Point(scaleBounds ? ScaleLayoutValue(x, dpi) : x,
                scaleBounds ? ScaleLayoutValue(y, dpi) : y),
            Size = new Size(glyphSize, glyphSize),
            DpiScaledLayout = scaleBounds,
            IconName = icon,
            Ink = ink ?? Theme.Muted,
            Spinning = spinning,
            Emphasized = emphasized,
            Success = success
        };
        parent.Controls.Add(glyph);
        return glyph;
    }

    private ActionButton ButtonAt(Control parent, string name, string text, int x, int y, int width,
        Action? click, bool primary = false, string icon = "", bool enabled = true, bool centerText = false,
        bool scaleBounds = true, bool rightAligned = false, int rightMargin = 0,
        bool xInDevicePixels = false, bool yInDevicePixels = false, bool widthInDevicePixels = false)
    {
        var dpi = LayoutDpi(parent);
        var buttonWidth = widthInDevicePixels ? width : scaleBounds ? ScaleLayoutValue(width, dpi) : width;
        var buttonX = !scaleBounds ? x
            : rightAligned ? RightAlignedLeft(parent.ClientSize.Width,
                widthInDevicePixels ? Math.Max(1, (int)Math.Round(width * 96d / dpi)) : width, rightMargin, dpi)
            : xInDevicePixels ? x : ScaleLayoutValue(x, dpi);
        var button = new ActionButton
        {
            Name = name,
            AccessibleName = text,
            Text = text,
            BackColor = parent.BackColor,
            Font = Theme.FontForDpi(14, dpi),
            Location = new Point(buttonX, !scaleBounds ? y : yInDevicePixels ? y : ScaleLayoutValue(y, dpi)),
            Size = new Size(buttonWidth, scaleBounds ? ScaleLayoutValue(42, dpi) : 42),
            Primary = primary,
            IconName = icon,
            Enabled = enabled,
            CenterText = centerText,
            DpiScaledLayout = scaleBounds
        };
        if (rightAligned || x > parent.Width / 2) button.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        Theme.BindFontForDpi(button);
        button.Click += (_, args) =>
        {
            var previous = _pointerAction;
            _pointerAction = args is MouseEventArgs;
            try { click?.Invoke(); }
            finally { _pointerAction = previous; }
        };
        parent.Controls.Add(button);
        return button;
    }

    private Label LabelAt(Control parent, string text, int x, int y, int width, int height = 26,
        int size = 14, Color? color = null, bool bold = false, bool scaleBounds = true,
        bool heightInDevicePixels = false, bool widthInDevicePixels = false,
        bool xInDevicePixels = false, bool yInDevicePixels = false)
    {
        var dpi = LayoutDpi(parent);
        var font = Theme.FontForDpi(size, dpi, bold ? FontStyle.Bold : FontStyle.Regular);
        var labelHeight = heightInDevicePixels ? height : scaleBounds ? ScaleLayoutValue(height, dpi) : height;
        var labelWidth = widthInDevicePixels ? width : scaleBounds ? ScaleLayoutValue(width, dpi) : width;
        if (scaleBounds && !heightInDevicePixels)
            labelHeight = Math.Max(labelHeight, font.Height + ScaleLayoutValue(4, dpi));
        var label = new Label
        {
            Text = text,
            Location = new Point(scaleBounds && !xInDevicePixels ? ScaleLayoutValue(x, dpi) : x,
                scaleBounds && !yInDevicePixels ? ScaleLayoutValue(y, dpi) : y),
            Size = new Size(labelWidth, labelHeight),
            Font = font,
            ForeColor = color ?? Theme.Text,
            BackColor = Color.Transparent,
            AutoEllipsis = false,
            UseMnemonic = false,
            TabStop = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        Theme.BindFontForDpi(label, size, bold ? FontStyle.Bold : FontStyle.Regular);
        parent.Controls.Add(label);
        return label;
    }

    private sealed class BrandLogo : Control
    {
        private readonly Bitmap? _dark = UiAssets.LoadBitmap("logo.png");
        private readonly Bitmap? _light = UiAssets.LoadBitmap("logo-light.png");

        public BrandLogo()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            AccessibleRole = AccessibleRole.Graphic;
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Side);
            var logo = Theme.Dark ? _dark : _light;
            if (logo == null) return;
            var height = (int)Math.Round((double)Width * logo.Height / logo.Width);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(logo, 0, (Height - height) / 2, Width, height);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _dark?.Dispose();
                _light?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static void DisposeChildren(Control parent)
    {
        foreach (Control child in parent.Controls.Cast<Control>().ToArray())
            child.Dispose();
    }
}
