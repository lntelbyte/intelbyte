using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

internal sealed class AppWindow : IbForm
{
    private readonly string _node;
    private readonly string _bin;
    private readonly string _app;
    private readonly bool _startMinimized;

    private readonly GlassView _ui;
    private readonly HoneypotManager _honeypot;

    private NotifyIcon _tray;
    private bool _externalQuit;
    private System.Windows.Forms.Timer _statusTimer;
    private readonly HashSet<string> _notifiedUnprot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private string[] _balloonReopenIds;
    private int _lastWireTick;
    private volatile bool _wiring;
    private System.Windows.Forms.Timer _refreshTimer;
    private System.Windows.Forms.Timer _updateTimer;
    private bool _running;
    private bool _busy;
    private bool _reallyQuit;
    private bool _allowShow;
    private bool _bootDone;
    private bool _setupAttempted;
    private bool _balloonShown;
    private bool _updateCheckStarted;
    private bool _updateInstalling;
    private volatile bool _refreshing;

    public static readonly int WmShowIntelByte =
        NativeMethods.RegisterWindowMessage("IntelByte_Show_Message_v1");

    public static readonly int WmQuitIntelByte =
        NativeMethods.RegisterWindowMessage("IntelByte_Quit_Message_v1");

    public static readonly int WmUpgradeQuitIntelByte =
        NativeMethods.RegisterWindowMessage("IntelByte_UpgradeQuit_Message_v1");

    public AppWindow(string node, string bin, string app, bool startMinimized)
    {
        _node = node;
        _bin = bin;
        _app = app;
        _startMinimized = startMinimized;
        _allowShow = !startMinimized;

        Text = "IntelByte";
        MinimizeBox = true;
        ClientSize = new Size(760, 480);
        if (startMinimized)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
        }
        Font = new Font("Segoe UI", 9.5f);
        var full = Program.LoadIconFull();
        if (full != null) Icon = full;

        _ui = new GlassView { Dock = DockStyle.Fill };
        _ui.CloseClick += delegate { Close(); };
        _ui.MinimizeClick += delegate { WindowState = FormWindowState.Minimized; };
        _ui.ToggleClick += delegate { ToggleShield(); };
        _ui.AddClick += delegate { QuickAdd(); };
        _ui.KindClick += delegate(string kind) { AddItem(kind); };
        _ui.RemoveClick += delegate { RemoveSelected(); };
        _ui.StartupClick += delegate
        {
            _ui.Startup = !_ui.Startup;
            OnStartupToggled();
            _ui.Invalidate();
        };
        _ui.StreamProofClick += delegate
        {
            _ui.StreamProof = !_ui.StreamProof;
            StreamCapture.SetHidden(_ui.StreamProof);
            _ui.Invalidate();
        };
        _ui.LanguageChanged += delegate { RebuildTrayMenu(); };
        _ui.MaskIpsClick += delegate { OnMaskIpsToggled(); };
        _ui.WhitelistClick += delegate { OpenWhitelistDialog(); };
        _ui.BulkAddClick += delegate { BulkAddItems(); };
        _ui.TrapToggleClick += delegate { OnTrapToggled(); };
        _ui.KillSwitchToggleClick += delegate { OnKillSwitchToggled(); };
        _ui.StrictModeToggleClick += delegate { OnStrictModeToggled(); };
        _ui.SetupGuardClick += delegate { SetupGuardAsync(false); };
        _ui.TestTrapClick += delegate { _honeypot.SimulateTestAlert(); };
        _ui.RestoreNetClick += delegate { RestoreNetAsync(); };
        _ui.ReopenClick += delegate(string[] ids) { ReopenProtected(ids); };
        _ui.Field.KeyDown += AddFieldKeyDown;
        Controls.Add(_ui);

        _honeypot = new HoneypotManager();
        _honeypot.StateChanged += delegate { SyncTrapUi(); };
        _honeypot.TrapTriggered += OnTrapTriggered;
        SyncTrapUi();

        Load += delegate { BeginUpdateCheck(); };

        SetupTray();

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        _refreshTimer.Tick += delegate { if (!_busy) RefreshAsync(false); };
        if (!startMinimized) _refreshTimer.Start();

