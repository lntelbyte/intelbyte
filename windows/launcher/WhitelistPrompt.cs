using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

internal sealed class WhitelistPrompt : IbForm
{
    private const int Header = 38;
    private const int Pad = 24;
    private const int RowH = 44;

    private readonly DibSurface _dib = new DibSurface();
    private readonly Font _fBrand;
    private readonly Font _fHeading;
    private readonly Font _fMeta;
    private readonly Font _fRow;
    private readonly Font _fBtn;

    private List<string> _items = new List<string>();
    private int _scroll;
    private int _hot = -1;     // 0=close, 1=addExe, 2=addDir, 3=dismiss
    private int _hoverRow = -1;
    private bool _hoverDel;

    private Rectangle _rClose, _rList, _rAddExe, _rAddDir, _rCloseBtn;

    public WhitelistPrompt()
    {
        Text = I18n.T("wl.title");
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ClientSize = new Size(520, 420);
        Font = Program.LoadUiFont(9.2f, 400);
        var ico = Program.LoadIconFull();
        if (ico != null) Icon = ico;
        ShowInTaskbar = false;
        KeyPreview = true;

        _fBrand = Program.LoadUiFont(8.2f, 600);
        _fHeading = Program.LoadUiFont(13f, 600);
        _fMeta = Program.LoadUiFont(8.4f, 400);
        _fRow = Program.LoadUiFont(9.0f, 500);
        _fBtn = Program.LoadUiFont(8.8f, 600);

        Reload();
        LayoutRects();

        KeyDown += delegate(object s, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.OK; Close(); }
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

    private void Reload()
    {
        _items = UserWhitelist.GetAll();
        ClampScroll();
        Invalidate();
    }

    private int VisibleCap
    {
        get { return Math.Max(1, (_rList.Height - 2) / RowH); }
    }

    private void ClampScroll()
    {
        var max = Math.Max(0, _items.Count - VisibleCap);
        if (_scroll < 0) _scroll = 0;
        if (_scroll > max) _scroll = max;
    }

    private void LayoutRects()
    {
        _rClose = new Rectangle(Width - 36, 6, 28, 26);
        var innerW = Width - Pad * 2;
        var listTop = Header + 68;
        var btnY = Height - Pad - 36;
        _rList = new Rectangle(Pad, listTop, innerW, Math.Max(RowH * 2, btnY - 16 - listTop));

        _rAddExe = new Rectangle(Pad, btnY, 124, 36);
        _rAddDir = new Rectangle(_rAddExe.Right + 10, btnY, 124, 36);
        _rCloseBtn = new Rectangle(Width - Pad - 96, btnY, 96, 36);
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

        PaintUtil.DrawText(g, I18n.T("wl.kicker"), _fBrand,
            new Rectangle(Pad, 0, 240, Header), Color.FromArgb(161, 161, 170),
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

        PaintUtil.DrawText(g, I18n.T("wl.heading"), _fHeading,
            new Rectangle(Pad, Header + 14, Width - Pad * 2, 24), AppTheme.TextPrimary,
            StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("wl.sub"), _fMeta,
            new Rectangle(Pad, Header + 40, Width - Pad * 2, 18), AppTheme.TextSecondary,
            StringAlignment.Near, StringAlignment.Center, false);

        // Glass list card
        using (var lp = UiShapes.RoundedRect(_rList, 12))
        using (var lb = new SolidBrush(ThemePrefs.GroupFill(false)))
            g.FillPath(lb, lp);
        GlassPaint.DrawTopSpecular(g, _rList, 12, 22);
        using (var lp = UiShapes.RoundedRect(new Rectangle(_rList.X, _rList.Y, _rList.Width - 1, _rList.Height - 1), 12))
        using (var lpen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f))
            g.DrawPath(lpen, lp);

        if (_items.Count == 0)
        {
            PaintUtil.DrawText(g, I18n.T("wl.empty"), _fMeta, _rList,
                Color.FromArgb(128, 128, 138), StringAlignment.Center, StringAlignment.Center, false);
        }
        else
        {
            var prevClip = g.Clip;
            using (var clip = UiShapes.RoundedRect(new Rectangle(_rList.X + 1, _rList.Y + 1, Math.Max(2, _rList.Width - 2), Math.Max(2, _rList.Height - 2)), 11))
            {
                g.SetClip(clip);
                var end = Math.Min(_items.Count, _scroll + VisibleCap);
                for (var i = _scroll; i < end; i++)
                {
                    var rc = new Rectangle(_rList.X + 1, _rList.Y + 1 + (i - _scroll) * RowH, _rList.Width - 2, RowH);
                    var hotRow = i == _hoverRow;
                    if (hotRow)
                    {
                        using (var hb = new SolidBrush(Color.FromArgb(14, 255, 255, 255)))
                            g.FillRectangle(hb, rc);
                    }
                    if (i > _scroll)
                    {
                        using (var dp = new Pen(Color.FromArgb(18, 255, 255, 255), 1f))
                            g.DrawLine(dp, rc.X + 14, rc.Y, rc.Right - 14, rc.Y);
                    }
                    var item = _items[i];
                    var shortName = Path.GetFileName(item.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(shortName)) shortName = item;

                    var textW = rc.Width - 54;
                    PaintUtil.DrawText(g, shortName, _fRow, new Rectangle(rc.X + 14, rc.Y + 5, textW, 18),
                        AppTheme.TextPrimary, StringAlignment.Near, StringAlignment.Center, false);
                    PaintUtil.DrawText(g, item, _fMeta, new Rectangle(rc.X + 14, rc.Y + 23, textW, 16),
                        Color.FromArgb(128, 128, 138), StringAlignment.Near, StringAlignment.Center, false);

                    // Remove X button on right
                    var delR = new Rectangle(rc.Right - 36, rc.Y + (rc.Height - 24) / 2, 24, 24);
                    var delHot = hotRow && _hoverDel;
                    if (delHot)
                    {
                        using (var dp = UiShapes.RoundedRect(delR, 6))
                        using (var db = new SolidBrush(Color.FromArgb(180, 239, 68, 68)))
                            g.FillPath(db, dp);
                    }
                    var dcx = delR.X + delR.Width / 2f;
                    var dcy = delR.Y + delR.Height / 2f;
                    using (var pen = new Pen(delHot ? Color.White : Color.FromArgb(hotRow ? 180 : 100, 255, 255, 255), 1.3f))
                    {
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, dcx - 3.5f, dcy - 3.5f, dcx + 3.5f, dcy + 3.5f);
                        g.DrawLine(pen, dcx + 3.5f, dcy - 3.5f, dcx - 3.5f, dcy + 3.5f);
                    }
                }
            }
            g.Clip = prevClip;
        }

        DrawBtn(g, _rAddExe, I18n.T("wl.add_exe"), true, _hot == 1);
        DrawBtn(g, _rAddDir, I18n.T("wl.add_folder"), false, _hot == 2);
        DrawBtn(g, _rCloseBtn, I18n.T("alert.dismiss"), false, _hot == 3);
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
            primary ? Color.FromArgb(12, 12, 15) : (hot ? Color.White : AppTheme.TextPrimary),
            StringAlignment.Center, StringAlignment.Center, false);
    }

    private int HitBtn(Point pt)
    {
        if (_rClose.Contains(pt)) return 0;
        if (_rAddExe.Contains(pt)) return 1;
        if (_rAddDir.Contains(pt)) return 2;
        if (_rCloseBtn.Contains(pt)) return 3;
        return -1;
    }

    private int HitRow(Point pt)
    {
        if (!_rList.Contains(pt) || _items.Count == 0) return -1;
        var rel = pt.Y - (_rList.Y + 1);
        if (rel < 0) return -1;
        var idx = _scroll + rel / RowH;
        return (idx >= 0 && idx < _items.Count) ? idx : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hot = HitBtn(e.Location);
        var row = HitRow(e.Location);
        var del = row >= 0 && e.X >= _rList.Right - 44;
        if (hot != _hot || row != _hoverRow || del != _hoverDel)
        {
            _hot = hot;
            _hoverRow = row;
            _hoverDel = del;
            Cursor = (hot >= 0 || del) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_hot != -1 || _hoverRow != -1 || _hoverDel)
        {
            _hot = -1;
            _hoverRow = -1;
            _hoverDel = false;
            Cursor = Cursors.Default;
            Invalidate();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_items.Count > VisibleCap)
        {
            _scroll += (e.Delta > 0) ? -1 : 1;
            ClampScroll();
            Invalidate();
        }
        base.OnMouseWheel(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
        var hot = HitBtn(e.Location);
        if (hot == 0 || hot == 3) { DialogResult = DialogResult.OK; Close(); return; }
        if (hot == 1)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*";
                dlg.Multiselect = true;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    for (var i = 0; i < dlg.FileNames.Length; i++)
                        UserWhitelist.Add(dlg.FileNames[i]);
                    Reload();
                }
            }
            return;
        }
        if (hot == 2)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                {
                    UserWhitelist.Add(dlg.SelectedPath);
                    Reload();
                }
            }
            return;
        }
        var row = HitRow(e.Location);
        if (row >= 0 && e.X >= _rList.Right - 44)
        {
            UserWhitelist.Remove(_items[row]);
            Reload();
            return;
        }
        if (!_rList.Contains(e.Location))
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
            _fRow.Dispose();
            _fBtn.Dispose();
        }
        base.Dispose(disposing);
    }
}
