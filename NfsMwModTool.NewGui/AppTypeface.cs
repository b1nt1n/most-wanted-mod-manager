using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace NfsMwModTool.NewGui;

internal static class AppTypeface
{
    // TextRenderer uses GDI, while the custom drawing code uses GDI+.
    // Keep both faces and their backing buffers alive for the shared font cache.
    private static readonly PrivateFontCollection Fonts = new();
    private static readonly List<byte[]> Buffers = [];
    internal static readonly FontFamily Family = Load();

    [DllImport("gdi32.dll")]
    private static extern IntPtr AddFontMemResourceEx(IntPtr data, uint length, IntPtr reserved, out uint count);

    private static FontFamily Load()
    {
        foreach (var face in new[] { "Onest-Regular.ttf", "Onest-Bold.ttf" })
        {
            using var stream = UiAssets.Open(face);
            if (stream == null) return SystemFonts.MessageBoxFont!.FontFamily;
            var bytes = GC.AllocateArray<byte>(checked((int)stream.Length), pinned: true);
            stream.ReadExactly(bytes);
            Buffers.Add(bytes);
            var address = Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0);
            if (AddFontMemResourceEx(address, (uint)bytes.Length, IntPtr.Zero, out _) == IntPtr.Zero)
                return SystemFonts.MessageBoxFont!.FontFamily;
            Fonts.AddMemoryFont(address, bytes.Length);
        }
        return Fonts.Families.FirstOrDefault(f => f.Name == "Onest") ?? SystemFonts.MessageBoxFont!.FontFamily;
    }
}
