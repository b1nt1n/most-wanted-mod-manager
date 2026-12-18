using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Svg;

namespace NfsMwModTool.NewGui;

static class Theme
{
    public static bool Dark { get; private set; } = true;
    public static Color Bg => ColorTranslator.FromHtml(Dark ? "#141518" : "#FAFBFC");
    public static Color Surface => ColorTranslator.FromHtml(Dark ? "#1C1E22" : "#FFFFFF");
    public static Color Side => ColorTranslator.FromHtml(Dark ? "#101114" : "#FFFFFF");
    public static Color Raised => ColorTranslator.FromHtml(Dark ? "#27292E" : "#F1F3F6");
    public static Color Hover => ColorTranslator.FromHtml(Dark ? "#32353B" : "#E5E8ED");
    public static Color Selected => ColorTranslator.FromHtml(Dark ? "#3A3020" : "#FFF1D7");
    public static Color Line => ColorTranslator.FromHtml(Dark ? "#35373C" : "#DEE1E6");
    public static Color Text => ColorTranslator.FromHtml(Dark ? "#F5F5F4" : "#141820");
    public static Color Muted => ColorTranslator.FromHtml(Dark ? "#B5B8BF" : "#55606D");
    public static Color Amber => ColorTranslator.FromHtml(Dark ? "#FFBD47" : "#713E00");
    public static Color Warning => Dark ? Amber : ColorTranslator.FromHtml("#874705");
    public static Color PrimaryFill => ColorTranslator.FromHtml(Dark ? "#FFB833" : "#FFB52E");
    public static Color OnAmber => ColorTranslator.FromHtml("#181A1D");
    public static Color Green => ColorTranslator.FromHtml(Dark ? "#83D9AB" : "#146B43");
    public static Color Red => ColorTranslator.FromHtml(Dark ? "#FF948C" : "#AE3028");
    public static void SetDark(bool value) => Dark = value;
    static readonly Dictionary<(float,FontStyle),Font> Fonts = new();
    internal static int ScaleForDpi(int logicalValue, int deviceDpi) =>
        (int)Math.Round(logicalValue * Math.Max(1, deviceDpi) / 96d, MidpointRounding.AwayFromZero);

    public static Font Font(float size = 14, FontStyle style = FontStyle.Regular)
    {
        var key = (size, style);
        if (!Fonts.TryGetValue(key, out var font))
            Fonts[key] = font = new Font(AppTypeface.Family, size, style, GraphicsUnit.Pixel);
        return font;
    }
    public static Font FontForDpi(float logicalSize = 14, int deviceDpi = 96, FontStyle style = FontStyle.Regular) =>
        Font(logicalSize * Math.Max(1, deviceDpi) / 96f, style);
    public static void BindFontForDpi(Control control, float logicalSize = 14, FontStyle style = FontStyle.Regular)
    {
        void Apply(object? sender, EventArgs args)
        {
            if (!control.IsDisposed && !control.Disposing)
                control.Font = FontForDpi(logicalSize, control.DeviceDpi, style);
        }
        // New controls initially inherit the process-start DPI. WinForms may
        // rescale their explicit pixel font when the HWND joins a changed-DPI
        // parent, so apply our logical font after that native rescaling.
        control.HandleCreated += Apply;
        control.DpiChangedAfterParent += Apply;
        if (control.IsHandleCreated) Apply(control, EventArgs.Empty);
    }
    public static GraphicsPath Round(RectangleF r, float radius = 8)
    {
        var p = new GraphicsPath(); float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right-d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right-d, r.Bottom-d, d, d, 0, 90); p.AddArc(r.X, r.Bottom-d, d, d, 90, 90); p.CloseFigure(); return p;
    }
    public static Color Mix(Color a, Color b, double t) => Color.FromArgb((int)(a.R+(b.R-a.R)*t), (int)(a.G+(b.G-a.G)*t), (int)(a.B+(b.B-a.B)*t));
}

