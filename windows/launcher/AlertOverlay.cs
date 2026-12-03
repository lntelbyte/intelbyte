using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

internal sealed class AlertOverlay : IbForm
{
    private const int Header = 42;
    private const int Pad = 24;

    private readonly TrapEventArgs _info;
    private readonly Action _onRestoreNet;
    private readonly DibSurface _dib = new DibSurface();

    private readonly Font _fBrand;
    private readonly Font _fTime;
    private readonly Font _fTitle;
    private readonly Font _fSub;
    private readonly Font _fLabel;
    private readonly Font _fVal;
    private readonly Font _fPill;
    private readonly Font _fBtn;

    private Rectangle _rClose, _rPrimary, _rKill, _rFolder;
    private int _hot = -1;
    private int _pressed = -1;
    private bool _netRestored;
    private bool _procKilled;
    private bool _procExited;

    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly Stopwatch _animClock = new Stopwatch();
    private float _pulsePhase;
    private float _hClose, _hPrimary, _hKill, _hFolder;

    public AlertOverlay(TrapEventArgs info, Action onRestoreNet)
    {
        _info = info;
        _onRestoreNet = onRestoreNet;

        if (_info != null && !_info.IsTest && _info.ProcessInfo != null && _info.ProcessInfo.Pid > 4 && !IsProcessAlive(_info.ProcessInfo.Pid))
            _procExited = true;

        var hasGuidance = !string.IsNullOrEmpty(AlertGuidance.For(info));
        Text = I18n.T("alert.window_title");
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        MinimizeBox = false;
        ClientSize = new Size(512, hasGuidance ? 512 : 396);
        var ico = Program.LoadIconFull();
        if (ico != null) Icon = ico;

        _fBrand = Program.LoadUiFont(7.8f, 600);
        _fTime = Program.LoadUiFont(7.6f, 500);
        _fTitle = Program.LoadUiFont(13.8f, 600);
        _fSub = Program.LoadUiFont(8.7f, 400);
        _fLabel = Program.LoadUiFont(7.2f, 600);
        _fVal = Program.LoadUiFont(9.0f, 500);
        _fPill = Program.LoadUiFont(6.8f, 600);
        _fBtn = Program.LoadUiFont(8.8f, 600);

        _animTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _animTimer.Tick += OnAnimTick;

        LayoutRects();
        KeyPreview = true;
        KeyDown += delegate(object s, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
        };
        Shown += delegate
        {
            _animTimer.Interval = 33;
            _animClock.Restart();
            _animTimer.Start();
            Invalidate();
        };
        VisibleChanged += delegate
        {
            if (IsDisposed || Disposing) return;
            if (Visible)
            {
                _animClock.Restart();
                if (!_animTimer.Enabled) _animTimer.Start();
            }
            else
            {
                _animTimer.Stop();
                _animClock.Stop();
            }
        };
    }

