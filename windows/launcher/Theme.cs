using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class AppTheme
{
    public static readonly Color Bg = Color.FromArgb(14, 14, 18);
    public static readonly Color HeaderBg = Color.FromArgb(88, 10, 10, 14);
    public static readonly Color Surface = Color.FromArgb(82, 16, 16, 22);
    public static readonly Color SurfaceHover = Color.FromArgb(118, 28, 28, 36);
    public static readonly Color Well = Color.FromArgb(115, 18, 18, 24);
    public static readonly Color Border = Color.FromArgb(30, 255, 255, 255);
    public static readonly Color BorderStrong = Color.FromArgb(62, 255, 255, 255);
    public static readonly Color TextPrimary = Color.FromArgb(246, 246, 250);
    public static readonly Color TextSecondary = Color.FromArgb(182, 182, 192);
    public static readonly Color TextMuted = Color.FromArgb(132, 132, 144);
    public static readonly Color ActiveFill = Color.FromArgb(240, 240, 244);
    public static readonly Color ActiveInk = Color.FromArgb(12, 12, 15);
    public static readonly Color AccentGreen = Color.FromArgb(34, 197, 94);
    public static readonly Color AccentRed = Color.FromArgb(239, 68, 68);

    // Backwards-compatible aliases
    public static readonly Color HeroA = Surface;
    public static readonly Color HeroB = Bg;
    public static readonly Color Glass = Surface;
    public static readonly Color GlassHi = SurfaceHover;
    public static readonly Color Card = Surface;
    public static readonly Color CardHi = SurfaceHover;
    public static readonly Color Line = Border;
    public static readonly Color Btn = Color.FromArgb(24, 24, 30);
    public static readonly Color BtnHover = Color.FromArgb(34, 34, 42);
    public static readonly Color BtnBorder = Color.FromArgb(44, 44, 54);
    public static readonly Color Dim = TextSecondary;
    public static readonly Color Muted = TextMuted;

    public const int Radius = 14;
    public const int BtnRadius = 10;
    public const int Caption = 36;
}

internal sealed class DibSurface : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage,
        out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr hdcDest, int xDest, int yDest, int w, int h,
        IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory")]
    private static extern void ZeroMemory(IntPtr dest, IntPtr size);

    private const uint Srccopy = 0x00CC0020;

    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldObj;
    private IntPtr _bits;
    private Bitmap _wrap;
    private int _w;
    private int _h;

    private void Ensure(IntPtr refHdc, int w, int h)
    {
        if (w < 1 || h < 1) return;
        if (_memDc != IntPtr.Zero && _dib != IntPtr.Zero && _wrap != null && _w == w && _h == h) return;
        Release();
        _memDc = CreateCompatibleDC(refHdc);
        if (_memDc == IntPtr.Zero) return;

        var bi = new BITMAPINFO();
        bi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
        bi.bmiHeader.biWidth = w;
        bi.bmiHeader.biHeight = -h; // top-down
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        bi.bmiHeader.biCompression = 0; // BI_RGB

        _dib = CreateDIBSection(_memDc, ref bi, 0, out _bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
        {
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
            return;
        }
        _oldObj = SelectObject(_memDc, _dib);
        _wrap = new Bitmap(w, h, w * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, _bits);
        _w = w;
        _h = h;
    }

    public void Paint(Graphics dest, int w, int h, Action<Graphics> draw)
    {
        if (dest == null || w < 1 || h < 1 || draw == null) return;
        var destHdc = dest.GetHdc();
        try
        {
            Ensure(destHdc, w, h);
            if (_memDc == IntPtr.Zero || _bits == IntPtr.Zero || _wrap == null) return;

            // Exact ARGB(0,0,0,0) -> reveals live Windows DWM Acrylic frosted blur behind the window
            ZeroMemory(_bits, (IntPtr)(w * h * 4));

            using (var g = Graphics.FromImage(_wrap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.CompositingQuality = CompositingQuality.Default;
                g.CompositingMode = CompositingMode.SourceOver;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                draw(g);
            }

            BitBlt(destHdc, 0, 0, w, h, _memDc, 0, 0, Srccopy);
        }
        finally
        {
            dest.ReleaseHdc(destHdc);
        }
    }

    public Bitmap RenderToBitmap(int w, int h, Action<Graphics> draw)
    {
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.CompositingMode = CompositingMode.SourceOver;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            draw(g);
        }
        return bmp;
    }

    private void Release()
    {
        if (_wrap != null)
        {
            try { _wrap.Dispose(); } catch {}
            _wrap = null;
        }
        if (_memDc != IntPtr.Zero)
        {
            if (_oldObj != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldObj);
                _oldObj = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero)
            {
                DeleteObject(_dib);
                _dib = IntPtr.Zero;
            }
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        _bits = IntPtr.Zero;
        _w = 0;
        _h = 0;
    }

    public void Dispose()
    {
        Release();
    }
}