internal static class TextLayout
{
    public static int MeasureWrappedHeight(string text, Font font, int width, int verticalPadding = 4, int deviceDpi = 96)
    {
        var measured = TextRenderer.MeasureText(text, font,
            new Size(Math.Max(1, width), 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
        var height = Math.Max(font.Height, measured.Height);
        // Round a single line outward at fractional DPI. For wrapped text the
        // native measurement already accounts for line spacing and wrapping.
        if (deviceDpi > 96 && height < font.Height * 2)
        {
            var logicalHeight = (int)Math.Ceiling(height * 96d / deviceDpi);
            height = Theme.ScaleForDpi(logicalHeight, deviceDpi);
        }
        return height + Theme.ScaleForDpi(Math.Max(0, verticalPadding), deviceDpi);
    }
}

static class UiAssets
{
    public static Stream? Open(string name) => typeof(UiAssets).Assembly.GetManifestResourceStream("Assets." + name);

    public static Bitmap? LoadBitmap(string name)
    {
        using var stream = Open(name);
        if (stream is null) return null;
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    }
}

static class Icons
{
    static readonly Dictionary<string, Bitmap> Cache = new();
    public static Bitmap Get(string name, Color color, int size = 22) => Render(name, color, size, size);

    private static Bitmap Render(string name, Color color, int width, int height)
    {
        string key = $"{name}:{color.ToArgb()}:{width}x{height}";
        if (Cache.TryGetValue(key, out var found)) return found;
        // Only bundled resources are read. User paths never reach the renderer.
        using var stream = UiAssets.Open(name + ".svg") ?? throw new InvalidDataException($"Missing icon: {name}");
        using var reader = new StreamReader(stream);
        string svg = reader.ReadToEnd().Replace("currentColor", ColorTranslator.ToHtml(color));
        var document = SvgDocument.FromSvg<SvgDocument>(svg);
        return Cache[key] = document.Draw(width, height);
    }
}

static class Motion
{
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint flags);
    public static bool ForceReduced;
    public static bool Reduced => ForceReduced || (SystemParametersInfo(0x1042, 0, out bool enabled, 0) && !enabled);
    // Cubic-bezier(.22,1,.36,1), shared with the visual reference.
    public static double Ease(double x)
    {
        double lo = 0, hi = 1, t = x;
        for (int i=0;i<12;i++) { t=(lo+hi)/2; double bx=3*(1-t)*(1-t)*t*.22+3*(1-t)*t*t*.36+t*t*t; if(bx<x)lo=t;else hi=t; }
        return 1-Math.Pow(1-t, 3);
    }
}

sealed class ActionButton : Control, IButtonControl
{
    public string IconName = "";
    public bool Primary;
    public bool CenterText;
    public bool WrapText;
    public bool DpiScaledLayout;
    public bool NavigationItem;
    public bool TabItem;
    public bool Destructive;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public DialogResult DialogResult { get; set; }
    bool selected, hover, down, keyboardDown;
    double current, origin, target;
    readonly Stopwatch clock = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            Retarget();
            if (AccessibleRole == AccessibleRole.RadioButton && IsHandleCreated)
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
    }
    public ActionButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.Opaque, true);
        SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
        BackColor = Theme.Bg;
        Font=Theme.Font(); Height=Theme.ScaleForDpi(42,DeviceDpi); Width=Theme.ScaleForDpi(180,DeviceDpi); Cursor=Cursors.Hand;TabStop=true;AccessibleRole=AccessibleRole.PushButton;
        timer.Tick += (_,_) => { if(IsDisposed || Disposing)return;double t=Math.Min(1, clock.Elapsed.TotalMilliseconds/160); current=origin+(target-origin)*Motion.Ease(t); if(Motion.Reduced || t>=1){current=target;timer.Stop();} Invalidate(); };
    }
    internal static Color FocusOutlineColor(bool primary) => primary ? Theme.OnAmber : Theme.Amber;
    void Retarget() { if(IsDisposed || Disposing)return;origin=current; target=selected ? 1 : hover ? .5 : 0; clock.Restart(); if(Motion.Reduced){current=target;Invalidate();}else timer.Start(); }
    public void NotifyDefault(bool value){Invalidate();}
    public void PerformClick() => PerformClick(EventArgs.Empty);
    private void PerformClick(EventArgs args)
    {
        if (IsDisposed || Disposing || !CanSelect) return;
        var form = FindForm();
        if (DialogResult != DialogResult.None && form != null) form.DialogResult = DialogResult;
        OnClick(args);
    }
    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hover=true;Retarget();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hover=false;Retarget();}
    protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button!=MouseButtons.Left)return;Focus();down=true;Capture=true;Invalidate();}
    protected override void OnMouseUp(MouseEventArgs e){bool click=e.Button==MouseButtons.Left && down && ClientRectangle.Contains(e.Location);down=false;Capture=false;Invalidate();base.OnMouseUp(e);if(click)PerformClick(e);}
    protected override void OnMouseCaptureChanged(EventArgs e){down=false;Invalidate();base.OnMouseCaptureChanged(e);}
    protected override bool IsInputKey(Keys keyData)=>keyData==Keys.Space || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e){if(e.KeyCode==Keys.Space){keyboardDown=true;Invalidate();e.Handled=true;e.SuppressKeyPress=true;}base.OnKeyDown(e);}
    protected override void OnKeyUp(KeyEventArgs e){bool click=e.KeyCode==Keys.Space && keyboardDown;keyboardDown=false;Invalidate();base.OnKeyUp(e);if(click && !IsDisposed)PerformClick();}
    protected override bool ProcessDialogKey(Keys keyData){if(keyData==Keys.Enter){PerformClick();return true;}return base.ProcessDialogKey(keyData);}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){keyboardDown=false;down=false;base.OnLostFocus(e);Invalidate();}
    protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);Invalidate();}
    protected override AccessibleObject CreateAccessibilityInstance()=>new ButtonAccessibility(this);
    sealed class ButtonAccessibility(ActionButton owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleStates State => owner.AccessibleRole == AccessibleRole.RadioButton && owner.Selected
            ? base.State | AccessibleStates.Checked : base.State;
        public override string DefaultAction => "Press";
        public override void DoDefaultAction()=>owner.PerformClick();
    }
    protected override void OnPaintBackground(PaintEventArgs e) { /* Entire buffer is painted below. */ }
    protected override void OnPaint(PaintEventArgs e)
    {
        int S(int value) => DpiScaledLayout ? Theme.ScaleForDpi(value, DeviceDpi) : value;
        var g=e.Graphics;
        var background = Parent?.BackColor ?? Theme.Bg;
        g.Clear(background);g.SmoothingMode=SmoothingMode.AntiAlias;
        Color fill=Primary ? Theme.Mix(Destructive ? Color.FromArgb(239, 150, 144) : Theme.PrimaryFill,
            Color.White, current*.15) : Theme.Mix(Theme.Raised, selected ? Theme.Selected : Theme.Hover,
                Math.Min(1, current * (selected ? 1 : 2)));
        if (NavigationItem)
            fill = Theme.Mix(background, selected ? Theme.Selected : Theme.Raised, Math.Min(1, current * (selected ? 1 : 2)));
        if (TabItem)
            fill = Theme.Mix(background, Theme.Raised, selected ? 0 : Math.Min(1, current * 2));
        if(down || keyboardDown)fill=Theme.Mix(fill, Color.Black, .18);if(!Enabled)fill=Theme.Raised;
        using var path=Theme.Round(new RectangleF(S(1),S(1),Width-S(3),Height-S(3)),S(8));using var brush=new SolidBrush(fill);g.FillPath(brush,path);
        if (NavigationItem && selected)
        {
            using var marker = new Pen(Theme.Amber, S(3)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(marker, S(3), S(12), S(3), Height - S(12));
        }
        Color ink=!Enabled ? Color.FromArgb(115,118,119) : Primary ? Theme.OnAmber
            : Destructive ? Theme.Red : selected ? Theme.Amber : Theme.Text;
        int left=S(16);
        if(IconName.Length>0){int iconSize=S(NavigationItem ? 20 : 22);int iconX=Text.Length==0?(Width-iconSize)/2:S(14);g.DrawImage(Icons.Get(IconName,ink,iconSize),iconX,(Height-iconSize)/2,iconSize,iconSize);left=S(NavigationItem ? 44 : 46);}
        if(Text.Length>0 && Width>left+S(12))
        {
            var textRect = CenterText ? new Rectangle(S(6),0,Width-S(12),Height) : new Rectangle(left,0,Width-left-S(12),Height);
            var alignment = CenterText ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;
            var textFlags = alignment | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
            if (WrapText)
            {
                var measured = TextRenderer.MeasureText(Text, Font,
                    new Size(Math.Max(1, textRect.Width), 0),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                textRect.Y = Math.Max(0, (Height - measured.Height) / 2);
                textRect.Height = Math.Min(Height - textRect.Y, measured.Height + S(2));
                textFlags |= TextFormatFlags.WordBreak;
            }
            else
            {
                textFlags |= TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            }
            TextRenderer.DrawText(g,Text,Font,textRect,ink,textFlags);
        }
        if(Focused && ShowFocusCues)
        {
            // Draw the ring fully inside the fill. A centered stroke on the outer
            // edge loses half its pixels against the parent background, especially
            // on the amber primary buttons.
            var inset=S(4);
            var focusBounds = new RectangleF(inset,inset,Math.Max(1,Width-inset*2),Math.Max(1,Height-inset*2));
            using var focusPath=Theme.Round(focusBounds,S(5));
            using var pen=new Pen(FocusOutlineColor(Primary),S(2));
            g.DrawPath(pen,focusPath);
        }
    }
    protected override void Dispose(bool disposing){if(disposing){timer.Stop();timer.Dispose();}base.Dispose(disposing);}
}

sealed class NonFocusablePanel : Panel
{
    public NonFocusablePanel()
    {
        SetStyle(ControlStyles.Selectable, false);
        DoubleBuffered = true;
        TabStop = false;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (AutoScroll && !SystemInformation.HighContrast)
            WindowChrome.StyleScrollbars(Handle, Theme.Dark);
    }
}

sealed class TabMarker : Control
{
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    private readonly Stopwatch clock = new();
    private Rectangle start, end;
    internal bool HasPosition => !end.IsEmpty;

    public TabMarker()
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        BackColor = Theme.Amber;
        timer.Tick += (_, _) =>
        {
            if (clock.ElapsedMilliseconds >= 150 || Motion.Reduced)
            {
                timer.Stop();
                Bounds = end;
                return;
            }
            var t = Motion.Ease(clock.Elapsed.TotalMilliseconds / 150);
            SetBounds(start.Left + (int)Math.Round((end.Left - start.Left) * t), end.Top,
                start.Width + (int)Math.Round((end.Width - start.Width) * t), end.Height);
        };
    }

    internal void MoveTo(Control button, bool animate)
    {
        timer.Stop();
        start = Bounds;
        var width = button.Width - Theme.ScaleForDpi(24, button.DeviceDpi);
        end = new Rectangle(button.Left + (button.Width - width) / 2, button.Bottom,
            width, Theme.ScaleForDpi(3, button.DeviceDpi));
        if (!animate || Motion.Reduced || start.Y != end.Y)
        {
            Bounds = end;
            return;
        }
        clock.Restart();
        timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}

sealed class BreadcrumbLabel : Label
{
    public BreadcrumbLabel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        DoubleBuffered = true;
    }
}

