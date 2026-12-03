using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed class GlassView : Control
{
    public const int Header = 52;
    public const int RailW = 76;
    public const int Row = 52;

    // Layout grid: every element snaps to these
    private const int TopRowMid = 30;   // vertical centre of title / badges / caption buttons
    private const int Pad = 28;         // page margin from sidebar and window edge
    private const int Inset = 18;       // inner padding inside groups, fields, tiles
    private const int Rad = 12;         // corner radius for every rectangle
    private const int CtlH = 42;        // height of search field and its buttons
    private const int ContentTop = 64;  // first block under a title

    private string _big = "OFF";
    public string Big
    {
        get { return _big; }
        set
        {
            var next = value ?? "OFF";
            if (_big == next) return;
            _big = next;
            if (!IsHandleCreated || !Visible)
                _heroOnAnim = _big == "ON" ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }
    public string Sub = "Click to start protecting.";
    public string Status = "Off";
    public string Count = "0";
    public string Foot = "";

    private string[] _unprotIds = new string[0];
    private string[] _unprotLabels = new string[0];
    public string[] UnprotectedIds { get { return _unprotIds; } }
    public void SetUnprotected(string[] ids, string[] labels)
    {
        ids = ids ?? new string[0];
        labels = labels ?? new string[0];
        if (string.Join("|", ids) == string.Join("|", _unprotIds)) return;
        _unprotIds = ids;
        _unprotLabels = labels;
        Invalidate();
    }
    private bool HasUnprotected { get { return _unprotLabels.Length > 0 && Big == "ON" && !Loading; } }

    private string[] _connected = new string[0];
    public string[] Connected
    {
        get { return _connected; }
        set
        {
            var next = value ?? new string[0];
            if (string.Join("|", next) == string.Join("|", _connected)) return;
            _connected = next;
            Invalidate();
        }
    }

    private bool _startup;
    public bool Startup
    {
        get { return _startup; }
        set
        {
            if (_startup == value) return;
            _startup = value;
            if (!IsHandleCreated || !Visible) _swStart = value ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }

    private bool _streamProof;
    public bool StreamProof
    {
        get { return _streamProof; }
        set
        {
            if (_streamProof == value) return;
            _streamProof = value;
            if (!IsHandleCreated || !Visible) _swProof = value ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }

    private bool _maskIps;
    public bool MaskIps
    {
        get { return _maskIps; }
        set
        {
            if (_maskIps == value) return;
            _maskIps = value;
            if (!IsHandleCreated || !Visible) _swMaskIps = value ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }

    public bool Busy;
    public bool Loading;
    public string LoadText = "Connecting";
    public BareField Field { get { return _search.Box; } }

    private bool _trapEnabled;
    public bool TrapEnabled
    {
        get { return _trapEnabled; }
        set
        {
            if (_trapEnabled == value) return;
            _trapEnabled = value;
            if (!IsHandleCreated || !Visible) _swTrap = value ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }
    private bool _killSwitchEnabled;
    public bool KillSwitchEnabled
    {
        get { return _killSwitchEnabled; }
        set
        {
            if (_killSwitchEnabled == value) return;
            _killSwitchEnabled = value;
            if (!IsHandleCreated || !Visible) _swKill = value ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }
    private bool _strictMode;
    public bool StrictMode
    {
        get { return _strictMode; }
        set
        {
            if (_strictMode == value) return;
            _strictMode = value;
            if (!IsHandleCreated || !Visible) _swStrict = value ? 1f : 0f;
            EnsureAnim();
            Invalidate();
        }
    }
    private bool _guardActive;
    public bool GuardActive
    {
        get { return _guardActive; }
        set { if (_guardActive == value) return; _guardActive = value; Invalidate(); }
    }
    private bool _guardOutdated;
    public bool GuardOutdated
    {
        get { return _guardOutdated; }
        set { if (_guardOutdated == value) return; _guardOutdated = value; Invalidate(); }
    }
    private bool _networkKilled;
    public bool NetworkKilled
    {
        get { return _networkKilled; }
        set { if (_networkKilled == value) return; _networkKilled = value; Invalidate(); }
    }
    private int _trapArmedCount;
    public int TrapArmedCount
    {
        get { return _trapArmedCount; }
        set { if (_trapArmedCount == value) return; _trapArmedCount = value; Invalidate(); }
    }
    private string _trapStatus = "Stealer trap off";
    public string TrapStatus
    {
        get { return _trapStatus; }
        set
        {
            var next = value ?? "";
            if (_trapStatus == next) return;
            _trapStatus = next;
            Invalidate();
        }
    }

    public event EventHandler CloseClick;
    public event EventHandler MinimizeClick;
    public event EventHandler ToggleClick;
    public event EventHandler AddClick;
    public event Action<string> KindClick;
    public event EventHandler RemoveClick;
    public event EventHandler StartupClick;
    public event EventHandler StreamProofClick;
    public event EventHandler TrapToggleClick;
    public event EventHandler KillSwitchToggleClick;
    public event EventHandler StrictModeToggleClick;
    public event EventHandler SetupGuardClick;
    public event EventHandler TestTrapClick;
    public event EventHandler RestoreNetClick;
    public event Action<string[]> ReopenClick;
    public event EventHandler LanguageChanged;
    public event EventHandler MaskIpsClick;
    public event EventHandler WhitelistClick;
    public event EventHandler BulkAddClick;

    // ---- Palette (opaque, so the desktop never bleeds through) -------------
    // Frosted glass: translucent layers over the DWM blur (the airy original look)
    private static readonly Color CBgOn = Color.FromArgb(142, 10, 10, 14);
    private static readonly Color CBgOff = Color.FromArgb(162, 10, 10, 14);
    private static readonly Color CRail = Color.FromArgb(46, 0, 0, 0);
    private static readonly Color CGroup = Color.FromArgb(58, 20, 20, 26);
    private static readonly Color CGroupHot = Color.FromArgb(92, 30, 30, 38);
    private static readonly Color CLine = Color.FromArgb(20, 255, 255, 255);
    private static readonly Color CEdge = Color.FromArgb(30, 255, 255, 255);
    private static readonly Color CText = Color.FromArgb(244, 244, 247);
    private static readonly Color CText2 = Color.FromArgb(161, 161, 170);
    private static readonly Color CText3 = Color.FromArgb(113, 113, 122);
    // Brand is black + off-white only: the 'on' accent is plain off-white
    private static readonly Color CGreen = Color.FromArgb(244, 244, 247);
    private static readonly Color CRed = Color.FromArgb(248, 113, 113);
    private static readonly Color CAmber = Color.FromArgb(251, 191, 36);

    private readonly Image _logo;
    private readonly Bitmap _logoHeroOn;
    private readonly Bitmap _logoHeroOff;
    private readonly Bitmap _logoInfo;
    private readonly Bitmap _logoRail;
    private readonly GlassField _search;
    private readonly DibSurface _dib = new DibSurface();
    private int _layW, _layH;

    // Active tab: 0 = Shield, 1 = Masks, 2 = Stealer Guard, 3 = About, 4 = Settings
    private int _tab;
    private int _hot = -1;
    private bool _heroPressed;
    private int _listHover = -1;
    private bool _listHoverRemove;
    private int _listSel = -1;
    private int _scrollIdx;

    private readonly List<RowData> _rows = new List<RowData>();
    private readonly HashSet<string> _revealed = new HashSet<string>();

    private Rectangle _card, _rail, _canvas;
    private Rectangle _rClose, _rMin;
    private Rectangle _rHero, _rHeroNetBanner;
    private Rectangle[] _tiles = new Rectangle[3];
    private Rectangle[] _railBtns = new Rectangle[5];
    private Rectangle _rBar, _rList, _rFoot;
    private Rectangle[] _nav = new Rectangle[4];
    private Rectangle _rTrapGroup, _rTrapRow1, _rTrapSw1, _rTrapRow2, _rTrapSw2, _rTrapRow3, _rTrapSw3;
    private Rectangle _rTrapBtnGuard, _rTrapBtnTest, _rTrapBtnRestore, _rTrapFoot;
    private Rectangle _rSettingsGroup, _rStart, _rProof, _rMaskIps, _rWhitelist, _rWhitelistBtn, _rStartSw, _rProofSw, _rMaskIpsSw;
    private Rectangle _rAppearGroup, _rTheme, _rOpacity, _rOpacityTrack, _rLang;
    private readonly Rectangle[] _rThemeBtns = new Rectangle[8];
    private readonly Rectangle[] _rLangBtns = new Rectangle[4];
    private bool _opacityDragging;
    private Rectangle _rInfoCard, _rSite, _rDisc;

    private readonly string[] _navKinds = { "email", "phone", "custom", "bulk" };
    private string[] _navLabels = { "Email", "Phone", "Custom", "Bulk" };
    private string[] _railLabels = { "Shield", "Masks", "Guard", "About", "Settings" };

    private readonly Font _fBrand;
    private readonly Font _fTitle;
    private readonly Font _fHeading;
    private readonly Font _fHeroStatus;
    private readonly Font _fNav;
    private readonly Font _fToggle;
    private readonly Font _fList;
    private readonly Font _fMeta;
    private readonly Font _fBadge;
    private readonly Font _fRail;
    private readonly Font _fStat;

    private System.Windows.Forms.Timer _animTimer;
    private readonly Stopwatch _animClock = new Stopwatch();
    private float _spinAng;
    private float _railAnimY;
    private bool _railAnimInit;
    private float _tabAnim = 1f;
    private Bitmap _tabBuffer;
    private float _swTrap;
    private float _swKill;
    private float _swStrict;
    private float _swStart;
    private float _swProof;
    private float _swMaskIps;
    private float _pulsePhase;
    private float _heroHover;
    private float _heroPress;
    private float _heroOnAnim;

    public GlassView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        DoubleBuffered = false;
        BackColor = Color.Black;
        Font = Program.LoadUiFont(9f, 400);
        _logo = Program.LoadMark();
        _logoHeroOn = BuildPlainLogo(_logo, 132, 1.0f);
        _logoHeroOff = BuildPlainLogo(_logo, 132, 0.30f);
        _logoInfo = BuildPlainLogo(_logo, 72, 1.0f);
        _logoRail = BuildPlainLogo(_logo, 34, 1.0f);
        _fBrand = Program.LoadUiFont(8.6f, 600);
        _fTitle = Program.LoadUiFont(15f, 600);
        _fHeading = Program.LoadUiFont(12f, 600);
        _fHeroStatus = Program.LoadUiFont(17f, 600);
        _fNav = Program.LoadUiFont(8.8f, 500);
        _fToggle = Program.LoadUiFont(9.8f, 500);
        _fList = Program.LoadUiFont(9.8f, 500);
        _fMeta = Program.LoadUiFont(8.6f, 400);
        _fBadge = Program.LoadUiFont(7.4f, 600);
        _fRail = Program.LoadUiFont(7.4f, 500);
        _fStat = Program.LoadUiFont(13.5f, 600);

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;

        _search = new GlassField(I18n.T("masks.placeholder"))
        {
            ShowPlus = true,
            OuterBg = CBgOn,
        };
        Controls.Add(_search);
        RefreshLocale();
        _search.PlusClick += delegate { if (AddClick != null && !Busy) AddClick(this, EventArgs.Empty); };
        _search.Box.GotFocus += delegate { Invalidate(); };
        _search.Box.LostFocus += delegate { Invalidate(); };
        _search.Box.TextChanged += delegate { Invalidate(); };
        _search.Visible = false;
        VisibleChanged += delegate { EnsureAnim(); };
        SetLoading(true, "Connecting");
    }

    // The logo is drawn as-is (white mark on transparent) — no backing disc.
    private static Bitmap BuildPlainLogo(Image src, int size, float alpha)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            if (src == null) return bmp;
            var scale = Math.Min((float)size / src.Width, (float)size / src.Height);
            var w = src.Width * scale;
            var h = src.Height * scale;
            var dst = new RectangleF((size - w) / 2f, (size - h) / 2f, w, h);
            if (alpha >= 0.99f)
            {
                g.DrawImage(src, dst);
            }
            else
            {
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = alpha });
                    g.DrawImage(src, new Rectangle((int)dst.X, (int)dst.Y, (int)Math.Round(w), (int)Math.Round(h)),
                        0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                }
            }
        }
        return bmp;
    }

    public int ActiveTab
    {
        get { return _tab; }
        set
        {
            if (value < 0 || value > 4 || _tab == value) return;
            _tab = value;
            if (IsHandleCreated && Visible)
            {
                _tabAnim = 0f;
            }
            else
            {
                _tabAnim = 1f;
                if (_railBtns[_tab].Height > 0)
                {
                    _railAnimY = _railBtns[_tab].Y;
                    _railAnimInit = true;
                }
            }
            SyncSearchVisibility();
            EnsureAnim();
            Invalidate();
        }
    }

    private void SyncSearchVisibility()
    {
        var show = !Loading && _tab == 1;
        if (_search.Visible != show) _search.Visible = show;
    }

    public void SetLoading(bool on, string text)
    {
        Loading = on;
        if (!string.IsNullOrEmpty(text)) LoadText = text;
        SyncSearchVisibility();
        EnsureAnim();
        Invalidate();
    }

    private bool IsViewVisible()
    {
        if (IsDisposed || Disposing || !Visible) return false;
        var f = FindForm();
        if (f != null && (!f.Visible || f.WindowState == FormWindowState.Minimized)) return false;
        return true;
    }

    private bool HasFastAnim()
    {
        if (Loading) return true;
        if (_tabAnim < 0.999f) return true;
        if (_railAnimInit && _railBtns[_tab].Height > 0 && Math.Abs(_railAnimY - _railBtns[_tab].Y) > 0.35f) return true;
        if (Math.Abs(_swTrap - (_trapEnabled ? 1f : 0f)) > 0.004f) return true;
        if (Math.Abs(_swKill - (_killSwitchEnabled ? 1f : 0f)) > 0.004f) return true;
        if (Math.Abs(_swStrict - (_strictMode ? 1f : 0f)) > 0.004f) return true;
        if (Math.Abs(_swStart - (_startup ? 1f : 0f)) > 0.004f) return true;
        if (Math.Abs(_swProof - (_streamProof ? 1f : 0f)) > 0.004f) return true;
        if (Math.Abs(_swMaskIps - (_maskIps ? 1f : 0f)) > 0.004f) return true;
        var heroHotTarget = (_tab == 0 && _hot == 6) ? 1f : 0f;
        var heroPressTarget = _heroPressed ? 1f : 0f;
        var heroOnTarget = _big == "ON" ? 1f : 0f;
        if (Math.Abs(_heroHover - heroHotTarget) > 0.004f) return true;
        if (Math.Abs(_heroPress - heroPressTarget) > 0.004f) return true;
        if (Math.Abs(_heroOnAnim - heroOnTarget) > 0.004f) return true;
        return false;
    }

    private bool HasAmbientAnim()
    {
        return !Loading && _tab == 0 && _big == "ON";
    }

    private void EnsureAnim()
    {
        if (_animTimer == null) return;
        if (!IsViewVisible())
        {
            if (_animTimer.Enabled) _animTimer.Stop();
            _animClock.Stop();
            return;
        }
        var fast = HasFastAnim();
        var ambient = !fast && HasAmbientAnim();
        if (fast || ambient)
        {
            var interval = fast ? 16 : 33;
            if (_animTimer.Interval != interval) _animTimer.Interval = interval;
            if (!_animClock.IsRunning) _animClock.Restart();
            if (!_animTimer.Enabled) _animTimer.Start();
        }
        else
        {
            if (_animTimer.Enabled) _animTimer.Stop();
            _animClock.Stop();
        }
    }

    private void OnAnimTick(object sender, EventArgs e)
    {
        if (!IsViewVisible())
        {
            _animTimer.Stop();
            _animClock.Stop();
            return;
        }
        var dt = (float)_animClock.Elapsed.TotalSeconds;
        _animClock.Restart();
        if (dt < 0.004f) dt = 0.016f;
        if (dt > 0.06f) dt = 0.06f;

        var dirty = false;

        if (Loading)
        {
            _spinAng += dt * 57f;
            if (_spinAng >= 360f) _spinAng -= 360f;
            dirty = true;
        }

        if (_tabAnim < 1f)
        {
            _tabAnim += dt / 0.16f;
            if (_tabAnim >= 1f) _tabAnim = 1f;
            dirty = true;
        }

        if (_railAnimInit && _railBtns[_tab].Height > 0)
        {
            if (UiAnim.StepToward(ref _railAnimY, _railBtns[_tab].Y, 20f, dt, 0.35f))
                dirty = true;
        }

        if (UiAnim.StepToward(ref _swTrap, _trapEnabled ? 1f : 0f, 18f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _swKill, _killSwitchEnabled ? 1f : 0f, 18f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _swStrict, _strictMode ? 1f : 0f, 18f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _swStart, _startup ? 1f : 0f, 18f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _swProof, _streamProof ? 1f : 0f, 18f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _swMaskIps, _maskIps ? 1f : 0f, 18f, dt, 0.004f)) dirty = true;

        var heroHotTarget = (_tab == 0 && _hot == 6) ? 1f : 0f;
        var heroPressTarget = _heroPressed ? 1f : 0f;
        var heroOnTarget = _big == "ON" ? 1f : 0f;
        if (UiAnim.StepToward(ref _heroHover, heroHotTarget, 15f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _heroPress, heroPressTarget, 24f, dt, 0.004f)) dirty = true;
        if (UiAnim.StepToward(ref _heroOnAnim, heroOnTarget, 10f, dt, 0.004f)) dirty = true;

        if (HasAmbientAnim())
        {
            _pulsePhase += dt * 2.1f;
            if (_pulsePhase >= (float)(Math.PI * 2.0)) _pulsePhase -= (float)(Math.PI * 2.0);
            dirty = true;
        }

        if (dirty) Invalidate();

        // Adjust interval or stop completely when settled
        var fast = HasFastAnim();
        var ambient = !fast && HasAmbientAnim();
        if (fast)
        {
            if (_animTimer.Interval != 16) _animTimer.Interval = 16;
        }
        else if (ambient)
        {
            if (_animTimer.Interval != 33) _animTimer.Interval = 33;
        }
        else
        {
            _animTimer.Stop();
            _animClock.Stop();
        }
    }

    public RowData SelectedRow
    {
        get
        {
            if (_listSel < 0 || _listSel >= _rows.Count) return null;
            return _rows[_listSel];
        }
    }

    public void Forget(string real)
    {
        if (real != null) _revealed.Remove(real);
    }

    public void SetRows(IList<RowData> rows)
    {
        var incomingCount = rows != null ? rows.Count : 0;
        if (incomingCount == _rows.Count)
        {
            var same = true;
            for (var i = 0; i < incomingCount; i++)
            {
                if (_rows[i].Real != rows[i].Real || _rows[i].Fake != rows[i].Fake || _rows[i].Type != rows[i].Type)
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }
        var keep = SelectedRow != null ? SelectedRow.Real : null;
        _rows.Clear();
        if (rows != null) foreach (var r in rows) _rows.Add(r);
        _listSel = -1;
        if (keep != null)
        {
            for (var i = 0; i < _rows.Count; i++)
                if (_rows[i].Real == keep) { _listSel = i; break; }
        }
        ClampScroll();
        Invalidate();
    }

    public string FieldText
    {
        get { return Field.Text; }
        set { Field.Text = value; }
    }

    private int VisibleCapacity
    {
        get { return Math.Max(1, (_rList.Height - 2) / Row); }
    }

    private void ClampScroll()
    {
        var maxScroll = Math.Max(0, _rows.Count - VisibleCapacity);
        if (_scrollIdx > maxScroll) _scrollIdx = maxScroll;
        if (_scrollIdx < 0) _scrollIdx = 0;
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

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutRects();
        if (_search.Bounds != _rBar) _search.Bounds = _rBar;
        _search.Busy = Busy;
        SyncSearchVisibility();
        ClampScroll();
        Invalidate();
    }

    // =====================================================================
    // Layout
    // =====================================================================
    private void LayoutRects()
    {
        _layW = Width;
        _layH = Height;
        _card = new Rectangle(0, 0, Width, Height);
        if (_card.Width < 200 || _card.Height < 200) return;

        _rClose = new Rectangle(Width - 16 - 32, TopRowMid - 14, 32, 28);
        _rMin = new Rectangle(_rClose.X - 4 - 32, TopRowMid - 14, 32, 28);

        // Sidebar: logo at top, 4 nav items, settings pinned to bottom
        var prevRailTarget = _railAnimInit ? _railBtns[_tab].Y : 0;
        _rail = new Rectangle(0, 0, RailW, Height);
        var bw = 60;
        var bh = 52;
        var bx = (RailW - bw) / 2;
        var top = 70;
        for (var i = 0; i < 4; i++)
            _railBtns[i] = new Rectangle(bx, top + i * (bh + 6), bw, bh);
        _railBtns[4] = new Rectangle(bx, Height - bh - 14, bw, bh);
        if (!_railAnimInit || Math.Abs(_railAnimY - prevRailTarget) < 1f)
        {
            _railAnimY = _railBtns[_tab].Y;
            _railAnimInit = true;
        }

        _canvas = new Rectangle(RailW, 0, Width - RailW, Height);
        var padX = Pad;
        var cx0 = _canvas.X + padX;
        var cw = _canvas.Width - padX * 2;

        // ---- Tab 0: Shield ------------------------------------------------
        var hcx = _canvas.X + _canvas.Width / 2;
        _rHero = new Rectangle(hcx - 74, 66, 148, 148);
        _rHeroNetBanner = new Rectangle(cx0, TopRowMid - 17, _rMin.X - 12 - cx0, 34);
        var tileGap = 12;
        var tileW = (cw - tileGap * 2) / 3;
        var tileH = 74;
        var tileY = Height - tileH - 24;
        for (var i = 0; i < 3; i++)
            _tiles[i] = new Rectangle(cx0 + i * (tileW + tileGap), tileY, tileW, tileH);

        // ---- Tab 1: Masks -------------------------------------------------
        // Search field and its Email / Phone / Custom buttons share one row, height and radius
        var gap = 8;
        var right = cx0 + cw;
        var maxLw = 0;
        for (var i = 0; i < _nav.Length; i++)
            maxLw = Math.Max(maxLw, TextRenderer.MeasureText(_navLabels[i], _fNav, Size.Empty, TextFormatFlags.NoPadding).Width);
        var chipW = 14 + 9 + 7 + maxLw + 14;   // equal widths, content centred inside
        for (var i = _nav.Length - 1; i >= 0; i--)
        {
            _nav[i] = new Rectangle(right - chipW, ContentTop, chipW, CtlH);
            right = _nav[i].X - gap;
        }
        _rBar = new Rectangle(cx0, ContentTop, right - cx0, CtlH);
        var listTop = _rBar.Bottom + 12;
        _rFoot = new Rectangle(cx0, Height - 34, cw, 22);
        var listH = Math.Max(Row, _rFoot.Y - 8 - listTop);
        listH = Math.Max(Row, (listH / Row) * Row + 2);
        _rList = new Rectangle(cx0, listTop, cw, listH);

        // ---- Tab 2: Stealer Guard -----------------------------------------
        _rTrapGroup = new Rectangle(cx0, ContentTop + 18, cw, 3 * 64);
        _rTrapRow1 = new Rectangle(_rTrapGroup.X, _rTrapGroup.Y, cw, 64);
        _rTrapRow2 = new Rectangle(_rTrapGroup.X, _rTrapRow1.Bottom, cw, 64);
        _rTrapRow3 = new Rectangle(_rTrapGroup.X, _rTrapRow2.Bottom, cw, 64);
        _rTrapSw1 = SwitchIn(_rTrapRow1);
        _rTrapSw2 = SwitchIn(_rTrapRow2);
        _rTrapSw3 = SwitchIn(_rTrapRow3);

        var tbY = _rTrapGroup.Bottom + 18;
        _rTrapBtnGuard = new Rectangle(cx0, tbY, 176, 38);
        _rTrapBtnRestore = new Rectangle(cx0 + cw - 150, tbY, 150, 38);
        _rTrapBtnTest = new Rectangle(_rTrapBtnRestore.X - 10 - 112, tbY, 112, 38);
        _rTrapFoot = new Rectangle(cx0, Height - 34, cw, 22);

        // ---- Tab 4: Settings ----------------------------------------------
        var sRow = 48;
        _rSettingsGroup = new Rectangle(cx0, ContentTop - 6, cw, 4 * sRow);
        _rStart = new Rectangle(cx0, _rSettingsGroup.Y, cw, sRow);
        _rProof = new Rectangle(cx0, _rStart.Bottom, cw, sRow);
        _rMaskIps = new Rectangle(cx0, _rProof.Bottom, cw, sRow);
        _rWhitelist = new Rectangle(cx0, _rMaskIps.Bottom, cw, sRow);
        _rStartSw = SwitchIn(_rStart);
        _rProofSw = SwitchIn(_rProof);
        _rMaskIpsSw = SwitchIn(_rMaskIps);
        _rWhitelistBtn = new Rectangle(_rWhitelist.Right - Inset - 96, _rWhitelist.Y + (_rWhitelist.Height - 28) / 2, 96, 28);

        var tRow = 114;
        var oRow = 54;
        var lRow = 56;
        _rAppearGroup = new Rectangle(cx0, _rSettingsGroup.Bottom + 12, cw, tRow + oRow + lRow);
        _rTheme = new Rectangle(cx0, _rAppearGroup.Y, cw, tRow);
        _rOpacity = new Rectangle(cx0, _rTheme.Bottom, cw, oRow);
        _rLang = new Rectangle(cx0, _rOpacity.Bottom, cw, lRow);

        // Modern 2x4 grid of glass theme cards
        var tGapX = 8;
        var tGapY = 8;
        var tCardH = 30;
        var tInnerW = cw - Inset * 2;
        var tCardW = (tInnerW - tGapX * 3) / 4;
        var tStartX = _rTheme.X + Inset;
        var tStartY = _rTheme.Y + 42;
        for (var i = 0; i < 8; i++)
        {
            var col = i % 4;
            var row = i / 4;
            _rThemeBtns[i] = new Rectangle(tStartX + col * (tCardW + tGapX), tStartY + row * (tCardH + tGapY), tCardW, tCardH);
        }

        var trackW = 210;
        var trackH = 24;
        _rOpacityTrack = new Rectangle(_rOpacity.Right - Inset - trackW - 44, _rOpacity.Y + (_rOpacity.Height - trackH) / 2, trackW, trackH);

        var langGap = 6;
        var langH = 28;
        var langY = _rLang.Y + (_rLang.Height - langH) / 2;
        var langW = 72;
        var langTotalW = langW * 4 + langGap * 3;
        var langX = _rLang.Right - Inset - langTotalW;
        for (var i = 0; i < 4; i++)
            _rLangBtns[i] = new Rectangle(langX + i * (langW + langGap), langY, langW, langH);

        // ---- Tab 3: About -------------------------------------------------
        var iw = Math.Min(380, cw);
        var ih = 270;
        _rInfoCard = new Rectangle(_canvas.X + (_canvas.Width - iw) / 2, (Height - ih) / 2, iw, ih);
        var linkW = 128;
        var linkGap = 10;
        var lx = _rInfoCard.X + (_rInfoCard.Width - (linkW * 2 + linkGap)) / 2;
        _rSite = new Rectangle(lx, _rInfoCard.Bottom - 40, linkW, 38);
        _rDisc = new Rectangle(lx + linkW + linkGap, _rInfoCard.Bottom - 40, linkW, 38);
    }

    private static Rectangle SwitchIn(Rectangle row)
    {
        return new Rectangle(row.Right - Inset - 40, row.Y + (row.Height - 22) / 2, 40, 22);
    }

    // =====================================================================
    // Paint
    // =====================================================================
    protected override void OnPaint(PaintEventArgs e)
    {
        if (IsDisposed || Disposing) return;
        if (_layW != Width || _layH != Height)
        {
            LayoutRects();
            if (_search.Bounds != _rBar) _search.Bounds = _rBar;
        }
        _search.Busy = Busy;
        if (_animTimer != null && !_animTimer.Enabled && (HasFastAnim() || HasAmbientAnim()))
            EnsureAnim();

        var on = Big == "ON";
        var nativeRound = DwmChrome.HasNativeRounding(FindForm());

        _dib.Paint(e.Graphics, Width, Height, delegate(Graphics g)
        {
            DrawBackground(g, on, !nativeRound);
            DrawRail(g);
            DrawActiveTab(g, on);
            DrawCaption(g);
        });
    }

    private void DrawActiveTab(Graphics g, bool on)
    {
        if (_tabAnim >= 0.999f || _canvas.Width < 8 || _canvas.Height < 8)
        {
            DrawTabBody(g, on);
            return;
        }

        if (_tabBuffer == null || _tabBuffer.Width != _canvas.Width || _tabBuffer.Height != _canvas.Height)
        {
            if (_tabBuffer != null) { _tabBuffer.Dispose(); _tabBuffer = null; }
            _tabBuffer = new Bitmap(_canvas.Width, _canvas.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        }

        using (var tg = Graphics.FromImage(_tabBuffer))
        {
            tg.Clear(Color.Transparent);
            tg.SmoothingMode = SmoothingMode.AntiAlias;
            tg.PixelOffsetMode = PixelOffsetMode.Default;
            tg.CompositingQuality = CompositingQuality.Default;
            tg.CompositingMode = CompositingMode.SourceOver;
            tg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            tg.TranslateTransform(-_canvas.X, 0f);
            DrawTabBody(tg, on);
        }

        var ease = UiAnim.EaseOutCubic(_tabAnim);
        var alpha = 0.25f + 0.75f * ease;
        var yOff = _tab == 1 ? 0 : (int)Math.Round((1f - ease) * 4f);

        var prevClip = g.Clip;
        g.SetClip(_canvas);
        using (var ia = new System.Drawing.Imaging.ImageAttributes())
        {
            ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = alpha });
            g.DrawImage(_tabBuffer,
                new Rectangle(_canvas.X, yOff, _canvas.Width, _canvas.Height),
                0, 0, _canvas.Width, _canvas.Height, GraphicsUnit.Pixel, ia);
        }
        g.Clip = prevClip;
    }

    private void DrawTabBody(Graphics g, bool on)
    {
        if (_tab == 0) DrawHeroTab(g, on);
        else if (_tab == 1) DrawVaultTab(g);
        else if (_tab == 2) DrawTrapTab(g);
        else if (_tab == 3) DrawInfoTab(g, on);
        else DrawSettingsTab(g);
    }

    private void DrawBackground(Graphics g, bool on, bool roundedBorder)
    {
        var bgTop = ThemePrefs.WindowTint(on);
        var bgBot = ThemePrefs.WindowBottomTint(on);
        _search.OuterBg = bgTop;

        if (_card.Width > 2 && _card.Height > 2)
        {
            using (var grad = new LinearGradientBrush(_card, bgTop, bgBot, LinearGradientMode.Vertical))
                g.FillRectangle(grad, _card);
        }
        else
        {
            using (var b = new SolidBrush(bgTop))
                g.FillRectangle(b, _card);
        }

        // Full-window ambient theme glow for colored themes
        if (ThemePrefs.ThemeIndex > 0 && _card.Width > 20 && _card.Height > 20)
        {
            var ac = ThemePrefs.AccentColor;
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(_card.Width * 0.15f, -_card.Height * 0.35f, _card.Width * 0.95f, _card.Height * 0.95f);
                using (var pgb = new PathGradientBrush(gp))
                {
                    pgb.CenterPoint = new PointF(_card.Width * 0.6f, 0f);
                    pgb.CenterColor = Color.FromArgb(on ? 44 : 28, ac.R, ac.G, ac.B);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(0, ac.R, ac.G, ac.B) };
                    g.FillPath(pgb, gp);
                }
            }
        }

        // Sidebar with subtle frosted depth gradient and crisp glass edge
        var railA1 = Math.Min(110, 44 + ThemePrefs.OpacityPercent / 2);
        var railA2 = Math.Min(85, 28 + ThemePrefs.OpacityPercent / 3);
        if (_rail.Width > 2 && _rail.Height > 2)
        {
            using (var rb = new LinearGradientBrush(_rail, Color.FromArgb(railA1, 0, 0, 0), Color.FromArgb(railA2, 0, 0, 0), LinearGradientMode.Horizontal))
                g.FillRectangle(rb, _rail);
        }
        else
        {
            using (var b = new SolidBrush(Color.FromArgb(railA1, 0, 0, 0)))
                g.FillRectangle(b, _rail);
        }
        using (var pen = new Pen(ThemePrefs.BorderTint(26), 1f))
            g.DrawLine(pen, _rail.Right - 1, 0, _rail.Right - 1, Height);
        using (var hi = new Pen(Color.FromArgb(8, 255, 255, 255), 1f))
            g.DrawLine(hi, _rail.Right, 1, _rail.Right, Math.Max(1, Height - 2));

        // Delicate 1px inner top specular glass highlight along the window top edge
        GlassPaint.DrawTopSpecular(g, _card, NativeMethods.WindowRadius, on ? 26 : 18);

        // Window rim (on Windows 11 native DWM already renders a crisp rounded border via DWMWA_BORDER_COLOR)
        if (roundedBorder)
        {
            var rim = new Rectangle(0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
            using (var pen = new Pen(ThemePrefs.BorderTint(40), 1f))
            using (var rp = UiShapes.RoundedRect(rim, NativeMethods.WindowRadius - 1))
                g.DrawPath(pen, rp);
        }
    }

    private void DrawCaption(Graphics g)
    {
        DrawCaptionButton(g, _rMin, _hot == 1, false);
        DrawCaptionButton(g, _rClose, _hot == 0, true);
    }

    private static void DrawCaptionButton(Graphics g, Rectangle r, bool hot, bool isClose)
    {
        if (hot)
        {
            var bg = isClose ? Color.FromArgb(230, 220, 38, 38) : Color.FromArgb(22, 255, 255, 255);
            using (var p = UiShapes.RoundedRect(r, 8))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, p);
        }
        var ink = hot ? Color.White : CText3;
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;
        using (var pen = new Pen(ink, 1.4f))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            if (isClose)
            {
                var d = 4.2f;
                g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                g.DrawLine(pen, cx + d, cy - d, cx - d, cy + d);
            }
            else
            {
                g.DrawLine(pen, cx - 5f, cy, cx + 5f, cy);
            }
        }
    }

    private void DrawPageTitle(Graphics g, string title, string sub)
    {
        var x = _canvas.X + Pad;
        PaintUtil.DrawText(g, title, _fTitle, new Rectangle(x, TopRowMid - 15, 360, 30),
            CText, StringAlignment.Near, StringAlignment.Center, false);
        if (!string.IsNullOrEmpty(sub))
            PaintUtil.DrawText(g, sub, _fMeta, new Rectangle(x, TopRowMid + 17, _canvas.Width - Pad * 2, 18),
                CText3, StringAlignment.Near, StringAlignment.Center, false);
    }

    // ---- Sidebar ----------------------------------------------------------
    private void DrawRail(Graphics g)
    {
        // Brand mark
        if (_logoRail != null)
        {
            var lx = (RailW - _logoRail.Width) / 2;
            g.DrawImageUnscaled(_logoRail, lx, 18);
        }

        // Hover pill behind non-active rail items
        for (var i = 0; i < 5; i++)
        {
            if (i != _tab && _hot == 20 + i)
            {
                var r = _railBtns[i];
                using (var bp = UiShapes.RoundedRect(r, 12))
                using (var bb = new SolidBrush(Color.FromArgb(12, 255, 255, 255)))
                    g.FillPath(bb, bp);
                using (var bp = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 12))
                using (var pen = new Pen(Color.FromArgb(18, 255, 255, 255), 1f))
                    g.DrawPath(pen, bp);
            }
        }

        // Smoothly sliding active glass pill + left indicator bar
        var activeBtn = _railBtns[_tab];
        if (activeBtn.Height > 0)
        {
            var ry = (int)Math.Round(_railAnimInit ? _railAnimY : activeBtn.Y);
            var pill = new Rectangle(activeBtn.X, ry, activeBtn.Width, activeBtn.Height);
            var ac = ThemePrefs.AccentColor;
            using (var bp = UiShapes.RoundedRect(pill, 12))
            using (var bb = new SolidBrush(ThemePrefs.ThemeIndex == 0 ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(36, ac.R, ac.G, ac.B)))
                g.FillPath(bb, bp);
            GlassPaint.DrawTopSpecular(g, pill, 12, 30);
            using (var bp = UiShapes.RoundedRect(new Rectangle(pill.X, pill.Y, pill.Width - 1, pill.Height - 1), 12))
            using (var pen = new Pen(ThemePrefs.BorderTint(46), 1f))
                g.DrawPath(pen, bp);

            using (var gb = new SolidBrush(Color.FromArgb(40, ac.R, ac.G, ac.B)))
                g.FillRectangle(gb, 2, ry + 13, 3, activeBtn.Height - 26);
            using (var ab = new SolidBrush(ac))
            using (var ap = UiShapes.RoundedRect(new Rectangle(0, ry + 14, 3, activeBtn.Height - 28), 1))
                g.FillPath(ab, ap);
        }

        for (var i = 0; i < 5; i++)
        {
            var r = _railBtns[i];
            var active = _tab == i;
            var hot = _hot == 20 + i;

            var ink = active ? CText : (hot ? Color.FromArgb(220, 220, 226) : CText3);
            var cx = r.X + r.Width / 2f;
            var cy = r.Y + 19f;
            if (i == 0) DrawShieldIcon(g, cx, cy, ink);
            else if (i == 1) DrawMaskIcon(g, cx, cy, ink);
            else if (i == 2) DrawTrapIcon(g, cx, cy, ink);
            else if (i == 3) DrawInfoIcon(g, cx, cy, ink);
            else DrawSettingsIcon(g, cx, cy, ink);

            PaintUtil.DrawText(g, _railLabels[i], _fRail, new Rectangle(r.X - 4, r.Y + 32, r.Width + 8, 14),
                ink, StringAlignment.Center, StringAlignment.Center, false);

            // Status dots
            if (i == 0)
            {
                if (Big == "ON")
                {
                    using (var hb = new SolidBrush(Color.FromArgb(46, 244, 244, 247)))
                        g.FillEllipse(hb, cx + 8f - 5f, cy - 9f - 5f, 10f, 10f);
                }
                Dot(g, cx + 8f, cy - 9f, Big == "ON" ? CGreen : CText3);
            }
            if (i == 2 && (NetworkKilled || TrapEnabled))
                Dot(g, cx + 8f, cy - 9f, NetworkKilled ? CRed : CGreen);
        }
    }

    private void Dot(Graphics g, float x, float y, Color c)
    {
        using (var b = new SolidBrush(c))
            g.FillEllipse(b, x - 3f, y - 3f, 6f, 6f);
    }

    private static Pen IconPen(Color ink)
    {
        var p = new Pen(ink, 1.55f);
        p.StartCap = LineCap.Round;
        p.EndCap = LineCap.Round;
        p.LineJoin = LineJoin.Round;
        return p;
    }

    private static void DrawShieldIcon(Graphics g, float cx, float cy, Color ink)
    {
        using (var p = IconPen(ink))
        using (var path = new GraphicsPath())
        {
            path.AddBezier(cx, cy - 8f, cx + 3f, cy - 6f, cx + 5.5f, cy - 5.6f, cx + 7f, cy - 5.4f);
            path.AddBezier(cx + 7f, cy - 5.4f, cx + 7.2f, cy + 1.5f, cx + 4f, cy + 6f, cx, cy + 8.5f);
            path.AddBezier(cx, cy + 8.5f, cx - 4f, cy + 6f, cx - 7.2f, cy + 1.5f, cx - 7f, cy - 5.4f);
            path.AddBezier(cx - 7f, cy - 5.4f, cx - 5.5f, cy - 5.6f, cx - 3f, cy - 6f, cx, cy - 8f);
            g.DrawPath(p, path);
            g.DrawLine(p, cx - 2.6f, cy + 0.4f, cx - 0.6f, cy + 2.4f);
            g.DrawLine(p, cx - 0.6f, cy + 2.4f, cx + 3.0f, cy - 1.6f);
        }
    }

    // Eye with slash = "hidden on screen"
    private static void DrawMaskIcon(Graphics g, float cx, float cy, Color ink)
    {
        using (var p = IconPen(ink))
        using (var path = new GraphicsPath())
        {
            path.AddBezier(cx - 8.5f, cy, cx - 5f, cy - 6f, cx + 5f, cy - 6f, cx + 8.5f, cy);
            path.AddBezier(cx + 8.5f, cy, cx + 5f, cy + 6f, cx - 5f, cy + 6f, cx - 8.5f, cy);
            g.DrawPath(p, path);
            g.DrawEllipse(p, cx - 2.6f, cy - 2.6f, 5.2f, 5.2f);
            g.DrawLine(p, cx - 7.5f, cy + 7f, cx + 7.5f, cy - 7f);
        }
    }

    private static void DrawTrapIcon(Graphics g, float cx, float cy, Color ink)
    {
        var body = new Rectangle((int)(cx - 6.5f), (int)(cy - 1.5f), 13, 10);
        using (var path = UiShapes.RoundedRect(body, 2))
        using (var p = IconPen(ink))
        {
            g.DrawPath(p, path);
            g.DrawArc(p, cx - 4f, cy - 8f, 8f, 9f, 180f, 180f);
            g.DrawLine(p, cx, cy + 2.2f, cx, cy + 4.8f);
        }
    }

    private static void DrawInfoIcon(Graphics g, float cx, float cy, Color ink)
    {
        using (var p = IconPen(ink))
        {
            g.DrawEllipse(p, cx - 7.5f, cy - 7.5f, 15f, 15f);
            g.DrawLine(p, cx, cy - 0.6f, cx, cy + 3.8f);
        }
        using (var b = new SolidBrush(ink))
            g.FillEllipse(b, cx - 1.05f, cy - 4.6f, 2.1f, 2.1f);
    }

    // Two sliders (lines stop at the knob so nothing opaque is needed on glass)
    private static void DrawSettingsIcon(Graphics g, float cx, float cy, Color ink)
    {
        using (var p = IconPen(ink))
        {
            g.DrawLine(p, cx - 7.5f, cy - 3.5f, cx + 0.5f, cy - 3.5f);
            g.DrawLine(p, cx + 5.5f, cy - 3.5f, cx + 7.5f, cy - 3.5f);
            g.DrawEllipse(p, cx + 0.5f, cy - 6f, 5f, 5f);
            g.DrawLine(p, cx - 7.5f, cy + 3.5f, cx - 5.5f, cy + 3.5f);
            g.DrawLine(p, cx - 0.5f, cy + 3.5f, cx + 7.5f, cy + 3.5f);
            g.DrawEllipse(p, cx - 5.5f, cy + 1f, 5f, 5f);
        }
    }

    // ---- Shared widgets ---------------------------------------------------
    private void FillGroup(Graphics g, Rectangle r, int radius)
    {
        using (var p = UiShapes.RoundedRect(r, radius))
        using (var b = new SolidBrush(ThemePrefs.GroupFill(false)))
            g.FillPath(b, p);
        GlassPaint.DrawTopSpecular(g, r, radius, 26);
        using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), radius))
        using (var pen = new Pen(ThemePrefs.BorderTint(34), 1f))
            g.DrawPath(pen, p);
    }

    private void Divider(Graphics g, int x1, int x2, int y)
    {
        using (var pen = new Pen(CLine, 1f))
            g.DrawLine(pen, x1, y, x2, y);
    }

    private void Badge(Graphics g, Rectangle r, string text, Color fg, Color bg)
    {
        using (var p = UiShapes.RoundedRect(r, r.Height / 2))
        using (var b = new SolidBrush(bg))
            g.FillPath(b, p);
        PaintUtil.DrawText(g, text, _fBadge, r, fg, StringAlignment.Center, StringAlignment.Center, false);
    }

    private static Color WithAlpha(Color c, int a)
    {
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    // =====================================================================
    // Tab 0 — Shield
    // =====================================================================
    private void DrawHeroTab(Graphics g, bool on)
    {
        if (NetworkKilled)
        {
            var banHot = _hot == 36;
            using (var bp = UiShapes.RoundedRect(_rHeroNetBanner, Rad))
            using (var bb = new SolidBrush(banHot ? Color.FromArgb(205, 185, 28, 28) : Color.FromArgb(150, 127, 29, 29)))
                g.FillPath(bb, bp);
            using (var bp = UiShapes.RoundedRect(_rHeroNetBanner, Rad))
            using (var pen = new Pen(WithAlpha(CRed, 110), 1f))
                g.DrawPath(pen, bp);
            PaintUtil.DrawText(g, "Internet was cut by Stealer Guard  —  click to restore", _fNav, _rHeroNetBanner,
                Color.FromArgb(254, 202, 202), StringAlignment.Center, StringAlignment.Center, false);
        }

        else if (HasUnprotected)
        {
            DrawUnprotectedBanner(g);
        }

        var cx = _rHero.X + _rHero.Width / 2f;
        var cy = _rHero.Y + _rHero.Height / 2f;
        var liftY = -2.5f * _heroHover + 1.5f * _heroPress;
        var drawCy = cy + liftY;

        // Gentle breathing monochrome radial halo behind hero logo when ON (or subtle glow on hover)
        if (!Loading && (_heroOnAnim > 0.01f || _heroHover > 0.01f))
        {
            var breath = 0.5f + 0.5f * (float)Math.Sin(_pulsePhase);
            var haloR = UiAnim.Lerp(82f, 94f, breath) * _heroOnAnim + (74f * (1f - _heroOnAnim)) + 7f * _heroHover;
            var centerAlpha = (int)Math.Round(
                Math.Min(62f, UiAnim.Lerp(24f, 42f, breath) * _heroOnAnim + 18f * _heroHover));
            if (haloR > 8f && centerAlpha > 1)
            {
                using (var hp = new GraphicsPath())
                {
                    hp.AddEllipse(cx - haloR, drawCy - haloR, haloR * 2f, haloR * 2f);
                    using (var pgb = new PathGradientBrush(hp))
                    {
                        pgb.CenterPoint = new PointF(cx, drawCy);
                        var cb = new ColorBlend(3);
                        cb.Positions = new float[] { 0f, 0.48f, 1f };
                        var hac = ThemePrefs.AccentColor;
                        cb.Colors = new Color[]
                        {
                            Color.FromArgb(0, hac.R, hac.G, hac.B),
                            Color.FromArgb((int)(centerAlpha * 0.42f), hac.R, hac.G, hac.B),
                            Color.FromArgb(Math.Min(85, centerAlpha + (ThemePrefs.ThemeIndex > 0 ? 18 : 0)), hac.R, hac.G, hac.B),
                        };
                        pgb.InterpolationColors = cb;
                        g.FillPath(pgb, hp);
                    }
                }
            }

            var ringAlpha = (int)Math.Round(
                Math.Min(36f, UiAnim.Lerp(10f, 22f, breath) * _heroOnAnim + 12f * _heroHover));
            if (ringAlpha > 2)
            {
                var ringRad = UiAnim.Lerp(70f, 75f, breath) + 2f * _heroHover - 4f * _heroPress;
                using (var rp = new Pen(Color.FromArgb(ringAlpha, 255, 255, 255), 1f))
                    g.DrawEllipse(rp, cx - ringRad, drawCy - ringRad, ringRad * 2f, ringRad * 2f);
            }
        }

        if (Loading)
        {
            var ringR = new RectangleF(cx - 76f, cy - 76f, 152f, 152f);
            using (var track = new Pen(Color.FromArgb(16, 255, 255, 255), 2f))
                g.DrawEllipse(track, ringR);
            using (var arc = new Pen(CText, 2f))
            {
                arc.StartCap = LineCap.Round;
                arc.EndCap = LineCap.Round;
                g.DrawArc(arc, ringR, _spinAng * 3.5f, 80f);
            }
        }

        // Logo with smooth hover lift/scale, smooth press scale, and smooth on/off brightness
        var diam = 132f + 4f * _heroHover - 10f * _heroPress;
        var circleRect = new RectangleF(cx - diam / 2f, drawCy - diam / 2f, diam, diam);
        var logoAlpha = UiAnim.Lerp(0.30f, 1.0f, Math.Max(_heroOnAnim, _heroHover * 0.85f));
        var isRestingSize = Math.Abs(diam - 132f) < 0.15f && Math.Abs(liftY) < 0.15f;
        if (isRestingSize && logoAlpha >= 0.99f && _logoHeroOn != null)
        {
            g.DrawImageUnscaled(_logoHeroOn, (int)Math.Round(circleRect.X), (int)Math.Round(circleRect.Y));
        }
        else if (isRestingSize && logoAlpha <= 0.31f && _logoHeroOff != null)
        {
            g.DrawImageUnscaled(_logoHeroOff, (int)Math.Round(circleRect.X), (int)Math.Round(circleRect.Y));
        }
        else if (_logoHeroOn != null)
        {
            var prevInterp = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (logoAlpha >= 0.99f)
            {
                g.DrawImage(_logoHeroOn, circleRect);
            }
            else
            {
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = logoAlpha });
                    var dst = new Rectangle(
                        (int)Math.Round(circleRect.X), (int)Math.Round(circleRect.Y),
                        (int)Math.Round(circleRect.Width), (int)Math.Round(circleRect.Height));
                    g.DrawImage(_logoHeroOn, dst, 0, 0, _logoHeroOn.Width, _logoHeroOn.Height, GraphicsUnit.Pixel, ia);
                }
            }
            g.InterpolationMode = prevInterp;
        }

        // Status text
        var title = Loading ? (LoadText ?? I18n.T("shield.connecting")) : (on ? (HasUnprotected ? I18n.T("shield.partly") : I18n.T("shield.protected")) : I18n.T("shield.is_off"));
        PaintUtil.DrawText(g, title, _fHeroStatus,
            new Rectangle(_canvas.X, _rHero.Bottom + 14, _canvas.Width, 30),
            CText, StringAlignment.Center, StringAlignment.Center, false);

        string sub;
        if (Loading) sub = I18n.T("shield.one_moment");
        else if (!string.IsNullOrEmpty(Foot)) sub = Foot;
        else if (on && HasUnprotected) sub = JoinLabels(_unprotLabels) + I18n.T("shield.not_masked_until");
        else if (on) sub = I18n.T("shield.hiding_desc");
        else sub = I18n.T("shield.click_logo");
        PaintUtil.DrawText(g, sub, _fMeta,
            new Rectangle(_canvas.X + 24, _rHero.Bottom + 44, _canvas.Width - 48, 18),
            CText2, StringAlignment.Center, StringAlignment.Center, false);

        // Connected app chips
        if (!Loading && on) DrawAppChips(g, _rHero.Bottom + 72);

        // Summary tiles
        var trapVal = NetworkKilled ? I18n.T("shield.internet_cut") : (TrapEnabled ? I18n.T("shield.armed") : I18n.T("shield.off_short"));
        var trapCol = NetworkKilled ? CRed : (TrapEnabled ? CGreen : CText2);
        DrawTile(g, _tiles[0], 0, I18n.T("shield.hidden_items"), Count ?? "0", CText, _hot == 3);
        DrawTile(g, _tiles[1], 1, I18n.T("shield.stealer_guard"), trapVal, trapCol, _hot == 41);
        DrawTile(g, _tiles[2], 2, I18n.T("shield.stream_proof"), StreamProof ? I18n.T("shield.on_short") : I18n.T("shield.off_short"), StreamProof ? CGreen : CText2, _hot == 42);
    }

    private static string JoinLabels(string[] labels)
    {
        if (labels.Length == 1) return labels[0];
        if (labels.Length == 2) return labels[0] + I18n.T("shield.and") + labels[1];
        return string.Join(", ", labels, 0, labels.Length - 1) + I18n.T("shield.and") + labels[labels.Length - 1];
    }

    private void DrawUnprotectedBanner(Graphics g)
    {
        var r = _rHeroNetBanner;
        var hot = _hot == 37;
        using (var bp = UiShapes.RoundedRect(r, Rad))
        using (var bb = new SolidBrush(hot ? CGroupHot : CGroup))
            g.FillPath(bb, bp);
        GlassPaint.DrawTopSpecular(g, r, Rad, hot ? 30 : 22);
        using (var bp = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), Rad))
        using (var pen = new Pen(Color.FromArgb(hot ? 90 : 60, 255, 255, 255), 1f))
            g.DrawPath(pen, bp);

        // warning triangle
        var ix = r.X + 20f;
        var iy = r.Y + r.Height / 2f;
        using (var p = IconPen(CText))
        {
            g.DrawPolygon(p, new[] { new PointF(ix, iy - 6.5f), new PointF(ix + 7f, iy + 5.5f), new PointF(ix - 7f, iy + 5.5f) });
            g.DrawLine(p, ix, iy - 2.2f, ix, iy + 1.2f);
        }
        using (var b = new SolidBrush(CText))
            g.FillEllipse(b, ix - 0.9f, iy + 2.6f, 1.8f, 1.8f);

        var btn = new Rectangle(r.Right - 6 - 136, r.Y + 5, 136, r.Height - 10);
        var verb = _unprotLabels.Length == 1 ? I18n.T("shield.open_unprot_sg") : I18n.T("shield.open_unprot_pl");
        PaintUtil.DrawText(g, JoinLabels(_unprotLabels) + verb, _fNav,
            new Rectangle(r.X + 36, r.Y, btn.X - r.X - 44, r.Height),
            CText, StringAlignment.Near, StringAlignment.Center, false);

        using (var p = UiShapes.RoundedRect(btn, 8))
        using (var b = new SolidBrush(hot ? Color.White : Color.FromArgb(240, 240, 240, 244)))
            g.FillPath(b, p);
        PaintUtil.DrawText(g, I18n.T("shield.reopen_protected"), _fNav, btn, Color.FromArgb(12, 12, 15),
            StringAlignment.Center, StringAlignment.Center, false);
    }

    private void DrawAppChips(Graphics g, int y)
    {
        var apps = _connected;
        if (apps.Length == 0)
        {
            PaintUtil.DrawText(g, I18n.T("shield.waiting"), _fMeta,
                new Rectangle(_canvas.X, y, _canvas.Width, 26), CText3,
                StringAlignment.Center, StringAlignment.Center, false);
            return;
        }
        var widths = new int[apps.Length];
        var total = 0;
        for (var i = 0; i < apps.Length; i++)
        {
            var w = (int)Math.Ceiling(g.MeasureString(apps[i], _fNav).Width) + 34;
            widths[i] = w;
            total += w + (i > 0 ? 8 : 0);
        }
        var x = _canvas.X + (_canvas.Width - total) / 2;
        for (var i = 0; i < apps.Length; i++)
        {
            var r = new Rectangle(x, y, widths[i], 26);
            using (var p = UiShapes.RoundedRect(r, 13))
            using (var b = new SolidBrush(CGroup))
                g.FillPath(b, p);
            GlassPaint.DrawTopSpecular(g, r, 13, 20);
            using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 13))
            using (var pen = new Pen(CEdge, 1f))
                g.DrawPath(pen, p);
            using (var db = new SolidBrush(CGreen))
                g.FillEllipse(db, r.X + 12, r.Y + 10, 6, 6);
            PaintUtil.DrawText(g, apps[i], _fNav, new Rectangle(r.X + 24, r.Y, r.Width - 30, r.Height),
                CText, StringAlignment.Near, StringAlignment.Center, false);
            x += widths[i] + 8;
        }
    }

    private void DrawTile(Graphics g, Rectangle r, int icon, string label, string value, Color valueColor, bool hot)
    {
        using (var p = UiShapes.RoundedRect(r, Rad))
        using (var b = new SolidBrush(hot ? CGroupHot : CGroup))
            g.FillPath(b, p);
        GlassPaint.DrawTopSpecular(g, r, Rad, hot ? 34 : 24);
        using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), Rad))
        using (var pen = new Pen(hot ? Color.FromArgb(52, 255, 255, 255) : CEdge, 1f))
            g.DrawPath(pen, p);

        var icx = r.X + Inset + 15f;
        var icy = r.Y + r.Height / 2f;
        using (var ib = new SolidBrush(Color.FromArgb(hot ? 22 : 14, 255, 255, 255)))
            g.FillEllipse(ib, icx - 15f, icy - 15f, 30f, 30f);
        using (var ip = new Pen(Color.FromArgb(hot ? 34 : 18, 255, 255, 255), 1f))
            g.DrawEllipse(ip, icx - 15f, icy - 15f, 30f, 30f);
        var ink = hot ? CText : CText2;
        if (icon == 0) DrawMaskIcon(g, icx, icy, ink);
        else if (icon == 1) DrawTrapIcon(g, icx, icy, ink);
        else DrawShieldIcon(g, icx, icy, ink);

        PaintUtil.DrawText(g, label, _fMeta, new Rectangle(r.X + Inset + 44, r.Y + r.Height / 2 - 20, r.Width - Inset - 44 - 30, 18),
            CText3, StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, value, _fStat, new Rectangle(r.X + Inset + 44, r.Y + r.Height / 2 - 2, r.Width - Inset - 44 - 30, 24),
            valueColor, StringAlignment.Near, StringAlignment.Center, false);

        // chevron
        var chx = r.Right - Inset - 1.5f + (hot ? 1.5f : 0f);
        var chy = r.Y + r.Height / 2f;
        using (var cp = IconPen(hot ? CText : CText3))
        {
            g.DrawLine(cp, chx - 2.5f, chy - 4f, chx + 1.5f, chy);
            g.DrawLine(cp, chx + 1.5f, chy, chx - 2.5f, chy + 4f);
        }
    }

    // =====================================================================
    // Tab 1 — Masks
    // =====================================================================
    private void DrawVaultTab(Graphics g)
    {
        var pageTitle = I18n.T("masks.title");
        DrawPageTitle(g, pageTitle, null);
        var tw = (int)Math.Ceiling(g.MeasureString(pageTitle, _fTitle, 1000, StringFormat.GenericTypographic).Width);
        var cntW = Math.Max(22, (int)Math.Ceiling(g.MeasureString(Count ?? "0", _fBadge, 200, StringFormat.GenericTypographic).Width) + 14);
        Badge(g, new Rectangle(_canvas.X + Pad + tw + 10, TopRowMid - 9, cntW, 18), Count ?? "0", CText, Color.FromArgb(28, 255, 255, 255));

        for (var i = 0; i < _nav.Length; i++)
        {
            var r = _nav[i];
            var hot = _hot == 10 + i;
            using (var p = UiShapes.RoundedRect(r, Rad))
            using (var b = new SolidBrush(hot ? CText : CGroup))
                g.FillPath(b, p);
            if (!hot)
            {
                GlassPaint.DrawTopSpecular(g, r, Rad, 22);
                using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), Rad))
                using (var pen = new Pen(CEdge, 1f))
                    g.DrawPath(pen, p);
            }
            var ink = hot ? Color.FromArgb(12, 12, 15) : CText;
            // Centre "+ label" as one group so every button has equal side padding
            var lw = g.MeasureString(_navLabels[i], _fNav, 500, StringFormat.GenericTypographic).Width;
            var groupW = 9f + 7f + lw;
            var gx = r.X + (r.Width - groupW) / 2f;
            using (var pp = IconPen(ink))
            {
                var px = gx + 4.5f;
                var py = r.Y + r.Height / 2f;
                g.DrawLine(pp, px - 4.5f, py, px + 4.5f, py);
                g.DrawLine(pp, px, py - 4.5f, px, py + 4.5f);
            }
            PaintUtil.DrawText(g, _navLabels[i], _fNav,
                new Rectangle((int)Math.Round(gx + 16f), r.Y, (int)Math.Ceiling(lw) + 4, r.Height),
                ink, StringAlignment.Near, StringAlignment.Center, false);
        }

        DrawList(g);

        var foot = !string.IsNullOrEmpty(Foot) ? Foot : I18n.T("masks.footer");
        PaintUtil.DrawText(g, foot, _fMeta, _rFoot, CText3,
            StringAlignment.Near, StringAlignment.Center, false);
    }

    private Rectangle RowRect(int index)
    {
        var vis = index - _scrollIdx;
        return new Rectangle(_rList.X + 1, _rList.Y + 1 + vis * Row, _rList.Width - 2, Row);
    }

    private void DrawList(Graphics g)
    {
        if (_rows.Count == 0)
        {
            FillGroup(g, _rList, Rad);
            var mid = _rList.Y + _rList.Height / 2;
            using (var ib = new SolidBrush(Color.FromArgb(14, 255, 255, 255)))
                g.FillEllipse(ib, _rList.X + _rList.Width / 2f - 22f, mid - 54f, 44f, 44f);
            DrawMaskIcon(g, _rList.X + _rList.Width / 2f, mid - 32f, CText2);
            PaintUtil.DrawText(g, I18n.T("masks.empty_title"), _fToggle,
                new Rectangle(_rList.X, mid + 0, _rList.Width, 22), CText,
                StringAlignment.Center, StringAlignment.Center, false);
            PaintUtil.DrawText(g, I18n.T("masks.empty_sub"), _fMeta,
                new Rectangle(_rList.X + 20, mid + 22, _rList.Width - 40, 20), CText3,
                StringAlignment.Center, StringAlignment.Center, false);
            return;
        }

        var cap = VisibleCapacity;
        var end = Math.Min(_rows.Count, _scrollIdx + cap);
        var used = new Rectangle(_rList.X, _rList.Y, _rList.Width, (end - _scrollIdx) * Row + 2);
        FillGroup(g, used, Rad);

        var prevClip = g.Clip;
        using (var clip = UiShapes.RoundedRect(used, Rad))
        {
            g.SetClip(clip);
            for (var i = _scrollIdx; i < end; i++)
            {
                var rc = RowRect(i);
                var hot = i == _listHover;
                if (hot)
                {
                    using (var b = new SolidBrush(Color.FromArgb(14, 255, 255, 255)))
                        g.FillRectangle(b, rc);
                }
                if (i > _scrollIdx) Divider(g, _rList.X + Inset + 32 + 14, _rList.Right - Inset, rc.Y);

                var row = _rows[i];
                var type = string.IsNullOrEmpty(row.Type) ? "custom" : row.Type.ToLowerInvariant();

                var icx = _rList.X + Inset + 16f;
                var icy = rc.Y + rc.Height / 2f;
                using (var ib = new SolidBrush(Color.FromArgb(hot ? 22 : 16, 255, 255, 255)))
                    g.FillEllipse(ib, icx - 16f, icy - 16f, 32f, 32f);
                using (var ip = new Pen(Color.FromArgb(hot ? 32 : 16, 255, 255, 255), 1f))
                    g.DrawEllipse(ip, icx - 16f, icy - 16f, 32f, 32f);
                DrawTypeGlyph(g, type, icx, icy, hot ? CText : CText2);

                var revealed = _revealed.Contains(row.Real);
                var textX = _rList.X + Inset + 32 + 14;
                var textW = _rList.Right - 56 - textX;
                PaintUtil.DrawText(g, row.Fake, _fList, new Rectangle(textX, rc.Y + 8, textW, 20),
                    CText, StringAlignment.Near, StringAlignment.Center, false);
                var typeLabel = type == "email" ? I18n.T("masks.email") : (type == "phone" ? I18n.T("masks.phone") : I18n.T("masks.custom"));
                var second = revealed ? (I18n.T("masks.real_prefix") + row.Real) : (typeLabel + I18n.T("masks.shown_stream"));
                PaintUtil.DrawText(g, second, _fMeta, new Rectangle(textX, rc.Y + 27, textW, 17),
                    revealed ? CAmber : CText3, StringAlignment.Near, StringAlignment.Center, false);

                if (hot || _listSel == i)
                {
                    var xBox = new Rectangle(_rList.Right - Inset + 7 - 30, rc.Y + (rc.Height - 30) / 2, 30, 30);
                    var xHot = hot && _listHoverRemove;
                    if (xHot)
                    {
                        using (var xp = UiShapes.RoundedRect(xBox, 8))
                        using (var xb = new SolidBrush(Color.FromArgb(40, 248, 113, 113)))
                            g.FillPath(xb, xp);
                    }
                    DrawTrashIcon(g, xBox.X + xBox.Width / 2f, xBox.Y + xBox.Height / 2f, xHot ? CRed : CText3);
                }
            }
        }
        g.Clip = prevClip;

        // Scroll hint
        if (_rows.Count > cap)
        {
            var trackH = _rList.Height - 20;
            var thumbH = Math.Max(24, trackH * cap / _rows.Count);
            var maxScroll = Math.Max(1, _rows.Count - cap);
            var ty = _rList.Y + 10 + (trackH - thumbH) * _scrollIdx / maxScroll;
            using (var p = UiShapes.RoundedRect(new Rectangle(_rList.Right + 6, ty, 3, thumbH), 1))
            using (var b = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
                g.FillPath(b, p);
        }
    }

    private static void DrawTypeGlyph(Graphics g, string type, float cx, float cy, Color ink)
    {
        using (var p = IconPen(ink))
        {
            if (type == "email")
            {
                var r = new Rectangle((int)(cx - 7f), (int)(cy - 5f), 14, 10);
                using (var path = UiShapes.RoundedRect(r, 2)) g.DrawPath(p, path);
                g.DrawLine(p, cx - 6f, cy - 3.5f, cx, cy + 0.8f);
                g.DrawLine(p, cx, cy + 0.8f, cx + 6f, cy - 3.5f);
            }
            else if (type == "phone")
            {
                var r = new Rectangle((int)(cx - 4.5f), (int)(cy - 7.5f), 9, 15);
                using (var path = UiShapes.RoundedRect(r, 2)) g.DrawPath(p, path);
                g.DrawLine(p, cx - 1.2f, cy + 4.6f, cx + 1.2f, cy + 4.6f);
            }
            else
            {
                g.DrawLine(p, cx - 6f, cy - 5f, cx + 6f, cy - 5f);
                g.DrawLine(p, cx, cy - 5f, cx, cy + 6f);
            }
        }
    }

    private static void DrawTrashIcon(Graphics g, float cx, float cy, Color ink)
    {
        using (var p = IconPen(ink))
        {
            g.DrawLine(p, cx - 5.5f, cy - 4f, cx + 5.5f, cy - 4f);
            g.DrawLine(p, cx - 2f, cy - 6f, cx + 2f, cy - 6f);
            g.DrawLine(p, cx - 4.2f, cy - 4f, cx - 3.4f, cy + 6f);
            g.DrawLine(p, cx - 3.4f, cy + 6f, cx + 3.4f, cy + 6f);
            g.DrawLine(p, cx + 3.4f, cy + 6f, cx + 4.2f, cy - 4f);
        }
    }

    // =====================================================================
    // Tab 2 — Stealer Guard
    // =====================================================================
    private void DrawTrapTab(Graphics g)
    {
        DrawPageTitle(g, I18n.T("guard.title"), I18n.T("guard.subtitle"));

        var isArming = TrapEnabled && TrapArmedCount == 0 &&
            (TrapStatus ?? "").StartsWith("Arming", StringComparison.OrdinalIgnoreCase);
        var badgeText = NetworkKilled
            ? I18n.T("shield.internet_cut")
            : (isArming ? "…" : (TrapEnabled ? (I18n.T("guard.armed_badge") + TrapArmedCount + I18n.T("guard.decoys_suffix")) : I18n.T("shield.off_short").ToUpperInvariant()));
        var bw = (int)Math.Ceiling(g.MeasureString(badgeText, _fBadge).Width) + 26;
        var badgeRect = new Rectangle(_rMin.X - 12 - bw, TopRowMid - 11, bw, 22);
        var fg = NetworkKilled ? Color.FromArgb(254, 202, 202) : (TrapEnabled ? CGreen : CText2);
        var bg = NetworkKilled ? Color.FromArgb(70, 239, 68, 68) : (TrapEnabled ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(20, 255, 255, 255));
        Badge(g, badgeRect, badgeText, fg, bg);

        FillGroup(g, _rTrapGroup, Rad);
        var prevTrapClip = g.Clip;
        using (var clip = UiShapes.RoundedRect(new Rectangle(_rTrapGroup.X + 1, _rTrapGroup.Y + 1, Math.Max(2, _rTrapGroup.Width - 2), Math.Max(2, _rTrapGroup.Height - 2)), Rad - 1))
        {
            g.SetClip(clip);
            DrawSettingRow(g, _rTrapRow1, _rTrapSw1,
                I18n.T("guard.decoys_title"),
                I18n.T("guard.decoys_desc"),
                _swTrap, _hot == 30);
            Divider(g, _rTrapGroup.X + Inset, _rTrapGroup.Right - Inset, _rTrapRow1.Bottom);
            DrawSettingRow(g, _rTrapRow2, _rTrapSw2,
                I18n.T("guard.kill_title"),
                GuardActive
                    ? I18n.T("guard.kill_desc")
                    : (GuardOutdated ? I18n.T("guard.admin_outdated") : I18n.T("guard.admin_needs")),
                _swKill, _hot == 31);
            Divider(g, _rTrapGroup.X + Inset, _rTrapGroup.Right - Inset, _rTrapRow2.Bottom);
            DrawSettingRow(g, _rTrapRow3, _rTrapSw3,
                I18n.T("guard.strict_title"),
                StrictMode
                    ? I18n.T("guard.strict_on_desc")
                    : I18n.T("guard.strict_off_desc"),
                _swStrict, _hot == 32);
        }
        g.Clip = prevTrapClip;

        if (!GuardActive)
        {
            DrawButton(g, _rTrapBtnGuard, GuardOutdated ? I18n.T("guard.update_btn") : I18n.T("guard.setup_btn"), true, _hot == 33);
        }
        else
        {
            using (var gp = UiShapes.RoundedRect(_rTrapBtnGuard, Rad))
            using (var gb = new SolidBrush(Color.FromArgb(18, 255, 255, 255)))
                g.FillPath(gb, gp);
            GlassPaint.DrawTopSpecular(g, _rTrapBtnGuard, Rad, 20);
            using (var gp = UiShapes.RoundedRect(new Rectangle(_rTrapBtnGuard.X, _rTrapBtnGuard.Y, _rTrapBtnGuard.Width - 1, _rTrapBtnGuard.Height - 1), Rad))
            using (var gpen = new Pen(CEdge, 1f))
                g.DrawPath(gpen, gp);
            using (var cp = IconPen(CGreen))
            {
                var x = _rTrapBtnGuard.X + Inset + 2f;
                var y = _rTrapBtnGuard.Y + _rTrapBtnGuard.Height / 2f;
                g.DrawLine(cp, x - 4f, y, x - 1f, y + 3f);
                g.DrawLine(cp, x - 1f, y + 3f, x + 4.5f, y - 3.5f);
            }
            PaintUtil.DrawText(g, I18n.T("guard.admin_ready"), _fNav,
                new Rectangle(_rTrapBtnGuard.X + Inset + 14, _rTrapBtnGuard.Y, _rTrapBtnGuard.Width - Inset - 18, _rTrapBtnGuard.Height),
                CGreen, StringAlignment.Near, StringAlignment.Center, false);
        }

        DrawButton(g, _rTrapBtnTest, I18n.T("guard.test_btn"), false, _hot == 34);
        DrawButton(g, _rTrapBtnRestore, I18n.T("shield.restore_internet"), NetworkKilled, _hot == 35);

        PaintUtil.DrawText(g, TrapStatus ?? "", _fMeta, _rTrapFoot,
            NetworkKilled ? CRed : CText3,
            StringAlignment.Near, StringAlignment.Center, false);
    }

    private void DrawButton(Graphics g, Rectangle r, string text, bool primary, bool hot)
    {
        using (var p = UiShapes.RoundedRect(r, Rad))
        {
            var bg = primary
                ? (hot ? Color.White : Color.FromArgb(240, 240, 240, 244))
                : (hot ? CGroupHot : CGroup);
            using (var b = new SolidBrush(bg)) g.FillPath(b, p);
        }
        if (!primary)
        {
            GlassPaint.DrawTopSpecular(g, r, Rad, hot ? 32 : 22);
            using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), Rad))
            using (var pen = new Pen(hot ? Color.FromArgb(54, 255, 255, 255) : CEdge, 1f))
                g.DrawPath(pen, p);
        }
        PaintUtil.DrawText(g, text, _fNav, r,
            primary ? Color.FromArgb(12, 12, 15) : CText,
            StringAlignment.Center, StringAlignment.Center, false);
    }

    public void RefreshLocale()
    {
        _railLabels = new[]
        {
            I18n.T("nav.shield"),
            I18n.T("nav.masks"),
            I18n.T("nav.guard"),
            I18n.T("nav.about"),
            I18n.T("nav.settings"),
        };
        _navLabels = new[]
        {
            I18n.T("masks.email"),
            I18n.T("masks.phone"),
            I18n.T("masks.custom"),
            I18n.T("masks.bulk"),
        };
        if (_search != null)
        {
            _search.Ghost = I18n.T("masks.placeholder");
            _search.Invalidate();
        }
        if (Width >= 200 && Height >= 200)
        {
            LayoutRects();
            if (_search != null && _search.Bounds != _rBar) _search.Bounds = _rBar;
        }
        Invalidate();
    }

    // =====================================================================
    // Tab 4 — Settings
    // =====================================================================
    private void DrawSettingsTab(Graphics g)
    {
        DrawPageTitle(g, I18n.T("settings.title"), null);
        FillGroup(g, _rSettingsGroup, Rad);
        var prevClip = g.Clip;
        using (var clip = UiShapes.RoundedRect(new Rectangle(_rSettingsGroup.X + 1, _rSettingsGroup.Y + 1, Math.Max(2, _rSettingsGroup.Width - 2), Math.Max(2, _rSettingsGroup.Height - 2)), Rad - 1))
        {
            g.SetClip(clip);
            DrawSettingRow(g, _rStart, _rStartSw, I18n.T("settings.startup_title"),
                I18n.T("settings.startup_desc"), _swStart, _hot == 4);
            Divider(g, _rSettingsGroup.X + Inset, _rSettingsGroup.Right - Inset, _rStart.Bottom);
            DrawSettingRow(g, _rProof, _rProofSw, I18n.T("settings.proof_title"),
                I18n.T("settings.proof_desc"), _swProof, _hot == 9);
            Divider(g, _rSettingsGroup.X + Inset, _rSettingsGroup.Right - Inset, _rProof.Bottom);
            DrawSettingRow(g, _rMaskIps, _rMaskIpsSw, I18n.T("settings.mask_ips_title"),
                I18n.T("settings.mask_ips_desc"), _swMaskIps, _hot == 55);
            Divider(g, _rSettingsGroup.X + Inset, _rSettingsGroup.Right - Inset, _rMaskIps.Bottom);
            DrawWhitelistRow(g);
        }
        g.Clip = prevClip;

        FillGroup(g, _rAppearGroup, Rad);
        var prevClip2 = g.Clip;
        using (var clip2 = UiShapes.RoundedRect(new Rectangle(_rAppearGroup.X + 1, _rAppearGroup.Y + 1, Math.Max(2, _rAppearGroup.Width - 2), Math.Max(2, _rAppearGroup.Height - 2)), Rad - 1))
        {
            g.SetClip(clip2);
            DrawThemeRow(g);
            Divider(g, _rAppearGroup.X + Inset, _rAppearGroup.Right - Inset, _rTheme.Bottom);
            DrawOpacityRow(g);
            Divider(g, _rAppearGroup.X + Inset, _rAppearGroup.Right - Inset, _rOpacity.Bottom);
            DrawLanguageRow(g);
        }
        g.Clip = prevClip2;
    }

    private void DrawThemeRow(Graphics g)
    {
        var tx = _rTheme.X + Inset;
        var tw = _rTheme.Width - Inset * 2;
        var cur = ThemePrefs.ThemeIndex;
        var title = I18n.T("settings.theme_title") + "  ·  " + ThemePrefs.Current.Name;
        PaintUtil.DrawText(g, title, _fToggle, new Rectangle(tx, _rTheme.Y + 8, tw, 18),
            CText, StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("settings.theme_desc"), _fMeta, new Rectangle(tx, _rTheme.Y + 24, tw, 15),
            CText3, StringAlignment.Near, StringAlignment.Center, false);

        for (var i = 0; i < 8; i++)
        {
            var r = _rThemeBtns[i];
            var active = i == cur;
            var hot = _hot == 60 + i;
            var def = ThemePrefs.Themes[i];

            // Sleek tinted glass pill card
            var cardBg = active
                ? Color.FromArgb(72, def.Swatch.R, def.Swatch.G, def.Swatch.B)
                : (hot ? Color.FromArgb(42, def.Swatch.R, def.Swatch.G, def.Swatch.B) : Color.FromArgb(24, def.GroupRgb.R, def.GroupRgb.G, def.GroupRgb.B));
            using (var p = UiShapes.RoundedRect(r, 8))
            using (var b = new SolidBrush(cardBg))
                g.FillPath(b, p);

            if (active || hot)
                GlassPaint.DrawTopSpecular(g, r, 8, active ? 44 : 26);

            var borderCol = active
                ? Color.FromArgb(220, def.Accent.R, def.Accent.G, def.Accent.B)
                : (hot ? Color.FromArgb(120, def.Accent.R, def.Accent.G, def.Accent.B) : Color.FromArgb(30, 255, 255, 255));
            using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 8))
            using (var pen = new Pen(borderCol, active ? 1.4f : 1f))
                g.DrawPath(pen, p);

            // Mini dual-tone gradient orb on left
            var orb = new Rectangle(r.X + 9, r.Y + (r.Height - 12) / 2, 12, 12);
            using (var ob = new LinearGradientBrush(orb, def.Accent, def.BgRgb, LinearGradientMode.ForwardDiagonal))
                g.FillEllipse(ob, orb);
            using (var op = new Pen(Color.FromArgb(active ? 200 : 90, 255, 255, 255), 1f))
                g.DrawEllipse(op, orb);

            PaintUtil.DrawText(g, def.Name, _fNav,
                new Rectangle(orb.Right + 7, r.Y, r.Right - orb.Right - 11, r.Height),
                active ? Color.White : (hot ? CText : CText2),
                StringAlignment.Near, StringAlignment.Center, false);
        }
    }

    private void DrawOpacityRow(Graphics g)
    {
        var tx = _rOpacity.X + Inset;
        var tw = Math.Max(80, _rOpacityTrack.X - tx - 16);
        PaintUtil.DrawText(g, I18n.T("settings.opacity_title"), _fToggle, new Rectangle(tx, _rOpacity.Y + 8, tw, 19),
            CText, StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("settings.opacity_desc"), _fMeta, new Rectangle(tx, _rOpacity.Y + 28, tw, 17),
            CText3, StringAlignment.Near, StringAlignment.Center, false);

        var pct = ThemePrefs.OpacityPercent;
        var frac = (pct - 15f) / 85f;
        var barH = 6;
        var barY = _rOpacityTrack.Y + (_rOpacityTrack.Height - barH) / 2;
        var trackRect = new Rectangle(_rOpacityTrack.X, barY, _rOpacityTrack.Width, barH);
        using (var tp = UiShapes.RoundedRect(trackRect, 3))
        using (var tb = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
            g.FillPath(tb, tp);

        var fillW = Math.Max(6, (int)Math.Round(frac * _rOpacityTrack.Width));
        var fillRect = new Rectangle(_rOpacityTrack.X, barY, fillW, barH);
        using (var fp = UiShapes.RoundedRect(fillRect, 3))
        using (var fb = new SolidBrush(ThemePrefs.AccentColor))
            g.FillPath(fb, fp);

        var kx = _rOpacityTrack.X + (int)Math.Round(frac * _rOpacityTrack.Width);
        var ky = _rOpacityTrack.Y + _rOpacityTrack.Height / 2;
        var kd = (_hot == 70 || _opacityDragging) ? 16 : 14;
        using (var kb = new SolidBrush(Color.White))
            g.FillEllipse(kb, kx - kd / 2, ky - kd / 2, kd, kd);

        PaintUtil.DrawText(g, pct + "%", _fNav,
            new Rectangle(_rOpacityTrack.Right + 8, _rOpacity.Y, 38, _rOpacity.Height),
            CText2, StringAlignment.Far, StringAlignment.Center, false);
    }

    private void DrawWhitelistRow(Graphics g)
    {
        var hot = _hot == 56;
        if (hot)
        {
            using (var b = new SolidBrush(Color.FromArgb(12, 255, 255, 255)))
                g.FillRectangle(b, _rWhitelist);
        }
        var tx = _rWhitelist.X + Inset;
        var tw = Math.Max(80, _rWhitelistBtn.X - tx - 16);
        var wlCount = UserWhitelist.Count;
        var title = I18n.T("settings.wl_title") + (wlCount > 0 ? (" (" + wlCount + ")") : "");
        PaintUtil.DrawText(g, title, _fToggle, new Rectangle(tx, _rWhitelist.Y + 7, tw, 19),
            CText, StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("settings.wl_desc"), _fMeta, new Rectangle(tx, _rWhitelist.Y + 27, tw, 17),
            CText3, StringAlignment.Near, StringAlignment.Center, false);
        DrawButton(g, _rWhitelistBtn, I18n.T("settings.wl_manage"), false, hot);
    }

    private void DrawLanguageRow(Graphics g)
    {
        var tx = _rLang.X + Inset;
        var tw = Math.Max(80, _rLangBtns[0].X - tx - 16);
        PaintUtil.DrawText(g, I18n.T("settings.lang_title"), _fToggle, new Rectangle(tx, _rLang.Y + 9, tw, 19),
            CText, StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("settings.lang_desc"), _fMeta, new Rectangle(tx, _rLang.Y + 29, tw, 17),
            CText3, StringAlignment.Near, StringAlignment.Center, false);

        var cur = I18n.CurrentIndex;
        for (var i = 0; i < 4; i++)
        {
            var r = _rLangBtns[i];
            var active = i == cur;
            var hot = _hot == 50 + i;
            var bg = active
                ? (hot ? Color.White : Color.FromArgb(240, 240, 240, 244))
                : (hot ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(20, 255, 255, 255));
            using (var p = UiShapes.RoundedRect(r, 8))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, p);
            if (!active)
            {
                using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 8))
                using (var pen = new Pen(hot ? Color.FromArgb(64, 255, 255, 255) : CEdge, 1f))
                    g.DrawPath(pen, p);
            }
            var fg = active ? Color.FromArgb(12, 12, 15) : (hot ? CText : CText2);
            PaintUtil.DrawText(g, I18n.NativeNames[i], _fNav, r, fg,
                StringAlignment.Center, StringAlignment.Center, false);
        }
    }

    private void DrawSettingRow(Graphics g, Rectangle row, Rectangle sw, string title, string desc, float swPos, bool hot)
    {
        if (hot)
        {
            using (var b = new SolidBrush(Color.FromArgb(12, 255, 255, 255)))
                g.FillRectangle(b, row);
        }
        var tx = row.X + Inset;
        var tw = sw.X - tx - 16;
        var topY = Math.Max(6, (row.Height - 38) / 2);
        PaintUtil.DrawText(g, title, _fToggle, new Rectangle(tx, row.Y + topY, tw, 19),
            CText, StringAlignment.Near, StringAlignment.Center, false);
        PaintUtil.DrawText(g, desc, _fMeta, new Rectangle(tx, row.Y + topY + 20, tw, 17),
            CText3, StringAlignment.Near, StringAlignment.Center, false);
        DrawSwitch(g, sw, swPos, hot);
    }

    private static void DrawSwitch(Graphics g, Rectangle r, float pos, bool hot)
    {
        pos = UiAnim.Clamp01(pos);
        var trackOff = hot ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(46, 255, 255, 255);
        var ac = ThemePrefs.AccentColor;
        var trackOn = hot ? Color.FromArgb(255, Math.Min(255, ac.R + 18), Math.Min(255, ac.G + 18), Math.Min(255, ac.B + 18)) : ac;
        var track = UiAnim.LerpColor(trackOff, trackOn, pos);
        using (var p = UiShapes.RoundedRect(r, r.Height / 2))
        using (var b = new SolidBrush(track))
            g.FillPath(b, p);
        if (pos < 0.95f)
        {
            var borderA = (int)Math.Round((1f - pos) * (hot ? 54f : 28f));
            if (borderA > 1)
            {
                using (var p = UiShapes.RoundedRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), r.Height / 2))
                using (var pen = new Pen(Color.FromArgb(borderA, 255, 255, 255), 1f))
                    g.DrawPath(pen, p);
            }
        }
        var d = r.Height - 6f;
        var kx = UiAnim.Lerp(r.X + 3f, r.Right - d - 3f, pos);
        var knob = UiAnim.LerpColor(Color.FromArgb(212, 212, 218), Color.FromArgb(12, 12, 15), pos);
        using (var kb = new SolidBrush(knob))
            g.FillEllipse(kb, kx, r.Y + 3f, d, d);
    }

    // =====================================================================
    // Tab 3 — About
    // =====================================================================
    private void DrawInfoTab(Graphics g, bool on)
    {
        var markBox = new Rectangle(_rInfoCard.X + (_rInfoCard.Width - 72) / 2, _rInfoCard.Y - 8, 72, 72);
        if (on)
        {
            var icx = markBox.X + markBox.Width / 2f;
            var icy = markBox.Y + markBox.Height / 2f;
            var hr = 52f;
            using (var hp = new GraphicsPath())
            {
                hp.AddEllipse(icx - hr, icy - hr, hr * 2f, hr * 2f);
                using (var pgb = new PathGradientBrush(hp))
                {
                    pgb.CenterPoint = new PointF(icx, icy);
                    pgb.CenterColor = Color.FromArgb(24, 244, 244, 250);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(0, 244, 244, 250) };
                    g.FillPath(pgb, hp);
                }
            }
        }
        if (_logoInfo != null) g.DrawImageUnscaled(_logoInfo, markBox.X, markBox.Y);

        PaintUtil.DrawText(g, "IntelByte", _fTitle,
            new Rectangle(_rInfoCard.X, markBox.Bottom + 14, _rInfoCard.Width, 28),
            CText, StringAlignment.Center, StringAlignment.Center, false);
        PaintUtil.DrawText(g, I18n.T("about.subtitle") + Program.AppVersion, _fMeta,
            new Rectangle(_rInfoCard.X, markBox.Bottom + 42, _rInfoCard.Width, 18),
            CText3, StringAlignment.Center, StringAlignment.Center, false);

        // Status pill
        var summary = (on ? I18n.T("shield.on") : I18n.T("shield.off")) + "   ·   " + (Count ?? "0") + " " + I18n.T("shield.hidden_items").ToLowerInvariant();
        var sw = (int)Math.Ceiling(g.MeasureString(summary, _fNav).Width) + 40;
        var sr = new Rectangle(_rInfoCard.X + (_rInfoCard.Width - sw) / 2, markBox.Bottom + 74, sw, 30);
        using (var p = UiShapes.RoundedRect(sr, 15))
        using (var b = new SolidBrush(CGroup))
            g.FillPath(b, p);
        GlassPaint.DrawTopSpecular(g, sr, 15, 22);
        using (var p = UiShapes.RoundedRect(new Rectangle(sr.X, sr.Y, sr.Width - 1, sr.Height - 1), 15))
        using (var pen = new Pen(CEdge, 1f))
            g.DrawPath(pen, p);
        using (var db = new SolidBrush(on ? CGreen : CText3))
            g.FillEllipse(db, sr.X + 14, sr.Y + 12, 6, 6);
        PaintUtil.DrawText(g, summary, _fNav, new Rectangle(sr.X + 26, sr.Y, sr.Width - 30, sr.Height),
            CText, StringAlignment.Near, StringAlignment.Center, false);

        DrawButton(g, _rSite, "intelbyte.cc", false, _hot == 7);
        DrawButton(g, _rDisc, "Discord", false, _hot == 8);
    }

    // =====================================================================
    // Input
    // =====================================================================
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_tab == 1 && _rows.Count > VisibleCapacity)
        {
            _scrollIdx += e.Delta < 0 ? 1 : -1;
            ClampScroll();
            Invalidate();
        }
        base.OnMouseWheel(e);
    }

    private void UpdateOpacityFromX(int x)
    {
        if (_rOpacityTrack.Width <= 0) return;
        var frac = (float)(x - _rOpacityTrack.X) / _rOpacityTrack.Width;
        if (frac < 0f) frac = 0f;
        if (frac > 1f) frac = 1f;
        ThemePrefs.SetOpacity((int)Math.Round(15f + frac * 85f));
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_opacityDragging)
        {
            UpdateOpacityFromX(e.X);
            return;
        }
        var hot = Hit(e.Location);
        var list = _tab == 1 ? ListAt(e.Location) : -1;
        var remHot = false;
        if (list >= 0)
        {
            var rc = RowRect(list);
            remHot = e.X >= rc.Right - 46;
        }
        if (hot != _hot || list != _listHover || remHot != _listHoverRemove)
        {
            var heroChanged = (_hot == 6) != (hot == 6);
            _hot = hot;
            _listHover = list;
            _listHoverRemove = remHot;
            Cursor = (hot >= 0 || list >= 0) ? Cursors.Hand : Cursors.Default;
            if (heroChanged) EnsureAnim();
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_hot != -1 || _listHover != -1 || _listHoverRemove || _heroPressed)
        {
            var heroChanged = _hot == 6 || _heroPressed;
            _hot = -1;
            _listHover = -1;
            _listHoverRemove = false;
            _heroPressed = false;
            Cursor = Cursors.Default;
            if (heroChanged) EnsureAnim();
            Invalidate();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            base.OnMouseDown(e);
            return;
        }
        var hot = Hit(e.Location);
        if (hot == 0) { if (CloseClick != null) CloseClick(this, EventArgs.Empty); return; }
        if (hot == 1) { if (MinimizeClick != null) MinimizeClick(this, EventArgs.Empty); return; }
        if (hot >= 20 && hot <= 24)
        {
            ActiveTab = hot - 20;
            return;
        }
        if (hot == 30) { if (TrapToggleClick != null) TrapToggleClick(this, EventArgs.Empty); return; }
        if (hot == 31) { if (KillSwitchToggleClick != null) KillSwitchToggleClick(this, EventArgs.Empty); return; }
        if (hot == 32) { if (StrictModeToggleClick != null) StrictModeToggleClick(this, EventArgs.Empty); return; }
        if (hot == 33) { if (SetupGuardClick != null) SetupGuardClick(this, EventArgs.Empty); return; }
        if (hot == 34) { if (TestTrapClick != null) TestTrapClick(this, EventArgs.Empty); return; }
        if (hot == 35 || hot == 36) { if (RestoreNetClick != null) RestoreNetClick(this, EventArgs.Empty); return; }
        if (hot == 37) { if (ReopenClick != null && _unprotIds.Length > 0) ReopenClick(_unprotIds); return; }
        if (hot == 3) { ActiveTab = 1; return; }
        if (hot == 41) { ActiveTab = 2; return; }
        if (hot == 42) { ActiveTab = 4; return; }
        if (hot == 6)
        {
            _heroPressed = true;
            EnsureAnim();
            Invalidate();
            return;
        }
        if (hot == 4) { if (StartupClick != null) StartupClick(this, EventArgs.Empty); return; }
        if (hot == 9) { if (StreamProofClick != null) StreamProofClick(this, EventArgs.Empty); return; }
        if (hot == 55) { if (MaskIpsClick != null) MaskIpsClick(this, EventArgs.Empty); return; }
        if (hot == 56) { if (WhitelistClick != null) WhitelistClick(this, EventArgs.Empty); return; }
        if (hot >= 50 && hot <= 53)
        {
            I18n.SetLanguage(I18n.Codes[hot - 50]);
            RefreshLocale();
            if (LanguageChanged != null) LanguageChanged(this, EventArgs.Empty);
            return;
        }
        if (hot >= 60 && hot <= 67)
        {
            ThemePrefs.SetTheme(hot - 60);
            Invalidate();
            return;
        }
        if (hot == 70)
        {
            _opacityDragging = true;
            Capture = true;
            UpdateOpacityFromX(e.X);
            return;
        }
        if (hot == 7) { OpenUrl("https://intelbyte.cc"); return; }
        if (hot == 8) { OpenUrl("https://discord.gg/intelbyte"); return; }
        if (hot >= 10 && hot <= 13)
        {
            if (hot == 13)
            {
                if (BulkAddClick != null && !Busy) BulkAddClick(this, EventArgs.Empty);
                return;
            }
            if (KindClick != null && !Busy) KindClick(_navKinds[hot - 10]);
            return;
        }
        if (_tab == 1)
        {
            var li = ListAt(e.Location);
            if (li >= 0)
            {
                _listSel = li;
                var row = _rows[li];
                var rc = RowRect(li);
                if (e.X >= rc.Right - 46)
                {
                    if (RemoveClick != null) RemoveClick(this, EventArgs.Empty);
                }
                else
                {
                    if (_revealed.Contains(row.Real)) _revealed.Remove(row.Real);
                    else _revealed.Add(row.Real);
                }
                Invalidate();
                return;
            }
        }
        if (_card.Contains(e.Location) && !(_tab == 1 && _rBar.Contains(e.Location)))
            NativeMethods.DragMove(FindForm());
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_opacityDragging)
        {
            _opacityDragging = false;
            Capture = false;
            Invalidate();
        }
        if (_heroPressed)
        {
            _heroPressed = false;
            EnsureAnim();
            Invalidate();
            if (!Loading && Hit(e.Location) == 6 && ToggleClick != null)
                ToggleClick(this, EventArgs.Empty);
        }
        base.OnMouseUp(e);
    }

    private int Hit(Point pt)
    {
        if (_rClose.Contains(pt)) return 0;
        if (_rMin.Contains(pt)) return 1;
        for (var i = 0; i < 5; i++)
            if (_railBtns[i].Contains(pt)) return 20 + i;

        if (_tab == 0)
        {
            if (NetworkKilled && _rHeroNetBanner.Contains(pt)) return 36;
            if (!NetworkKilled && HasUnprotected && _rHeroNetBanner.Contains(pt)) return 37;
            if (_rHero.Contains(pt)) return 6;
            if (_tiles[0].Contains(pt)) return 3;
            if (_tiles[1].Contains(pt)) return 41;
            if (_tiles[2].Contains(pt)) return 42;
        }
        else if (_tab == 1)
        {
            for (var i = 0; i < _nav.Length; i++)
                if (_nav[i].Contains(pt)) return 10 + i;
        }
        else if (_tab == 2)
        {
            if (_rTrapRow1.Contains(pt)) return 30;
            if (_rTrapRow2.Contains(pt)) return 31;
            if (_rTrapRow3.Contains(pt)) return 32;
            if (!GuardActive && _rTrapBtnGuard.Contains(pt)) return 33;
            if (_rTrapBtnTest.Contains(pt)) return 34;
            if (_rTrapBtnRestore.Contains(pt)) return 35;
        }
        else if (_tab == 3)
        {
            if (_rSite.Contains(pt)) return 7;
            if (_rDisc.Contains(pt)) return 8;
        }
        else if (_tab == 4)
        {
            if (_rStart.Contains(pt)) return 4;
            if (_rProof.Contains(pt)) return 9;
            if (_rMaskIps.Contains(pt)) return 55;
            if (_rWhitelist.Contains(pt)) return 56;
            for (var i = 0; i < 8; i++)
                if (_rThemeBtns[i].Contains(pt)) return 60 + i;
            var hitTrack = new Rectangle(_rOpacityTrack.X - 8, _rOpacityTrack.Y - 6, _rOpacityTrack.Width + 16, _rOpacityTrack.Height + 12);
            if (hitTrack.Contains(pt)) return 70;
            for (var i = 0; i < 4; i++)
                if (_rLangBtns[i].Contains(pt)) return 50 + i;
        }
        return -1;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch {}
    }

    private int ListAt(Point pt)
    {
        if (!_rList.Contains(pt) || _rows.Count == 0) return -1;
        var relY = pt.Y - (_rList.Y + 1);
        if (relY < 0) return -1;
        var vis = relY / Row;
        if (vis < 0 || vis >= VisibleCapacity) return -1;
        var idx = _scrollIdx + vis;
        if (idx < 0 || idx >= _rows.Count) return -1;
        return idx;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _dib.Dispose();
            if (_animTimer != null) { _animTimer.Stop(); _animTimer.Dispose(); _animTimer = null; }
            if (_tabBuffer != null) { _tabBuffer.Dispose(); _tabBuffer = null; }
            if (_logoHeroOn != null) _logoHeroOn.Dispose();
            if (_logoHeroOff != null) _logoHeroOff.Dispose();
            if (_logoInfo != null) _logoInfo.Dispose();
            if (_logoRail != null) _logoRail.Dispose();
            if (_logo != null) _logo.Dispose();
            _fBrand.Dispose();
            _fTitle.Dispose();
            _fHeading.Dispose();
            _fHeroStatus.Dispose();
            _fNav.Dispose();
            _fToggle.Dispose();
            _fList.Dispose();
            _fMeta.Dispose();
            _fBadge.Dispose();
            _fRail.Dispose();
            _fStat.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class RowData
{
    public string Type;
    public string Real;
    public string Fake;
}