internal static class PaintUtil
{
    public static void FillOpaque(Graphics g, Rectangle r, Color color)
    {
        var prev = g.CompositingMode;
        g.CompositingMode = CompositingMode.SourceCopy;
        using (var b = new SolidBrush(Color.FromArgb(255, color)))
            g.FillRectangle(b, r);
        g.CompositingMode = prev;
    }

    public static Color ParentSurface(Control c)
    {
        if (c == null || c.Parent == null) return AppTheme.Bg;
        return c.Parent.BackColor.A == 255 ? c.Parent.BackColor : AppTheme.Bg;
    }

    private static readonly StringFormat SfNear = MakeSf(StringAlignment.Near, false);
    private static readonly StringFormat SfCenter = MakeSf(StringAlignment.Center, false);
    private static readonly StringFormat SfFar = MakeSf(StringAlignment.Far, false);

    private static StringFormat MakeSf(StringAlignment align, bool wrap)
    {
        var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.Alignment = align;
        sf.LineAlignment = StringAlignment.Center;
        sf.Trimming = StringTrimming.EllipsisCharacter;
        sf.FormatFlags = StringFormatFlags.MeasureTrailingSpaces;
        if (!wrap) sf.FormatFlags |= StringFormatFlags.NoWrap;
        return sf;
    }

    public static void DrawText(
        Graphics g,
        string text,
        Font font,
        Rectangle rect,
        Color color,
        StringAlignment align,
        StringAlignment lineAlign,
        bool wrap)
    {
        if (string.IsNullOrEmpty(text) || rect.Width < 2 || rect.Height < 2) return;
        var rf = new RectangleF(rect.X, rect.Y, rect.Width, rect.Height);
        using (var brush = new SolidBrush(color))
        {
            if (!wrap && lineAlign == StringAlignment.Center)
            {
                var sf = align == StringAlignment.Center ? SfCenter : (align == StringAlignment.Far ? SfFar : SfNear);
                g.DrawString(text, font, brush, rf, sf);
                return;
            }
            using (var sf = MakeSf(align, wrap))
            {
                sf.LineAlignment = lineAlign;
                g.DrawString(text, font, brush, rf, sf);
            }
        }
    }
}

internal static class UiAnim
{
    public static float Clamp01(float v)
    {
        if (v < 0f) return 0f;
        if (v > 1f) return 1f;
        return v;
    }

    public static float Lerp(float a, float b, float t)
    {
        return a + (b - a) * t;
    }

    public static float EaseOutCubic(float t)
    {
        t = Clamp01(t);
        var inv = 1f - t;
        return 1f - inv * inv * inv;
    }

    public static Color LerpColor(Color a, Color b, float t)
    {
        t = Clamp01(t);
        var ca = (int)Math.Round(a.A + (b.A - a.A) * t);
        var cr = (int)Math.Round(a.R + (b.R - a.R) * t);
        var cg = (int)Math.Round(a.G + (b.G - a.G) * t);
        var cb = (int)Math.Round(a.B + (b.B - a.B) * t);
        return Color.FromArgb(
            Math.Max(0, Math.Min(255, ca)),
            Math.Max(0, Math.Min(255, cr)),
            Math.Max(0, Math.Min(255, cg)),
            Math.Max(0, Math.Min(255, cb)));
    }

    public static bool StepToward(ref float current, float target, float speed, float dt, float epsilon)
    {
        var diff = target - current;
        if (Math.Abs(diff) <= epsilon)
        {
            var changed = current != target;
            current = target;
            return changed;
        }
        var factor = 1f - (float)Math.Exp(-speed * Math.Max(0.001f, Math.Min(0.1f, dt)));
        current += diff * factor;
        if (Math.Abs(target - current) <= epsilon)
            current = target;
        return true;
    }
}

internal static class GlassPaint
{
    public static readonly Color WellFill = Color.FromArgb(255, 24, 24, 30);

    public static Bitmap MakeFrost(int w, int h, Image logo)
    {
        return null;
    }