sealed class NonFocusableFlowLayoutPanel : FlowLayoutPanel
{
    public NonFocusableFlowLayoutPanel()
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }
}

class Card : Panel
{
    public bool DpiScaledLayout;
    public Color Accent;
    private System.Windows.Forms.Timer? feedback;
    internal void HighlightChange()
    {
        if (Motion.Reduced || IsDisposed) return;
        feedback?.Dispose();
        var elapsed = Stopwatch.StartNew();
        Accent = Theme.Green;
        Invalidate();
        feedback = new System.Windows.Forms.Timer { Interval = 16 };
        feedback.Tick += (_, _) =>
        {
            var progress = Math.Clamp((elapsed.ElapsedMilliseconds - 140) / 320d, 0, 1);
            if (progress >= 1 || Motion.Reduced)
            {
                feedback.Dispose();
                feedback = null;
                Accent = Color.Empty;
            }
            else Accent = Theme.Mix(Theme.Green, Theme.Surface, progress);
            Invalidate();
        };
        feedback.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) feedback?.Dispose();
        base.Dispose(disposing);
    }
    public Card(){SetStyle(ControlStyles.Selectable,false);DoubleBuffered=true;TabStop=false;BackColor=Theme.Surface;}
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Bg);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        var scale = DpiScaledLayout ? DeviceDpi : 96;
        using var path=Theme.Round(new RectangleF(0,0,Width-1,Height-1),Theme.ScaleForDpi(8,scale));
        using var fill=new SolidBrush(Theme.Surface);
        using var pen=new Pen(Theme.Line,Theme.ScaleForDpi(1,scale));
        e.Graphics.FillPath(fill,path);
        e.Graphics.DrawPath(pen,path);
        if (!Accent.IsEmpty)
        {
            var inset = Theme.ScaleForDpi(3, scale);
            using var marker = new Pen(Accent, inset) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            e.Graphics.DrawLine(marker, inset, Theme.ScaleForDpi(16, scale),
                inset, Height - Theme.ScaleForDpi(16, scale));
        }
    }
}