        _updateTimer = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };
        _updateTimer.Tick += delegate
        {
            if (!_updateInstalling)
            {
                _updateCheckStarted = false;
                BeginUpdateCheck();
            }
        };
        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") != "1")
            _updateTimer.Start();

        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") != "1")
            StreamCapture.Attach(this);

        // Started hidden (--minimized / by the guard) the form may never get a window,
        // so the broadcast quit/show messages would have nowhere to land: create it now.
        try { var h = Handle; } catch {}

        // Second quit channel that doesn't depend on window messages (job objects with a
        // private atom table, hidden windows): named events for external --quit and verified upgrades.
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IntelByte_Quit_v1"))
                using (var upg = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IntelByte_UpgradeQuit_v1"))
                {
                    WaitHandle.WaitAny(new WaitHandle[] { quit, upg });
                    if (IsDisposed) return;
                    BeginInvoke((Action)delegate { _externalQuit = true; _reallyQuit = true; try { Close(); } catch {} });
                }
            }
            catch {}
        });

        // Light status poll (status.json only): keeps connected / unprotected apps
        // current even while the window is hidden in the tray.
        _statusTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _statusTimer.Tick += delegate { PollStatus(); };
        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") != "1")
            _statusTimer.Start();
    }

    private void EnsureBooted()
    {
        if (_bootDone) return;
        _bootDone = true;
        _ui.Startup = StartupEnabled();
        _ui.MaskIps = LoadMaskIpsState();
        AutoStart();
        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") != "1")
        {
            _honeypot.StartIfEnabled();
            RefreshGuardStatusAsync();
        }
        // Start the update check independently of the shield boot callback. The
        // shield can take a while on a first run, and should not delay updates.
        BeginUpdateCheck();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        EnsureBooted();
        if (_startMinimized) HideToTray();
    }

    protected override void SetVisibleCore(bool value)
    {
        if (!_allowShow && _startMinimized)
        {
            base.SetVisibleCore(false);
            if (!IsHandleCreated) CreateHandle();
            EnsureBooted();
            return;
        }
        base.SetVisibleCore(value);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmShowIntelByte)
        {
            try { ShowFromTray(); } catch {}
            return;
        }
        if (m.Msg == WmQuitIntelByte || m.Msg == WmUpgradeQuitIntelByte)
        {
            _externalQuit = true;
            _reallyQuit = true;
            try { Close(); } catch {}
            return;
        }
        base.WndProc(ref m);
    }

    private void SetupTray()
    {
        _tray = new NotifyIcon();
        // White mark on a dark taskbar, black mark on a light one; follows theme / DPI changes.
        var ico = Program.LoadTrayIcon();
        _tray.Icon = ico != null ? ico : (Icon ?? SystemIcons.Application);
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += delegate
        {
            try
            {
                if (IsDisposed || _tray == null) return;
                BeginInvoke(new Action(delegate
                {
                    var fresh = Program.LoadTrayIcon();
                    if (fresh != null && _tray != null) _tray.Icon = fresh;
                }));
            }
            catch {}
        };
        _tray.Text = "IntelByte — screen privacy";
        _tray.Visible = true;
        _tray.DoubleClick += delegate { ShowFromTray(); };
        _tray.BalloonTipClicked += delegate
        {
            var ids = _balloonReopenIds;
            _balloonReopenIds = null;
            if (ids != null && ids.Length > 0) ReopenProtected(ids);
        };

        RebuildTrayMenu();
    }

    private void RebuildTrayMenu()
    {
        if (_tray == null) return;
        _tray.Text = I18n.T("tray.tooltip");
        var old = _tray.ContextMenuStrip;
        var menu = new ContextMenuStrip();
        menu.Items.Add(I18n.T("tray.open"), null, delegate { ShowFromTray(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(I18n.T("tray.toggle"), null, delegate { ToggleShield(); });
        menu.Items.Add(I18n.T("tray.restore_net"), null, delegate { RestoreNetAsync(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(I18n.T("tray.quit"), null, delegate { _reallyQuit = true; Close(); });
        _tray.ContextMenuStrip = menu;
        if (old != null)
        {
            try { old.Dispose(); } catch { }
        }
    }

    private static bool LoadMaskIpsState()
    {
        try
        {
            var cfgPath = Path.Combine(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "intelbyte"),
                "config.json");
            if (!File.Exists(cfgPath)) return false;
            var txt = File.ReadAllText(cfgPath);
            return Regex.IsMatch(txt, "\"maskIps\"\\s*:\\s*true", RegexOptions.IgnoreCase);
        }
        catch { return false; }
    }

    private void OnMaskIpsToggled()
    {
        var next = !_ui.MaskIps;
        _ui.MaskIps = next;
        _ui.Invalidate();
        RunBg(new[] { new[] { "mask-ips", next ? "on" : "off" } }, delegate { });
    }

    private void OpenWhitelistDialog()
    {
        using (var dlg = new WhitelistPrompt())
        {
            dlg.ShowDialog(this);
        }
        _ui.Invalidate();
    }

    private void BulkAddItems()
    {
        using (var dlg = new BulkImportPrompt())
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var entries = dlg.Entries;
            if (entries == null || entries.Length == 0) return;
            var fake = dlg.FakeOverride;
            var cmds = new List<string[]>();
            for (var i = 0; i < entries.Length; i++)
            {
                var raw = entries[i];
                var cmd = DetectProtectCommand(raw);
                if (!string.IsNullOrEmpty(fake))
                    cmds.Add(new[] { cmd, raw, fake });
                else
                    cmds.Add(new[] { cmd, raw });
            }
            SetBusy(true, I18n.T("status.adding"));
            RunBg(cmds.ToArray(), delegate { RefreshAsync(true); });
        }
    }

    private static string DetectProtectCommand(string raw)
    {
        if (raw.IndexOf('@') > 0 && raw.IndexOf('.') > raw.IndexOf('@'))
            return "protect-mail";
        var digits = 0;
        var validPhone = true;
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (char.IsDigit(ch)) digits++;
            else if (ch != '+' && ch != ' ' && ch != '-' && ch != '(' && ch != ')' && ch != '.')
            {
                validPhone = false;
                break;
            }
        }
        if (validPhone && digits >= 7 && digits <= 15)
            return "protect-phone";
        return "protect-custom";
    }

    private void HideToTray()
    {
        _allowShow = false;
        if (_refreshTimer != null) _refreshTimer.Stop();
        Hide();
        if (!_balloonShown && !QuietTest.IsActive())
        {
            _balloonShown = true;
            _balloonReopenIds = null;
            try { _tray.ShowBalloonTip(2500, "IntelByte", "Still protecting in the background. Right-click the tray icon to quit.", ToolTipIcon.None); }
            catch {}
        }
    }

    private void ShowFromTray()
    {
        _allowShow = true;
        ShowInTaskbar = true;
        if (Location.X < -10000 || Location.Y < -10000)
        {
            var area = Screen.PrimaryScreen != null
                ? Screen.PrimaryScreen.WorkingArea
                : new Rectangle(0, 0, 1280, 720);
            Location = new Point(
                area.Left + Math.Max(0, (area.Width - Width) / 2),
                area.Top + Math.Max(0, (area.Height - Height) / 2));
        }
        WindowState = FormWindowState.Normal;
        Show();
        BringToFront();
        Activate();
        if (_refreshTimer != null && !_refreshTimer.Enabled) _refreshTimer.Start();
        RefreshAsync(true);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_reallyQuit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        // Deliberate exit (Quit, update, --quit, shutdown): tell the guard so it doesn't
        // treat our disappearance as tampering and restart us.
        // An external "--quit" (any program can send it) does NOT say BYE, so the guard's
        // watchdog brings protection back unless the user quit from the tray or we're updating.
        if (!_externalQuit) NetGuardClient.SayBye();
        if (_tray != null) _tray.Visible = false;
        if (_updateTimer != null) _updateTimer.Stop();
        try { if (_honeypot != null) _honeypot.Dispose(); } catch {}
        base.OnFormClosing(e);
    }

    private void SyncTrapUi()
    {
        if (IsDisposed || Disposing || _honeypot == null) return;
        Action apply = delegate
        {
            if (IsDisposed || Disposing) return;
            _ui.TrapEnabled = _honeypot.Enabled;
            _ui.KillSwitchEnabled = _honeypot.KillSwitchEnabled;
            _ui.StrictMode = _honeypot.StrictMode;
            _ui.TrapArmedCount = _honeypot.ArmedCount;
            _ui.TrapStatus = _honeypot.LastStatus;
            _ui.NetworkKilled = NetGuard.IsNetworkKilledFlag();
        };
        if (InvokeRequired && IsHandleCreated)
        {
            try { BeginInvoke(apply); } catch {}
        }
        else
        {
            apply();
        }
    }

    private void RefreshGuardStatusAsync()
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            var running = NetGuardClient.IsGuardUsable();
            var outdated = !running && (NetGuardClient.IsGuardRunning() || ShieldTrust.GuardInstalled);
            var killed = NetGuard.IsNetworkKilledFlag();
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || Disposing) return;
                    _ui.GuardActive = running;
                    _ui.GuardOutdated = outdated;
                    _ui.NetworkKilled = killed;
                    if (killed)
                    {
                        ShowAlertDialog(new TrapEventArgs
                        {
                            TrapLabel = "Previous Security Lock",
                            TrapPath = NetGuard.KillStatePath,
                            NetworkCut = true,
                            IsTest = false,
                            Timestamp = DateTime.Now,
                            Reason = "Internet remained disconnected from a previous Stealer Trap alert.",
                        });
                    }
                });
            }
            catch {}
        });
    }

    private void OnTrapToggled()
    {
        var want = !_honeypot.Enabled;
        ThreadPool.QueueUserWorkItem(delegate
        {
            _honeypot.SetEnabled(want);
            SyncTrapUi();
        });
    }

    private void OnKillSwitchToggled()
    {
        var want = !_honeypot.KillSwitchEnabled;
        if (want && !_ui.GuardActive)
        {
            SetupGuardAsync(true);
            return;
        }
        _honeypot.SetKillSwitch(want);
        SyncTrapUi();
    }

    private void OnStrictModeToggled()
    {
        _honeypot.SetStrictMode(!_honeypot.StrictMode);
        SyncTrapUi();
    }

    private void SetupGuardAsync(bool alsoEnableKillSwitch)
    {
        _ui.TrapStatus = "Requesting one-time Admin permission…";
        ThreadPool.QueueUserWorkItem(delegate
        {
            // Updating Admin Guard + copying the protected shield (~70MB node.exe) can take
            // longer than the watchdog retry window: suppress false tamper alarms during setup.
            try { if (_honeypot != null) _honeypot.SuppressGuardWatchdog(45); } catch {}
            var ok = NetGuard.TriggerElevatedSelf("--install-guard");
            if (ok)
            {
                for (var i = 0; i < 12; i++)
                {
                    if (NetGuardClient.IsGuardUsable()) break;
                    Thread.Sleep(250);
                }
            }
            var running = NetGuardClient.IsGuardUsable();
            if (running)
            {
                if (alsoEnableKillSwitch)
                    _honeypot.SetKillSwitch(true);
                else
                    _honeypot.SyncGuardConfig();
            }
            var outdated = !running && (NetGuardClient.IsGuardRunning() || ShieldTrust.GuardInstalled);

            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || Disposing) return;
                    _ui.GuardActive = running;
                    _ui.GuardOutdated = outdated;
                    _ui.KillSwitchEnabled = _honeypot.KillSwitchEnabled;
                    _ui.TrapStatus = running
                        ? "Admin Guard installed & running (zero future UAC)."
                        : "Admin Guard setup cancelled or not running.";
                });
            }
            catch {}
        });
    }

    private void RestoreNetAsync()
    {
        _ui.TrapStatus = "Restoring internet connection…";
        ThreadPool.QueueUserWorkItem(delegate
        {
            var ok = NetGuardClient.RestoreNetwork();
            var stillCut = NetGuard.IsNetworkKilledFlag();
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || Disposing) return;
                    _ui.NetworkKilled = stillCut;
                    _ui.TrapStatus = (ok && !stillCut)
                        ? "Internet connection restored."
                        : "Could not restore automatically — run IntelByte.exe restore-net as Admin.";
                });
            }
            catch {}
        });
    }

    // Incident history users (and support) can review later: one line per alert.
    private static void LogIncident(TrapEventArgs e)
    {
        try
        {
            if (e == null || e.IsTest) return;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "intelbyte");
            var file = Path.Combine(dir, "alerts.log");
            var fi = new FileInfo(file);
            if (fi.Exists && fi.Length > 512 * 1024) { try { File.Delete(file + ".1"); File.Move(file, file + ".1"); } catch {} }
            var pi = e.ProcessInfo;
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + (e.TrapLabel ?? "?") + " | " + (e.TrapPath ?? "") +
                       " | " + (pi != null ? (pi.Name + " (" + pi.Pid + ") " + pi.Path) : "-") +
                       " | frozen=" + (e.ProcessSuspended ? "yes" : "no") + " net-cut=" + (e.NetworkCut ? "yes" : "no") +
                       " | " + (e.Reason ?? "") + Environment.NewLine;
            File.AppendAllText(file, line);
        }
        catch {}
    }

    private void OnTrapTriggered(object sender, TrapEventArgs e)
    {
        LogIncident(e);
        if (IsDisposed || Disposing) return;
        if (e.Quiet || QuietTest.IsActive()) return; // verified simulator run: enforced + logged, no popup
        Action show = delegate
        {
            if (IsDisposed || Disposing) return;
            _ui.NetworkKilled = NetGuard.IsNetworkKilledFlag();
            _ui.TrapStatus = _honeypot.LastStatus;
            ShowAlertDialog(e);
        };
        if (InvokeRequired && IsHandleCreated)
        {
            try { BeginInvoke(show); } catch {}
        }
        else
        {
            show();
        }
    }

    private readonly Dictionary<string, int> _recentPopupTicks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AlertOverlay> _openPopups = new Dictionary<string, AlertOverlay>(StringComparer.OrdinalIgnoreCase);

    private void ShowAlertDialog(TrapEventArgs e)
    {
        try
        {
            string dedupKey = null;
            if (e != null && !e.IsTest)
            {
                var pid = e.ProcessInfo != null ? e.ProcessInfo.Pid : 0;
                dedupKey = (e.TrapLabel ?? "") + "|" + pid + (pid <= 0 ? ("|" + (e.TrapPath ?? "")) : "");
                AlertOverlay openDlg;
                if (_openPopups.TryGetValue(dedupKey, out openDlg) && openDlg != null && !openDlg.IsDisposed)
                {
                    try { openDlg.BringToFront(); openDlg.Activate(); } catch {}
                    return;
                }
                int prevTick;
                var nowTick = Environment.TickCount;
                if (_recentPopupTicks.TryGetValue(dedupKey, out prevTick) && unchecked(nowTick - prevTick) < 15000)
                    return;
                if (_recentPopupTicks.Count > 64) _recentPopupTicks.Clear();
                _recentPopupTicks[dedupKey] = nowTick;
            }

            var dlg = new AlertOverlay(e, delegate { RestoreNetAsync(); });
            if (dedupKey != null)
            {
                _openPopups[dedupKey] = dlg;
                var capKey = dedupKey;
                dlg.FormClosed += delegate
                {
                    try
                    {
                        AlertOverlay cur;
                        if (_openPopups.TryGetValue(capKey, out cur) && cur == dlg)
                            _openPopups.Remove(capKey);
                    }
                    catch {}
                    try { dlg.Dispose(); } catch {}
                };
            }
            else
            {
                dlg.FormClosed += delegate { try { dlg.Dispose(); } catch {} };
            }
            dlg.Show();
            dlg.BringToFront();
            dlg.Activate();
        }
        catch {}
    }

    private void AutoStart()
    {
        if (Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") == "1")
        {
            RefreshAsync(true);
            _ui.SetLoading(false, null);
            SetBusy(false, "");
            return;
        }
        SetBusy(false, "");
        BootOn();
    }

    private void BootOn()
    {
        _ui.SetLoading(true, "Turning on");
        ThreadPool.QueueUserWorkItem(delegate
        {
            var startOut = "";
            try
            {
                if (!_setupAttempted)
                {
                    var before = Program.RunCli(_node, _bin, _app, new[] { "status" });
                    if (before.IndexOf("IB_APPS=0", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var setup = Program.RunCli(_node, _bin, _app, new[] { "setup" });
                        _setupAttempted = setup.IndexOf("Setup done", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                    else
                    {
                        _setupAttempted = true;
                    }
                }
            }
            catch {}
            try { startOut = Program.RunCli(_node, _bin, _app, new[] { "start" }); }
            catch {}
            string status = null, list = null;
            try
            {
                status = Program.RunCli(_node, _bin, _app, new[] { "status" });
                list = Program.RunCli(_node, _bin, _app, new[] { "list", "--reveal" });
            }
            catch {}
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (_updateInstalling) return;
                    ApplyState(status, list);
                    _ui.SetLoading(false, null);
                    SetBusy(false, "");
                    if (!_running)
                    {
                        var fail = FailHint(startOut) ?? FailHint(status);
                        if (fail != null) _ui.Sub = fail;
                    }
                    _ui.Invalidate();
                    BeginUpdateCheck();
                });
            }
            catch {}
        });
    }

    private sealed class UpdateInfo
    {
        public Version Version;
        public string Tag;
        public string DownloadUrl;
    }

    private void BeginUpdateCheck()
    {
        if (_updateCheckStarted || Environment.GetEnvironmentVariable("INTELBYTE_GUI_PREVIEW") == "1") return;
        _updateCheckStarted = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Thread.Sleep(900);
                var update = CheckForUpdate();
                if (update == null) return;
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (!_updateInstalling) StartUpdate(update);
                    });
                }
                catch {}
            }
            catch {}
        });
    }

    private static UpdateInfo CheckForUpdate()
    {
        try
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch {}
            var current = Assembly.GetExecutingAssembly().GetName().Version;
            if (current == null) return null;

            var request = (HttpWebRequest)WebRequest.Create(
                "https://api.github.com/repos/lntelbyte/intelbyte/releases/latest");
            request.Method = "GET";
            request.UserAgent = "IntelByte-Updater/1.0";
            request.Accept = "application/vnd.github+json";
            request.Timeout = 7000;
            request.ReadWriteTimeout = 7000;

            string json;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
                json = reader.ReadToEnd();

            var tagMatch = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!tagMatch.Success) return null;
            var tag = tagMatch.Groups[1].Value.Trim();
            var versionText = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? tag.Substring(1) : tag;
            Version remote;
            if (!Version.TryParse(versionText, out remote) || remote <= current) return null;
            if (!Regex.IsMatch(tag, "^v?\\d+(\\.\\d+){1,3}$", RegexOptions.CultureInvariant)) return null;

            return new UpdateInfo
            {
                Version = remote,
                Tag = tag,
                DownloadUrl = "https://github.com/lntelbyte/intelbyte/releases/download/"
                    + Uri.EscapeDataString(tag) + "/IntelByte-Setup.exe",
            };
        }
        catch { return null; }
    }

    private void StartUpdate(UpdateInfo update)
    {
        if (update == null || _updateInstalling || IsDisposed) return;
        _updateInstalling = true;
        _busy = true;
        _ui.Busy = true;
        _ui.SetLoading(true, "New version detected");

        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Thread.Sleep(900);
                try { BeginInvoke((Action)delegate { _ui.SetLoading(true, "Updating"); }); }
                catch {}

                var setupPath = DownloadUpdate(update);
                try { BeginInvoke((Action)delegate { LaunchUpdate(setupPath); }); }
                catch {}
            }
            catch
            {
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        _updateInstalling = false;
                        _busy = false;
                        _ui.Busy = false;
                        _ui.SetLoading(false, null);
                        _ui.Sub = "Could not update automatically. Try again later.";
                        _ui.Invalidate();
                    });
                }
                catch {}
            }
        });
    }

    private static string DownloadUpdate(UpdateInfo update)
    {
        var safeVersion = update.Version.ToString().Replace('.', '_');
        var path = Path.Combine(Path.GetTempPath(), "IntelByte-Setup-" + safeVersion + ".exe");
        try { if (File.Exists(path)) File.Delete(path); } catch {}

        try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch {}
        using (var client = new WebClient())
        {
            client.Headers[HttpRequestHeader.UserAgent] = "IntelByte-Updater/1.0";
            client.DownloadFile(update.DownloadUrl, path);
        }
        if (!File.Exists(path) || new FileInfo(path).Length < 1024 * 1024)
            throw new InvalidOperationException("Downloaded installer is incomplete.");
        return path;
    }

    private void LaunchUpdate(string setupPath)
    {
        try
        {
            if (string.IsNullOrEmpty(setupPath) || !File.Exists(setupPath)) throw new FileNotFoundException();
            var root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var safeRoot = (root ?? "").Replace("\"", "");
            // Notify the SYSTEM guard BEFORE starting the updater so AppWatchdog enters upgrade
            // grace and never triggers Tamper Protection or relaunches us during file replacement.
            try { if (_honeypot != null) _honeypot.SuppressGuardWatchdog(60); } catch {}
            try { NetGuardClient.SendCommand("UPGRADE|120", 1200); } catch {}
            try { NetGuardClient.SayBye(); } catch {}
            Process.Start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = "/update \"" + safeRoot + "\"",
                WorkingDirectory = Path.GetDirectoryName(setupPath),
                UseShellExecute = true,
            });
            _reallyQuit = true;
            Close();
        }
        catch
        {
            _updateInstalling = false;
            _busy = false;
            _ui.Busy = false;
            _ui.SetLoading(false, null);
            _ui.Sub = "Could not start the update. Try again later.";
            _ui.Invalidate();
        }
    }

    private void ToggleShield()
    {
        if (!_running)
        {
            _ui.Big = "ON";
            _ui.Sub = "Starting…";
            _ui.Invalidate();
            BootOn();
            return;
        }
        _ui.Big = "OFF";
        _ui.Sub = "Stopping…";
        _ui.Invalidate();
        RunBg(new string[][] { new[] { "stop" } }, delegate
        {
            RefreshAsync(true);
        });
    }

    private void AddFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter) return;
        e.Handled = true;
        e.SuppressKeyPress = true;
        QuickAdd();
    }

    private void QuickAdd()
    {
        var text = (_ui.FieldText ?? "").Trim();
        if (text.Length == 0)
        {
            AddItem("email");
            return;
        }
        if (_busy) return;
        var kind = GuessKind(text);
        var cmd = kind == "email" ? "protect-mail" : kind == "phone" ? "protect-phone" : "protect-custom";
        SetBusy(true, "Adding…");
        RunBg(new string[][] { new[] { cmd, text } }, delegate
        {
            _ui.FieldText = "";
            RefreshAsync(true);
            SetBusy(false, "");
        });
    }

    private static string GuessKind(string v)
    {
        if (v.IndexOf('@') >= 0) return "email";
        var digits = 0;
        for (var i = 0; i < v.Length; i++)
            if (char.IsDigit(v[i])) digits++;
        if (digits >= 7) return "phone";
        return "custom";
    }

    private void AddItem(string kind)
    {
        if (_busy) return;
        using (var dlg = new InputPrompt(kind))
        {
            DialogResult result;
            try { result = dlg.ShowDialog(this); }
            catch { return; }
            if (result != DialogResult.OK) return;
            var real = (dlg.Value ?? "").Trim();
            if (real.Length == 0) return;
            var fake = (dlg.Fake ?? "").Trim();
            var picked = (dlg.Kind ?? kind ?? "email").ToLowerInvariant();
            string cmd;
            if (picked == "email") cmd = "protect-mail";
            else if (picked == "phone") cmd = "protect-phone";
            else cmd = "protect-custom";

            string[] command;
            if (fake.Length > 0)
            {
                if (picked == "custom") command = new[] { "protect-custom-custom", real, fake };
                else command = new[] { cmd, "custom", real, fake };
            }
            else
            {
                command = new[] { cmd, real };
            }

            SetBusy(true, "Adding…");
            RunBg(new string[][] { command }, delegate
            {
                RefreshAsync(true);
                SetBusy(false, "");
            });
        }
    }

    private void RemoveSelected()
    {
        if (_busy) return;
        var row = _ui.SelectedRow;
        if (row == null) return;
        string cmd = row.Type == "Email" ? "unprotect-mail" : row.Type == "Phone" ? "unprotect-phone" : "unprotect-custom";
        _ui.Forget(row.Real);
        SetBusy(true, "Removing…");
        RunBg(new string[][] { new[] { cmd, row.Real } }, delegate
        {
            RefreshAsync(true);
            SetBusy(false, "");
        });
    }

    private static string StartupLnkPath()
    {
        var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        return Path.Combine(startup, "IntelByte.lnk");
    }

    private static bool StartupEnabled()
    {
        return File.Exists(StartupLnkPath());
    }

    private void OnStartupToggled()
    {
        var want = _ui.Startup;
        if (want == StartupEnabled()) return;
        try
        {
            if (want)
            {
                var exe = Assembly.GetExecutingAssembly().Location;
                CreateShortcut(StartupLnkPath(), exe, "--minimized",
                    Path.GetDirectoryName(exe), "IntelByte — screen privacy shield");
                _ui.Foot = "Opens to tray when Windows starts.";
            }
            else
            {
                var lnk = StartupLnkPath();
                if (File.Exists(lnk)) File.Delete(lnk);
                _ui.Foot = "Won’t start with Windows.";
            }
            _ui.Invalidate();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not update auto-start:\n" + ex.Message, "IntelByte",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _ui.Startup = StartupEnabled();
            _ui.Invalidate();
        }
    }

    private static void CreateShortcut(string path, string target, string args, string workdir, string desc)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path)) File.Delete(path);

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) throw new InvalidOperationException("Windows Script Host unavailable.");
        var shell = Activator.CreateInstance(shellType);
        var sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
        var t = sc.GetType();
        t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
        t.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { args });
        t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workdir });
        t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
        t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { desc });
        if (!string.IsNullOrEmpty(args) && args.IndexOf("--minimized", StringComparison.OrdinalIgnoreCase) >= 0)
            t.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, sc, new object[] { 7 });
        t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
    }

    private void RunBg(string[][] commands, Action done)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            foreach (var c in commands)
            {
                try { Program.RunCli(_node, _bin, _app, c); }
                catch {}
            }
            try { BeginInvoke(done); } catch {}
        });
    }

    private void RefreshAsync(bool full)
    {
        if (_refreshing) return;
        _refreshing = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                var status = Program.RunCli(_node, _bin, _app, new[] { "status" });
                var list = Program.RunCli(_node, _bin, _app, new[] { "list", "--reveal" });
                try { BeginInvoke((Action)delegate { if (!_updateInstalling) ApplyState(status, list); }); }
                catch {}
            }
            finally { _refreshing = false; }
        });
    }

    private void ApplyState(string status, string list)
    {
        var running = IsShieldUp(status);
        _running = running;
        _ui.Big = running ? "ON" : "OFF";
        var restart = running ? RestartHint(status) : null;
        _ui.Sub = restart ?? (running ? "Masking email & phone on stream." : "Click ON to start protecting.");
        var rows = ParseList(list);
        _ui.SetRows(rows);
        _ui.Status = running ? "On" : "Off";
        _ui.Count = rows.Count.ToString();
        _ui.Connected = running ? LabelsFor(ReadStatusIds("connected")) : new string[0];
        if (!_busy) _ui.Foot = "";
        _ui.Invalidate();
    }

    private static readonly Dictionary<string, string> AppLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "discord", "Discord" }, { "discordptb", "Discord PTB" }, { "discordcanary", "Discord Canary" },
        { "brave", "Brave" }, { "chrome", "Chrome" }, { "edge", "Edge" }, { "msedge", "Edge" },
        { "firefox", "Firefox" }, { "opera", "Opera" }, { "operagx", "Opera GX" }, { "vivaldi", "Vivaldi" },
        { "vscode", "VS Code" }, { "slack", "Slack" }, { "spotify", "Spotify" }, { "signal", "Signal" },
    };

    private static string StatusPath
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "intelbyte", "status.json"); }
    }

    // Shield writes %APPDATA%\intelbyte\status.json with e.g. "connected": ["discord","brave"],
    // "unprotected": ["chrome"] (browsers open WITHOUT the debug port).
    private static string[] ReadStatusIds(string key)
    {
        try
        {
            if (!File.Exists(StatusPath)) return new string[0];
            var json = File.ReadAllText(StatusPath);
            var m = Regex.Match(json, "\"" + key + @"""\s*:\s*\[([^\]]*)\]");
            if (!m.Success) return new string[0];
            var list = new List<string>();
            foreach (Match id in Regex.Matches(m.Groups[1].Value, "\"([^\"]+)\""))
            {
                if (!list.Contains(id.Groups[1].Value)) list.Add(id.Groups[1].Value);
                if (list.Count >= 6) break;
            }
            return list.ToArray();
        }
        catch { return new string[0]; }
    }

    private static string LabelFor(string id)
    {
        string label;
        if (AppLabels.TryGetValue(id, out label)) return label;
        return id.Length > 0 ? char.ToUpperInvariant(id[0]) + id.Substring(1) : id;
    }

    private static string[] LabelsFor(string[] ids)
    {
        var list = new List<string>();
        foreach (var id in ids)
        {
            var l = LabelFor(id);
            if (!list.Contains(l)) list.Add(l);
            if (list.Count >= 4) break;
        }
        return list.ToArray();
    }

    private void PollStatus()
    {
        if (IsDisposed || Disposing) return;
        var unprot = _running ? ReadStatusIds("unprotected") : new string[0];
        if (_running) _ui.Connected = LabelsFor(ReadStatusIds("connected"));
        var labels = new string[unprot.Length];
        for (var i = 0; i < unprot.Length; i++) labels[i] = LabelFor(unprot[i]);
        _ui.SetUnprotected(unprot, labels);

        // Tray notification once per newly unprotected browser
        var fresh = new List<string>();
        foreach (var id in unprot) if (_notifiedUnprot.Add(id)) fresh.Add(id);
        var gone = new List<string>();
        foreach (var id in _notifiedUnprot) if (Array.IndexOf(unprot, id) < 0) gone.Add(id);
        foreach (var id in gone) _notifiedUnprot.Remove(id);
        if (fresh.Count > 0 && _tray != null && !QuietTest.IsActive())
        {
            var names = LabelsFor(fresh.ToArray());
            var who = string.Join(" and ", names);
            _balloonReopenIds = unprot;
            try
            {
                _tray.ShowBalloonTip(6000, who + " is not protected",
                    who + " was opened without IntelByte, so your info is NOT hidden there. Click to reopen it protected (tabs are restored).",
                    ToolTipIcon.Warning);
            }
            catch {}
        }

        // Keep all-users browser shortcuts wired (needs the elevated Admin Guard)
        if (_running && !_wiring && (_lastWireTick == 0 || unchecked(Environment.TickCount - _lastWireTick) > 60000 || fresh.Count > 0))
        {
            _lastWireTick = Environment.TickCount;
            _wiring = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (!NetGuardClient.IsGuardUsable()) return;
                    var cfgPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "intelbyte", "config.json");
                    if (File.Exists(cfgPath)) ShortcutWiring.WireAllViaGuard(File.ReadAllText(cfgPath));
                }
                catch {}
                finally { _wiring = false; }
            });
        }
    }

    private void ReopenProtected(string[] ids)
    {
        if (ids == null || ids.Length == 0) return;
        var cmds = new string[ids.Length][];
        for (var i = 0; i < ids.Length; i++) cmds[i] = new[] { "relaunch", ids[i] };
        _ui.Foot = "Reopening " + string.Join(" and ", LabelsFor(ids)) + " with protection…";
        _ui.Invalidate();
        RunBg(cmds, delegate
        {
            _ui.Foot = "";
            PollStatus();
            RefreshAsync(false);
        });
    }

    private static bool IsShieldUp(string status)
    {
        if (string.IsNullOrEmpty(status)) return false;
        if (status.IndexOf("IB_STATE=running", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (status.IndexOf("IB_STATE=stopped", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (status.IndexOf("IB_STATE=failed", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        return status.IndexOf("running", StringComparison.OrdinalIgnoreCase) >= 0
            && status.IndexOf("Not running", StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static string FailHint(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.IndexOf("IB_STATE=failed", StringComparison.OrdinalIgnoreCase) >= 0
            || text.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase) >= 0
            || text.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
            return "Could not start the shield. Close IntelByte and try ON again.";
        return null;
    }

    private static string RestartHint(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.IndexOf("RUNNING UNPROTECTED", StringComparison.OrdinalIgnoreCase) >= 0
            || text.IndexOf("running unprotected", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            if (text.IndexOf("Brave", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Brave is being reopened with masking enabled.";
            return "The unprotected app is being reopened with masking enabled.";
        }
        return null;
    }

    private static List<RowData> ParseList(string list)
    {
        var rows = new List<RowData>();
        if (string.IsNullOrEmpty(list)) return rows;
        var type = "";
        var lines = list.Replace("\r", "").Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var t = line.Trim();
            if (t.StartsWith("Protected email")) { type = "Email"; continue; }
            if (t.StartsWith("Protected phone")) { type = "Phone"; continue; }
            if (t.StartsWith("Protected custom")) { type = "Custom"; continue; }
            var arrow = line.IndexOf("→");
            if (arrow < 0) arrow = line.IndexOf("->");
            if (arrow >= 0 && type.Length > 0)
            {
                var left = line.Substring(0, arrow).Trim();
                var right = line.Substring(arrow + 1).Trim();
                if (right.StartsWith(">")) right = right.Substring(1).Trim();
                if (left.Length == 0) continue;
                rows.Add(new RowData { Type = type, Real = left, Fake = right });
            }
        }
        return rows;
    }

    private void SetBusy(bool busy, string msg)
    {
        _busy = busy;
        _ui.Busy = busy;
        if (msg.Length > 0)
        {
            _ui.Foot = msg;
            _ui.Sub = msg;
        }
        else
        {
            _ui.Foot = "";
            _ui.Sub = _running ? "Masking email & phone on stream." : "Click ON to start protecting.";
        }
        _ui.Invalidate();
    }
}