    // Delicate 1px inner top specular glass sheen fading smoothly to transparent at the corners
    public static void DrawTopSpecular(Graphics g, Rectangle r, int radius, int peakAlpha)
    {
        if (g == null || peakAlpha <= 0 || r.Width < 12 || r.Height < 4) return;
        var inset = Math.Max(4, Math.Min(radius, r.Width / 4));
        var x1 = r.X + inset;
        var x2 = r.Right - inset;
        if (x2 - x1 < 6) return;
        var y = r.Y + 1;
        var a = Math.Max(0, Math.Min(255, peakAlpha));
        var clear = Color.FromArgb(0, 255, 255, 255);
        var peak = Color.FromArgb(a, 255, 255, 255);
        using (var brush = new LinearGradientBrush(new Point(x1, y), new Point(x2, y), clear, clear))
        {
            var cb = new ColorBlend(4);
            cb.Positions = new float[] { 0f, 0.22f, 0.78f, 1f };
            cb.Colors = new Color[] { clear, peak, peak, clear };
            brush.InterpolationColors = cb;
            using (var pen = new Pen(brush, 1f))
                g.DrawLine(pen, x1, y, x2, y);
        }
    }

    public static void FillGlassTint(Graphics g, Rectangle bounds, bool active, bool roundedBorder)
    {
        if (bounds.Width < 4 || bounds.Height < 4) return;

        // Uniform smoked frosted glass tint layered directly over pure DWM BlurBehind
        using (var tint = new SolidBrush(ThemePrefs.WindowTint(active)))
            g.FillRectangle(tint, bounds);

        // Subtle top ambient theme glow for non-monochrome themes
        var accent = ThemePrefs.AccentColor;
        if (ThemePrefs.ThemeIndex > 0)
        {
            var glowH = Math.Min(160, bounds.Height / 2);
            var glowRect = new Rectangle(bounds.X, bounds.Y, bounds.Width, Math.Max(4, glowH));
            using (var lg = new LinearGradientBrush(glowRect, Color.FromArgb(active ? 26 : 14, accent.R, accent.G, accent.B), Color.FromArgb(0, accent.R, accent.G, accent.B), LinearGradientMode.Vertical))
                g.FillRectangle(lg, glowRect);
        }

        // Delicate 1px inner top specular glass highlight along the window top edge
        DrawTopSpecular(g, bounds, NativeMethods.WindowRadius, active ? 24 : 16);

        // Crisp 1px frosted glass rim (Windows 11 draws its own rounded border via DWMWA_BORDER_COLOR)
        if (roundedBorder)
        {
            var rim = new Rectangle(bounds.X, bounds.Y, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1));
            using (var pen = new Pen(Color.FromArgb(34, 255, 255, 255), 1f))
            using (var rp = UiShapes.RoundedRect(rim, NativeMethods.WindowRadius - 1))
                g.DrawPath(pen, rp);
        }
    }

    public static void FillCard(Graphics g, Rectangle bounds, Bitmap backdrop)
    {
        FillGlassTint(g, bounds, true, true);
    }

    public static void DrawMark(Graphics g, Rectangle box, Image src)
    {
        if (box.Width < 4 || box.Height < 4) return;
        var prevSmooth = g.SmoothingMode;
        var prevInterp = g.InterpolationMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        using (var circle = new GraphicsPath())
        {
            circle.AddEllipse(box);
            g.SetClip(circle);
            using (var matte = new SolidBrush(Color.FromArgb(180, 14, 14, 18)))
                g.FillEllipse(matte, box);
            if (src != null)
                g.DrawImage(src, box);
            g.ResetClip();
            using (var pen = new Pen(Color.FromArgb(44, 255, 255, 255), 1f))
                g.DrawEllipse(pen, box);
        }
        g.SmoothingMode = prevSmooth;
        g.InterpolationMode = prevInterp;
    }

    public static void DrawDot(Graphics g, Rectangle r, Color c, bool hot)
    {
        if (hot) r.Inflate(1, 1);
        using (var b = new SolidBrush(c))
            g.FillEllipse(b, r);
    }

    public static void DrawWell(Graphics g, Rectangle r, bool focus)
    {
        using (var path = UiShapes.RoundedRect(r, 10))
        using (var fill = new SolidBrush(Color.FromArgb(128, 18, 18, 24)))
            g.FillPath(fill, path);
        using (var path = UiShapes.RoundedRect(r, 10))
        using (var pen = new Pen(Color.FromArgb(focus ? 96 : 32, 255, 255, 255), 1f))
            g.DrawPath(pen, path);
    }
}