sealed class StateBadge : Label
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color Indicator { get; init; }

    public StateBadge()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        UseMnemonic = false;
        AccessibleRole = AccessibleRole.StaticText;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int S(int value) => Theme.ScaleForDpi(value, DeviceDpi);
        if (Width < S(20) || Height < S(12)) return;
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var shape = Theme.Round(new RectangleF(0, 0, Width - 1, Height - 1), S(6));
        using var fill = new SolidBrush(Theme.Mix(BackColor, Indicator, .11));
        graphics.FillPath(fill, shape);
        using var dot = new SolidBrush(Indicator);
        var dotSize = S(6);
        graphics.FillEllipse(dot, S(8), (Height - dotSize) / 2, dotSize, dotSize);
        TextRenderer.DrawText(graphics, Text, Font,
            new Rectangle(S(20), 0, Math.Max(1, Width - S(27)), Height), Theme.Text,
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

sealed class WrappedModTitle : Label
{
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 0 || Height <= 0) return;
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        var text = Text.Replace('\r', ' ').Replace('\n', ' ');
        var lineHeight = Font.Height;
        var split = -1;
        if (Height >= lineHeight * 2 && TextRenderer.MeasureText(text, Font).Width > Width)
        {
            split = text.LastIndexOf(' ');
            while (split > 0 && TextRenderer.MeasureText(text[..split], Font).Width > Width)
                split = text.LastIndexOf(' ', split - 1);
        }

        if (split > 0)
        {
            var y = (Height - lineHeight * 2) / 2;
            TextRenderer.DrawText(e.Graphics, text[..split], Font, new Rectangle(0, y, Width, lineHeight), ForeColor, flags);
            TextRenderer.DrawText(e.Graphics, text[(split + 1)..].TrimStart(), Font,
                new Rectangle(0, y + lineHeight, Width, lineHeight), ForeColor, flags);
        }
        else
            TextRenderer.DrawText(e.Graphics, text, Font, ClientRectangle, ForeColor, flags);
    }
}

