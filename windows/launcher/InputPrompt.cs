using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed class InputPrompt : IbForm
{
    private const int Pad = 24;
    private const int Header = 36;
    private const int WellH = 58;
    private const int WellGap = 12;
    private const int BtnW = 96;
    private const int BtnH = 36;

    private readonly GlassField _real;
    private readonly GlassField _fake;
    private readonly Font _fBrand;
    private readonly Font _fHeading;
    private readonly Font _fMeta;
    private readonly Font _fBtn;
    private readonly Font _fNav;
    private readonly DibSurface _dib = new DibSurface();

    private string _kind;
    private string _heading;
    private string _sub;

    private Rectangle _rClose, _rSegTrack, _rReal, _rFake, _rOk, _rCancel;
    private Rectangle[] _rSegs = new Rectangle[3];
    private readonly string[] _segKinds = { "email", "phone", "custom" };
    private readonly string[] _segLabels = { I18n.T("masks.email"), I18n.T("masks.phone"), I18n.T("masks.custom") };
    private int _hot = -1;
    private bool _pressed;

    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly Stopwatch _animClock = new Stopwatch();
    private float _segAnimX;
    private float _segAnimW;
    private bool _segAnimInit;

    public string Kind { get { return _kind; } }
    public string Value { get { return _real.Box.Text; } }
    public string Fake { get { return _fake.Box.Text; } }

    public InputPrompt(string kind)
    {
        Text = "IntelByte";
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ClientSize = new Size(430, 366);
        Font = Program.LoadUiFont(9.2f, 400);
        var ico = Program.LoadIconFull();
        if (ico != null) Icon = ico;
        ShowInTaskbar = false;
        KeyPreview = true;
        AutoValidate = AutoValidate.Disable;
        CausesValidation = false;

        _fBrand = Program.LoadUiFont(8.2f, 600);
        _fHeading = Program.LoadUiFont(13f, 600);
        _fMeta = Program.LoadUiFont(8.4f, 400);
        _fBtn = Program.LoadUiFont(9.2f, 600);
        _fNav = Program.LoadUiFont(8.4f, 500);

        _real = MakeField("name@company.com", "VALUE", null);
        _fake = MakeField(I18n.T("prompt.ph_fake"), I18n.T("prompt.show_instead"), null);
        Controls.Add(_real);
        Controls.Add(_fake);

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;

        ApplyKind(kind);
        LayoutFields();
        SnapSegToCurrent();

        KeyDown += OnKeys;
        Shown += delegate
        {
            LayoutFields();
            if (!_segAnimInit) SnapSegToCurrent();
            _real.Box.Focus();
            Invalidate();
        };
        SizeChanged += delegate
        {
            if (IsDisposed || Disposing) return;
            LayoutFields();
            SnapSegToCurrent();
            Invalidate();
        };
        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") != "1")
            StreamCapture.Attach(this);
    }

    private int ActiveKindIndex()
    {
        for (var i = 0; i < _segKinds.Length; i++)
            if (_segKinds[i] == _kind) return i;
        return 0;
    }

    private void SnapSegToCurrent()
    {
        var sr = _rSegs[ActiveKindIndex()];
        if (sr.Width > 0)
        {
            _segAnimX = sr.X;
            _segAnimW = sr.Width;
            _segAnimInit = true;
        }
    }

    private void StartAnim()
    {
        if (IsDisposed || Disposing) return;
        if (!_animClock.IsRunning) _animClock.Restart();
        if (!_animTimer.Enabled) _animTimer.Start();
    }

    private void OnAnimTick(object sender, EventArgs e)
    {
        if (IsDisposed || Disposing)
        {
            _animTimer.Stop();
            return;
        }
        var dt = (float)_animClock.Elapsed.TotalSeconds;
        _animClock.Restart();
        if (dt < 0.004f) dt = 0.016f;
        if (dt > 0.05f) dt = 0.05f;

        var needRepaint = false;
        var stillRunning = false;

        if (_segAnimInit)
        {
            var target = _rSegs[ActiveKindIndex()];
            var mx = UiAnim.StepToward(ref _segAnimX, target.X, 22f, dt, 0.35f);
            var mw = UiAnim.StepToward(ref _segAnimW, target.Width, 22f, dt, 0.35f);
            if (mx || mw)
            {
                needRepaint = true;
                if (Math.Abs(_segAnimX - target.X) > 0.35f || Math.Abs(_segAnimW - target.Width) > 0.35f)
                    stillRunning = true;
            }
        }

        if (needRepaint) Invalidate();

        if (!stillRunning)
        {
            _animTimer.Stop();
            _animClock.Stop();
        }
    }

    private void ApplyKind(string kind)
    {
        var k = (kind ?? "email").ToLowerInvariant();
        if (k == "phone")
        {
            _kind = "phone";
            _heading = I18n.T("prompt.hide_phone");
            _sub = I18n.T("prompt.desc_phone");
            _real.Ghost = "+1 555 0100";
        }
        else if (k == "custom")
        {
            _kind = "custom";
            _heading = I18n.T("prompt.hide_custom");
            _sub = I18n.T("prompt.desc_custom");
            _real.Ghost = I18n.T("prompt.ph_custom");
        }
        else
        {
            _kind = "email";
            _heading = I18n.T("prompt.hide_email");
            _sub = I18n.T("prompt.desc_email");
            _real.Ghost = "name@company.com";
        }
        if (_segAnimInit && Visible) StartAnim();
        _real.Invalidate();
        Invalidate();
    }

    private GlassField MakeField(string ghost, string kicker, string optional)
    {
        var box = new GlassField(ghost)
        {
            Kicker = kicker,
            Optional = optional,
            OuterBg = Color.FromArgb(142, 10, 10, 14),
        };
        box.Box.GotFocus += delegate { if (!IsDisposed && !Disposing) Invalidate(); };
        box.Box.LostFocus += delegate { if (!IsDisposed && !Disposing) Invalidate(); };
        return box;
    }

    private void LayoutFields()
    {
        _rClose = new Rectangle(Width - 36, 5, 28, 26);

        var innerW = Width - Pad * 2;
        _rSegTrack = new Rectangle(Pad, Header + 16, innerW, 32);
        var sw = (innerW - 8) / 3;
        _rSegs[0] = new Rectangle(_rSegTrack.X + 4, _rSegTrack.Y + 4, sw, 24);
        _rSegs[1] = new Rectangle(_rSegs[0].Right, _rSegTrack.Y + 4, sw, 24);
        _rSegs[2] = new Rectangle(_rSegs[1].Right, _rSegTrack.Y + 4, _rSegTrack.Right - 4 - _rSegs[1].Right, 24);

        var wellsTop = _rSegTrack.Bottom + 62;
        _rReal = new Rectangle(Pad, wellsTop, innerW, WellH);
        _rFake = new Rectangle(Pad, _rReal.Bottom + WellGap, innerW, WellH);

        _rOk = new Rectangle(Width - Pad - BtnW, Height - Pad - BtnH, BtnW, BtnH);
        _rCancel = new Rectangle(_rOk.X - 10 - BtnW, _rOk.Y, BtnW, BtnH);

        _real.Bounds = _rReal;
        _fake.Bounds = _rFake;
    }

    private void OnKeys(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            DialogResult = DialogResult.Cancel;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            e.Handled = true;
            Accept();
        }
    }

    private void Accept()
    {
        if (string.IsNullOrWhiteSpace(_real.Box.Text))
        {
            _real.Box.Visible = true;
            _real.Box.Focus();
            Invalidate();
            return;
        }
        DialogResult = DialogResult.OK;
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
        catch {}
    }

    private void PaintCard(Graphics g, bool roundedBorder)
    {
        GlassPaint.FillGlassTint(g, new Rectangle(0, 0, Width, Height), true, roundedBorder);

        using (var pen = new Pen(Color.FromArgb(18, 255, 255, 255), 1f))
            g.DrawLine(pen, 1, Header, Math.Max(1, Width - 2), Header);

        PaintUtil.DrawText(g, I18n.T("prompt.add_mask"), _fBrand,
            new Rectangle(24, 0, 140, Header), Color.FromArgb(161, 161, 170),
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

        // Segmented kind selector (frosted glass)
        using (var tp = UiShapes.RoundedRect(_rSegTrack, 9))
        using (var tb = new SolidBrush(Color.FromArgb(88, 16, 16, 22)))
            g.FillPath(tb, tp);
        GlassPaint.DrawTopSpecular(g, _rSegTrack, 9, 18);
        using (var tp = UiShapes.RoundedRect(_rSegTrack, 9))
        using (var tpen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f))
            g.DrawPath(tpen, tp);

        // Hover pill behind non-active segment
        for (var i = 0; i < 3; i++)
        {
            if (_hot == 10 + i && _segKinds[i] != _kind)
            {
                using (var sp = UiShapes.RoundedRect(_rSegs[i], 6))
                using (var sb = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
                    g.FillPath(sb, sp);
            }
        }

        // Smoothly sliding active pill
        var activeIdx = ActiveKindIndex();
        var pillX = _segAnimInit ? _segAnimX : _rSegs[activeIdx].X;
        var pillW = _segAnimInit ? _segAnimW : _rSegs[activeIdx].Width;
        var pillRect = new Rectangle((int)Math.Round(pillX), _rSegs[0].Y, Math.Max(8, (int)Math.Round(pillW)), _rSegs[0].Height);
        using (var sp = UiShapes.RoundedRect(pillRect, 6))
        using (var sb = new SolidBrush(AppTheme.ActiveFill))
            g.FillPath(sb, sp);

        for (var i = 0; i < 3; i++)
        {
            var sr = _rSegs[i];
            var hot = _hot == 10 + i;
            var overlapLeft = Math.Max(pillX, sr.X);
            var overlapRight = Math.Min(pillX + pillW, sr.Right);
            var overlap = sr.Width > 0 ? UiAnim.Clamp01((overlapRight - overlapLeft) / sr.Width) : 0f;
            var baseCol = hot ? Color.White : AppTheme.TextSecondary;
            var ink = UiAnim.LerpColor(baseCol, AppTheme.ActiveInk, overlap);
            PaintUtil.DrawText(g, _segLabels[i], _fNav, sr, ink,
                StringAlignment.Center, StringAlignment.Center, false);
        }

        PaintUtil.DrawText(g, _heading, _fHeading,
            new Rectangle(Pad, _rSegTrack.Bottom + 14, Width - Pad * 2, 24), AppTheme.TextPrimary,
            StringAlignment.Near, StringAlignment.Center, false);

        PaintUtil.DrawText(g, _sub, _fMeta,
            new Rectangle(Pad, _rSegTrack.Bottom + 38, Width - Pad * 2, 18), AppTheme.TextSecondary,
            StringAlignment.Near, StringAlignment.Center, false);

        var okHot = _hot == 1;
        var cancelHot = _hot == 2;

        using (var cp = UiShapes.RoundedRect(_rCancel, 9))
        using (var cb = new SolidBrush(cancelHot ? Color.FromArgb(115, 32, 32, 40) : Color.FromArgb(82, 16, 16, 22)))
            g.FillPath(cb, cp);
        GlassPaint.DrawTopSpecular(g, _rCancel, 9, cancelHot ? 30 : 20);
        using (var cp = UiShapes.RoundedRect(_rCancel, 9))
        using (var cpen = new Pen(Color.FromArgb(cancelHot ? 52 : 30, 255, 255, 255), 1f))
            g.DrawPath(cpen, cp);
        PaintUtil.DrawText(g, I18n.T("prompt.cancel"), _fBtn, _rCancel,
            cancelHot ? Color.White : AppTheme.TextSecondary,
            StringAlignment.Center, StringAlignment.Center, false);

        var okFill = okHot ? Color.White : AppTheme.ActiveFill;
        if (_pressed && okHot) okFill = Color.FromArgb(210, 210, 216);
        using (var op = UiShapes.RoundedRect(_rOk, 9))
        using (var ob = new SolidBrush(okFill))
            g.FillPath(ob, op);
        PaintUtil.DrawText(g, I18n.T("prompt.add"), _fBtn, _rOk, AppTheme.ActiveInk,
            StringAlignment.Center, StringAlignment.Center, false);
    }

    private int Hit(Point pt)
    {
        if (_rClose.Contains(pt)) return 0;
        if (_rOk.Contains(pt)) return 1;
        if (_rCancel.Contains(pt)) return 2;
        for (var i = 0; i < 3; i++)
            if (_rSegs[i].Contains(pt)) return 10 + i;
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
        if (_hot != -1)
        {
            _hot = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
        var hot = Hit(e.Location);
        if (hot == 0 || hot == 2) { DialogResult = DialogResult.Cancel; return; }
        if (hot == 1) { _pressed = true; Invalidate(); return; }
        if (hot >= 10 && hot <= 12)
        {
            ApplyKind(_segKinds[hot - 10]);
            _real.Box.Focus();
            return;
        }
        NativeMethods.DragMove(this);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_pressed)
        {
            _pressed = false;
            Invalidate();
            if (Hit(e.Location) == 1) Accept();
        }
        base.OnMouseUp(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _animTimer.Stop(); _animTimer.Dispose(); } catch {}
            _dib.Dispose();
            _fBrand.Dispose();
            _fHeading.Dispose();
            _fMeta.Dispose();
            _fBtn.Dispose();
            _fNav.Dispose();
        }
        base.Dispose(disposing);
    }
}