internal static class UiShapes
{
    public static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(4, radius * 2);
        // Clamp to a full pill instead of falling back to a square box
        d = Math.Min(d, Math.Min(r.Width, r.Height));
        if (d < 2)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static GraphicsPath Scallop(float cx, float cy, float rBase, float rAmp, int lobes, float rotDeg)
    {
        var steps = lobes * 16;
        var pts = new PointF[steps];
        var rotRad = rotDeg * (float)(Math.PI / 180.0);
        for (var i = 0; i < steps; i++)
        {
            var t = (float)(2.0 * Math.PI * i / steps);
            var r = rBase + rAmp * (float)Math.Cos(lobes * t);
            var a = t + rotRad;
            pts[i] = new PointF(cx + r * (float)Math.Cos(a), cy + r * (float)Math.Sin(a));
        }
        var path = new GraphicsPath();
        path.AddClosedCurve(pts, 0.35f);
        return path;
    }

    public static void ApplyRoundedRegion(Control c, int radius)
    {
        if (c == null || c.IsDisposed || c.Width < 8 || c.Height < 8) return;
        try
        {
            using (var path = RoundedRect(new Rectangle(0, 0, c.Width, c.Height), radius))
                c.Region = new Region(path);
        }
        catch {}
    }
}

internal class BareField : TextBox
{
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string app, string id);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref RECT lParam);

    private const int EmSetRect = 0xB3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    public BareField()
    {
        BorderStyle = BorderStyle.None;
        BackColor = GlassPaint.WellFill;
        ForeColor = AppTheme.TextPrimary;
        Multiline = true;
        AcceptsReturn = false;
        WordWrap = false;
        CausesValidation = false;
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        if (e.KeyChar == '\r' || e.KeyChar == '\n')
        {
            e.Handled = true;
            return;
        }
        base.OnKeyPress(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { SetWindowTheme(Handle, "", ""); } catch {}
        PadText();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        PadText();
    }

    public void PadText()
    {
        if (IsDisposed || !IsHandleCreated || Width < 8 || Height < 8) return;
        var line = Math.Max(12, Font.Height);
        var top = Math.Max(0, (Height - line) / 2);
        var rc = new RECT { Left = 10, Top = top, Right = Math.Max(12, Width - 6), Bottom = Height - 2 };
        try { SendMessage(Handle, EmSetRect, IntPtr.Zero, ref rc); } catch {}
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle &= ~0x00000200;
            cp.Style &= ~0x00800000;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0085)
        {
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }
}

internal sealed class GlassField : Panel
{
    public readonly BareField Box;
    public string Ghost;
    public string Kicker;
    public string Optional;
    public bool ShowPlus;
    public bool Busy;
    public Color OuterBg = Color.FromArgb(142, 10, 10, 14);
    public event EventHandler PlusClick;

    private bool _plusHot;
    private bool _caretOn = true;
    private float _scrollX;
    private readonly System.Windows.Forms.Timer _caretTimer;
    private readonly Font _kicker;
    private readonly Font _ghost;
    private readonly DibSurface _dib = new DibSurface();

    public GlassField(string ghost)
    {
        Ghost = ghost;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        DoubleBuffered = false;
        BackColor = Color.Black;
        TabStop = false;
        _kicker = Program.LoadUiFont(7.2f, 600);
        _ghost = Program.LoadUiFont(9.5f, 400);
        Box = new BareField
        {
            BackColor = GlassPaint.WellFill,
            ForeColor = AppTheme.TextPrimary,
            Font = _ghost,
            Visible = true,
            Bounds = new Rectangle(-4000, 0, 260, 22),
        };
        Controls.Add(Box);

        _caretTimer = new System.Windows.Forms.Timer { Interval = 530 };
        _caretTimer.Tick += delegate
        {
            if (IsDisposed || Disposing || !Box.Focused)
            {
                _caretTimer.Stop();
                return;
            }
            _caretOn = !_caretOn;
            Invalidate();
        };

        Box.GotFocus += delegate
        {
            if (IsDisposed || Disposing) return;
            _caretOn = true;
            _caretTimer.Stop();
            _caretTimer.Start();
            Invalidate();
        };
        Box.LostFocus += delegate
        {
            if (IsDisposed || Disposing) return;
            _caretTimer.Stop();
            _caretOn = false;
            Invalidate();
        };
        Box.TextChanged += delegate { OnCaretActivity(); };
        Box.KeyUp += delegate { OnCaretActivity(); };
        Box.KeyDown += delegate { OnCaretActivity(); };
        SizeChanged += delegate { if (!IsDisposed && !Disposing) LayoutInner(); };
    }

