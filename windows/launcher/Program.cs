using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    private const int AttachParentProcess = -1;

    internal static bool NoVaultReads;

    // Child node processes must not inherit variables that make node load extra code.
    private static void CleanNodeEnv(ProcessStartInfo psi)
    {
        foreach (var k in new[] { "NODE_OPTIONS", "NODE_PATH", "NODE_REPL_EXTERNAL_MODULE" })
            if (psi.EnvironmentVariables.ContainsKey(k)) psi.EnvironmentVariables.Remove(k);
        if (NoVaultReads) psi.EnvironmentVariables["INTELBYTE_NO_VAULT_READS"] = "1";
    }

    internal static string AppVersion
    {
        get
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var info = (AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                    asm, typeof(AssemblyInformationalVersionAttribute));
                if (info != null && !string.IsNullOrEmpty(info.InformationalVersion))
                    return info.InformationalVersion;
                return asm.GetName().Version != null ? asm.GetName().Version.ToString(3) : "0.0.0";
            }
            catch { return "0.0.0"; }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    private static bool HasVisibleSetupWindow(int pid)
    {
        var found = false;
        try
        {
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint wpid;
                GetWindowThreadProcessId(hWnd, out wpid);
                if ((int)wpid != pid) return true;
                if (!IsWindowVisible(hWnd)) return true;
                var sb = new StringBuilder(128);
                if (GetWindowText(hWnd, sb, sb.Capacity) <= 0) return true;
                var title = sb.ToString().Trim();
                if (string.Equals(title, "IntelByte Setup", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(title, "IntelByte Update", StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch {}
        return found;
    }

    private static bool HasSetupManifestResources(string exePath)
    {
        try
        {
            var fi = new FileInfo(exePath);
            if (!fi.Exists || fi.Length < 1024 * 1024) return false;
            var asm = Assembly.ReflectionOnlyLoadFrom(exePath);
            var names = asm.GetManifestResourceNames();
            var hasPayload = false;
            var hasMark = false;
            for (var i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], "IntelByteSetup.Payload.zip", StringComparison.OrdinalIgnoreCase)) hasPayload = true;
                else if (string.Equals(names[i], "IntelByteSetup.Mark.png", StringComparison.OrdinalIgnoreCase)) hasMark = true;
            }
            return hasPayload && hasMark;
        }
        catch { return false; }
    }

    private static bool VerifyUpgradeCaller(int setupPid)
    {
        if (setupPid <= 4) return false;
        var info = NetGuard.DescribePid(setupPid, "prepare-upgrade");
        if (info == null || string.IsNullOrEmpty(info.Path) || !File.Exists(info.Path)) return false;

        var selfExe = Assembly.GetExecutingAssembly().Location ?? "";
        if (!string.IsNullOrEmpty(selfExe) && NetGuard.VerifyAuthenticodePublisher(selfExe, null))
        {
            // Release build (signed): require caller to carry a valid Authenticode signature
            // from the exact same publisher certificate subject.
            try
            {
                if (!NetGuard.VerifyAuthenticodePublisher(info.Path, null)) return false;
                var selfCert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(selfExe);
                var callerCert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(info.Path);
                if (selfCert == null || callerCert == null) return false;
                var s1 = selfCert.Subject ?? "";
                var s2 = callerCert.Subject ?? "";
                return s1.Length > 0 && string.Equals(s1, s2, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // Unsigned dev/sandbox build: require a visible IntelByte Setup/Update window
        // AND the real embedded IntelByteSetup payload manifest resources.
        return HasVisibleSetupWindow(setupPid) && HasSetupManifestResources(info.Path);
    }

    private static int HandlePrepareUpgrade(string pidArg)
    {
        var setupPid = 0;
        if (!string.IsNullOrEmpty(pidArg)) int.TryParse(pidArg.Trim(), out setupPid);
        if (setupPid <= 4)
        {
            try
            {
                var me = NetGuard.DescribePid(Process.GetCurrentProcess().Id, "upgrade-self");
                if (me != null && me.ParentPid > 4) setupPid = me.ParentPid;
            }
            catch {}
        }

        if (!VerifyUpgradeCaller(setupPid))
            return 2;

        // Verified IntelByte Setup: notify the SYSTEM guard directly (authenticated as our own binary)
        // so AppWatchdog enters upgrade grace and does not fire Tamper Protection or relaunch us.
        var resp = NetGuardClient.SendCommand("UPGRADE|120", 1200);
        if (resp == null || !resp.StartsWith("OK|", StringComparison.Ordinal))
            NetGuardClient.SayBye();

        // Ask the running tray app to exit cleanly and release its file handles & oplocks.
        try
        {
            NativeMethods.PostMessage(new IntPtr(NativeMethods.HWND_BROADCAST),
                AppWindow.WmUpgradeQuitIntelByte, IntPtr.Zero, IntPtr.Zero);
        }
        catch {}
        try
        {
            EventWaitHandle ev;
            if (EventWaitHandle.TryOpenExisting(@"Local\IntelByte_UpgradeQuit_v1", out ev)) { ev.Set(); ev.Dispose(); }
        }
        catch {}
        return 0;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args != null && args.Length > 0)
        {
            var first = args[0];
            if (first == "--guard") return NetGuard.RunGuardService();
            if (first == "--install-guard") return NetGuard.InstallGuardTaskElevated();
            if (first == "--uninstall-guard") return NetGuard.UninstallGuardTaskElevated();
            if (first == "--register-test-tool") return QuietTest.Register(args.Length > 1 ? args[1] : null);
            if (first == "--quiet-for") return QuietTest.SetQuietFor(args.Length > 1 ? args[1] : null);
            if (first == "--restore-net-elevated") return NetGuard.RestoreNetworkDirect() ? 0 : 1;
            if (first == "restore-net")
            {
                // From the command line this must be the user's decision (UAC): otherwise any
                // program could undo the kill-switch right after a stealer was caught.
                if (NetGuard.IsElevated()) return NetGuard.RestoreNetworkDirect() ? 0 : 1;
                return NetGuard.TriggerElevatedSelf("--restore-net-elevated") ? 0 : 1;
            }
            if (first == "--prepare-upgrade")
            {
                return HandlePrepareUpgrade(args.Length > 1 ? args[1] : null);
            }
            if (first == "--quit")
            {
                // Graceful stop for installers/scripts (the app's process can't be killed by
                // ordinary programs — see SelfDefense).
                try
                {
                    NativeMethods.PostMessage(new IntPtr(NativeMethods.HWND_BROADCAST),
                        AppWindow.WmQuitIntelByte, IntPtr.Zero, IntPtr.Zero);
                }
                catch {}
                try
                {
                    EventWaitHandle ev;
                    if (EventWaitHandle.TryOpenExisting(@"Local\IntelByte_Quit_v1", out ev)) { ev.Set(); ev.Dispose(); }
                }
                catch {}
                return 0;
            }
        }

        var root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        var node = Path.Combine(root, "node", "node.exe");
        var app = Path.Combine(root, "app");
        var bin = Path.Combine(app, "bin", "intelbyte.js");
        // Prefer the guard-protected shield copy; if the guard exists but its copy is
        // outdated, keep the shield away from browser databases until it's refreshed.
        var userNode = node; var userApp = app; var userBin = bin;
        if (!ShieldTrust.ResolveTrusted(root, ref node, ref app, ref bin) && ShieldTrust.GuardInstalled)
            NoVaultReads = true;
        if (!File.Exists(node) || !File.Exists(bin)) { node = userNode; app = userApp; bin = userBin; }

        if (!File.Exists(node) || !File.Exists(bin))
        {
            MessageBox.Show(
                "IntelByte install is broken.\n\nRe-run IntelByte-Setup.exe.",
                "IntelByte", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        var minimized = false;
        var passthrough = new List<string>();
        foreach (var a in args)
        {
            if (a == "--minimized" || a == "/min" || a == "-m") minimized = true;
            else if (a == PackageEscape.Marker || a == "--after-tamper") { }
            else passthrough.Add(a);
        }
        if (passthrough.Count > 0) return RunCliConsole(node, bin, app, passthrough.ToArray());

        // GUI only: never run inside another app's MSIX package (decoys would be virtualized)
        if (PackageEscape.TryRelaunchOutsidePackage(args))
        {
            // Only step aside once the clean copy is really up (it takes the single-instance
            // mutex); if it never shows, keep running here rather than leaving no protection.
            for (var i = 0; i < 40; i++)
            {
                Mutex existing;
                if (Mutex.TryOpenExisting("IntelByte_SingleInstance_v1", out existing)) { existing.Dispose(); return 0; }
                Thread.Sleep(200);
            }
        }

        bool createdNew;
        var mutex = new Mutex(true, "IntelByte_SingleInstance_v1", out createdNew);
        if (!createdNew)
        {
            try
            {
                NativeMethods.PostMessage(new IntPtr(NativeMethods.HWND_BROADCAST),
                    AppWindow.WmShowIntelByte, IntPtr.Zero, IntPtr.Zero);
            }
            catch {}
            return 0;
        }

        SelfDefense.HardenProcess();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        DwmChrome.ForceAppDark();
        try
        {
            var win = new AppWindow(node, bin, app, minimized);
            Application.Run(win);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "IntelByte could not start:\n\n" + ex.Message,
                "IntelByte",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
        GC.KeepAlive(mutex);
        return 0;
    }

    internal static string RunCli(string node, string bin, string app, string[] args)
    {
        var full = new string[args.Length + 1];
        full[0] = bin;
        Array.Copy(args, 0, full, 1, args.Length);

        var psi = new ProcessStartInfo
        {
            FileName = node,
            Arguments = QuoteArgs(full),
            WorkingDirectory = app,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["INTELBYTE_APP_ROOT"] = app;
        psi.EnvironmentVariables["INTELBYTE_NODE"] = node;
        psi.EnvironmentVariables["NO_COLOR"] = "1";
        CleanNodeEnv(psi);

        try
        {
            using (var proc = Process.Start(psi))
            {
                if (proc == null) return "";
                var output = new StringBuilder();
                var error = new StringBuilder();
                proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (output) output.AppendLine(e.Data);
                };
                proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (error) error.AppendLine(e.Data);
                };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                if (!proc.WaitForExit(45000))
                {
                    try { proc.Kill(); } catch {}
                    try { proc.WaitForExit(2000); } catch {}
                    return "ERROR: timed out";
                }
                return output.ToString() + error.ToString();
            }
        }
        catch (Exception ex)
        {
            return "ERROR: " + ex.Message;
        }
    }

    private static int RunCliConsole(string node, string bin, string app, string[] args)
    {
        if (!AttachConsole(AttachParentProcess)) AllocConsole();

        var full = new string[args.Length + 1];
        full[0] = bin;
        Array.Copy(args, 0, full, 1, args.Length);

        var psi = new ProcessStartInfo
        {
            FileName = node,
            Arguments = QuoteArgs(full),
            WorkingDirectory = app,
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        psi.EnvironmentVariables["INTELBYTE_APP_ROOT"] = app;
        psi.EnvironmentVariables["INTELBYTE_NODE"] = node;
        CleanNodeEnv(psi);

        using (var proc = Process.Start(psi))
        {
            if (proc == null) return 1;
            proc.WaitForExit();
            return proc.ExitCode;
        }
    }

    private static string QuoteArgs(string[] parts)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(Quote(parts[i]));
        }
        return sb.ToString();
    }

    internal static string Quote(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        if (value.IndexOf(' ') < 0 && value.IndexOf('"') < 0) return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    internal static Icon LoadIcon(int size)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("intelbyte.ico"))
            {
                if (s == null) return null;
                return new Icon(s, new Size(size, size));
            }
        }
        catch { return null; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    // Tray icon: the DPI-matched small frame (16 @100 %, 20 @125 %, 24 @150 %), recoloured to near-black when the
    // taskbar uses the light theme (the white mark would vanish there).
    internal static Icon LoadTrayIcon()
    {
        var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        var ico = LoadIcon(size);
        if (ico == null || !TaskbarIsLight()) return ico;
        try
        {
            using (var src = ico.ToBitmap())
            using (var dark = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                for (var y = 0; y < src.Height; y++)
                    for (var x = 0; x < src.Width; x++)
                    {
                        var c = src.GetPixel(x, y);
                        dark.SetPixel(x, y, Color.FromArgb(c.A, 18, 18, 22));
                    }
                var h = dark.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { DestroyIcon(h); }
            }
        }
        catch { return ico; }
    }

    private static bool TaskbarIsLight()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                var v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                return v is int && (int)v == 1;
            }
        }
        catch { return false; }
    }

    internal static Icon LoadIconFull()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("intelbyte.ico"))
            {
                if (s == null) return null;
                return new Icon(s);
            }
        }
        catch { return null; }
    }

    // Plain white IntelByte mark on transparent (no backing disc) for in-app UI
    internal static Image LoadMark()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("intelbyte-mark.png"))
            {
                if (s == null) return LoadLogo();
                using (var tmp = Image.FromStream(s))
                {
                    return new Bitmap(tmp);
                }
            }
        }
        catch { return LoadLogo(); }
    }

    internal static Image LoadLogo()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("intelbyte-logo.png"))
            {
                if (s == null) return null;
                using (var tmp = Image.FromStream(s))
                {
                    return new Bitmap(tmp);
                }
            }
        }
        catch { return null; }
    }

    internal static Font LoadUiFont(float size, int weight = 400)
    {
        // Window layout uses fixed pixel rects (AutoScaleMode.None + PerMonitorV2 manifest),
        // so convert point sizes to 96-DPI pixels (pt * 4/3) to prevent 125%/150% Windows 11
        // scaling from overflowing buttons, badges, and footer labels.
        var px = size * (96f / 72f);
        try
        {
            PrivateFontCollection col;
            if (weight >= 600) col = EnsureUiFont(ref _uiSemi, ref _uiSemiPin, "Inter-SemiBold.ttf");
            else if (weight >= 500) col = EnsureUiFont(ref _uiMed, ref _uiMedPin, "Inter-Medium.ttf");
            else col = EnsureUiFont(ref _uiReg, ref _uiRegPin, "Inter-Regular.ttf");

            if (col != null && col.Families.Length > 0)
                return new Font(col.Families[0], px, FontStyle.Regular, GraphicsUnit.Pixel);
        }
        catch {}
        return new Font(weight >= 500 ? "Segoe UI Semibold" : "Segoe UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    private static PrivateFontCollection _uiReg, _uiMed, _uiSemi;
    private static GCHandle _uiRegPin, _uiMedPin, _uiSemiPin;

    private static PrivateFontCollection EnsureUiFont(ref PrivateFontCollection col, ref GCHandle pin, string resourceName)
    {
        if (col != null) return col;
        var asm = Assembly.GetExecutingAssembly();
        using (var s = asm.GetManifestResourceStream(resourceName))
        {
            if (s == null) return null;
            var buf = new byte[s.Length];
            var read = 0;
            while (read < buf.Length)
            {
                var n = s.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            col = new PrivateFontCollection();
            col.AddMemoryFont(pin.AddrOfPinnedObject(), read);
            return col;
        }
    }

    internal static Font LoadDetectiveFont(float size, FontStyle style = FontStyle.Regular)
    {
        var px = size * (96f / 72f);
        try
        {
            EnsureDetective();
            if (_detective == null || _detective.Families.Length == 0)
                return new Font("Courier New", px, style, GraphicsUnit.Pixel);
            return new Font(_detective.Families[0], px, style, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Courier New", px, style, GraphicsUnit.Pixel);
        }
    }

    private static PrivateFontCollection _detective;
    private static GCHandle _detectivePin;

    private static void EnsureDetective()
    {
        if (_detective != null) return;
        var asm = Assembly.GetExecutingAssembly();
        using (var s = asm.GetManifestResourceStream("SpecialElite-Regular.ttf"))
        {
            if (s == null) return;
            var buf = new byte[s.Length];
            s.Read(buf, 0, buf.Length);
            _detectivePin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            _detective = new PrivateFontCollection();
            _detective.AddMemoryFont(_detectivePin.AddrOfPinnedObject(), buf.Length);
        }
    }
}