sealed class ModSourceCard : Card
{
    public bool Empty;
    public bool Dragging;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!Dragging && !Empty) return;
        int S(int value) => Theme.ScaleForDpi(value, DeviceDpi);
        using var outline = Theme.Round(new RectangleF(S(1), S(1), Width - S(3), Height - S(3)), S(8));
        using var pen = new Pen(Dragging ? Theme.Amber : Theme.Mix(Theme.Line, Theme.Muted, .36), S(1));
        if (Empty && !Dragging) pen.DashPattern = [6, 5];
        e.Graphics.DrawPath(pen, outline);
    }
}

sealed class GarageBanner : Panel
{
    private static readonly Size ArtworkSize = new(2172, 724);
    private static readonly Bitmap? Night = LoadArt("garage-dark.png");
    private static readonly Bitmap? Day = LoadArt("garage-light.png");
    private static Size _frameSize;
    private static Bitmap? _nightFrame, _dayFrame;

    private readonly bool _dark = Theme.Dark;

    private static Bitmap? LoadArt(string name)
    {
        try
        {
            var image = UiAssets.LoadBitmap(name);
            if (image?.Size == ArtworkSize) return image;
            image?.Dispose();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or ExternalException or OutOfMemoryException)
        {
            // GDI+ also reports invalid image data as OutOfMemoryException.
            return null;
        }
    }

    public GarageBanner()
    {
        BackColor = _dark ? Color.FromArgb(16, 16, 17) : Color.White;
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = false;
        SetStyle(ControlStyles.Selectable | ControlStyles.Opaque, false);
    }

    private static Bitmap? ScaleFrame(Bitmap? art, Size size)
    {
        if (art is null) return null;
        var frame = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(frame);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        // The left third sits behind the text. Keep the wheel and splitter above the lower edge.
        float sourceWidth = art.Width * 2 / 3f;
        float sourceHeight = sourceWidth * size.Height / size.Width;
        var source = new RectangleF(art.Width - sourceWidth, (art.Height - sourceHeight) * .54f,
            sourceWidth, sourceHeight);
        g.DrawImage(art, new Rectangle(Point.Empty, size), source, GraphicsUnit.Pixel);
        return frame;
    }

