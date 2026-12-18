using System.Diagnostics;
using System.Runtime.InteropServices;
namespace NfsMwModTool.NewGui;

static class WindowChrome
{
    private const uint Invalidate = 0x0001;
    private const uint AllChildren = 0x0080;
    private const uint UpdateNow = 0x0100;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetWindowTheme(IntPtr window, string name, string? subId);

    internal static void StyleScrollbars(IntPtr window, bool dark) =>
        SetWindowTheme(window, dark ? "DarkMode_Explorer" : "Explorer", null);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr rectangle, IntPtr region, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint parameter, nint data);

    internal static void RepaintTogether(Form window, Action update)
    {
        if (!window.IsHandleCreated || !window.Visible)
        {
            update();
            return;
        }
        const uint setRedraw = 0x000B;
        var handle = window.Handle;
        SendMessage(handle, setRedraw, 0, 0);
        try { update(); }
        finally
        {
            if (window.IsHandleCreated && window.Handle == handle)
            {
                SendMessage(handle, setRedraw, 1, 0);
                const uint erase = 0x0004, frame = 0x0400;
                if (!RedrawWindow(handle, 0, 0, Invalidate | AllChildren | UpdateNow | erase | frame))
                    window.Refresh();
            }
        }
    }

    internal static void PaintBeforeShowing(Form window)
    {
        if (window.IsHandleCreated && !RedrawWindow(window.Handle, IntPtr.Zero, IntPtr.Zero, Invalidate | AllChildren | UpdateNow))
            window.Refresh();
    }

    public static void Apply(IntPtr handle, bool dark = true)
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10))return;
        try
        {
            int enabled=dark ? 1 : 0;
            if(DwmSetWindowAttribute(handle,20,ref enabled,4)<0)DwmSetWindowAttribute(handle,19,ref enabled,4);
            int caption=dark ? 0x00171615 : 0x00F3F4F6;
            int text=dark ? 0x00EBEFEE : 0x00202326;
            DwmSetWindowAttribute(handle,35,ref caption,4);DwmSetWindowAttribute(handle,36,ref text,4);
        }
        catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
    }
}
sealed class DarkDialog : Form
{
    private System.Windows.Forms.Timer? openingTimer;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool AnimateOpening { get; set; }

    public DarkDialog()
    {
        Opacity = 0;
        AutoScaleMode = AutoScaleMode.None;
        Theme.BindFontForDpi(this);
    }

    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);WindowChrome.Apply(Handle,Theme.Dark);}

    protected override void OnShown(EventArgs e)
    {
        WindowChrome.PaintBeforeShowing(this);
        Opacity = AnimateOpening && !Motion.Reduced ? .78 : 1;
        base.OnShown(e);
        if (IsDisposed || Disposing || Opacity >= 1) return;
        var clock = Stopwatch.StartNew();
        openingTimer = new System.Windows.Forms.Timer { Interval = 15 };
        openingTimer.Tick += (_, _) =>
        {
            var progress = Math.Min(1, clock.Elapsed.TotalMilliseconds / 180);
            if (progress < 1 && !Motion.Reduced)
            {
                Opacity = .78 + .22 * Motion.Ease(progress);
                return;
            }
            Opacity = 1;
            StopOpening();
        };
        openingTimer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) StopOpening();
        base.Dispose(disposing);
    }

    private void StopOpening()
    {
        openingTimer?.Dispose();
        openingTimer = null;
    }
}