    private void OnAnimTick(object sender, EventArgs e)
    {
        if (IsDisposed || Disposing || !Visible)
        {
            _animTimer.Stop();
            _animClock.Stop();
            return;
        }
        var dt = (float)_animClock.Elapsed.TotalSeconds;
        _animClock.Restart();
        if (dt < 0.004f) dt = 0.016f;
        if (dt > 0.08f) dt = 0.08f;

        var hoverMoved = false;
        if (UiAnim.StepToward(ref _hClose, _hot == 0 ? 1f : 0f, 18f, dt, 0.005f)) hoverMoved = true;
        if (UiAnim.StepToward(ref _hPrimary, _hot == 1 ? 1f : 0f, 18f, dt, 0.005f)) hoverMoved = true;
        if (UiAnim.StepToward(ref _hKill, (_hot == 2 && HasKillableProcess) ? 1f : 0f, 18f, dt, 0.005f)) hoverMoved = true;
        if (UiAnim.StepToward(ref _hFolder, (_hot == 3 && HasProcessPath) ? 1f : 0f, 18f, dt, 0.005f)) hoverMoved = true;

        _pulsePhase += dt * 2.4f;
        if (_pulsePhase > (float)(Math.PI * 2.0))
            _pulsePhase -= (float)(Math.PI * 2.0);

        var wantInterval = hoverMoved ? 16 : 33;
        if (_animTimer.Interval != wantInterval)
            _animTimer.Interval = wantInterval;

        Invalidate();
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 4) return false;
        try
        {
            using (var p = Process.GetProcessById(pid))
                return !p.HasExited;
        }
        catch { return false; }
    }

    private bool HasKillableProcess
    {
        get
        {
            return _info != null
                && !_info.IsTest
                && !_procKilled
                && !_procExited
                && _info.ProcessInfo != null
                && _info.ProcessInfo.Pid > 4
                && !_info.ProcessInfo.IsAllowlisted;
        }
    }

    private bool HasProcessPath
    {
        get
        {
            return _info != null
                && !_info.IsTest
                && _info.ProcessInfo != null
                && !string.IsNullOrEmpty(_info.ProcessInfo.Path)
                && File.Exists(_info.ProcessInfo.Path);
        }
    }

    private void LayoutRects()
    {
        _rClose = new Rectangle(Width - 40, 7, 28, 28);
        var btnY = Height - Pad - 38;
        _rPrimary = new Rectangle(Width - Pad - 158, btnY, 158, 38);
        _rKill = new Rectangle(_rPrimary.X - 10 - 118, btnY, 118, 38);
        _rFolder = new Rectangle(Pad, btnY, 128, 38);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (IsDisposed || Disposing) return;
        LayoutRects();
        var nativeRound = DwmChrome.HasNativeRounding(this);
        _dib.Paint(e.Graphics, Width, Height, delegate(Graphics g)
        {
            PaintAlert(g, !nativeRound);
        });
    }

    private void PaintAlert(Graphics g, bool roundedBorder)
    {
        var netStillCut = _info != null && _info.NetworkCut && !_netRestored;
        var isTest = _info != null && _info.IsTest;
        var pulse = 0.5f + 0.5f * (float)Math.Sin(_pulsePhase);

        // 1. Smoked-glass base surface matching IntelByte's main window
        using (var bg = new SolidBrush(Color.FromArgb(164, 11, 11, 15)))
            g.FillRectangle(bg, 0, 0, Width, Height);

        // Soft radial ambient glow radiating gently behind the top-left alert emblem
        var glowCenter = new PointF(Pad + 22f, Header + 42f);
        var glowRect = new RectangleF(glowCenter.X - 230f, glowCenter.Y - 150f, 460f, 300f);
        using (var gp = new GraphicsPath())
        {
            gp.AddEllipse(glowRect);
            using (var pgb = new PathGradientBrush(gp))
            {
                pgb.CenterPoint = glowCenter;
                Color glowColor;
                if (_netRestored)
                    glowColor = Color.FromArgb((int)Math.Round(UiAnim.Lerp(26f, 38f, pulse)), 34, 197, 94);
                else if (isTest)
                    glowColor = Color.FromArgb((int)Math.Round(UiAnim.Lerp(26f, 38f, pulse)), 228, 228, 240);
                else
                    glowColor = Color.FromArgb((int)Math.Round(UiAnim.Lerp(34f, 48f, pulse)), 239, 68, 68);
                pgb.CenterColor = glowColor;
                pgb.SurroundColors = new[] { Color.FromArgb(0, glowColor.R, glowColor.G, glowColor.B) };
                g.FillPath(pgb, gp);
            }
        }

        // Subtle frosted header band
        using (var hb = new SolidBrush(Color.FromArgb(62, 14, 14, 20)))
            g.FillRectangle(hb, 0, 0, Width, Header);

        // Delicate 1px inner top specular glass highlight
        GlassPaint.DrawTopSpecular(g, new Rectangle(0, 0, Width, Height), NativeMethods.WindowRadius, 28);

        if (roundedBorder)
        {
            var rim = new Rectangle(0, 0, Width - 1, Height - 1);
            var rimColor = _netRestored
                ? Color.FromArgb(64, 74, 222, 128)
                : (isTest ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(72, 239, 68, 68));
            using (var pen = new Pen(rimColor, 1f))
            using (var rp = UiShapes.RoundedRect(rim, NativeMethods.WindowRadius - 1))
                g.DrawPath(pen, rp);
        }

        // Crisp hairline divider beneath header
        using (var pen = new Pen(Color.FromArgb(20, 255, 255, 255), 1f))
            g.DrawLine(pen, 1, Header, Width - 2, Header);

        // 2. Top header bar: pulsing status dot + title + timestamp pill + rounded close button
        var dotCx = 24f;
        var dotCy = Header / 2f;
        var dotColor = _netRestored ? AppTheme.AccentGreen : (isTest ? Color.FromArgb(228, 228, 236) : AppTheme.AccentRed);
        var haloR = UiAnim.Lerp(5.8f, 10.2f, pulse);
        var haloA = (int)Math.Round(UiAnim.Lerp(68f, 12f, pulse));
        using (var hbDot = new SolidBrush(Color.FromArgb(haloA, dotColor)))
            g.FillEllipse(hbDot, dotCx - haloR, dotCy - haloR, haloR * 2f, haloR * 2f);
        using (var dot = new SolidBrush(dotColor))
            g.FillEllipse(dot, dotCx - 3.6f, dotCy - 3.6f, 7.2f, 7.2f);
        using (var hi = new SolidBrush(Color.FromArgb(135, 255, 255, 255)))
            g.FillEllipse(hi, dotCx - 1.7f, dotCy - 2.1f, 2.8f, 1.9f);

        var headerText = isTest
            ? "INTELBYTE  \u00B7  TEST SIMULATION"
            : "INTELBYTE  \u00B7  STEALER GUARD";
        var brandColor = _netRestored
            ? Color.FromArgb(187, 247, 208)
            : (isTest ? AppTheme.TextSecondary : Color.FromArgb(236, 204, 210));
        PaintUtil.DrawText(g, headerText, _fBrand,
            new Rectangle(38, 0, 280, Header), brandColor,
            StringAlignment.Near, StringAlignment.Center, false);

        // Subtle timestamp pill beside close button
        var tsShort = _info != null ? _info.Timestamp.ToString("HH:mm:ss") : "";
        if (!string.IsNullOrEmpty(tsShort))
        {
            var tsW = (int)Math.Ceiling(MeasureTextWidth(g, tsShort, _fTime)) + 16;
            var tsRect = new Rectangle(_rClose.X - 8 - tsW, (Header - 20) / 2, tsW, 20);
            using (var tp = UiShapes.RoundedRect(tsRect, 10))
            using (var tb = new SolidBrush(Color.FromArgb(20, 255, 255, 255)))
                g.FillPath(tb, tp);
            using (var tp = UiShapes.RoundedRect(tsRect, 10))
            using (var tpen = new Pen(Color.FromArgb(26, 255, 255, 255), 1f))
                g.DrawPath(tpen, tp);
            PaintUtil.DrawText(g, tsShort, _fTime, tsRect, AppTheme.TextMuted,
                StringAlignment.Center, StringAlignment.Center, false);
        }

        // Hover-rounded close button
        if (_hClose > 0.01f)
        {
            var cr = _pressed == 0 ? Rectangle.Inflate(_rClose, -1, -1) : _rClose;
            using (var p = UiShapes.RoundedRect(cr, 8))
            using (var b = new SolidBrush(Color.FromArgb((int)Math.Round(42 * _hClose), 255, 255, 255)))
                g.FillPath(b, p);
            using (var p = UiShapes.RoundedRect(cr, 8))
            using (var pen = new Pen(Color.FromArgb((int)Math.Round(34 * _hClose), 255, 255, 255), 1f))
                g.DrawPath(pen, p);
        }
        var cx = _rClose.X + _rClose.Width / 2f;
        var cy = _rClose.Y + _rClose.Height / 2f;
        var closeColor = UiAnim.LerpColor(AppTheme.TextSecondary, Color.White, _hClose);
        using (var pen = new Pen(closeColor, 1.45f))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawLine(pen, cx - 4.2f, cy - 4.2f, cx + 4.2f, cy + 4.2f);
            g.DrawLine(pen, cx + 4.2f, cy - 4.2f, cx - 4.2f, cy + 4.2f);
        }

        // 3. Hero header: 44x44 frosted glass shield emblem + bold headline + wrapped 2-line subtitle
        var emblem = new Rectangle(Pad, Header + 20, 44, 44);
        DrawHeroEmblem(g, emblem, _netRestored, isTest, pulse);

        var heroX = emblem.Right + 15;
        var heroW = Width - heroX - Pad;
        var headline = netStillCut
            ? I18n.T("alert.title_net")
            : (_netRestored ? I18n.T("alert.restore_net") : (isTest ? I18n.T("alert.title_sim") : I18n.T("alert.title_blocked")));

        PaintUtil.DrawText(g, headline, _fTitle,
            new Rectangle(heroX, Header + 16, heroW, 26), AppTheme.TextPrimary,
            StringAlignment.Near, StringAlignment.Center, false);

        var sub = (_info != null && !string.IsNullOrEmpty(_info.Reason))
            ? _info.Reason
            : I18n.T("alert.default_reason");
        PaintUtil.DrawText(g, sub, _fSub,
            new Rectangle(heroX, Header + 44, heroW, 38), Color.FromArgb(196, 196, 206),
            StringAlignment.Near, StringAlignment.Near, true);

        // 4. Structured Glass Telemetry Card
        var card = new Rectangle(Pad, Header + 94, Width - Pad * 2, 172);
        using (var cp = UiShapes.RoundedRect(card, 12))
        using (var cb = new SolidBrush(Color.FromArgb(74, 18, 18, 25)))
            g.FillPath(cb, cp);
        GlassPaint.DrawTopSpecular(g, card, 12, 26);
        using (var cp = UiShapes.RoundedRect(card, 12))
        using (var cpen = new Pen(AppTheme.Border, 1f))
            g.DrawPath(cpen, cp);

        var targetText = FormatTargetText(_info);
        var procBase = I18n.T("alert.unidentified");
        var pathText = _info != null && !string.IsNullOrEmpty(_info.TrapPath) ? _info.TrapPath : "-";
        var pillMode = 0; // 0 = none, 1 = FROZEN, 2 = TERMINATED, 3 = EXITED
        if (_info != null && _info.ProcessInfo != null && !string.IsNullOrEmpty(_info.ProcessInfo.Name))
        {
            procBase = _info.ProcessInfo.Name + (_info.ProcessInfo.Pid > 0 ? "  (PID " + _info.ProcessInfo.Pid + ")" : "");
            if (_procKilled) pillMode = 2;
            else if (_procExited) pillMode = 3;
            else if (_info.ProcessSuspended) pillMode = 1;
            if (!string.IsNullOrEmpty(_info.ProcessInfo.Path)) pathText = _info.ProcessInfo.Path;
        }
        var dateText = _info != null ? _info.Timestamp.ToString("dd.MM.yyyy") : "";

        DrawTelemetryRow(g, card, 0, I18n.T("alert.target_label"), targetText, null, 0, false);
        using (var div = new Pen(Color.FromArgb(18, 255, 255, 255), 1f))
        {
            g.DrawLine(div, card.X + 14, card.Y + 57, card.Right - 14, card.Y + 57);
            g.DrawLine(div, card.X + 14, card.Y + 114, card.Right - 14, card.Y + 114);
        }
        DrawTelemetryRow(g, card, 1, "PROCESS", procBase, null, pillMode, false);
        DrawTelemetryRow(g, card, 2, "LOCATION", pathText, dateText, 0, true);

        // 5. Refined Guidance Callout (WHAT TO DO NOW)
        var steps = AlertGuidance.For(_info);
        if (!string.IsNullOrEmpty(steps))
        {
            var box = new Rectangle(Pad, card.Bottom + 14, Width - Pad * 2, 110);
            var boxFill = _netRestored
                ? Color.FromArgb(56, 16, 22, 18)
                : Color.FromArgb(60, 20, 16, 20);
            using (var bp = UiShapes.RoundedRect(box, 11))
            using (var bb = new SolidBrush(boxFill))
                g.FillPath(bb, bp);
            GlassPaint.DrawTopSpecular(g, box, 11, 20);
            using (var bp = UiShapes.RoundedRect(box, 11))
            using (var bpen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f))
                g.DrawPath(bpen, bp);

            // Subtle 2.5px left crimson/emerald accent bar
            var barColor = _netRestored ? Color.FromArgb(190, 34, 197, 94) : Color.FromArgb(195, 239, 68, 68);
            var barRect = new Rectangle(box.X + 1, box.Y + 11, 3, box.Height - 22);
            using (var barPath = UiShapes.RoundedRect(barRect, 2))
            using (var barBrush = new SolidBrush(barColor))
                g.FillPath(barBrush, barPath);

            var labelColor = _netRestored ? Color.FromArgb(156, 220, 178) : Color.FromArgb(206, 172, 178);
            PaintUtil.DrawText(g, I18n.T("alert.what_to_do"), _fLabel,
                new Rectangle(box.X + 16, box.Y + 11, box.Width - 28, 15), labelColor,
                StringAlignment.Near, StringAlignment.Center, false);
            PaintUtil.DrawText(g, steps, _fSub,
                new Rectangle(box.X + 16, box.Y + 29, box.Width - 28, 74), Color.FromArgb(216, 212, 220),
                StringAlignment.Near, StringAlignment.Near, true);
        }

        // 6. Tactile Bottom Action Buttons
        if (HasProcessPath)
            DrawActionBtn(g, _rFolder, I18n.T("alert.open_folder"), 3, _hFolder, false, false, true);

        if (HasKillableProcess)
            DrawActionBtn(g, _rKill, I18n.T("alert.kill"), 2, _hKill, false, true, false);

        var primaryLabel = netStillCut ? I18n.T("alert.restore_net") : I18n.T("alert.dismiss");
        DrawActionBtn(g, _rPrimary, primaryLabel, 1, _hPrimary, true, netStillCut, false);
    }

    private static string FormatTargetText(TrapEventArgs info)
    {
        if (info == null) return "-";
        var label = info.TrapLabel ?? "Security Alert";
        var tp = info.TrapPath ?? "";
        if (string.IsNullOrEmpty(tp)) return label;
        string detail = tp;
        if (tp.IndexOf('\\') >= 0 || tp.IndexOf('/') >= 0)
        {
            try
            {
                var fn = Path.GetFileName(tp);
                if (!string.IsNullOrEmpty(fn)) detail = fn;
            }
            catch {}
        }
        return label + "  \u00B7  " + detail;
    }

    private void DrawHeroEmblem(Graphics g, Rectangle r, bool restored, bool isTest, float pulse)
    {
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;

        // Subtle breathing outer aura behind the glass circle
        var auraPad = UiAnim.Lerp(6f, 12f, pulse);
        var auraRect = new RectangleF(r.X - auraPad, r.Y - auraPad, r.Width + auraPad * 2f, r.Height + auraPad * 2f);
        using (var ap = new GraphicsPath())
        {
            ap.AddEllipse(auraRect);
            using (var pb = new PathGradientBrush(ap))
            {
                var ac = restored
                    ? Color.FromArgb((int)Math.Round(UiAnim.Lerp(32f, 52f, pulse)), 34, 197, 94)
                    : (isTest
                        ? Color.FromArgb((int)Math.Round(UiAnim.Lerp(24f, 40f, pulse)), 255, 255, 255)
                        : Color.FromArgb((int)Math.Round(UiAnim.Lerp(38f, 64f, pulse)), 239, 68, 68));
                pb.CenterColor = ac;
                pb.SurroundColors = new[] { Color.FromArgb(0, ac.R, ac.G, ac.B) };
                g.FillPath(pb, ap);
            }
        }

        // Frosted circle fill
        var topFill = restored
            ? Color.FromArgb(62, 34, 197, 94)
            : (isTest ? Color.FromArgb(42, 255, 255, 255) : Color.FromArgb(68, 239, 68, 68));
        var botFill = restored
            ? Color.FromArgb(24, 21, 128, 61)
            : (isTest ? Color.FromArgb(18, 180, 180, 200) : Color.FromArgb(26, 153, 27, 27));
        using (var lg = new LinearGradientBrush(r, topFill, botFill, LinearGradientMode.Vertical))
            g.FillEllipse(lg, r);

        var rimC = restored
            ? Color.FromArgb(120, 74, 222, 128)
            : (isTest ? Color.FromArgb(80, 255, 255, 255) : Color.FromArgb(128, 248, 113, 113));
        using (var pen = new Pen(rimC, 1.15f))
            g.DrawEllipse(pen, r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);

        // Crisp vector shield outline
        using (var sp = new GraphicsPath())
        {
            sp.AddLines(new PointF[]
            {
                new PointF(cx, cy - 10.5f),
                new PointF(cx + 8.6f, cy - 7.0f),
                new PointF(cx + 8.6f, cy + 0.6f),
            });
            sp.AddBezier(
                new PointF(cx + 8.6f, cy + 0.6f),
                new PointF(cx + 8.6f, cy + 6.4f),
                new PointF(cx + 3.8f, cy + 9.4f),
                new PointF(cx, cy + 11.2f));
            sp.AddBezier(
                new PointF(cx, cy + 11.2f),
                new PointF(cx - 3.8f, cy + 9.4f),
                new PointF(cx - 8.6f, cy + 6.4f),
                new PointF(cx - 8.6f, cy + 0.6f));
            sp.AddLine(new PointF(cx - 8.6f, cy + 0.6f), new PointF(cx - 8.6f, cy - 7.0f));
            sp.CloseFigure();

            using (var sf = new SolidBrush(Color.FromArgb(28, 255, 255, 255)))
                g.FillPath(sf, sp);
            using (var pen = new Pen(Color.FromArgb(245, 252, 248, 250), 1.65f))
            {
                pen.LineJoin = LineJoin.Round;
                g.DrawPath(pen, sp);
            }
        }

        // Exclamation mark (or checkmark when network restored)
        if (restored)
        {
            using (var pen = new Pen(Color.White, 1.85f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(cx - 3.6f, cy + 0.6f),
                    new PointF(cx - 0.9f, cy + 3.4f),
                    new PointF(cx + 4.1f, cy - 2.4f),
                });
            }
        }
        else
        {
            using (var pen = new Pen(Color.White, 1.85f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, cx, cy - 4.4f, cx, cy + 1.4f);
            }
            using (var b = new SolidBrush(Color.White))
                g.FillEllipse(b, cx - 1.15f, cy + 3.8f, 2.3f, 2.3f);
        }
    }

    private void DrawTelemetryRow(
        Graphics g, Rectangle card, int rowIndex,
        string label, string val, string rightMeta,
        int pillMode, bool isPath)
    {
        var rowY = card.Y + rowIndex * 57;
        var iconBox = new Rectangle(card.X + 14, rowY + 16, 26, 26);

        // Subtle frosted icon well
        using (var ip = UiShapes.RoundedRect(iconBox, 7))
        using (var ib = new SolidBrush(Color.FromArgb(22, 255, 255, 255)))
            g.FillPath(ib, ip);
        using (var ip = UiShapes.RoundedRect(iconBox, 7))
        using (var ipen = new Pen(Color.FromArgb(24, 255, 255, 255), 1f))
            g.DrawPath(ipen, ip);

        DrawRowIcon(g, iconBox, rowIndex);

        var textX = iconBox.Right + 12;
        var textW = card.Right - 14 - textX;

        PaintUtil.DrawText(g, label, _fLabel, new Rectangle(textX, rowY + 10, textW, 14),
            AppTheme.TextMuted, StringAlignment.Near, StringAlignment.Center, false);

        if (!string.IsNullOrEmpty(rightMeta))
        {
            PaintUtil.DrawText(g, rightMeta, _fLabel, new Rectangle(textX, rowY + 10, textW, 14),
                Color.FromArgb(108, 108, 122), StringAlignment.Far, StringAlignment.Center, false);
        }

        var valRect = new Rectangle(textX, rowY + 26, textW, 20);
        if (pillMode > 0)
        {
            var pillText = pillMode == 2 ? "TERMINATED" : (pillMode == 3 ? "EXITED" : "FROZEN");
            var pillW = (int)Math.Ceiling(MeasureTextWidth(g, pillText, _fPill)) + 20;
            var maxValW = Math.Max(40, textW - pillW - 10);
            var measuredValW = (int)Math.Ceiling(MeasureTextWidth(g, val, _fVal));
            var actualValW = Math.Min(maxValW, measuredValW + 2);

            PaintUtil.DrawText(g, val, _fVal, new Rectangle(textX, rowY + 26, actualValW, 20),
                AppTheme.TextPrimary, StringAlignment.Near, StringAlignment.Center, false);

            var pillRect = new Rectangle(textX + actualValW + 8, rowY + 27, pillW, 18);
            DrawStatusPill(g, pillRect, pillText, pillMode);
        }
        else if (isPath)
        {
            DrawEllipsisPathText(g, val, _fVal, valRect, Color.FromArgb(214, 214, 224));
        }
        else
        {
            PaintUtil.DrawText(g, val, _fVal, valRect, AppTheme.TextPrimary,
                StringAlignment.Near, StringAlignment.Center, false);
        }
    }

    private static void DrawRowIcon(Graphics g, Rectangle box, int kind)
    {
        var cx = box.X + box.Width / 2f;
        var cy = box.Y + box.Height / 2f;
        var stroke = kind == 0 ? Color.FromArgb(228, 248, 130, 130) : Color.FromArgb(196, 200, 214);
        using (var pen = new Pen(stroke, 1.3f))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            if (kind == 0)
            {
                // Crosshair / target glyph
                g.DrawEllipse(pen, cx - 5.2f, cy - 5.2f, 10.4f, 10.4f);
                g.DrawLine(pen, cx, cy - 7.0f, cx, cy - 3.6f);
                g.DrawLine(pen, cx, cy + 3.6f, cx, cy + 7.0f);
                g.DrawLine(pen, cx - 7.0f, cy, cx - 3.6f, cy);
                g.DrawLine(pen, cx + 3.6f, cy, cx + 7.0f, cy);
                using (var b = new SolidBrush(stroke))
                    g.FillEllipse(b, cx - 1.5f, cy - 1.5f, 3f, 3f);
            }
            else if (kind == 1)
            {
                // Terminal / process glyph
                var r = new Rectangle((int)(cx - 6f), (int)(cy - 5f), 12, 10);
                using (var p = UiShapes.RoundedRect(r, 2))
                    g.DrawPath(pen, p);
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(cx - 3.2f, cy - 1.8f),
                    new PointF(cx - 1.0f, cy + 0.2f),
                    new PointF(cx - 3.2f, cy + 2.2f),
                });
                g.DrawLine(pen, cx + 0.6f, cy + 2.2f, cx + 3.4f, cy + 2.2f);
            }
            else
            {
                // Folder / location glyph
                using (var fp = new GraphicsPath())
                {
                    fp.AddLines(new PointF[]
                    {
                        new PointF(cx - 5.8f, cy - 4.4f),
                        new PointF(cx - 1.8f, cy - 4.4f),
                        new PointF(cx - 0.5f, cy - 2.8f),
                        new PointF(cx + 5.8f, cy - 2.8f),
                        new PointF(cx + 5.8f, cy + 4.4f),
                        new PointF(cx - 5.8f, cy + 4.4f),
                    });
                    fp.CloseFigure();
                    g.DrawPath(pen, fp);
                }
            }
        }
    }

    private void DrawStatusPill(Graphics g, Rectangle r, string text, int pillMode)
    {
        Color fill, border, fg;
        if (pillMode == 2) // TERMINATED (green)
        {
            fill = Color.FromArgb(36, 34, 197, 94);
            border = Color.FromArgb(95, 74, 222, 128);
            fg = Color.FromArgb(134, 239, 172);
        }
        else if (pillMode == 3) // EXITED (muted cool slate)
        {
            fill = Color.FromArgb(30, 161, 161, 178);
            border = Color.FromArgb(72, 161, 161, 178);
            fg = Color.FromArgb(198, 198, 210);
        }
        else // FROZEN (amber)
        {
            fill = Color.FromArgb(38, 245, 158, 11);
            border = Color.FromArgb(96, 251, 191, 36);
            fg = Color.FromArgb(253, 224, 134);
        }

        using (var p = UiShapes.RoundedRect(r, r.Height / 2))
        using (var b = new SolidBrush(fill))
            g.FillPath(b, p);
        using (var p = UiShapes.RoundedRect(r, r.Height / 2))
        using (var pen = new Pen(border, 1f))
            g.DrawPath(pen, p);

        using (var db = new SolidBrush(fg))
            g.FillEllipse(db, r.X + 6.5f, r.Y + (r.Height - 4.5f) / 2f, 4.5f, 4.5f);

        PaintUtil.DrawText(g, text, _fPill,
            new Rectangle(r.X + 13, r.Y, r.Width - 15, r.Height), fg,
            StringAlignment.Near, StringAlignment.Center, false);
    }

    private void DrawActionBtn(
        Graphics g, Rectangle r, string text, int id, float hover,
        bool primary, bool crimsonTone, bool folderGlyph)
    {
        var down = _pressed == id;
        var rr = down ? Rectangle.Inflate(r, -1, -1) : r;
        var radius = primary ? rr.Height / 2 : 10;

        Color fill, border, ink;
        if (primary)
        {
            if (hover > 0.01f)
            {
                var glowR = Rectangle.Inflate(rr, 2, 2);
                var glowC = crimsonTone
                    ? Color.FromArgb((int)Math.Round(34 * hover), 239, 68, 68)
                    : Color.FromArgb((int)Math.Round(22 * hover), 255, 255, 255);
                using (var gp = UiShapes.RoundedRect(glowR, glowR.Height / 2))
                using (var gb = new SolidBrush(glowC))
                    g.FillPath(gb, gp);
            }
            if (crimsonTone)
            {
                fill = UiAnim.LerpColor(Color.FromArgb(228, 220, 38, 38), Color.FromArgb(248, 239, 68, 68), hover);
                border = Color.FromArgb(95, 252, 165, 165);
                ink = Color.White;
            }
            else
            {
                fill = UiAnim.LerpColor(Color.FromArgb(236, 236, 242), Color.White, hover);
                border = Color.Transparent;
                ink = AppTheme.ActiveInk;
            }
        }
        else if (crimsonTone)
        {
            fill = UiAnim.LerpColor(Color.FromArgb(62, 127, 29, 29), Color.FromArgb(132, 185, 28, 28), hover);
            border = UiAnim.LerpColor(Color.FromArgb(72, 248, 113, 113), Color.FromArgb(138, 252, 165, 165), hover);
            ink = UiAnim.LerpColor(Color.FromArgb(254, 215, 215), Color.White, hover);
        }
        else
        {
            fill = UiAnim.LerpColor(Color.FromArgb(78, 22, 22, 30), Color.FromArgb(128, 34, 34, 46), hover);
            border = UiAnim.LerpColor(Color.FromArgb(34, 255, 255, 255), Color.FromArgb(74, 255, 255, 255), hover);
            ink = UiAnim.LerpColor(Color.FromArgb(216, 216, 226), Color.White, hover);
        }

        using (var p = UiShapes.RoundedRect(rr, radius))
        using (var b = new SolidBrush(fill))
            g.FillPath(b, p);

        if (!primary || crimsonTone)
            GlassPaint.DrawTopSpecular(g, rr, radius, (int)Math.Round(18 + 18 * hover));

        if (border.A > 0)
        {
            using (var p = UiShapes.RoundedRect(rr, radius))
            using (var pen = new Pen(border, 1f))
                g.DrawPath(pen, p);
        }

        if (folderGlyph)
        {
            var tw = MeasureTextWidth(g, text, _fBtn);
            var gap = 7f;
            var iconW = 13f;
            var totalW = iconW + gap + tw;
            var sx = rr.X + (rr.Width - totalW) / 2f;
            var cy = rr.Y + rr.Height / 2f;
            using (var pen = new Pen(ink, 1.3f))
            {
                pen.LineJoin = LineJoin.Round;
                using (var fp = new GraphicsPath())
                {
                    fp.AddLines(new PointF[]
                    {
                        new PointF(sx, cy - 4.4f),
                        new PointF(sx + 4.2f, cy - 4.4f),
                        new PointF(sx + 5.5f, cy - 2.7f),
                        new PointF(sx + 12.2f, cy - 2.7f),
                        new PointF(sx + 12.2f, cy + 4.4f),
                        new PointF(sx, cy + 4.4f),
                    });
                    fp.CloseFigure();
                    g.DrawPath(pen, fp);
                }
            }
            var tx = (int)Math.Round(sx + iconW + gap);
            PaintUtil.DrawText(g, text, _fBtn,
                new Rectangle(tx, rr.Y, Math.Max(10, rr.Right - tx - 4), rr.Height), ink,
                StringAlignment.Near, StringAlignment.Center, false);
        }
        else
        {
            PaintUtil.DrawText(g, text, _fBtn, rr, ink,
                StringAlignment.Center, StringAlignment.Center, false);
        }
    }

    private static float MeasureTextWidth(Graphics g, string text, Font font)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        using (var sf = new StringFormat(StringFormat.GenericTypographic))
        {
            sf.FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            return g.MeasureString(text, font, 2000, sf).Width;
        }
    }

    private static void DrawEllipsisPathText(Graphics g, string text, Font font, Rectangle rect, Color color)
    {
        if (string.IsNullOrEmpty(text) || rect.Width < 4 || rect.Height < 4) return;
        using (var sf = new StringFormat(StringFormat.GenericTypographic))
        using (var brush = new SolidBrush(color))
        {
            sf.Alignment = StringAlignment.Near;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisPath;
            sf.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            g.DrawString(text, font, brush, new RectangleF(rect.X, rect.Y, rect.Width, rect.Height), sf);
        }
    }

    private int Hit(Point pt)
    {
        if (_rClose.Contains(pt)) return 0;
        if (_rPrimary.Contains(pt)) return 1;
        if (HasKillableProcess && _rKill.Contains(pt)) return 2;
        if (HasProcessPath && _rFolder.Contains(pt)) return 3;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var h = Hit(e.Location);
        if (h != _hot)
        {
            _hot = h;
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            if (_animTimer.Interval != 16) _animTimer.Interval = 16;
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
            if (_animTimer.Interval != 16) _animTimer.Interval = 16;
            Invalidate();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
        var h = Hit(e.Location);
        if (h < 0)
        {
            NativeMethods.DragMove(this);
            return;
        }
        _pressed = h;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var was = _pressed;
        _pressed = -1;
        Invalidate();
        if (was < 0 || Hit(e.Location) != was) return;

        if (was == 0) { Close(); return; }
        if (was == 1)
        {
            if (_info != null && _info.NetworkCut && !_netRestored)
            {
                if (_onRestoreNet != null) _onRestoreNet();
                _netRestored = true;
                Invalidate();
            }
            else
            {
                Close();
            }
            return;
        }
        if (was == 2 && HasKillableProcess)
        {
            if (NetGuardClient.KillProcess(_info.ProcessInfo.Pid))
            {
                _procKilled = true;
                Invalidate();
            }
            else if (!IsProcessAlive(_info.ProcessInfo.Pid))
            {
                _procExited = true;
                Invalidate();
            }
            return;
        }
        if (was == 3 && HasProcessPath)
        {
            try
            {
                Process.Start("explorer.exe", "/select,\"" + _info.ProcessInfo.Path + "\"");
            }
            catch {}
            return;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _animTimer.Stop(); _animTimer.Dispose(); } catch {}
            _dib.Dispose();
            _fBrand.Dispose();
            _fTime.Dispose();
            _fTitle.Dispose();
            _fSub.Dispose();
            _fLabel.Dispose();
            _fVal.Dispose();
            _fPill.Dispose();
            _fBtn.Dispose();
        }
        base.Dispose(disposing);
    }
}

