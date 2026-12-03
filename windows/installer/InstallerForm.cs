using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace IntelByteSetup
{
    // IntelByte Setup: the same transparent "smoked glass" window as the app (DWM blur behind a translucent
    // per-pixel-alpha surface, 16px rounded corners, Inter type, white pill buttons). Everything is painted.
    internal sealed class InstallerForm : Form
    {
        // ---- look (mirrors launcher/Theme.cs) ----
        private static readonly Color Tint = Color.FromArgb(146, 10, 10, 14);
        private static readonly Color Rim = Color.FromArgb(34, 255, 255, 255);
        private static readonly Color Well = Color.FromArgb(108, 18, 18, 25);
        private static readonly Color WellHover = Color.FromArgb(136, 28, 28, 38);
        private static readonly Color Border = Color.FromArgb(28, 255, 255, 255);
        private static readonly Color BorderHover = Color.FromArgb(56, 255, 255, 255);
        private static readonly Color TextPrimary = Color.FromArgb(246, 246, 250);
        private static readonly Color TextSecondary = Color.FromArgb(182, 182, 192);
        private static readonly Color TextMuted = Color.FromArgb(134, 134, 148);
        private static readonly Color Ink = Color.FromArgb(12, 12, 15);
        private static readonly Color Red = Color.FromArgb(239, 68, 68);
        private static readonly Color Green = Color.FromArgb(34, 197, 94);
        private const int Radius = 16;
        private const int W = 520, H = 436;
        private const int WmEraseBkgnd = 0x0014;

        private enum Phase { Ready, Installing, Done, Failed }
        private Phase _phase = Phase.Ready;
        private readonly bool _updateMode;
        private readonly string _versionText;
        private string _target;
        private bool _desktop = true, _launch = true;
        private string _status = "";
        private string _error;
        private int _percent;
        private float _shown;                 // eased progress actually drawn
        private string _hover;                // id of the hovered hit area
        private bool _hoverCard;
        private string _pressed;

        // smooth animation states
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _lastTickSec;
        private float _t1Anim = 1f;
        private float _t2Anim = 1f;
        private float _hClose, _hChange, _hT1, _hT2, _hCancel, _hPrimary, _hCard;
        private float _doneAnim;

        private readonly System.Windows.Forms.Timer _anim;
        private readonly GlassSurface _surface = new GlassSurface();
        private readonly Image _mark;
        private readonly Font _fTitle, _fSub, _fBody, _fSmall, _fBtn, _fCaption, _fBadge;

        private Rectangle _rClose, _rWell, _rChange, _rToggle1, _rToggle2, _rCancel, _rPrimary, _rCaption;

        public InstallerForm() : this(new string[0]) {}

        public InstallerForm(string[] args)
        {
            _updateMode = HasUpdateFlag(args);
            _versionText = LoadVersionText();
            _target = (_updateMode ? UpdateTarget(args) : null) ?? DefaultInstallDir();
            Text = _updateMode ? "IntelByte Update" : "IntelByte Setup";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(W, H);
            BackColor = Color.Black;
            ShowInTaskbar = true;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch {}

            _mark = LoadMark();
            _fTitle = Fonts.Get(26, 600);
            _fSub = Fonts.Get(13.5f, 400);
            _fBody = Fonts.Get(13, 500);
            _fSmall = Fonts.Get(11.5f, 400);
            _fBtn = Fonts.Get(13, 600);
            _fCaption = Fonts.Get(12, 500);
            _fBadge = Fonts.Get(10.5f, 500);

            _t1Anim = _desktop ? 1f : 0f;
            _t2Anim = _launch ? 1f : 0f;

            Layout();
            _status = _updateMode ? "Updating IntelByte…" : "Ready to install.";
            HandleCreated += delegate { Glass.Apply(this); };
            Shown += delegate
            {
                Glass.Apply(this);
                if (_updateMode) BeginInstall();
            };

            _lastTickSec = _clock.Elapsed.TotalSeconds;
            _anim = new System.Windows.Forms.Timer { Interval = 16 };
            _anim.Tick += OnAnimTick;
            _anim.Start();
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing) return;
            var now = _clock.Elapsed.TotalSeconds;
            var dt = (float)Math.Max(0.001, Math.Min(0.05, now - _lastTickSec));
            _lastTickSec = now;

            var fastNeeded = false;

            var targetPct = (float)_percent;
            if (Math.Abs(_shown - targetPct) > 0.15f)
            {
                var pk = 1f - (float)Math.Exp(-dt * 10f);
                _shown += (targetPct - _shown) * pk;
                if (Math.Abs(_shown - targetPct) <= 0.15f) _shown = targetPct;
                fastNeeded = true;
            }
            else if (_shown != targetPct)
            {
                _shown = targetPct;
            }

            var toggleRate = 1f - (float)Math.Exp(-dt * 18f);
            var hoverRate = 1f - (float)Math.Exp(-dt * 16f);

            if (StepEase(ref _t1Anim, _desktop ? 1f : 0f, toggleRate)) fastNeeded = true;
            if (StepEase(ref _t2Anim, _launch ? 1f : 0f, toggleRate)) fastNeeded = true;

            var canInteract = !_updateMode && _phase != Phase.Installing;
            var canEdit = !_updateMode && (_phase == Phase.Ready || _phase == Phase.Failed);
            if (StepEase(ref _hClose, (canInteract && _hover == "close") ? 1f : 0f, hoverRate)) fastNeeded = true;
            if (StepEase(ref _hChange, (canEdit && _hover == "change") ? 1f : 0f, hoverRate)) fastNeeded = true;
            if (StepEase(ref _hT1, (canEdit && _hover == "t1") ? 1f : 0f, hoverRate)) fastNeeded = true;
            if (StepEase(ref _hT2, (canEdit && _hover == "t2") ? 1f : 0f, hoverRate)) fastNeeded = true;
            if (StepEase(ref _hCancel, (canEdit && _hover == "cancel") ? 1f : 0f, hoverRate)) fastNeeded = true;
            if (StepEase(ref _hPrimary, (canInteract && _hover == "primary") ? 1f : 0f, hoverRate)) fastNeeded = true;
            if (StepEase(ref _hCard, (canEdit && _hoverCard) ? 1f : 0f, hoverRate)) fastNeeded = true;

            if (_phase == Phase.Done)
            {
                var doneRate = 1f - (float)Math.Exp(-dt * 8.5f);
                if (StepEase(ref _doneAnim, 1f, doneRate)) fastNeeded = true;
            }
            else if (_doneAnim != 0f)
            {
                _doneAnim = 0f;
            }

            if (_phase == Phase.Installing) fastNeeded = true;

            var desiredInterval = fastNeeded ? 16 : 33;
            if (_anim.Interval != desiredInterval) _anim.Interval = desiredInterval;

            if (Visible && WindowState != FormWindowState.Minimized)
                Invalidate();
        }

        private static bool StepEase(ref float current, float target, float k)
        {
            var diff = target - current;
            if (Math.Abs(diff) < 0.004f)
            {
                current = target;
                return false;
            }
            current += diff * k;
            return true;
        }

        private static Color LerpColor(Color a, Color b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * t),
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        private static string LoadVersionText()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var attrs = asm.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                if (attrs != null && attrs.Length > 0)
                {
                    var info = ((AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion;
                    if (!string.IsNullOrEmpty(info))
                    {
                        info = info.Trim();
                        var plus = info.IndexOf('+');
                        if (plus > 0) info = info.Substring(0, plus);
                        return info.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? info : "v" + info;
                    }
                }
                var ver = asm.GetName().Version;
                if (ver != null)
                    return "v" + ver.Major + "." + ver.Minor + "." + ver.Build;
            }
            catch {}
            return null;
        }

        private new void Layout()
        {
            _rCaption = new Rectangle(0, 0, W, 46);
            _rClose = new Rectangle(W - 44, 10, 30, 28);
            _rWell = new Rectangle(28, 236, W - 56, 52);
            _rChange = new Rectangle(W - 28 - 12 - 84, 236 + 11, 84, 30);
            _rToggle1 = new Rectangle(28, 306, (W - 56) / 2 - 6, 30);
            _rToggle2 = new Rectangle(28 + (W - 56) / 2 + 6, 306, (W - 56) / 2 - 6, 30);
            _rPrimary = new Rectangle(W - 28 - 128, H - 28 - 40, 128, 40);
            _rCancel = new Rectangle(_rPrimary.X - 12 - 96, H - 28 - 40, 96, 40);
        }

        // ------------------------------------------------------------------ window messages
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmEraseBkgnd)
            {
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        // ------------------------------------------------------------------ painting
        protected override void OnPaintBackground(PaintEventArgs e) {}

        protected override void OnPaint(PaintEventArgs e)
        {
            _surface.Paint(e.Graphics, ClientSize.Width, ClientSize.Height, Draw);
        }

        private void Draw(Graphics g)
        {
            var elapsed = _clock.Elapsed.TotalSeconds;
            var all = new Rectangle(0, 0, W, H);
            var nativeRound = Glass.HasNativeRounding(this);

            using (var b = new SolidBrush(Tint)) g.FillRectangle(b, all);
            if (!nativeRound)
                using (var path = RoundRect(new Rectangle(0, 0, W - 1, H - 1), Radius))
                using (var p = new Pen(Rim))
                    g.DrawPath(p, path);

            // delicate top-edge glass specular highlight
            DrawSpecularLine(g, Radius + 2, W - Radius - 2, nativeRound ? 0f : 1f, 36);

            // caption bar
            if (_mark != null) g.DrawImage(_mark, new Rectangle(20, 15, 18, 18));
            var capTitle = _updateMode ? "IntelByte Update" : "IntelByte Setup";
            var capWidth = (int)Math.Ceiling(MeasureWidth(g, capTitle, _fCaption));
            Text_(g, capTitle, _fCaption, new Rectangle(46, 12, capWidth + 4, 24), TextSecondary, StringAlignment.Near);

            if (!string.IsNullOrEmpty(_versionText))
            {
                var bw = (int)Math.Ceiling(MeasureWidth(g, _versionText, _fBadge)) + 14;
                var badgeRect = new Rectangle(46 + capWidth + 10, 15, bw, 18);
                using (var path = RoundRect(badgeRect, 9))
                using (var b = new SolidBrush(Color.FromArgb(18, 255, 255, 255)))
                    g.FillPath(b, path);
                using (var path = RoundRect(badgeRect, 9))
                using (var p = new Pen(Color.FromArgb(26, 255, 255, 255), 1f))
                    g.DrawPath(p, path);
                DrawSpecularLine(g, badgeRect.X + 7, badgeRect.Right - 7, badgeRect.Y + 1f, 22);
                Text_(g, _versionText, _fBadge, badgeRect, Color.FromArgb(164, 164, 178), StringAlignment.Center);
            }

            if (!_updateMode)
            {
                if (_hClose > 0.01f && _phase != Phase.Installing)
                {
                    using (var path = RoundRect(_rClose, 8))
                    using (var b = new SolidBrush(Color.FromArgb((int)Math.Round(38 * _hClose), 255, 255, 255)))
                        g.FillPath(b, path);
                    using (var path = RoundRect(_rClose, 8))
                    using (var p = new Pen(Color.FromArgb((int)Math.Round(30 * _hClose), 255, 255, 255), 1f))
                        g.DrawPath(p, path);
                }
                var xColor = _phase == Phase.Installing
                    ? TextMuted
                    : LerpColor(TextSecondary, TextPrimary, _hClose);
                using (var p = new Pen(xColor, 1.5f))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    var cx = _rClose.X + _rClose.Width / 2f;
                    var cy = _rClose.Y + _rClose.Height / 2f;
                    g.DrawLine(p, cx - 4.5f, cy - 4.5f, cx + 4.5f, cy + 4.5f);
                    g.DrawLine(p, cx + 4.5f, cy - 4.5f, cx - 4.5f, cy + 4.5f);
                }
            }

            // hero: centered IntelByte mark + slow breathing radial monochrome halo
            var mk = new Rectangle((W - 72) / 2, 64, 72, 72);
            var breath = (float)(0.5 + 0.5 * Math.Sin((elapsed * 2.0 * Math.PI) / 3.8));
            var outerPadX = 34f + 7f * breath;
            var outerPadY = 28f + 6f * breath;
            using (var glow = new GraphicsPath())
            {
                glow.AddEllipse(mk.X - outerPadX, mk.Y - outerPadY, mk.Width + outerPadX * 2f, mk.Height + outerPadY * 2f);
                var alpha = (int)Math.Round(18 + 16 * breath);
                using (var pb = new PathGradientBrush(glow)
                {
                    CenterColor = Color.FromArgb(alpha, 255, 255, 255),
                    SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) }
                })
                    g.FillPath(pb, glow);
            }
            var innerPad = 10f + 2.5f * breath;
            using (var core = new GraphicsPath())
            {
                core.AddEllipse(mk.X - innerPad, mk.Y - innerPad, mk.Width + innerPad * 2f, mk.Height + innerPad * 2f);
                var coreAlpha = (int)Math.Round(16 + 12 * breath);
                using (var pb = new PathGradientBrush(core)
                {
                    CenterColor = Color.FromArgb(coreAlpha, 255, 255, 255),
                    SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) }
                })
                    g.FillPath(pb, core);
            }

            // completion ring & subtle check glow on Phase.Done
            if (_doneAnim > 0.01f)
            {
                var ringDia = 84f + 8f * _doneAnim;
                var rx = mk.X + (mk.Width - ringDia) / 2f;
                var ry = mk.Y + (mk.Height - ringDia) / 2f;
                using (var aura = new GraphicsPath())
                {
                    aura.AddEllipse(rx - 14f, ry - 14f, ringDia + 28f, ringDia + 28f);
                    using (var pb = new PathGradientBrush(aura)
                    {
                        CenterColor = Color.FromArgb((int)Math.Round(24 * _doneAnim), 134, 239, 172),
                        SurroundColors = new[] { Color.FromArgb(0, 134, 239, 172) }
                    })
                        g.FillPath(pb, aura);
                }
                using (var p = new Pen(Color.FromArgb((int)Math.Round(72 * _doneAnim), 255, 255, 255), 1.25f))
                    g.DrawEllipse(p, rx, ry, ringDia, ringDia);
            }

            if (_mark != null) g.DrawImage(_mark, mk);

            if (_doneAnim > 0.01f)
            {
                var scale = 0.72f + 0.28f * _doneAnim;
                var br = 10.5f * scale;
                var bx = mk.Right + 1f;
                var by = mk.Bottom - 2f;
                var badge = new RectangleF(bx - br, by - br, br * 2f, br * 2f);
                using (var fill = new SolidBrush(Color.FromArgb((int)Math.Round(235 * _doneAnim), 16, 20, 18)))
                    g.FillEllipse(fill, badge);
                using (var rim = new Pen(Color.FromArgb((int)Math.Round(195 * _doneAnim), 74, 222, 128), 1.25f))
                    g.DrawEllipse(rim, badge);
                using (var ck = new Pen(Color.FromArgb((int)Math.Round(245 * _doneAnim), 246, 246, 250), 1.7f))
                {
                    ck.StartCap = LineCap.Round;
                    ck.EndCap = LineCap.Round;
                    ck.LineJoin = LineJoin.Round;
                    var pts = new PointF[]
                    {
                        new PointF(bx - 3.8f * scale, by + 0.2f * scale),
                        new PointF(bx - 1.0f * scale, by + 3.0f * scale),
                        new PointF(bx + 4.2f * scale, by - 2.8f * scale)
                    };
                    g.DrawLines(ck, pts);
                }
            }

            Text_(g, "IntelByte", _fTitle, new Rectangle(0, 148, W, 38), TextPrimary, StringAlignment.Center);
            string line;
            switch (_phase)
            {
                case Phase.Done: line = _updateMode ? "Updated. Restarting IntelByte…" : "Installed. Protection turns on by itself."; break;
                case Phase.Failed: line = "Setup could not finish."; break;
                case Phase.Installing: line = _updateMode ? "Updating to the latest version…" : "Installing… this takes a few seconds."; break;
                default: line = "Screen privacy and stealer protection for Windows."; break;
            }
            Text_(g, line, _fSub, new Rectangle(0, 190, W, 24), _phase == Phase.Failed ? Red : TextSecondary, StringAlignment.Center);

            // install location card with delicate inner top specular highlight
            var well = _rWell;
            var cardFill = LerpColor(Well, WellHover, _hCard * 0.4f);
            var cardBorder = LerpColor(Border, BorderHover, _hCard * 0.65f);
            using (var path = RoundRect(well, 12)) using (var b = new SolidBrush(cardFill)) g.FillPath(b, path);
            using (var path = RoundRect(well, 12)) using (var p = new Pen(cardBorder, 1f)) g.DrawPath(p, path);
            DrawSpecularLine(g, well.X + 14, well.Right - 14, well.Y + 1f, (int)Math.Round(26 + 14 * _hCard));

            Text_(g, "Install location", _fSmall, new Rectangle(well.X + 16, well.Y + 7, 200, 18), TextMuted, StringAlignment.Near);
            Text_(g, _target, _fBody, new Rectangle(well.X + 16, well.Y + 24, well.Width - 16 - 110, 22), TextPrimary, StringAlignment.Near);
            if (!_updateMode) Pill(g, _rChange, "Change", "change", false, _phase == Phase.Ready || _phase == Phase.Failed, _hChange);

            // options or progress
            if (_phase == Phase.Installing || _phase == Phase.Done || _updateMode)
            {
                var bar = new Rectangle(28, 314, W - 56, 6);
                using (var path = RoundRect(bar, 3))
                using (var b = new SolidBrush(Color.FromArgb(34, 255, 255, 255)))
                    g.FillPath(b, path);
                using (var path = RoundRect(bar, 3))
                using (var p = new Pen(Color.FromArgb(20, 255, 255, 255), 1f))
                    g.DrawPath(p, path);

                var clampedPct = Math.Max(0f, Math.Min(100f, _shown));
                var fw = (int)Math.Round(bar.Width * clampedPct / 100.0);
                if (fw > 0)
                {
                    var state = g.Save();
                    using (var trackClip = RoundRect(bar, 3))
                    {
                        g.SetClip(trackClip, CombineMode.Intersect);
                        var fillRect = new Rectangle(bar.X, bar.Y, Math.Max(6, fw), bar.Height);
                        using (var fillPath = RoundRect(fillRect, 3))
                        {
                            var leftC = _phase == Phase.Done ? Color.FromArgb(230, 34, 197, 94) : Color.FromArgb(215, 228, 228, 238);
                            var rightC = _phase == Phase.Done ? Color.FromArgb(255, 74, 222, 128) : Color.FromArgb(255, 250, 250, 255);
                            using (var lg = new LinearGradientBrush(fillRect, leftC, rightC, LinearGradientMode.Horizontal))
                                g.FillPath(lg, fillPath);

                            // subtle animated glass shimmer sweeping across the progress fill
                            if (_phase == Phase.Installing && fw > 12)
                            {
                                g.SetClip(fillPath, CombineMode.Intersect);
                                var shimmerW = 80f;
                                var cycle = (float)((elapsed / 1.35) % 1.0);
                                var sx = bar.X - shimmerW + (bar.Width + shimmerW * 2f) * cycle;
                                var sr = new RectangleF(sx, bar.Y - 2f, shimmerW, bar.Height + 4f);
                                using (var sb = new LinearGradientBrush(sr, Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal))
                                {
                                    var blend = new ColorBlend(3);
                                    blend.Positions = new[] { 0f, 0.5f, 1f };
                                    blend.Colors = new[]
                                    {
                                        Color.FromArgb(0, 255, 255, 255),
                                        Color.FromArgb(145, 255, 255, 255),
                                        Color.FromArgb(0, 255, 255, 255)
                                    };
                                    sb.InterpolationColors = blend;
                                    g.FillRectangle(sb, sr);
                                }
                            }
                        }
                    }
                    g.Restore(state);
                }

                Text_(g, _status, _fSmall, new Rectangle(28, 328, W - 116, 18), TextMuted, StringAlignment.Near);
                var pctText = ((int)Math.Round(clampedPct)) + "%";
                Text_(g, pctText, _fSmall, new Rectangle(W - 84, 328, 56, 18), TextSecondary, StringAlignment.Far);
            }
            else
            {
                Toggle(g, _rToggle1, "Desktop shortcut", _t1Anim, _hT1);
                Toggle(g, _rToggle2, "Open when done", _t2Anim, _hT2);
                if (_phase == Phase.Failed && !string.IsNullOrEmpty(_error))
                    Text_(g, _error, _fSmall, new Rectangle(28, 344, W - 56, 18), Red, StringAlignment.Near);
            }

            // buttons
            if (!_updateMode)
            {
                switch (_phase)
                {
                    case Phase.Ready:
                        Pill(g, _rCancel, "Cancel", "cancel", false, true, _hCancel);
                        Pill(g, _rPrimary, Directory.Exists(_target) ? "Reinstall" : "Install", "primary", true, true, _hPrimary);
                        break;
                    case Phase.Installing:
                        Pill(g, _rPrimary, "Installing…", "none", true, false, 0f);
                        break;
                    case Phase.Done:
                        Pill(g, _rPrimary, "Done", "primary", true, true, _hPrimary);
                        break;
                    case Phase.Failed:
                        Pill(g, _rCancel, "Close", "cancel", false, true, _hCancel);
                        Pill(g, _rPrimary, "Try again", "primary", true, true, _hPrimary);
                        break;
                }
            }
        }

        private static void DrawSpecularLine(Graphics g, float x1, float x2, float y, int peakAlpha)
        {
            var w = x2 - x1;
            if (w < 4f || peakAlpha <= 0) return;
            var alpha = Math.Max(0, Math.Min(255, peakAlpha));
            var rect = new RectangleF(x1, y, w, 1f);
            using (var lg = new LinearGradientBrush(rect, Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal))
            {
                var blend = new ColorBlend(3);
                blend.Positions = new[] { 0f, 0.5f, 1f };
                blend.Colors = new[]
                {
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(alpha, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255)
                };
                lg.InterpolationColors = blend;
                g.FillRectangle(lg, rect);
            }
        }

        private void Pill(Graphics g, Rectangle r, string text, string id, bool primary, bool enabled, float hover)
        {
            var h = enabled ? hover : 0f;
            var down = enabled && _pressed == id;
            var rr = down ? Rectangle.Inflate(r, -1, -1) : r;
            Color fill, ink;
            if (primary)
            {
                if (enabled && h > 0.01f)
                {
                    var glowRect = Rectangle.Inflate(rr, 2, 2);
                    using (var gp = RoundRect(glowRect, glowRect.Height / 2))
                    using (var gb = new SolidBrush(Color.FromArgb((int)Math.Round(24 * h), 255, 255, 255)))
                        g.FillPath(gb, gp);
                }
                fill = !enabled
                    ? Color.FromArgb(115, 240, 240, 244)
                    : LerpColor(Color.FromArgb(238, 238, 244), Color.White, h);
                ink = enabled ? Ink : Color.FromArgb(180, 12, 12, 15);
            }
            else
            {
                fill = !enabled
                    ? Color.FromArgb(40, 24, 24, 30)
                    : LerpColor(Color.FromArgb(98, 22, 22, 30), Color.FromArgb(142, 34, 34, 44), h);
                ink = enabled ? LerpColor(TextSecondary, TextPrimary, 0.65f + 0.35f * h) : TextMuted;
            }
            using (var path = RoundRect(rr, rr.Height / 2)) using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            if (!primary)
            {
                var borderC = enabled ? LerpColor(Border, Color.FromArgb(70, 255, 255, 255), h) : Color.FromArgb(18, 255, 255, 255);
                using (var path = RoundRect(rr, rr.Height / 2)) using (var p = new Pen(borderC, 1f)) g.DrawPath(p, path);
                if (enabled)
                    DrawSpecularLine(g, rr.X + rr.Height / 2f, rr.Right - rr.Height / 2f, rr.Y + 1f, (int)Math.Round(18 + 20 * h));
            }
            Text_(g, text, _fBtn, rr, ink, StringAlignment.Center);
        }

        private void Toggle(Graphics g, Rectangle r, string label, float anim, float hover)
        {
            var sw = new Rectangle(r.X, r.Y + (r.Height - 20) / 2, 36, 20);
            var offTrack = LerpColor(Color.FromArgb(50, 255, 255, 255), Color.FromArgb(82, 255, 255, 255), hover);
            var onTrack = LerpColor(Color.FromArgb(236, 236, 242), Color.White, hover * 0.6f);
            var trackColor = LerpColor(offTrack, onTrack, anim);
            using (var path = RoundRect(sw, 10)) using (var b = new SolidBrush(trackColor)) g.FillPath(b, path);

            var trackRimAlpha = (int)Math.Round((26 + 26 * hover) * (1f - anim));
            if (trackRimAlpha > 1)
                using (var path = RoundRect(sw, 10))
                using (var p = new Pen(Color.FromArgb(trackRimAlpha, 255, 255, 255), 1f))
                    g.DrawPath(p, path);

            var knobX = sw.X + 2f + (sw.Width - 20f) * anim;
            var knobColor = LerpColor(Color.FromArgb(236, 246, 246, 250), Ink, anim);
            using (var b = new SolidBrush(knobColor))
                g.FillEllipse(b, knobX, sw.Y + 2f, 16f, 16f);

            var textColor = LerpColor(TextSecondary, TextPrimary, Math.Max(hover, anim * 0.35f));
            Text_(g, label, _fBody, new Rectangle(sw.Right + 10, r.Y, r.Width - sw.Width - 10, r.Height), textColor, StringAlignment.Near);
        }

        private static float MeasureWidth(Graphics g, string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            using (var sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                return g.MeasureString(s, f, 1000, sf).Width;
            }
        }

        private static void Text_(Graphics g, string s, Font f, Rectangle r, Color c, StringAlignment align)
        {
            if (string.IsNullOrEmpty(s)) return;
            using (var sf = new StringFormat(StringFormat.GenericTypographic))
            using (var b = new SolidBrush(c))
            {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisPath;
                sf.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                g.DrawString(s, f, b, new RectangleF(r.X, r.Y, r.Width, r.Height), sf);
            }
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            var d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ------------------------------------------------------------------ input
        private string HitTest(Point p)
        {
            if (_updateMode) return null;
            if (_rClose.Contains(p)) return "close";
            if (_phase == Phase.Ready || _phase == Phase.Failed)
            {
                if (_rChange.Contains(p)) return "change";
                if (_rToggle1.Contains(p)) return "t1";
                if (_rToggle2.Contains(p)) return "t2";
                if (_rCancel.Contains(p)) return "cancel";
            }
            if (_phase != Phase.Installing && _rPrimary.Contains(p)) return "primary";
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var h = HitTest(e.Location);
            var hc = !_updateMode && (_phase == Phase.Ready || _phase == Phase.Failed) && _rWell.Contains(e.Location);
            if (h != _hover || hc != _hoverCard)
            {
                _hover = h;
                _hoverCard = hc;
                Cursor = h != null ? Cursors.Hand : Cursors.Default;
                if (_anim.Interval != 16) _anim.Interval = 16;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != null || _hoverCard)
            {
                _hover = null;
                _hoverCard = false;
                Cursor = Cursors.Default;
                if (_anim.Interval != 16) _anim.Interval = 16;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            var h = HitTest(e.Location);
            if (h == null)
            {
                if (_rCaption.Contains(e.Location) || e.Y < 230) Glass.DragMove(this);
                return;
            }
            _pressed = h; Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            var was = _pressed;
            _pressed = null;
            Invalidate();
            if (was == null || HitTest(e.Location) != was) return;
            Activate_(was);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Enter && _phase != Phase.Installing) Activate_("primary");
            else if (e.KeyCode == Keys.Escape && _phase != Phase.Installing) Activate_("cancel");
        }

        private void Activate_(string id)
        {
            switch (id)
            {
                case "close":
                case "cancel":
                    if (_phase == Phase.Installing) return;
                    DialogResult = _phase == Phase.Done ? DialogResult.OK : DialogResult.Cancel;
                    Close();
                    break;
                case "change": BrowseForFolder(); break;
                case "t1": _desktop = !_desktop; if (_anim.Interval != 16) _anim.Interval = 16; Invalidate(); break;
                case "t2": _launch = !_launch; if (_anim.Interval != 16) _anim.Interval = 16; Invalidate(); break;
                case "primary":
                    if (_phase == Phase.Done) { DialogResult = DialogResult.OK; Close(); }
                    else if (_phase == Phase.Ready || _phase == Phase.Failed) BeginInstall();
                    break;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_phase == Phase.Installing && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _anim.Stop(); _anim.Dispose(); } catch {}
                _surface.Dispose();
                if (_mark != null) _mark.Dispose();
                if (_fTitle != null) _fTitle.Dispose();
                if (_fSub != null) _fSub.Dispose();
                if (_fBody != null) _fBody.Dispose();
                if (_fSmall != null) _fSmall.Dispose();
                if (_fBtn != null) _fBtn.Dispose();
                if (_fCaption != null) _fCaption.Dispose();
                if (_fBadge != null) _fBadge.Dispose();
            }
            base.Dispose(disposing);
        }

        // ------------------------------------------------------------------ flow
        private static Image LoadMark()
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("IntelByteSetup.Mark.png"))
                    if (s != null) using (var tmp = Image.FromStream(s)) return new Bitmap(tmp);
            }
            catch {}
            return null;
        }

        private static bool HasUpdateFlag(string[] args)
        {
            if (args == null) return false;
            foreach (var arg in args)
                if (string.Equals(arg, "/update", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--update", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string UpdateTarget(string[] args)
        {
            if (args == null) return null;
            for (var i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], "/update", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(args[i], "--update", StringComparison.OrdinalIgnoreCase))
                {
                    var value = (args[i + 1] ?? "").Trim();
                    if (value.Length > 0 && !value.StartsWith("/", StringComparison.Ordinal)) return value;
                }
            }
            return null;
        }

        private static string DefaultInstallDir()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "Programs", "IntelByte");
        }

        private void BrowseForFolder()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose where to install IntelByte";
                dlg.SelectedPath = _target;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    var chosen = dlg.SelectedPath;
                    // installing straight into an existing folder would wipe it: always use an IntelByte subfolder
                    if (!string.Equals(Path.GetFileName(chosen.TrimEnd('\\')), "IntelByte", StringComparison.OrdinalIgnoreCase))
                        chosen = Path.Combine(chosen, "IntelByte");
                    _target = chosen;
                    Invalidate();
                }
            }
        }

        private void BeginInstall()
        {
            var target = (_target ?? "").Trim();
            if (string.IsNullOrEmpty(target)) { _phase = Phase.Failed; _error = "Choose an install folder."; Invalidate(); return; }
            _phase = Phase.Installing;
            _error = null;
            _percent = 2;
            Invalidate();
            var desktop = _desktop;
            var launch = _launch;
            var worker = new Thread(() =>
            {
                try
                {
                    RunInstall(target, desktop, launch);
                    BeginInvoke(new Action(InstallSucceeded));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() => InstallFailed(ex.Message)));
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        private void SetStatus(string text, int percent)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => SetStatus(text, percent)));
                return;
            }
            _status = text;
            _percent = Math.Max(0, Math.Min(100, percent));
            Invalidate();
        }

        private void InstallSucceeded()
        {
            _phase = Phase.Done;
            _percent = 100;
            _status = "Install complete.";
            Invalidate();
            if (_updateMode)
            {
                var t = new System.Windows.Forms.Timer { Interval = 900 };
                t.Tick += delegate { t.Stop(); DialogResult = DialogResult.OK; Close(); };
                t.Start();
            }
        }

        private void InstallFailed(string message)
        {
            _phase = Phase.Failed;
            _percent = 0;
            _shown = 0;
            _error = (message ?? "Unknown error").Replace("\r", " ").Replace("\n", " ");
            Invalidate();
        }

        private void RunInstall(string targetDir, bool desktopShortcut, bool launchAfter)
        {

            SetStatus("Closing any running IntelByte…", 6);
            StopRunningInstall(targetDir);

            SetStatus("Preparing…", 12);
            if (Directory.Exists(targetDir))
            {
                Exception last = null;
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    try { Directory.Delete(targetDir, true); last = null; break; }
                    catch (Exception ex)
                    {
                        last = ex;
                        StopRunningInstall(targetDir);
                        Thread.Sleep(600);
                    }
                }
                if (last != null && Directory.Exists(targetDir))
                    throw new InvalidOperationException(
                        "Could not replace the existing install folder.\n\n" +
                        "Right-click the IntelByte icon near the clock → Quit, then run setup again.");
            }
            Directory.CreateDirectory(targetDir);

            SetStatus("Extracting files…", 20);
            var payloadZip = Path.Combine(Path.GetTempPath(), "intelbyte-payload-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                File.WriteAllBytes(payloadZip, LoadPayloadBytes());
                ExtractZip(payloadZip, targetDir);
            }
            finally
            {
                try { if (File.Exists(payloadZip)) File.Delete(payloadZip); }
                catch {}
            }

            var appExe = Path.Combine(targetDir, "IntelByte.exe");
            var nodeExe = Path.Combine(targetDir, "node", "node.exe");
            var binJs = Path.Combine(targetDir, "app", "bin", "intelbyte.js");
            if (!File.Exists(appExe) || !File.Exists(nodeExe) || !File.Exists(binJs))
                throw new InvalidOperationException("Install package is incomplete. Re-download IntelByte-Setup.exe.");

            SetStatus("Creating shortcuts…", 88);
            if (desktopShortcut)
                CreateShortcut(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        "IntelByte.lnk"),
                    appExe,
                    targetDir,
                    "IntelByte — screen privacy shield");

            CreateShortcut(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "IntelByte.lnk"),
                appExe,
                targetDir,
                "IntelByte — screen privacy shield");

            var startupLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "IntelByte.lnk");
            if (File.Exists(startupLnk))
                CreateShortcut(
                    startupLnk,
                    appExe,
                    targetDir,
                    "IntelByte — screen privacy shield",
                    "--minimized");

            // If Admin Guard was already installed from an older version, refresh it so its
            // binary hash and protected shield copy match the newly installed files.
            var guardDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "IntelByte", "Guard");
            var guardExe = Path.Combine(guardDir, "IntelByte.exe");
            var guardBinJs = Path.Combine(guardDir, "shield", "app", "bin", "intelbyte.js");
            var guardNodeExe = Path.Combine(guardDir, "shield", "node", "node.exe");
            if (File.Exists(guardExe) && (
                !FilesMatchByLengthAndTime(appExe, guardExe)
                || !FilesMatchByLengthAndTime(binJs, guardBinJs)
                || !FilesMatchByLengthAndTime(nodeExe, guardNodeExe)))
            {
                SetStatus("Updating Admin Guard…", 92);
                try
                {
                    using (var gp = Process.Start(new ProcessStartInfo
                    {
                        FileName = appExe,
                        Arguments = "--install-guard",
                        WorkingDirectory = targetDir,
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden,
                    }))
                    {
                        if (gp != null) gp.WaitForExit(30000);
                    }
                }
                catch {}
            }

            SetStatus("Finishing…", 96);
            if (launchAfter)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = appExe,
                    WorkingDirectory = targetDir,
                    UseShellExecute = true,
                });
            }
            SetStatus("Install complete.", 100);
        }

        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(
            IntPtr hProcess,
            int dwFlags,
            System.Text.StringBuilder lpExeName,
            ref int lpdwSize);

        private static string TryGetProcessImagePath(int pid)
        {
            var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new System.Text.StringBuilder(1024);
                var len = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref len) && len > 0)
                    return sb.ToString(0, len);
                return null;
            }
            catch { return null; }
            finally { CloseHandle(h); }
        }

        private static bool HasNamedProcessInDir(string procName, string norm, int selfPid)
        {
            Process[] list;
            try { list = Process.GetProcessesByName(procName); }
            catch { return false; }

            var found = false;
            foreach (var p in list)
            {
                try
                {
                    if (!found && p.Id != selfPid)
                    {
                        var path = TryGetProcessImagePath(p.Id);
                        if (path != null && path.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                            found = true;
                    }
                }
                catch {}
                finally { try { p.Dispose(); } catch {} }
            }
            return found;
        }

        private static bool HasRunningInstallProcesses(string norm, int selfPid, bool includeNode)
        {
            if (HasNamedProcessInDir("IntelByte", norm, selfPid)) return true;
            if (includeNode && HasNamedProcessInDir("node", norm, selfPid)) return true;
            return false;
        }

        private static bool WaitForInstallProcessesToExit(string norm, int selfPid, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (!HasRunningInstallProcesses(norm, selfPid, true)) return true;
                Thread.Sleep(150);
            }
            return !HasRunningInstallProcesses(norm, selfPid, true);
        }

        private static void KillInstallProcesses(string norm, int selfPid, string procName)
        {
            Process[] list;
            try { list = Process.GetProcessesByName(procName); }
            catch { return; }

            foreach (var p in list)
            {
                try
                {
                    if (p.Id == selfPid) continue;
                    var path = TryGetProcessImagePath(p.Id);
                    if (path != null && path.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                    {
                        try { p.Kill(); p.WaitForExit(3000); }
                        catch {}
                    }
                }
                catch {}
                finally { try { p.Dispose(); } catch {} }
            }
        }

        private static bool FilesMatchByLengthAndTime(string a, string b)
        {
            try
            {
                var fa = new FileInfo(a);
                var fb = new FileInfo(b);
                if (!fa.Exists || !fb.Exists || fa.Length != fb.Length) return false;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var sa = File.OpenRead(a))
                using (var sb = File.OpenRead(b))
                    return BitConverter.ToString(sha.ComputeHash(sa)) == BitConverter.ToString(sha.ComputeHash(sb));
            }
            catch { return false; }
        }

        private static void StopRunningInstall(string targetDir)
        {
            string norm;
            try { norm = Path.GetFullPath(targetDir).TrimEnd('\\') + "\\"; }
            catch { return; }

            var selfPid = Process.GetCurrentProcess().Id;
            if (!HasRunningInstallProcesses(norm, selfPid, true)) return;

            // Ask the running tray app to prepare for a clean upgrade (verifies this Setup process
            // and notifies Admin Guard so AppWatchdog does not trigger Tamper Protection or relaunch).
            var exe = Path.Combine(norm, "IntelByte.exe");
            if (File.Exists(exe) && HasRunningInstallProcesses(norm, selfPid, false))
            {
                var upgradeOk = false;
                try
                {
                    using (var q = Process.Start(new ProcessStartInfo(exe, "--prepare-upgrade " + selfPid)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    }))
                    {
                        if (q != null && q.WaitForExit(4000))
                            upgradeOk = (q.ExitCode == 0);
                    }
                }
                catch {}

                if (WaitForInstallProcessesToExit(norm, selfPid, upgradeOk ? 6000 : 2000))
                    return;

                // Backward-compatibility fallback for older installed builds that predate --prepare-upgrade.
                if (HasRunningInstallProcesses(norm, selfPid, false))
                {
                    try
                    {
                        using (var q = Process.Start(new ProcessStartInfo(exe, "--quit")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        }))
                        {
                            if (q != null) q.WaitForExit(3000);
                        }
                    }
                    catch {}

                    if (WaitForInstallProcessesToExit(norm, selfPid, 4000))
                        return;
                }
            }

            // Clean up any leftover IntelByte or bundled node processes still running inside targetDir.
            // Never inspect unrelated processes and never read Process.MainModule (which uses VM_READ).
            KillInstallProcesses(norm, selfPid, "IntelByte");
            KillInstallProcesses(norm, selfPid, "node");
        }

        private static byte[] LoadPayloadBytes()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("IntelByteSetup.Payload.zip"))
            {
                if (stream == null)
                    throw new InvalidOperationException("Embedded install package not found.");
                var bytes = new byte[stream.Length];
                var read = 0;
                while (read < bytes.Length)
                    read += stream.Read(bytes, read, bytes.Length - read);
                return bytes;
            }
        }

        private static void ExtractZip(string zipPath, string destDir)
        {
            var root = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    if (rel.Length == 0) continue;
                    while (rel.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        rel = rel.Substring(2);
                    if (rel.IndexOf("..", StringComparison.Ordinal) >= 0) continue;

                    var dest = Path.GetFullPath(Path.Combine(destDir, rel));
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;

                    if (string.IsNullOrEmpty(entry.Name)
                        || rel.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(dest);
                        continue;
                    }

                    var parent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    entry.ExtractToFile(dest, true);
                }
            }
        }

        private static void CreateShortcut(string shortcutPath, string targetExe, string workingDir, string description)
        {
            CreateShortcut(shortcutPath, targetExe, workingDir, description, null);
        }

        private static void CreateShortcut(string shortcutPath, string targetExe, string workingDir, string description, string arguments)
        {
            var dir = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(shortcutPath)) File.Delete(shortcutPath);

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("Could not create shortcuts.");
            var shell = Activator.CreateInstance(shellType);
            var shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { shortcutPath });
            var t = shortcut.GetType();
            t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
            if (!string.IsNullOrEmpty(arguments))
            {
                t.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
                if (arguments.IndexOf("--minimized", StringComparison.OrdinalIgnoreCase) >= 0)
                    t.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, shortcut, new object[] { 7 });
            }
            t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
            t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe + ",0" });
            t.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
    }
}
