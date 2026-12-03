using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class NativeMethods
{
    public const int HWND_BROADCAST = 0xffff;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    public const int WindowRadius = 16;

    public static void ClipRoundWindow(Form form)
    {
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        var w = form.Width;
        var h = form.Height;
        if (w < 8 || h < 8) return;
        var d = WindowRadius * 2;
        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, d, d);
        if (rgn == IntPtr.Zero) return;
        SetWindowRgn(form.Handle, rgn, true);
    }

    private const int WmNclButtonDown = 0xA1;
    private const int HtCaption = 2;

    public static void ForceHandle(Form form)
    {
        if (form == null) return;
        try { if (form.Handle == IntPtr.Zero) { } } catch {}
    }

    public static void DragMove(Form form)
    {
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        try
        {
            ReleaseCapture();
            SendMessage(form.Handle, WmNclButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
        }
        catch {}
    }
}

internal static class DwmChrome
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int preferredAppMode);

    public static void ForceAppDark()
    {
        try { SetPreferredAppMode(2); } catch {}
    }

    public static void Apply(Form form)
    {
        if (form == null) return;
        ApplyHandle(form);
        form.HandleCreated += delegate { ApplyHandle(form); };
        form.Shown += delegate { ApplyHandle(form); };
    }

    private static int _nativeRoundState; // 0 = unknown, 1 = yes, -1 = no

    public static bool HasNativeRounding(Form form)
    {
        if (_nativeRoundState != 0) return _nativeRoundState == 1;
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return false;
        try
        {
            var round = DwmwcpRound;
            var ok = DwmSetWindowAttribute(form.Handle, DwmwaWindowCornerPreference, ref round, 4) == 0;
            _nativeRoundState = ok ? 1 : -1;
            return ok;
        }
        catch
        {
            _nativeRoundState = -1;
            return false;
        }
    }

    private static void ApplyHandle(Form form)
    {
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        try
        {
            var hwnd = form.Handle;
            var dark = 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, 4);
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref dark, 4);
            if (HasNativeRounding(form))
            {
                var round = DwmwcpRound;
                var border = ColorTranslator.ToWin32(Color.FromArgb(46, 46, 54));
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, 4);
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, 4);
            }
            // Never set DWMWA_CAPTION_COLOR or DWMWA_NCRENDERING_POLICY on borderless glass windows:
            // DWMWA_CAPTION_COLOR paints a solid black strip across the top on Windows 11, and
            // DWMWA_NCRENDERING_POLICY breaks SetWindowRgn rounded corners & DWM blur on Windows 10.
        }
        catch {}
    }
}

internal class IbForm : Form
{
    private const int WmEraseBkgnd = 0x0014;

    public IbForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        BackColor = Color.Black;
        ForeColor = Color.White;
        DoubleBuffered = false;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw,
            true);
        DwmChrome.Apply(this);
        HandleCreated += delegate { ApplyGlassAndCorners(); };
        SizeChanged += delegate { ClipCorners(); };
        Shown += delegate { ApplyGlassAndCorners(); };
        VisibleChanged += delegate { if (Visible) ApplyGlassAndCorners(); };
    }

    private bool _applying;
    private bool _glassApplied;
    private int _clippedW;
    private int _clippedH;

    private void ApplyGlassAndCorners()
    {
        if (_applying || IsDisposed || Disposing || !IsHandleCreated || !Visible) return;
        _applying = true;
        try
        {
            if (!_glassApplied)
            {
                DwmGlass.Apply(this);
                _glassApplied = true;
            }
            if (DwmChrome.HasNativeRounding(this))
            {
                if (Region != null) Region = null;
            }
            else if (_clippedW != Width || _clippedH != Height)
            {
                _clippedW = Width;
                _clippedH = Height;
                NativeMethods.ClipRoundWindow(this);
            }
        }
        catch {}
        finally { _applying = false; }
    }

    private void ClipCorners()
    {
        if (_applying || IsDisposed || Disposing || !IsHandleCreated || !Visible) return;
        if (DwmChrome.HasNativeRounding(this)) return;
        if (_clippedW == Width && _clippedH == Height) return;
        _clippedW = Width;
        _clippedH = Height;
        try { NativeMethods.ClipRoundWindow(this); }
        catch {}
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmEraseBkgnd)
        {
            m.Result = (IntPtr)1;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
    }
}

internal static class DwmGlass
{
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtTransientWindow = 3; // Win11 native Acrylic
    private const int WcaAccentPolicy = 19;
    private const int AccentBlurBehind = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int State;
        public int Flags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinCompAttrData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WinCompAttrData data);

    public static void Apply(Form form)
    {
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        try
        {
            var dark = 1;
            DwmSetWindowAttribute(form.Handle, 20, ref dark, 4);
            DwmSetWindowAttribute(form.Handle, 19, ref dark, 4);
        }
        catch {}

        try
        {
            var m = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(form.Handle, ref m);
        }
        catch {}

        try
        {
            var backdrop = DwmsbtTransientWindow;
            if (DwmSetWindowAttribute(form.Handle, DwmwaSystemBackdropType, ref backdrop, 4) == 0)
                return;
        }
        catch {}

        // On Windows 10, ACCENT_ENABLE_BLURBEHIND (3) composites cleanly with 32-bit DIB alpha
        // both while idle and while dragging (unlike AccentAcrylic=4 + SetWindowRgn).
        SetAccent(form.Handle, AccentBlurBehind, 0);
    }

    private static bool SetAccent(IntPtr hwnd, int state, int color)
    {
        var accent = new AccentPolicy { State = state, Flags = 0, GradientColor = color };
        var size = Marshal.SizeOf(accent);
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WinCompAttrData
            {
                Attribute = WcaAccentPolicy,
                Data = ptr,
                SizeOfData = size,
            };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}

internal static class StreamCapture
{
    private const uint WdaNone = 0x00000000;
    private const uint WdaExcludeFromCapture = 0x00000011;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    private static readonly List<Form> _forms = new List<Form>();
    public static bool Hidden;

    public static void Attach(Form form)
    {
        if (form == null) return;
        if (!_forms.Contains(form)) _forms.Add(form);
        form.HandleCreated += StreamCaptureOnHandle;
        form.Shown += StreamCaptureOnHandle;
        form.FormClosed += delegate
        {
            _forms.Remove(form);
        };
        Apply(form);
    }

    public static void SetHidden(bool hidden)
    {
        Hidden = hidden;
        foreach (var f in _forms.ToArray()) Apply(f);
    }

    private static void StreamCaptureOnHandle(object sender, EventArgs e)
    {
        Apply(sender as Form);
    }

    private static void Apply(Form form)
    {
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        try { SetWindowDisplayAffinity(form.Handle, Hidden ? WdaExcludeFromCapture : WdaNone); }
        catch {}
    }
}
