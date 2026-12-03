using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace IntelByteSetup
{
    // DWM glass + rounded corners + caption drag, same recipe as the app (launcher/Native.cs DwmGlass/IbForm).
    internal static class Glass
    {
        [StructLayout(LayoutKind.Sequential)] private struct Margins { public int L, R, T, B; }
        [StructLayout(LayoutKind.Sequential)] private struct AccentPolicy { public int State, Flags, GradientColor, AnimationId; }
        [StructLayout(LayoutKind.Sequential)] private struct WinCompAttrData { public int Attribute; public IntPtr Data; public int SizeOfData; }

        [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WinCompAttrData data);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);

        private static int _nativeRoundState; // 0 = unknown, 1 = yes, -1 = no

        public static bool HasNativeRounding(Form f)
        {
            if (_nativeRoundState != 0) return _nativeRoundState == 1;
            if (f == null || f.IsDisposed || !f.IsHandleCreated) return false;
            try
            {
                var round = 2; // DWMWCP_ROUND
                var ok = DwmSetWindowAttribute(f.Handle, 33, ref round, 4) == 0;
                _nativeRoundState = ok ? 1 : -1;
                return ok;
            }
            catch
            {
                _nativeRoundState = -1;
                return false;
            }
        }

        public static void Apply(Form f)
        {
            if (f == null || f.IsDisposed || !f.IsHandleCreated) return;
            var h = f.Handle;
            try { var dark = 1; DwmSetWindowAttribute(h, 20, ref dark, 4); DwmSetWindowAttribute(h, 19, ref dark, 4); } catch {}
            var nativeRound = HasNativeRounding(f);
            if (nativeRound)
            {
                try { var round = 2; DwmSetWindowAttribute(h, 33, ref round, 4); } catch {}
                try { var border = ColorTranslator.ToWin32(Color.FromArgb(46, 46, 54)); DwmSetWindowAttribute(h, 34, ref border, 4); } catch {}
            }
            try { var m = new Margins { L = -1, R = -1, T = -1, B = -1 }; DwmExtendFrameIntoClientArea(h, ref m); } catch {}
            var backdropOk = false;
            try { var backdrop = 3; backdropOk = DwmSetWindowAttribute(h, 38, ref backdrop, 4) == 0; } catch {}   // Win11 acrylic
            if (!backdropOk) SetAccent(h, 3);                                                                       // Win10 blur-behind
            if (nativeRound)
            {
                if (f.Region != null) f.Region = null;
            }
            else
            {
                var rgn = CreateRoundRectRgn(0, 0, f.Width + 1, f.Height + 1, 32, 32);
                if (rgn != IntPtr.Zero) SetWindowRgn(h, rgn, true);
            }
        }

        private static void SetAccent(IntPtr hwnd, int state)
        {
            var accent = new AccentPolicy { State = state };
            var size = Marshal.SizeOf(accent);
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WinCompAttrData { Attribute = 19, Data = ptr, SizeOfData = size };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            catch {}
            finally { Marshal.FreeHGlobal(ptr); }
        }

        public static void DragMove(Form f)
        {
            try { ReleaseCapture(); SendMessage(f.Handle, 0xA1, (IntPtr)2, IntPtr.Zero); } catch {}
        }
    }

    // 32-bit top-down DIB: alpha 0 shows the live blur behind the window, partial alpha = smoked glass.
    internal sealed class GlassSurface : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
            public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
            public uint biClrUsed; public uint biClrImportant;
        }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory")] private static extern void ZeroMemory(IntPtr dest, IntPtr size);

        private IntPtr _dc, _dib, _old, _bits;
        private Bitmap _wrap;
        private int _w, _h;

        private void Ensure(IntPtr refHdc, int w, int h)
        {
            if (_dc != IntPtr.Zero && _w == w && _h == h) return;
            Release();
            _dc = CreateCompatibleDC(refHdc);
            var bi = new BITMAPINFO();
            bi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bi.bmiHeader.biWidth = w; bi.bmiHeader.biHeight = -h; bi.bmiHeader.biPlanes = 1; bi.bmiHeader.biBitCount = 32;
            _dib = CreateDIBSection(_dc, ref bi, 0, out _bits, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero) { DeleteDC(_dc); _dc = IntPtr.Zero; return; }
            _old = SelectObject(_dc, _dib);
            _wrap = new Bitmap(w, h, w * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, _bits);
            _w = w; _h = h;
        }

        public void Paint(Graphics dest, int w, int h, Action<Graphics> draw)
        {
            if (w < 1 || h < 1) return;
            var hdc = dest.GetHdc();
            try
            {
                Ensure(hdc, w, h);
                if (_wrap == null) return;
                ZeroMemory(_bits, (IntPtr)(w * h * 4));
                using (var g = Graphics.FromImage(_wrap))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.TextRenderingHint = TextRenderingHint.AntiAlias;
                    draw(g);
                }
                BitBlt(hdc, 0, 0, w, h, _dc, 0, 0, 0x00CC0020);
            }
            finally { dest.ReleaseHdc(hdc); }
        }

        private void Release()
        {
            if (_wrap != null) { _wrap.Dispose(); _wrap = null; }
            if (_dc != IntPtr.Zero)
            {
                if (_old != IntPtr.Zero) SelectObject(_dc, _old);
                if (_dib != IntPtr.Zero) DeleteObject(_dib);
                DeleteDC(_dc);
            }
            _dc = _dib = _old = _bits = IntPtr.Zero; _w = _h = 0;
        }

        public void Dispose() { Release(); }
    }

    // Inter (same files as the app), loaded from embedded resources; falls back to Segoe UI.
    internal static class Fonts
    {
        private static PrivateFontCollection _reg, _med, _semi;

        public static Font Get(float px, int weight)
        {
            try
            {
                var col = weight >= 600 ? Load(ref _semi, "IntelByteSetup.Inter-SemiBold.ttf")
                        : weight >= 500 ? Load(ref _med, "IntelByteSetup.Inter-Medium.ttf")
                        : Load(ref _reg, "IntelByteSetup.Inter-Regular.ttf");
                if (col != null && col.Families.Length > 0) return new Font(col.Families[0], px, FontStyle.Regular, GraphicsUnit.Pixel);
            }
            catch {}
            return new Font("Segoe UI", px, weight >= 600 ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private static PrivateFontCollection Load(ref PrivateFontCollection col, string res)
        {
            if (col != null) return col;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(res))
            {
                if (s == null) return null;
                var bytes = new byte[s.Length];
                var read = 0;
                while (read < bytes.Length) read += s.Read(bytes, read, bytes.Length - read);
                var mem = Marshal.AllocCoTaskMem(bytes.Length);       // kept alive for the process lifetime (GDI+ reads it lazily)
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                col = new PrivateFontCollection();
                col.AddMemoryFont(mem, bytes.Length);
            }
            return col;
        }
    }
}