// Short, concrete follow-up for each kind of alert. The program was frozen / the change
// undone already; these are the precautions in case something left before that.
internal static class AlertGuidance
{
    public static string For(TrapEventArgs e)
    {
        if (e == null || e.IsTest) return null;
        var l = (e.TrapLabel ?? "").ToLowerInvariant();
        const string scan = "Didn't start it yourself? Delete the program (Open Folder) and run a full Microsoft Defender scan.";
        if (l.Contains("wallet") || l.Contains("exodus") || l.Contains("electrum") || l.Contains("metamask"))
            return scan + " To be safe, move your crypto to a NEW wallet (new seed) created on a clean device.";
        if (l.Contains("discord") || l.Contains("telegram") || l.Contains("steam"))
            return scan + " Then end all other sessions: Discord > Settings > Devices; Telegram > Settings > Devices > Terminate other sessions; change the password.";
        if (l.Contains("clipper"))
            return "Your copied address was put back. Always compare the first and last characters of a crypto address before sending. " + scan;
        if (l.Contains("clickfix") || l.Contains("paste trap"))
            return "Nothing was run. Never paste commands from a website into Win+R, Terminal or PowerShell - \"verify you are human\" pages that ask this are attacks.";
        if (l.Contains("persistence") || l.Contains("uac bypass") || l.Contains("policy"))
            return "The entry was removed. " + scan;
        if (l.Contains("tamper") || l.Contains("watchdog"))
            return "If you didn't close IntelByte yourself, run a full Microsoft Defender scan.";
        if (l.Contains("ssh") || l.Contains("developer") || l.Contains("credential store"))
            return scan + " Rotate the affected keys/tokens (new SSH key, new cloud access keys) if the program ran for long.";
        return scan + " Then sign out of all sessions (Google: Security > Your devices; Discord; Telegram) and change important passwords from another device.";
    }
}