    private void DrawGarage(Graphics g, int width, int height)
    {
        var frameWidth = Math.Clamp((int)Math.Round(width * .58), height * 2, (int)Math.Round(height * 2.36));
        var size = new Size(frameWidth, height);
        if (size != _frameSize)
        {
            _nightFrame?.Dispose();
            _dayFrame?.Dispose();
            _nightFrame = ScaleFrame(Night, size);
            _dayFrame = ScaleFrame(Day, size);
            _frameSize = size;
        }
        var left = Math.Max(width - frameWidth, (int)Math.Round(Math.Max(width * .39, height * .84)));
        var destination = new Rectangle(left, 0, frameWidth, height);
        var frame = _dark ? _nightFrame : _dayFrame;
        if (frame != null) g.DrawImageUnscaled(frame, destination.Location);

        // Overlap the solid edge and mirror the transparent end so GDI+ cannot wrap to opaque.
        var fade = new Rectangle(left - 1, 0, (int)(frameWidth * .46) + 1, height);
        using var shade = new LinearGradientBrush(fade, BackColor, Color.Transparent, 0f) { WrapMode = WrapMode.TileFlipX };
        shade.InterpolationColors = new ColorBlend
        {
            Colors = [BackColor, Color.FromArgb(235, BackColor), Color.FromArgb(35, BackColor), Color.FromArgb(0, BackColor)],
            Positions = [0, .35f, .83f, 1]
        };
        g.FillRectangle(shade, fade);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        var width = ClientSize.Width;
        var height = ClientSize.Height;
        using var background = new SolidBrush(Parent?.BackColor ?? Theme.Bg);
        g.FillRectangle(background, ClientRectangle);
        if (width < 24 || height < 24) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var border = Theme.Round(new RectangleF(0, 0, width - 1, height - 1), Theme.ScaleForDpi(16, DeviceDpi));
        g.SetClip(border, CombineMode.Intersect);
        using var garage = new SolidBrush(BackColor);
        g.FillRectangle(garage, ClientRectangle);
        DrawGarage(g, width, height);
        using var accent = new SolidBrush(Theme.PrimaryFill);
        int S(int value) => Theme.ScaleForDpi(value, DeviceDpi);
        for (var x = 29; x < 53; x += 8)
            g.FillPolygon(accent, new Point[] { new(S(x + 6), S(30)), new(S(x + 11), S(30)),
                new(S(x + 5), S(43)), new(S(x), S(43)) });
        g.Restore(state);
        using var outline = new Pen(Theme.Line);
        g.DrawPath(outline, border);
    }
}

// A click-through snapshot over live native controls. No layout is animated.
sealed class TransitionLayer : Control
{
    private const int DurationMs = 180;
    readonly Control parent;
    readonly Bitmap snapshot;
    readonly System.Windows.Forms.Timer timer = new() {Interval=15};
    readonly Stopwatch clock = new();
    readonly int offset;
    public TransitionLayer(Control parent, int direction)
    {
        this.parent=parent;
        offset = direction * Theme.ScaleForDpi(8, parent.DeviceDpi);
        var viewport = parent.ClientRectangle;
        Bounds=viewport;BackColor=parent.BackColor;TabStop=false;
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
        SetStyle(ControlStyles.Selectable, false);
        snapshot=new Bitmap(viewport.Width,viewport.Height);parent.DrawToBitmap(snapshot,viewport);
        parent.Resize+=OnParentResize;
        parent.Controls.Add(this);BringToFront();
        timer.Tick+=(_,_)=>{if(clock.ElapsedMilliseconds>=DurationMs || Motion.Reduced){Dispose();return;}Invalidate();};
        clock.Start();
        timer.Start();
    }
    void OnParentResize(object? sender,EventArgs e)=>Dispose();
    protected override void WndProc(ref Message m){if(m.Msg==0x84){m.Result=new IntPtr(-1);return;}base.WndProc(ref m);}
    protected override void OnPaint(PaintEventArgs e)
    {
        double t=Motion.Ease(Math.Min(1,clock.Elapsed.TotalMilliseconds/DurationMs));
        using var attrs=new ImageAttributes();attrs.SetColorMatrix(new ColorMatrix { Matrix33=(float)(.78+.22*t) });
        var destination = new Rectangle((int)Math.Round(offset * (1 - t)), 0, Width, Height);
        e.Graphics.DrawImage(snapshot,destination,0,0,snapshot.Width,snapshot.Height,GraphicsUnit.Pixel,attrs);
    }
    protected override void Dispose(bool disposing){if(disposing){parent.Resize-=OnParentResize;timer.Stop();timer.Dispose();snapshot.Dispose();}base.Dispose(disposing);}
}

sealed class StatusGlyph : Control
{
    private int SuccessDurationMs => Emphasized ? 320 : 180;
    public string IconName="loader-circle";
    public Color Ink=Theme.Muted;
    public bool Spinning;
    public bool Success;
    public bool Emphasized;
    public bool DpiScaledLayout;
    readonly Stopwatch clock = new();
    System.Windows.Forms.Timer? timer;
    bool successPlayed;