    private void OnCaretActivity()
    {
        if (IsDisposed || Disposing) return;
        _caretOn = true;
        if (Box.Focused)
        {
            _caretTimer.Stop();
            _caretTimer.Start();
        }
        Invalidate();
    }

    private Rectangle PlusRect
    {
        get { return new Rectangle(Math.Max(0, Width - Height), 0, Height, Height); }
    }

    private Rectangle TextAreaRect
    {
        get
        {
            if (!string.IsNullOrEmpty(Kicker))
                return new Rectangle(14, 25, Math.Max(8, Width - 28), Math.Max(14, Height - 31));
            var rightPad = ShowPlus ? Height + 4 : 14;
            return new Rectangle(18, 4, Math.Max(8, Width - 18 - rightPad), Math.Max(14, Height - 8));
        }
    }

    private bool HasText
    {
        get { return !string.IsNullOrEmpty(Box.Text); }
    }

    private void LayoutInner()
    {
        if (IsDisposed || Disposing) return;
        if (Box.Location.X > -2000)
            Box.Bounds = new Rectangle(-4000, 0, 260, 22);
    }

    private float MeasurePrefix(Graphics g, string text, int len)
    {
        if (string.IsNullOrEmpty(text) || len <= 0) return 0f;
        if (len > text.Length) len = text.Length;
        var sub = text.Substring(0, len);
        using (var sf = new StringFormat(StringFormat.GenericTypographic))
        {
            sf.FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            return g.MeasureString(sub, _ghost, 10000, sf).Width;
        }
    }

