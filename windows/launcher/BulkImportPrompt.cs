using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed class BulkImportPrompt : IbForm
{
    private const int Header = 38;
    private const int Pad = 24;

    private readonly DibSurface _dib = new DibSurface();
    private readonly Font _fBrand;
    private readonly Font _fHeading;
    private readonly Font _fMeta;
    private readonly Font _fBtn;

    private readonly TextBox _lines;
    private readonly GlassField _fake;

    private Rectangle _rClose, _rBoxWrap, _rFake, _rCancel, _rOk;
    private int _hot = -1; // 0=close, 1=ok, 2=cancel

    public string[] Entries
    {
        get
        {
            var raw = (_lines.Text ?? "").Replace("\r", "").Split('\n');
            var list = new List<string>();
            for (var i = 0; i < raw.Length; i++)
            {
                var s = raw[i].Trim();
                if (s.Length > 0) list.Add(s);
            }
            return list.ToArray();
        }
    }

    public string FakeOverride { get { return (_fake.Box.Text ?? "").Trim(); } }

    public BulkImportPrompt()
    {
        Text = I18n.T("bulk.title");
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ClientSize = new Size(460, 420);
        Font = Program.LoadUiFont(9.2f, 400);
        var ico = Program.LoadIconFull();
        if (ico != null) Icon = ico;
        ShowInTaskbar = false;
        KeyPreview = true;

        _fBrand = Program.LoadUiFont(8.2f, 600);
        _fHeading = Program.LoadUiFont(13f, 600);
        _fMeta = Program.LoadUiFont(8.4f, 400);
        _fBtn = Program.LoadUiFont(9.0f, 600);

        _lines = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            AcceptsReturn = true,
            BackColor = Color.FromArgb(20, 20, 26),
            ForeColor = Color.FromArgb(244, 244, 247),
            BorderStyle = BorderStyle.None,
            Font = Program.LoadUiFont(9.2f, 400),
        };
        Controls.Add(_lines);

        _fake = new GlassField(I18n.T("prompt.ph_fake"))
        {
            Kicker = I18n.T("prompt.show_instead"),
            OuterBg = ThemePrefs.WindowTint(true),
        };
        Controls.Add(_fake);

        LayoutRects();

        KeyDown += delegate(object s, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };
        Shown += delegate
        {
            LayoutRects();
            _lines.Focus();
            Invalidate();
        };
        SizeChanged += delegate
        {
            if (IsDisposed || Disposing) return;
            LayoutRects();
            Invalidate();
        };
        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") != "1")
            StreamCapture.Attach(this);
    }

    private void LayoutRects()
    {
        _rClose = new Rectangle(Width - 36, 6, 28, 26);
        var innerW = Width - Pad * 2;
        var boxTop = Header + 68;
        var btnY = Height - Pad - 36;
        _rFake = new Rectangle(Pad, btnY - 16 - 50, innerW, 50);
        _rBoxWrap = new Rectangle(Pad, boxTop, innerW, Math.Max(90, _rFake.Y - 14 - boxTop));

        _lines.Bounds = new Rectangle(_rBoxWrap.X + 12, _rBoxWrap.Y + 10, _rBoxWrap.Width - 24, _rBoxWrap.Height - 20);
        _fake.Bounds = _rFake;

        _rOk = new Rectangle(Width - Pad - 104, btnY, 104, 36);
        _rCancel = new Rectangle(_rOk.X - 10 - 94, btnY, 94, 36);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            var nativeRound = DwmChrome.HasNativeRounding(this);
            _dib.Paint(e.Graphics, Width, Height, delegate(Graphics g)
            {
                PaintCard(g, !nativeRound);
            });
        }
        catch { }
    }

    private void PaintCard(Graphics g, bool roundedBorder)
    {
        GlassPaint.FillGlassTint(g, new Rectangle(0, 0, Width, Height), true, roundedBorder);

        using (var pen = new Pen(Color.FromArgb(18, 255, 255, 255), 1f))
            g.DrawLine(pen, 1, Header, Math.Max(1, Width - 2), Header);

        PaintUtil.DrawText(g, I18n.T("bulk.kicker"), _fBrand,
            new Rectangle(Pad, 0, 220, Header), Color.FromArgb(161, 161, 170),
            StringAlignment.Near, StringAlignment.Center, false);

        if (_hot == 0)
        {
            using (var p = UiShapes.RoundedRect(_rClose, 6))
            using (var b = new SolidBrush(Color.FromArgb(215, 239, 68, 68)))
                g.FillPath(b, p);
        }
        var cx = _rClose.X + _rClose.Width / 2f;
        var cy = _rClose.Y + _rClose.Height / 2f;
        using (var pen = new Pen(_hot == 0 ? Color.White : Color.FromArgb(182, 182, 192), 1.35f))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawLine(pen, cx - 4f, cy - 4f, cx + 4f, cy + 4f);
            g.DrawLine(pen, cx + 4f, cy - 4f, cx - 4f, cy + 4f);
        }

        PaintUtil.DrawText(g, I18n.T("bulk.heading"), _fHeading,
            new Rectangle(Pad, Header + 14, Width - Pad * 2, 24), AppTheme.TextPrimary,
            StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("bulk.sub"), _fMeta,
            new Rectangle(Pad, Header + 40, Width - Pad * 2, 18), AppTheme.TextSecondary,
            StringAlignment.Near, StringAlignment.Center, false);

        // Glass text area wrapper
        using (var bp = UiShapes.RoundedRect(_rBoxWrap, 12))
        using (var bb = new SolidBrush(Color.FromArgb(20, 20, 26)))
            g.FillPath(bb, bp);
        GlassPaint.DrawTopSpecular(g, _rBoxWrap, 12, 20);
        using (var bp = UiShapes.RoundedRect(new Rectangle(_rBoxWrap.X, _rBoxWrap.Y, _rBoxWrap.Width - 1, _rBoxWrap.Height - 1), 12))
        using (var bpen = new Pen(Color.FromArgb(34, 255, 255, 255), 1f))
            g.DrawPath(bpen, bp);

        DrawBtn(g, _rCancel, I18n.T("prompt.cancel"), false, _hot == 2);
        DrawBtn(g, _rOk, I18n.T("bulk.add_all"), true, _hot == 1);
    }

    private void DrawBtn(Graphics g, Rectangle r, string text, bool primary, bool hot)
    {
        using (var p = UiShapes.RoundedRect(r, 9))
        {
            var bg = primary
                ? (hot ? Color.White : Color.FromArgb(240, 240, 244))
                : (hot ? ThemePrefs.GroupFill(true) : ThemePrefs.GroupFill(false));
            using (var b = new SolidBrush(bg)) g.FillPath(b, p);
        }
        if (!primary)
        {
            GlassPaint.DrawTopSpecular(g, r, 9, hot ? 30 : 20);
            using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 9))
            using (var pen = new Pen(Color.FromArgb(hot ? 56 : 30, 255, 255, 255), 1f))
                g.DrawPath(pen, p);
        }
        PaintUtil.DrawText(g, text, _fBtn, r,
            primary ? Color.FromArgb(12, 12, 15) : (hot ? Color.White : AppTheme.TextSecondary),
            StringAlignment.Center, StringAlignment.Center, false);
    }

    private int Hit(Point pt)
    {
        if (_rClose.Contains(pt)) return 0;
        if (_rOk.Contains(pt)) return 1;
        if (_rCancel.Contains(pt)) return 2;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hot = Hit(e.Location);
        if (hot != _hot)
        {
            _hot = hot;
            Cursor = hot >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_hot != -1) { _hot = -1; Cursor = Cursors.Default; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
        var hot = Hit(e.Location);
        if (hot == 0 || hot == 2) { DialogResult = DialogResult.Cancel; Close(); return; }
        if (hot == 1) { DialogResult = DialogResult.OK; Close(); return; }
        if (!_rBoxWrap.Contains(e.Location) && !_rFake.Contains(e.Location))
            NativeMethods.DragMove(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _dib.Dispose();
            _fBrand.Dispose();
            _fHeading.Dispose();
            _fMeta.Dispose();
            _fBtn.Dispose();
        }
        base.Dispose(disposing);
    }
}