    public StatusGlyph()
    {
        var size = Theme.ScaleForDpi(44, DeviceDpi);
        Size = new Size(size, size);
        TabStop = false;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        StartAnimationIfVisible();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        StopAnimation();
        base.OnHandleDestroyed(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) StartAnimationIfVisible();
        else StopAnimation();
    }

    public void ShowStatus(string icon, Color ink, bool spinning, bool success)
    {
        if (IconName == icon && Ink == ink && Spinning == spinning && !success) return;
        StopAnimation();
        IconName = icon;
        Ink = ink;
        Spinning = spinning;
        Success = success;
        successPlayed = false;
        StartAnimationIfVisible();
        Invalidate();
    }

    private void StartAnimationIfVisible()
    {
        if (!Visible || !IsHandleCreated || Disposing || timer is not null
            || !(Spinning || Success && !successPlayed) || Motion.Reduced)
            return;
        successPlayed = Success;
        clock.Restart();
        timer = new System.Windows.Forms.Timer { Interval = 20 };
        timer.Tick += (_, _) =>
        {
            if (Motion.Reduced || (!Spinning && clock.ElapsedMilliseconds >= SuccessDurationMs))
                StopAnimation();
            Invalidate();
        };
        timer.Start();
    }

    private void StopAnimation()
    {
        timer?.Dispose();
        timer = null;
        clock.Stop();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int S(int value) => DpiScaledLayout ? Theme.ScaleForDpi(value,DeviceDpi) : value;
        var animatedSuccess = timer is not null && Success;
        var progress = animatedSuccess ? Motion.Ease(Math.Min(1, clock.Elapsed.TotalMilliseconds / SuccessDurationMs)) : 1;
        float scale = (float)(.88 + .12 * progress);
        e.Graphics.TranslateTransform(Width/2f,Height/2f);
        if (Emphasized)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var disc = new SolidBrush(Theme.Mix(Parent?.BackColor ?? Theme.Surface, Ink, .13));
            var diameter = S(52) * (float)(.84 + .16 * progress);
            e.Graphics.FillEllipse(disc, -diameter / 2f, -diameter / 2f, diameter, diameter);
            if (animatedSuccess)
            {
                PaintCheck(e.Graphics, clock.Elapsed.TotalMilliseconds / SuccessDurationMs, S(32));
                return;
            }
        }
        if (timer is not null && Spinning)
            e.Graphics.RotateTransform(clock.ElapsedMilliseconds % 900 * 360f / 900);
        int size = (int)Math.Round(S(32) * scale);
        int imageSize = S(40);
        var bounds = new Rectangle(-size / 2, -size / 2, size, size);
        var icon = Icons.Get(IconName, Ink, imageSize);
        if (!animatedSuccess)
        {
            e.Graphics.DrawImage(icon, bounds);
            return;
        }
        using var attrs = new ImageAttributes();
        attrs.SetColorMatrix(new ColorMatrix { Matrix33 = (float)(.65 + .35 * progress) });
        e.Graphics.DrawImage(icon,bounds,0,0,imageSize,imageSize,GraphicsUnit.Pixel,attrs);
    }

    private void PaintCheck(Graphics graphics, double time, int iconSize)
    {
        var unit = iconSize / 24f;
        using var pen = new Pen(Ink, 2 * unit) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var ringProgress = Motion.Ease(Math.Clamp(time / .72, 0, 1));
        if (ringProgress > 0)
            graphics.DrawArc(pen, -10 * unit, -10 * unit, 20 * unit, 20 * unit, -90, (float)(360 * ringProgress));
        var checkProgress = Motion.Ease(Math.Clamp((time - .32) / .68, 0, 1));
        if (checkProgress <= 0) return;
        var start = new PointF(-3 * unit, 0);
        var joint = new PointF(-unit, 2 * unit);
        if (checkProgress < 1.0 / 3)
        {
            var first = (float)(checkProgress * 3);
            graphics.DrawLine(pen, start, new PointF(start.X + 2 * unit * first, 2 * unit * first));
        }
        else
        {
            var second = (float)((checkProgress * 3 - 1) / 2);
            graphics.DrawLines(pen, [start, joint, new PointF(joint.X + 4 * unit * second, joint.Y - 4 * unit * second)]);
        }
    }

    protected override void Dispose(bool disposing){if(disposing)StopAnimation();base.Dispose(disposing);}
}