    private int HitIndex(int clickX)
    {
        var text = Box.Text ?? "";
        if (text.Length == 0) return 0;
        var area = TextAreaRect;
        var targetX = (clickX - area.X) + _scrollX;
        if (targetX <= 0f) return 0;
        using (var g = CreateGraphics())
        {
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            var prev = 0f;
            for (var i = 1; i <= text.Length; i++)
            {
                var w = MeasurePrefix(g, text, i);
                if (targetX < (prev + w) / 2f) return i - 1;
                prev = w;
            }
        }
        return text.Length;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0014) // WM_ERASEBKGND
        {
            m.Result = (IntPtr)1;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (IsDisposed || Disposing || Box == null || Box.IsDisposed) return;
        _dib.Paint(e.Graphics, Width, Height, delegate(Graphics g)
        {
            // Match surrounding frosted glass surface seamlessly so rounded corners never show ghost boxes
            using (var outer = new SolidBrush(OuterBg))
                g.FillRectangle(outer, 0, 0, Width, Height);

            var r = new Rectangle(0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
            var wellFill = Box.Focused
                ? Color.FromArgb(115, 22, 22, 30)
                : Color.FromArgb(72, 18, 18, 25);
            using (var path = UiShapes.RoundedRect(r, 12))
            using (var fill = new SolidBrush(wellFill))
                g.FillPath(fill, path);

            GlassPaint.DrawTopSpecular(g, r, 12, Box.Focused ? 28 : 16);

            using (var path = UiShapes.RoundedRect(r, 12))
            using (var pen = new Pen(Color.FromArgb(Box.Focused ? 115 : 36, 255, 255, 255), 1f))
                g.DrawPath(pen, path);

            if (!string.IsNullOrEmpty(Kicker))
            {
                PaintUtil.DrawText(g, Kicker, _kicker,
                    new Rectangle(14, 7, Math.Max(40, Width - 96), 15), AppTheme.TextMuted,
                    StringAlignment.Near, StringAlignment.Center, false);
                if (!string.IsNullOrEmpty(Optional))
                    PaintUtil.DrawText(g, Optional, _kicker,
                        new Rectangle(Width - 92, 7, 78, 15), Color.FromArgb(124, 126, 138),
                        StringAlignment.Far, StringAlignment.Center, false);
            }

            var area = TextAreaRect;
            var text = Box.Text ?? "";
            if (text.Length == 0 && !string.IsNullOrEmpty(Ghost))
            {
                PaintUtil.DrawText(g, Ghost, _ghost, area, AppTheme.TextMuted,
                    StringAlignment.Near, StringAlignment.Center, false);
            }

            var prevClip = g.Clip;
            g.SetClip(area);

            var selStart = Math.Max(0, Math.Min(Box.SelectionStart, text.Length));
            var selLen = Math.Max(0, Math.Min(Box.SelectionLength, text.Length - selStart));
            var caretIdx = selStart + selLen;
            var caretXRaw = MeasurePrefix(g, text, caretIdx);

            if (caretXRaw - _scrollX > area.Width - 6)
                _scrollX = caretXRaw - area.Width + 12;
            else if (caretXRaw - _scrollX < 0)
                _scrollX = Math.Max(0f, caretXRaw - 8);
            if (text.Length == 0) _scrollX = 0f;

            var textY = area.Y + (area.Height - _ghost.GetHeight(g)) / 2f;

            if (Box.Focused && selLen > 0)
            {
                var sx1 = area.X + MeasurePrefix(g, text, selStart) - _scrollX;
                var sx2 = area.X + MeasurePrefix(g, text, selStart + selLen) - _scrollX;
                var selRect = new Rectangle((int)sx1, area.Y + 3, Math.Max(2, (int)(sx2 - sx1)), Math.Max(8, area.Height - 6));
                using (var sp = UiShapes.RoundedRect(selRect, 3))
                using (var sb = new SolidBrush(Color.FromArgb(68, 255, 255, 255)))
                    g.FillPath(sb, sp);
            }

            if (text.Length > 0)
            {
                using (var sf = new StringFormat(StringFormat.GenericTypographic))
                using (var tb = new SolidBrush(AppTheme.TextPrimary))
                {
                    sf.FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                    g.DrawString(text, _ghost, tb, area.X - _scrollX, textY, sf);
                }
            }

            if (Box.Focused && _caretOn)
            {
                var cx = area.X + caretXRaw - _scrollX;
                var cy1 = area.Y + 4f;
                var cy2 = area.Bottom - 4f;
                using (var cp = new Pen(Color.FromArgb(245, 255, 255, 255), 1.4f))
                    g.DrawLine(cp, cx, cy1, cx, cy2);
            }

            g.Clip = prevClip;

            if (ShowPlus) DrawPlus(g, PlusRect, _plusHot, Busy);
        });
    }

    private static void DrawPlus(Graphics g, Rectangle r, bool hot, bool busy)
    {
        if (r.Width < 8) return;
        var ink = busy
            ? Color.FromArgb(110, 110, 120)
            : hot ? Color.White : AppTheme.TextSecondary;
        if (hot && !busy)
        {
            var box = new Rectangle(r.X + 5, r.Y + 5, Math.Max(8, r.Width - 10), Math.Max(8, r.Height - 10));
            using (var p = UiShapes.RoundedRect(box, 7))
            using (var b = new SolidBrush(Color.FromArgb(32, 255, 255, 255)))
                g.FillPath(b, p);
            using (var p = UiShapes.RoundedRect(new Rectangle(box.X, box.Y, box.Width - 1, box.Height - 1), 7))
            using (var bp = new Pen(Color.FromArgb(44, 255, 255, 255), 1f))
                g.DrawPath(bp, p);
        }
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;
        var s = 5.5f;
        using (var p = new Pen(ink, 1.6f))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            g.DrawLine(p, cx - s, cy, cx + s, cy);
            g.DrawLine(p, cx, cy - s, cx, cy + s);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hot = ShowPlus && PlusRect.Contains(e.Location);
        if (hot != _plusHot)
        {
            _plusHot = hot;
            Cursor = hot ? Cursors.Hand : Cursors.IBeam;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_plusHot)
        {
            _plusHot = false;
            Cursor = Cursors.Default;
            Invalidate();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && ShowPlus && !Busy && PlusRect.Contains(e.Location))
        {
            if (PlusClick != null) PlusClick(this, EventArgs.Empty);
            return;
        }
        Box.Focus();
        if (e.Clicks >= 2)
        {
            Box.SelectAll();
        }
        else
        {
            var idx = HitIndex(e.X);
            Box.SelectionStart = idx;
            Box.SelectionLength = 0;
        }
        OnCaretActivity();
        base.OnMouseDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _caretTimer.Stop(); _caretTimer.Dispose(); } catch {}
            try
            {
                if (Box != null && !Box.IsDisposed && object.ReferenceEquals(Box.Font, _ghost))
                    Box.Font = SystemFonts.MessageBoxFont;
            }
            catch {}
            try { _dib.Dispose(); } catch {}
            try { _kicker.Dispose(); } catch {}
            try { _ghost.Dispose(); } catch {}
        }
        try { base.Dispose(disposing); } catch {}
    }
}