sealed class InstallActivityRail : Control
{
    private readonly Stopwatch clock = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 20 };

    public InstallActivityRail()
    {
        TabStop = false;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        timer.Tick += (_, _) =>
        {
            if (Motion.Reduced) timer.Stop();
            Invalidate();
        };
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Disposing || IsDisposed) return;
        if (Visible && !Motion.Reduced)
        {
            clock.Restart();
            timer.Start();
        }
        else timer.Stop();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 2 || Height < 2) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var track = Theme.Round(new RectangleF(0, 0, Width, Height), Height / 2f);
        using var background = new SolidBrush(Theme.Line);
        g.FillPath(background, track);
        if (!timer.Enabled) return;
        g.SetClip(track, CombineMode.Intersect);
        var band = Math.Max(1, Width / 3);
        var phase = (clock.ElapsedMilliseconds % 1400) / 1400f;
        var segment = new RectangleF(phase * (Width + band) - band, 0, band, Height);
        using var fill = new LinearGradientBrush(segment, Theme.Line, Theme.Line, 0f);
        fill.InterpolationColors = new ColorBlend
        {
            Colors = [Theme.Line, Theme.Amber, Theme.Line],
            Positions = [0f, .67f, 1f]
        };
        g.FillRectangle(fill, segment);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}

sealed class DarkCheckBox : CheckBox
{
    public bool DpiScaledLayout;
    public DarkCheckBox(){SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);UseVisualStyleBackColor=false;Theme.BindFontForDpi(this);}
    internal static int MeasureRequiredHeight(string text, Font font, int width, int deviceDpi = 96) =>
        Math.Max(Theme.ScaleForDpi(32,deviceDpi), TextLayout.MeasureWrappedHeight(text, font,
            Math.Max(1, width - Theme.ScaleForDpi(38,deviceDpi)), 8, deviceDpi));
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override void OnPaint(PaintEventArgs e)
    {
        int S(int value) => DpiScaledLayout ? Theme.ScaleForDpi(value,DeviceDpi) : value;
        var g=e.Graphics;g.Clear(Parent?.BackColor??Theme.Surface);g.SmoothingMode=SmoothingMode.AntiAlias;
        var box=new Rectangle(S(7),(Height-S(16))/2,S(16),S(16));
        using var fill=new SolidBrush(Checked?Theme.PrimaryFill:Theme.Raised);g.FillRectangle(fill,box);
        using var edge=new Pen(Theme.Muted,S(1));g.DrawRectangle(edge,box);
        if(Checked){using var check=new Pen(Theme.OnAmber,S(2));g.DrawLines(check,new Point[]{new Point(box.X+S(3),box.Y+S(8)),new Point(box.X+S(7),box.Y+S(12)),new Point(box.X+S(13),box.Y+S(4))});}
        var textWidth = Math.Max(1, Width - S(38));
        var measuredTextHeight = TextRenderer.MeasureText(Text, Font, new Size(textWidth, 0),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        var textTop = Math.Max(0, (Height - measuredTextHeight) / 2);
        var textRect = new Rectangle(S(31), textTop, textWidth,
            Math.Max(1, Math.Min(Height - textTop, measuredTextHeight + 2)));
        TextRenderer.DrawText(g, Text, Font, textRect, ForeColor,
            TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak |
            TextFormatFlags.PreserveGraphicsClipping);
        if(Focused && ShowFocusCues){using var p=Theme.Round(new RectangleF(S(1),S(1),Width-S(3),Height-S(3)),S(4));using var pen=new Pen(Theme.Amber,S(2));g.DrawPath(pen,p);}
    }
}


static class NativeFocusBorder
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetWindowDC(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window,IntPtr dc);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out NativeRect rect);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct NativeRect{public int Left,Top,Right,Bottom;}
    public static void Paint(IntPtr handle,bool focus)
    {
        if(!GetWindowRect(handle,out var r))return;IntPtr dc=GetWindowDC(handle);if(dc==IntPtr.Zero)return;
        try{using var g=Graphics.FromHdc(dc);using var pen=new Pen(focus?Theme.Amber:Theme.Line,2);g.DrawRectangle(pen,1,1,r.Right-r.Left-2,r.Bottom-r.Top-2);}finally{ReleaseDC(handle,dc);}
    }
}
sealed class DarkLogBox : TextBox
{
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);NativeFocusBorder.Paint(Handle,true);}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);NativeFocusBorder.Paint(Handle,false);}
    protected override void WndProc(ref Message m){base.WndProc(ref m);if(m.Msg is 0x85 or 0xF && IsHandleCreated && !IsDisposed)NativeFocusBorder.Paint(Handle,Focused);}
}
