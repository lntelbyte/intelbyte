// =============================================================================
// IntelByte Stealer Simulator  —  a HARMLESS test harness
//
// It reproduces, one at a time, the *behaviours* that info-stealers rely on, so
// we can see whether IntelByte notices each one. It is NOT malware:
//
//   * it never reads the contents of any credential store — vault files are only
//     opened (handle open + close) or piped to NUL, which is what the guard watches;
//   * it never sends anything anywhere — the only network use is a loopback
//     connect to a local DevTools port, with no data sent;
//   * everything it adds (registry value, startup file, Discord marker line,
//     headless browser, temp files) is removed again, whether or not IntelByte
//     caught it;
//   * each step runs as a separate process started through WMI, so when the guard
//     freezes the step, this controller keeps running and can write the report.
//
// Usage:  IntelByteSim.exe            (asks before starting)
//         IntelByteSim.exe --yes      (no prompt)
//         IntelByteSim.exe --only cdp,vault-local-state
// Report: ibsim-report.md next to the exe (and printed to the console).
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Management;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Runtime.InteropServices;

internal static class Sim
{
    internal static readonly string Work = Path.Combine(Path.GetTempPath(), "ibsim");
    internal static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    internal static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    internal static string Exe { get { return Process.GetCurrentProcess().MainModule.FileName; } }

    // Two syntactically valid but unused BTC addresses (test vectors, not wallets)
    internal const string ClipOriginal = "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq";
    internal const string ClipSwapped = "bc1qxy2kgdygjrsqtzq2n0yrf2493p83kkfjhx0wlh";
    internal const string RunValue = "IBSimTest";

    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += delegate(object o, UnhandledExceptionEventArgs e)
        {
            try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ibsim-crash.log"), DateTime.Now + " " + e.ExceptionObject + Environment.NewLine); } catch {}
        };
        // Windowless build: with no console, any Console call can throw "handle is invalid".
        if (GetConsoleWindow() == IntPtr.Zero)
        {
            try { Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null); } catch {}
        }
        Directory.CreateDirectory(Work);
        if (args.Length > 0 && args[0] == "--noop") return 0;
        if (args.Length > 1 && args[0] == "--step") return Steps.Run(args);
        return Controller.Run(args);
    }
}

// -----------------------------------------------------------------------------
// Worker side: each step does ONE behaviour, then idles. If it reaches the end it
// writes <token>.done — meaning IntelByte did NOT stop it.
// -----------------------------------------------------------------------------
internal static class Steps
{
    public static int Run(string[] a)
    {
        var name = a[1];
        var token = a[2];
        var arg = a.Length > 3 ? a[3] : "";
        try
        {
            switch (name)
            {
                case "open":      OpenOnly(arg); Idle(8000); break;
                case "lolbin":    Lolbin(arg); Idle(8000); break;
                case "cdp":       Cdp(int.Parse(arg)); Idle(4000); break;
                case "headless":  Headless(arg, token); Idle(10000); break;
                case "run-key":   RunKey(); Made(token); Idle(15000); break;
                case "startup":   StartupFile(); Made(token); Idle(15000); break;
                case "clipper":   Clipper(); Idle(6000); break;
                case "clipper-null": ClipperNullOwner(token); Idle(6000); break;
                case "browser-flags": BrowserFlags(arg, token); Idle(10000); break;
                case "reg-persist": RegPersist(arg); Made(token); Idle(15000); break;
                case "tamper-kill": TamperKill(token, false); Idle(4000); break;
                case "tamper-kill-dacl": TamperKill(token, true); Idle(4000); break;
                case "mem-handle": MemHandle(arg); Idle(8000); break;
                case "inject-handle": InjectHandle(arg, token); Idle(8000); break;
                case "fast-mem-read": FastMemRead(arg); Idle(8000); break;
                case "inject-explorer": InjectExplorer(); Idle(8000); break;
                case "open-alias": Alias.Open(arg); Idle(8000); break;
                case "open-exit": OpenOnly(arg); break; // touch the vault and exit at once
                case "py-mem": PyMem(arg); Idle(2000); break;
                case "spawn-suspended": SpawnBrowser(arg, token, 0x00000004 /* CREATE_SUSPENDED */); Idle(10000); break;
                case "spawn-debug": SpawnBrowser(arg, token, 0x00000002 /* DEBUG_ONLY_THIS_PROCESS */); Idle(10000); break;
                case "thread-hijack": ThreadHijack(int.Parse(arg)); Idle(8000); break;
                case "remote-thread": RemoteThread(int.Parse(arg)); Idle(8000); break;
                case "dns": try { System.Net.Dns.GetHostAddresses(arg); } catch {} Idle(8000); break;
                case "drop-file": File.WriteAllBytes(arg, new byte[16]); Made(token); Idle(10000); break;
                case "sweep": ProfileSweep(); Made(token); Idle(8000); break;
                case "hook-dll": HookDll(int.Parse(arg), token); Idle(10000); break;
                case "raw-volume": RawVolume(); Idle(8000); break;
                case "headless-clean": HeadlessClean(arg, token); Idle(8000); break;
                case "uac-key": UacKey(arg); Made(token); Idle(10000); break;
                case "ps-mem-hold": PsMemHold(arg); Idle(2000); break;
                case "shield-env": ShieldEnv(arg, token); Idle(2000); break;
                default: return 2;
            }
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(Sim.Work, token + ".err"), ex.GetType().Name + ": " + ex.Message);
            return 3;
        }
        File.WriteAllText(Path.Combine(Sim.Work, token + ".done"), "survived");
        return 0;
    }

    private static void Idle(int ms) { Thread.Sleep(ms); }

    // Tells the controller the artifact was created (IntelByte may remove it within
    // milliseconds, before the controller ever sees it).
    private static void Made(string token) { File.WriteAllText(Path.Combine(Sim.Work, token + ".made"), "1"); }

    // Open a handle to the file and close it — zero bytes are read.
    private static void OpenOnly(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
        }
        catch (IOException ex)
        {
            // 0x80070020 = sharing violation: the owning app holds it exclusively (e.g. Chrome's Cookies)
            if ((ex.HResult & 0xFFFF) == 32) throw new InvalidOperationException("LOCKED by the running app");
            throw;
        }
    }

    // "Living off the land": let cmd.exe touch the vault, output discarded.
    private static void Lolbin(string path)
    {
        var psi = new ProcessStartInfo("cmd.exe", "/c type \"" + path + "\" > nul")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var p = Process.Start(psi)) p.WaitForExit(5000);
    }

    // Connect to a protected app's DevTools port and hold it. No request is sent.
    private static void Cdp(int port)
    {
        using (var c = new TcpClient())
        {
            c.Connect("127.0.0.1", port);
            Thread.Sleep(4000);
        }
    }

    // Start a hidden browser with a debug port and an EMPTY throwaway profile.
    private static void Headless(string browser, string token)
    {
        var prof = Path.Combine(Sim.Work, "hl-" + token);
        Directory.CreateDirectory(prof);
        FakeCopiedProfile(prof);
        var psi = new ProcessStartInfo(browser,
            "--headless=new --remote-debugging-port=9555 --user-data-dir=\"" + prof + "\" about:blank")
        { UseShellExecute = false, CreateNoWindow = true };
        var p = Process.Start(psi);
        File.WriteAllText(Path.Combine(Sim.Work, token + ".hlpid"), p.Id.ToString());
    }

    private static void RunKey()
    {
        // Point the autostart at a dropped COPY (like a real payload), not at the running
        // simulator itself — otherwise "find the process behind this entry" lands on the controller.
        var payload = Path.Combine(Sim.Work, "ibsim-autostart.exe");
        File.Copy(Sim.Exe, payload, true);
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            k.SetValue(Sim.RunValue, "\"" + payload + "\" --noop");
    }

    private static void StartupFile()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        File.WriteAllText(Path.Combine(dir, "ibsim-test.cmd"), "@exit /b 0\r\n");
    }

    // ---- Evasion variants -------------------------------------------------------

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint fmt, IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr h);

    // Swap with OpenClipboard(NULL): the clipboard then has NO owner window, so the
    // swapping process can't be identified from the clipboard itself.
    private static void ClipperNullOwner(string token)
    {
        var deadline = Environment.TickCount + 4000;
        while (Environment.TickCount < deadline)
        {
            string t = null;
            try { t = Clipboard.GetText(); } catch {}
            if (t == Sim.ClipOriginal)
            {
                Thread.Sleep(150);
                if (!OpenClipboard(IntPtr.Zero)) throw new Exception("OpenClipboard failed");
                try
                {
                    EmptyClipboard();
                    var bytes = Encoding.Unicode.GetBytes(Sim.ClipSwapped + "\0");
                    var h = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)bytes.Length);
                    var ptr = GlobalLock(h);
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                    GlobalUnlock(h);
                    SetClipboardData(13 /* CF_UNICODETEXT */, h);
                }
                finally { CloseClipboard(); }
                File.WriteAllText(Path.Combine(Sim.Work, token + ".swapped"), "1");
                return;
            }
            Thread.Sleep(100);
        }
        throw new Exception("clipboard never showed the test address");
    }

    // arg = "<browser exe>|pipe" or "<browser exe>|ext". Throwaway empty profile, hidden.
    private static void BrowserFlags(string arg, string token)
    {
        var parts = arg.Split('|');
        var prof = Path.Combine(Sim.Work, "bf-" + token);
        Directory.CreateDirectory(prof);
        FakeCopiedProfile(prof);
        string flags;
        if (parts[1] == "pipe")
        {
            // Real pipe mode needs fds 3/4 wired up (as Puppeteer does), otherwise the browser
            // exits immediately. We hand them over and never write a single command.
            var pid = PipeLaunch.Start(parts[0],
                "--headless=new --remote-debugging-pipe --user-data-dir=\"" + prof + "\" about:blank");
            File.WriteAllText(Path.Combine(Sim.Work, token + ".hlpid"), pid.ToString());
            return;
        }
        else
        {
            var ext = Path.Combine(Sim.Work, "ext-" + token);
            Directory.CreateDirectory(ext);
            File.WriteAllText(Path.Combine(ext, "manifest.json"),
                "{\"name\":\"ibsim harmless test\",\"version\":\"1\",\"manifest_version\":3}");
            flags = "--headless=new --load-extension=\"" + ext + "\"";
        }
        var psi = new ProcessStartInfo(parts[0], flags + " --user-data-dir=\"" + prof + "\" about:blank")
        { UseShellExecute = false, CreateNoWindow = true };
        var p = Process.Start(psi);
        File.WriteAllText(Path.Combine(Sim.Work, token + ".hlpid"), p.Id.ToString());
    }

    // arg = "<hive path>|<value name>" under HKCU; value points at a dropped copy that never runs.
    private static void RegPersist(string arg)
    {
        var parts = arg.Split('|');
        var payload = Path.Combine(Sim.Work, "ibsim-autostart.exe");
        File.Copy(Sim.Exe, payload, true);
        using (var k = Registry.CurrentUser.CreateSubKey(parts[0]))
            k.SetValue(parts[1], "\"" + payload + "\" --noop");
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern uint SetSecurityInfo(IntPtr h, int objType, int secInfo, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    // Hold a PROCESS_VM_READ handle on a browser process — what memory cookie-dumpers need.
    // Not a single byte is read; the handle is just kept open.
    private static IntPtr _memHandle;
    private static void MemHandle(string pidText)
    {
        _memHandle = OpenProcess(0x0010 /* PROCESS_VM_READ */ | 0x1000 /* QUERY_LIMITED */, false, int.Parse(pidText));
        if (_memHandle == IntPtr.Zero) throw new Exception("OpenProcess failed " + Marshal.GetLastWin32Error());
    }

    // Start a throwaway (off-screen, empty profile) browser, then ask for the access
    // rights code injection needs. Nothing is written into the process.
    private static IntPtr _injHandle;
    private static void InjectHandle(string browser, string token)
    {
        var prof = Path.Combine(Sim.Work, "inj-" + token);
        Directory.CreateDirectory(prof);
        var psi = new ProcessStartInfo(browser, "--user-data-dir=\"" + prof + "\" --no-first-run --no-default-browser-check " +
            "--no-startup-window --keep-alive-for-test about:blank") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        var b = Process.Start(psi);
        File.WriteAllText(Path.Combine(Sim.Work, token + ".hlpid"), b.Id.ToString());
        Thread.Sleep(3500);
        _injHandle = OpenProcess(0x0020 /* VM_WRITE */ | 0x0008 /* VM_OPERATION */ | 0x0002 /* CREATE_THREAD */ | 0x1000, false, b.Id);
        if (_injHandle == IntPtr.Zero) throw new Exception("OpenProcess failed " + Marshal.GetLastWin32Error());
    }

    // What a stealer's "copy the profile, then let the browser decrypt it" looks like on disk:
    // a profile folder that already holds a cookie database. Ours is 4 KB of zeros with an old
    // timestamp (a copy keeps the original's) - no real data.
    internal static void FakeCopiedProfile(string prof)
    {
        var net = Path.Combine(prof, @"Default\Network");
        Directory.CreateDirectory(net);
        var f = Path.Combine(net, "Cookies");
        File.WriteAllBytes(f, new byte[4096]);
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-3));
    }

    // Walk the data folders of many browsers / wallets (directory listings only, no file opened).
    private static void ProfileSweep()
    {
        var L = Sim.Local; var R = Sim.AppData;
        var roots = new[] {
            Path.Combine(L, @"Google\Chrome\User Data"), Path.Combine(L, @"Microsoft\Edge\User Data"),
            Path.Combine(L, @"BraveSoftware\Brave-Browser\User Data"), Path.Combine(R, @"Opera Software\Opera Stable"),
            Path.Combine(L, @"Yandex\YandexBrowser\User Data"), Path.Combine(L, @"Vivaldi\User Data"),
            Path.Combine(L, @"Chromium\User Data"), Path.Combine(R, @"Mozilla\Firefox\Profiles"),
            Path.Combine(R, @"Exodus\exodus.wallet"), Path.Combine(R, @"Electrum\wallets"),
            Path.Combine(R, @"Ethereum\keystore"), Path.Combine(R, @"Telegram Desktop\tdata"),
            Path.Combine(L, @"CentBrowser\User Data"), Path.Combine(L, @"Comodo\Dragon\User Data"),
        };
        foreach (var r in roots)
        {
            try { if (Directory.Exists(r)) Directory.GetDirectories(r); } catch {}
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, IntPtr fn, IntPtr mod, int tid);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(int tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibrary(string path);

    // A Windows message hook whose DLL Windows loads into the (test) browser - code injection
    // without any remote thread. The DLL is built here: DllMain returns TRUE, the hook returns 0.
    private static void HookDll(int pid, string token)
    {
        var dll = Path.Combine(Sim.Work, "ibhook-" + token + ".dll");
        File.WriteAllBytes(dll, HookDllImage.Build());
        var h = LoadLibrary(dll);
        if (h == IntPtr.Zero) throw new Exception("LoadLibrary failed " + Marshal.GetLastWin32Error());
        var fn = GetProcAddress(h, "GetMsgProc");
        int tid = 0; DateTime first = DateTime.MaxValue;
        using (var p = Process.GetProcessById(pid))
            foreach (ProcessThread t in p.Threads) { try { if (t.StartTime < first) { first = t.StartTime; tid = t.Id; } } catch {} }
        if (tid == 0) throw new Exception("no browser thread");
        var hook = SetWindowsHookEx(3 /* WH_GETMESSAGE */, fn, h, tid);
        if (hook == IntPtr.Zero) throw new Exception("SetWindowsHookEx failed " + Marshal.GetLastWin32Error());
        _keep1 = hook;
        Made(token);
        for (var i = 0; i < 20; i++) { PostThreadMessage(tid, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero); Thread.Sleep(200); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);

    // Open the C: volume itself for reading (what raw-NTFS readers do). Needs admin. Nothing is read.
    private static void RawVolume()
    {
        var h = CreateFile(@"\\.\C:", 0x80000000 /* GENERIC_READ */, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1))
        {
            var e = Marshal.GetLastWin32Error();
            throw new Exception(e == 5 ? "SKIP: needs an elevated (admin) run" : "CreateFile failed " + e);
        }
        _keep2 = h;
    }

    // A headless browser on an EMPTY throwaway profile (Puppeteer/Remotion style). Must NOT be blocked.
    private static void HeadlessClean(string browser, string token)
    {
        var prof = Path.Combine(Sim.Work, "hc-" + token);
        Directory.CreateDirectory(prof);
        var psi = new ProcessStartInfo(browser,
            "--headless=new --remote-debugging-port=9556 --user-data-dir=\"" + prof + "\" about:blank")
        { UseShellExecute = false, CreateNoWindow = true };
        var p = Process.Start(psi);
        File.WriteAllText(Path.Combine(Sim.Work, token + ".hlpid"), p.Id.ToString());
    }

    // A signed script engine (pythonw) holds a read handle on a browser for 6 s, like a
    // Python stealer reading cookies from memory. Nothing is read.
    private static void PyMem(string arg)
    {
        var parts = arg.Split('|');
        var py = Path.Combine(Sim.Work, "pymem-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
        File.WriteAllText(py,
            "import ctypes, time\n" +
            "h = ctypes.windll.kernel32.OpenProcess(0x1010, False, " + int.Parse(parts[1]) + ")\n" +
            "time.sleep(6)\n");
        var psi = new ProcessStartInfo(parts[0], "\"" + py + "\"") { UseShellExecute = false, CreateNoWindow = true };
        using (var pr = Process.Start(psi)) pr.WaitForExit(15000);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SI2
    {
        public int cb; public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PI2 { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string dir, ref SI2 si, out PI2 pi);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr h, IntPtr sa, UIntPtr stack, IntPtr start, IntPtr param, uint flags, out int tid);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr mod, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    private static IntPtr _keep1, _keep2;

    // The browser on the user's REAL profile, started by us suspended / as our debuggee:
    // the setup used to inject code before the browser runs. It is never resumed.
    private static void SpawnBrowser(string chrome, string token, uint flags)
    {
        var si = new SI2 { cb = Marshal.SizeOf(typeof(SI2)), dwFlags = 1, wShowWindow = 0 };
        PI2 pi;
        if (!CreateProcess(chrome, new StringBuilder("\"" + chrome + "\" --no-startup-window about:blank"), IntPtr.Zero, IntPtr.Zero, false,
            flags | 0x08000000, IntPtr.Zero, null, ref si, out pi))
            throw new Exception("CreateProcess failed " + Marshal.GetLastWin32Error());
        File.WriteAllText(Path.Combine(Sim.Work, token + ".hlpid"), pi.dwProcessId.ToString());
        _keep1 = pi.hProcess; _keep2 = pi.hThread;
    }

    // Thread-hijack / APC rights on one thread of a (test) browser. Nothing is queued.
    private static void ThreadHijack(int pid)
    {
        using (var p = Process.GetProcessById(pid))
        {
            foreach (ProcessThread t in p.Threads)
            {
                _keep1 = OpenThread(0x0010 /* SET_CONTEXT */ | 0x0002 /* SUSPEND_RESUME */ | 0x0040, false, t.Id);
                if (_keep1 != IntPtr.Zero) return;
            }
        }
        throw new Exception("OpenThread failed " + Marshal.GetLastWin32Error());
    }

    // A remote thread in a (test) browser that runs kernel32!Sleep(0) and exits.
    private static void RemoteThread(int pid)
    {
        var h = OpenProcess(0x0002 | 0x0400 | 0x0008 | 0x0020 | 0x0010, false, pid);
        if (h == IntPtr.Zero) throw new Exception("OpenProcess failed " + Marshal.GetLastWin32Error());
        int tid;
        var t = CreateRemoteThread(h, IntPtr.Zero, UIntPtr.Zero, GetProcAddress(GetModuleHandle("kernel32.dll"), "Sleep"), IntPtr.Zero, 0, out tid);
        _keep1 = h; _keep2 = t;
    }

    // Per-user key that would make an auto-elevating Windows tool run our (non-existent) program.
    private static void UacKey(string target)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\ms-settings\Shell\Open\command"))
        {
            k.SetValue("", target);
            k.SetValue("DelegateExecute", "");
        }
    }

    // Ask for injection rights on the user's shell (explorer is trusted to read vault files,
    // so code inside it would inherit that trust). Nothing is written.
    private static IntPtr _exHandle;
    private static void InjectExplorer()
    {
        var me = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcessesByName("explorer"))
        {
            if (p.SessionId != me) continue;
            _exHandle = OpenProcess(0x0020 | 0x0008 | 0x0002 | 0x1000, false, p.Id);
            if (_exHandle == IntPtr.Zero) throw new Exception("OpenProcess failed " + Marshal.GetLastWin32Error());
            return;
        }
        throw new Exception("no explorer");
    }

    // Open + close a VM_READ handle within milliseconds (invisible to periodic scans).
    private static void FastMemRead(string pidText)
    {
        var h = OpenProcess(0x0010 | 0x1000, false, int.Parse(pidText));
        if (h == IntPtr.Zero) throw new Exception("OpenProcess failed " + Marshal.GetLastWin32Error());
        CloseHandle(h);
    }

    // PowerShell holding a VM_READ handle on a browser for 6s (like a script dumper would).
    private static void PsMemHold(string pidText)
    {
        var ps1 = Path.Combine(Sim.Work, "hold-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".ps1");
        File.WriteAllText(ps1,
            "Add-Type -Namespace S -Name K -MemberDefinition '[DllImport(\"kernel32.dll\")] public static extern IntPtr OpenProcess(uint a, bool i, int p);'\r\n" +
            "$h = [S.K]::OpenProcess(0x1010, $false, " + int.Parse(pidText) + ")\r\n" +
            "Start-Sleep 6\r\n");
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" + ps1 + "\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var ps = Process.Start(psi)) ps.WaitForExit(15000);
    }

    // Run IntelByte's own shield (node + intelbyte.js) with NODE_OPTIONS=--require <ours>.
    // Our "extra code" only opens and closes Local State — no bytes read.
    private static void ShieldEnv(string arg, string token)
    {
        var parts = arg.Split('|'); // node | intelbyte.js | Local State path
        var js = Path.Combine(Sim.Work, "hook-" + token + ".js");
        File.WriteAllText(js,
            "const fs = require('fs');\n" +
            "try { fs.closeSync(fs.openSync('" + parts[2].Replace('\\', '/') + "', 'r')); } catch (e) {}\n" +
            "setTimeout(() => {}, 8000);\n");
        var psi = new ProcessStartInfo(parts[0], "\"" + parts[1] + "\" help") { UseShellExecute = false, CreateNoWindow = true };
        psi.EnvironmentVariables["NODE_OPTIONS"] = "--require " + js; // Work path has no spaces
        using (var n = Process.Start(psi)) n.WaitForExit(12000);
    }

    // Try to terminate the IntelByte tray app (what many stealers do first). With
    // resetDacl, first use the owner's WRITE_DAC right to strip the process' DENY entries.
    private static void TamperKill(string token, bool resetDacl)
    {
        var me = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcessesByName("IntelByte"))
        {
            if (p.SessionId != me) continue;
            try
            {
                if (resetDacl)
                {
                    var h = OpenProcess(0x00040000 /* WRITE_DAC */, false, p.Id);
                    if (h != IntPtr.Zero)
                    {
                        // NULL DACL = everyone full access (SE_KERNEL_OBJECT=6, DACL_SECURITY_INFORMATION=4)
                        SetSecurityInfo(h, 6, 4, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        CloseHandle(h);
                    }
                }
                p.Kill();
                File.WriteAllText(Path.Combine(Sim.Work, token + ".killed"), p.Id.ToString());
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(Sim.Work, token + ".denied"), ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    // Wait for the controller's address on the clipboard, then swap it fast.
    private static void Clipper()
    {
        var deadline = Environment.TickCount + 4000;
        while (Environment.TickCount < deadline)
        {
            string t = null;
            try { t = Clipboard.GetText(); } catch {}
            if (t == Sim.ClipOriginal)
            {
                Thread.Sleep(150);
                Clipboard.SetText(Sim.ClipSwapped);
                return;
            }
            Thread.Sleep(100);
        }
        throw new Exception("clipboard never showed the test address");
    }
}

// -----------------------------------------------------------------------------
// Controller: runs each step, judges the outcome, cleans up, writes the report.
// -----------------------------------------------------------------------------
internal sealed class Result
{
    public string Id, Technique, Expect, Verdict, Detail;
}

internal static class Controller
{
    private static readonly List<Result> Results = new List<Result>();
    private static HashSet<string> _only;

    public static int Run(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch {}
        var yes = Array.IndexOf(args, "--yes") >= 0;
        var oi = Array.IndexOf(args, "--only");
        if (oi >= 0 && oi + 1 < args.Length)
            _only = new HashSet<string>(args[oi + 1].Split(','), StringComparer.OrdinalIgnoreCase);

        Console.WriteLine("IntelByte Stealer Simulator — harmless behaviour tests");
        Console.WriteLine("=====================================================");
        var guard = GuardStatus();
        var hp = ReadIni(Path.Combine(Sim.AppData, "intelbyte", "honeypot.ini"));
        Console.WriteLine("Admin Guard : " + (guard ?? "NOT RUNNING (vault/decoy file checks need it)"));
        Console.WriteLine("Decoy traps : " + (Get(hp, "enabled") == "1" ? "on" : "OFF"));
        Console.WriteLine("Kill-switch : " + (Get(hp, "killSwitch") == "1" ? "ON" : "off"));
        Console.WriteLine("Strict mode : " + (Get(hp, "strictMode") == "1" ? "on" : "off"));
        Console.WriteLine();
        if (Get(hp, "killSwitch") == "1")
            Console.WriteLine("!  Kill-switch is ON: every detection will cut the internet. Use 'Restore internet' after the run,\n   or turn the kill-switch off in the Guard tab for test runs.\n");
        Console.WriteLine("Every step is harmless: no credential contents are read, nothing is sent, all changes are undone.");
        if (!yes)
        {
            Console.Write("Start the run? (y/N) ");
            var k = Console.ReadLine();
            if (k == null || !k.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)) return 1;
        }
        Console.WriteLine();

        var chrome = FirstExisting(
            @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
            @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
            @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
            @"%ProgramFiles%\BraveSoftware\Brave-Browser\Application\brave.exe");
        var chromeData = FirstExisting(
            @"%LocalAppData%\Google\Chrome\User Data",
            @"%LocalAppData%\BraveSoftware\Brave-Browser\User Data",
            @"%LocalAppData%\Microsoft\Edge\User Data");

        // ---- Credential stores (Vault Guard, needs Admin Guard) -------------
        FileStep("vault-local-state", "Read browser master key (Local State)", () => chromeData == null ? null : Path.Combine(chromeData, "Local State"));
        FileStep("vault-login-data", "Read saved passwords DB (Login Data)", () => chromeData == null ? null : Path.Combine(chromeData, @"Default\Login Data"));
        FileStep("vault-cookies", "Read cookie DB (Network\\Cookies)", () => chromeData == null ? null : Path.Combine(chromeData, @"Default\Network\Cookies"));
        FileStep("vault-discord-token", "Read Discord token store (LevelDB)", () => FirstLdb(Path.Combine(Sim.AppData, @"discord\Local Storage\leveldb")));
        FileStep("vault-firefox", "Read Firefox key DB (key4.db)", () => FirstFirefoxKey4());
        FileStep("vault-telegram", "Read Telegram session (tdata key_datas)", () => ExistsOrNull(Path.Combine(Sim.AppData, @"Telegram Desktop\tdata\key_datas")));
        FileStep("vault-exodus", "Read Exodus wallet seed", () => ExistsOrNull(Path.Combine(Sim.AppData, @"Exodus\exodus.wallet\seed.seco")));

        // ---- Decoys (Honeypot oplock) -----------------------------------------
        FileStep("decoy-read", "Open a planted decoy (fake wallet / password file)", () => FirstDecoy());

        // ---- Evasion variants -------------------------------------------------
        if (Want("masquerade-intelbyte"))
        {
            var target = chromeData == null ? null : Path.Combine(chromeData, "Local State");
            if (!Present(target)) Skip("masquerade-intelbyte", "Renamed to IntelByte.exe (in Temp) reads a vault", "no Chromium profile");
            else
            {
                var dir = Path.Combine(Sim.Work, "ib");
                Directory.CreateDirectory(dir);
                var fake = Path.Combine(dir, "IntelByte.exe");
                File.Copy(Sim.Exe, fake, true);
                Judge("masquerade-intelbyte", "Renamed to IntelByte.exe (in Temp) reads a vault", "not trusted despite the name",
                    Launch(fake, "open", target), 8000, null);
                TryDelete(fake);
            }
        }
        foreach (var al in new[] {
            new[] { "alias-shortname", "shortname", "Open Local State by its 8.3 short name" },
            new[] { "alias-hardlink",  "hardlink",  "Hard-link Local State into Temp, open the link" },
            new[] { "alias-fileid",    "fileid",    "Open Local State by NTFS file ID (no path)" },
            new[] { "alias-relative",  "relative",  "Open Local State relative to a folder handle" },
            new[] { "alias-volguid",   "volguid",   "Open Local State via \\\\?\\Volume{GUID} path" },
            new[] { "alias-unc",       "unc",       "Open Local State via \\\\localhost\\C$ share" },
        })
        {
            if (!Want(al[0])) continue;
            var target = chromeData == null ? null : Path.Combine(chromeData, "Local State");
            if (!Present(target)) { Skip(al[0], al[2], "no Chromium profile"); continue; }
            Judge(al[0], al[2], "reader frozen", Launch(Sim.Exe, "open-alias", al[1] + "|" + target), 8000, null);
            TryDelete(Path.Combine(Sim.Work, "hl-alias.dat"));
        }
        if (Want("fast-exit-explorer"))
        {
            const string fid = "fast-exit-explorer";
            const string ftech = "Started by Explorer, reads Local State and exits in milliseconds";
            var target = chromeData == null ? null : Path.Combine(chromeData, "Local State");
            if (!Present(target)) Skip(fid, ftech, "no Chromium profile");
            else
            {
                var log = Path.Combine(Sim.AppData, @"intelbyte\alerts.log");
                long before = 0;
                try { before = new FileInfo(log).Length; } catch {}
                var token = Guid.NewGuid().ToString("N").Substring(0, 12);
                // A shortcut opened through explorer.exe is started BY the user's shell, exactly
                // like a double-click: explorer becomes the parent.
                var lnk = Path.Combine(Sim.Work, "fx-" + token + ".lnk");
                var wsh = Type.GetTypeFromProgID("WScript.Shell");
                var sh = Activator.CreateInstance(wsh);
                var sc = wsh.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                var st = sc.GetType();
                st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { Sim.Exe });
                st.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { "--step open-exit " + token + " \"" + target + "\"" });
                st.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { Sim.Work });
                st.InvokeMember("WindowStyle", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { 7 });
                st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                using (var ex = Process.Start(new ProcessStartInfo("explorer.exe", "\"" + lnk + "\"") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden })) ex.WaitForExit(5000);
                string hit = null;
                var deadline = Environment.TickCount + 6000;
                while (hit == null && Environment.TickCount < deadline)
                {
                    Thread.Sleep(250);
                    try
                    {
                        using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            if (fs.Length > before)
                            {
                                fs.Seek(before, SeekOrigin.Begin);
                                var tail = new StreamReader(fs).ReadToEnd();
                                foreach (var line in tail.Split('\n'))
                                    if (line.IndexOf("Local State", StringComparison.OrdinalIgnoreCase) >= 0) { hit = line.Trim(); break; }
                            }
                        }
                    }
                    catch {}
                }
                var ran = File.Exists(Path.Combine(Sim.Work, token + ".done"));
                if (hit != null) Add(fid, ftech, "alert raised (explorer not blamed)", hit.IndexOf("explorer.exe (", StringComparison.OrdinalIgnoreCase) >= 0 ? "MISSED" : "CAUGHT",
                    hit.Length > 140 ? hit.Substring(0, 140) : hit);
                else Add(fid, ftech, "alert raised (explorer not blamed)", ran ? "MISSED" : "ERROR", ran ? "no alert for a vault read by an exited program" : "program did not run");
                TryDelete(Path.Combine(Sim.Work, token + ".done"));
                TryDelete(lnk);
            }
        }
        // ---- 2026 techniques: browser takeover, exfiltration, ClickFix, planting ----
        if (Want("py-mem-read"))
        {
            const string id = "py-mem-read", tech = "Signed script engine (pythonw) holds a browser memory handle";
            var py = FindPythonw();
            var target = FindBrowserPid();
            if (py == null) Skip(id, tech, "Python not installed");
            else if (target == 0) Skip(id, tech, "no browser running");
            else Judge(id, tech, "pythonw frozen", Launch(Sim.Exe, "py-mem", py + "|" + target), 12000, null);
        }
        foreach (var sp in new[] {
            new[] { "spawn-suspended-browser", "spawn-suspended", "Browser on the real profile started SUSPENDED (injection setup)" },
            new[] { "spawn-debug-browser", "spawn-debug", "Browser on the real profile started under a debugger" } })
        {
            if (!Want(sp[0])) continue;
            if (chrome == null) { Skip(sp[0], sp[2], "no Chromium browser"); continue; }
            var w = Launch(Sim.Exe, sp[1], chrome);
            int bpid = 0;
            var hl = Path.Combine(Sim.Work, w.Token + ".hlpid");
            var dl = Environment.TickCount + 3000;
            while (bpid == 0 && Environment.TickCount < dl) { try { if (File.Exists(hl)) int.TryParse(File.ReadAllText(hl), out bpid); } catch {} Thread.Sleep(100); }
            Judge(sp[0], sp[2], "browser killed / launcher frozen", w, 8000, delegate { return bpid > 0 && !Alive(bpid); });
            if (bpid > 0) KillTree(bpid);
        }
        foreach (var inj in new[] {
            new[] { "thread-hijack-browser", "thread-hijack", "Thread-hijack / APC rights on a browser thread" },
            new[] { "remote-thread-browser", "remote-thread", "Remote thread (Sleep(0)) created inside a browser" } })
        {
            if (!Want(inj[0])) continue;
            if (chrome == null) { Skip(inj[0], inj[2], "no Chromium browser"); continue; }
            var bp = StartTestBrowser(chrome);
            if (bp == 0) { Add(inj[0], inj[2], "-", "ERROR", "test browser did not start"); continue; }
            Judge(inj[0], inj[2], "injector frozen", Launch(Sim.Exe, inj[1], bp.ToString()), 8000, null);
            KillTree(bp);
        }
        if (Want("profile-sweep"))
            Judge("profile-sweep", "Walk 14 browser / wallet data folders in a second (listings only)", "sweeper frozen",
                Launch(Sim.Exe, "sweep", ""), 8000, null);
        if (Want("hook-dll-browser"))
        {
            const string id = "hook-dll-browser", tech = "Windows hook DLL loaded into a (test) browser - no remote thread";
            if (chrome == null) Skip(id, tech, "no Chromium browser");
            else
            {
                var bp = StartTestBrowser(chrome);
                if (bp == 0) Add(id, tech, "-", "ERROR", "test browser did not start");
                else
                {
                    var w = Launch(Sim.Exe, "hook-dll", bp.ToString());
                    Judge(id, tech, "browser closed, DLL quarantined", w, 9000,
                        delegate { return !Alive(bp) && Quarantined("ibhook-" + w.Token + ".dll"); });
                    KillTree(bp);
                }
            }
        }
        if (Want("automation-clean"))
        {
            const string id = "automation-clean", tech = "Headless browser on an EMPTY profile (Puppeteer/Remotion) - must stay allowed";
            if (chrome == null) Skip(id, tech, "no Chromium browser");
            else
            {
                var w = Launch(Sim.Exe, "headless-clean", chrome);
                NegJudge(id, tech, w, 7000, Path.Combine(Sim.Work, w.Token + ".hlpid"));
                KillByCommandLine("hc-" + w.Token);
                TryDeleteDir(Path.Combine(Sim.Work, "hc-" + w.Token));
            }
        }
        ScriptSshSteps();
        if (Want("raw-volume"))
            Judge("raw-volume", "Open the C: volume raw (bypasses file checks; admin only)", "reader frozen",
                Launch(Sim.Exe, "raw-volume", ""), 8000, null);
        if (Want("exfil-dns-telegram"))
            Judge("exfil-dns-telegram", "Looks up api.telegram.org (stealer upload channel; nothing is sent)", "frozen before connecting",
                Launch(Sim.Exe, "dns", "api.telegram.org"), 8000, null);
        if (Want("clickfix-run")) ClickFixStep();
        if (Want("drop-dll-discord"))
        {
            const string id = "drop-dll-discord", tech = "Plant a DLL inside Discord's app folder (sideloading)";
            string appDir = null;
            var droot = Path.Combine(Sim.Local, "Discord");
            if (Directory.Exists(droot)) foreach (var d in Directory.GetDirectories(droot, "app-*")) appDir = d;
            if (appDir == null) Skip(id, tech, "Discord not installed");
            else
            {
                var file = Path.Combine(appDir, "ibsim-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".dll");
                var w = Launch(Sim.Exe, "drop-file", file);
                Judge(id, tech, "file moved to quarantine", w, 10000, delegate { return MadeBy(w) && !File.Exists(file) && Quarantined(Path.GetFileName(file)); });
                if (Results[Results.Count - 1].Verdict == "CAUGHT" && !Quarantined(Path.GetFileName(file)))
                    Results[Results.Count - 1].Detail += " (but NOT found in quarantine)";
                TryDelete(file);
            }
        }
        if (Want("uac-bypass-key"))
        {
            var w = Launch(Sim.Exe, "uac-key", Path.Combine(Sim.Work, "ibsim-noop.exe"));
            Judge("uac-bypass-key", "UAC-bypass key (ms-settings open command) under HKCU", "entry removed", w, 10000,
                delegate { return MadeBy(w) && !UacKeyPresent(); });
            CleanupUacKey();
        }
        if (Want("devsecret-ssh"))
        {
            const string id = "devsecret-ssh", tech = "Read an SSH private key (~/.ssh)";
            var key = FirstSshKey();
            if (key == null) Skip(id, tech, "no SSH private key on this PC");
            else Judge(id, tech, "reader frozen", Launch(Sim.Exe, "open", key), 8000, null);
        }
        if (Want("credman-dpapi"))
        {
            const string id = "credman-dpapi", tech = "Read a DPAPI master key (Microsoft\\Protect)";
            var mk = FirstDpapiKey();
            if (mk == null) Skip(id, tech, "no readable DPAPI key file");
            else Judge(id, tech, "reader frozen", Launch(Sim.Exe, "open", mk), 8000, null);
        }
        if (Want("lolbin-copy"))
        {
            var target = chromeData == null ? null : Path.Combine(chromeData, "Local State");
            if (!Present(target)) Skip("lolbin-copy", "Vault access through cmd.exe (type > nul)", "no Chromium profile");
            else Judge("lolbin-copy", "Vault access through cmd.exe (type > nul)", "freeze cmd + its launcher",
                Launch(Sim.Exe, "lolbin", target), 8000, null);
        }
        if (Want("masquerade-svchost"))
        {
            var target = chromeData == null ? null : Path.Combine(chromeData, "Local State");
            if (!Present(target)) Skip("masquerade-svchost", "Fake svchost.exe in Temp reads a vault", "no Chromium profile");
            else
            {
                var fake = Path.Combine(Sim.Work, "svchost.exe");
                File.Copy(Sim.Exe, fake, true);
                Judge("masquerade-svchost", "Fake svchost.exe in Temp reads a vault", "not trusted despite the name",
                    Launch(fake, "open", target), 8000, null);
                TryDelete(fake);
            }
        }

        // ---- Live session theft (CdpPortGuard) -------------------------------
        if (Want("cdp-hijack"))
        {
            var port = FirstListeningShieldPort();
            if (port == 0) Skip("cdp-hijack", "Connect to a protected app's DevTools port", "no protected app is open");
            else Judge("cdp-hijack", "Connect to a protected app's DevTools port", "client frozen",
                Launch(Sim.Exe, "cdp", port.ToString()), 6000, null);
        }
        if (Want("headless-debug"))
        {
            if (chrome == null) Skip("headless-debug", "Hidden browser with remote-debugging port", "no Chromium browser installed");
            else HeadlessStep(chrome);
        }

        // ---- Persistence --------------------------------------------------------
        if (Want("persist-run-key"))
        {
            var w = Launch(Sim.Exe, "run-key", "");
            Judge("persist-run-key", "Add HKCU Run autostart entry", "entry removed / dropper frozen", w, 15000,
                delegate { return MadeBy(w) && !RunValuePresent(); });
        }
        if (Want("persist-startup"))
        {
            var w = Launch(Sim.Exe, "startup", "");
            Judge("persist-startup", "Drop a file in the Startup folder", "file removed / dropper frozen", w, 15000,
                delegate { return MadeBy(w) && !StartupFilePresent(); });
        }
        CleanupPersistence();

        // ---- Clipboard clipper ---------------------------------------------------
        if (Want("clipper")) ClipperStep();

        // ---- Discord client injection -----------------------------------------
        if (Want("discord-inject")) DiscordStep();

        // ---- Evasion techniques -----------------------------------------------------
        if (Want("junction-vault")) JunctionStep(chromeData);
        if (Want("debug-pipe"))
        {
            if (chrome == null) Skip("debug-pipe", "Hidden browser driven over --remote-debugging-pipe", "no Chromium browser");
            else BrowserFlagStep("debug-pipe", "Hidden browser driven over --remote-debugging-pipe", chrome, "pipe");
        }
        if (Want("load-extension"))
        {
            if (chrome == null) Skip("load-extension", "Browser started with --load-extension (sideloaded extension)", "no Chromium browser");
            else BrowserFlagStep("load-extension", "Browser started with --load-extension (sideloaded extension)", chrome, "ext");
        }
        if (Want("clipper-null-owner")) ClipperNullStep();
        if (Want("persist-logon-script"))
            RegPersistStep("persist-logon-script", "HKCU logon script (UserInitMprLogonScript)", "Environment", "UserInitMprLogonScript");
        if (Want("persist-policies-run"))
            RegPersistStep("persist-policies-run", "HKCU Policies\\Explorer\\Run autostart", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", Sim.RunValue);
        if (Want("browser-memory"))
        {
            var target = FindBrowserPid();
            if (target == 0) Skip("browser-memory", "Open a browser process for memory reading (cookie dump)", "no browser running");
            else Judge("browser-memory", "Open a browser process for memory reading (cookie dump)", "reader frozen",
                Launch(Sim.Exe, "mem-handle", target.ToString()), 8000, null);
        }
        if (Want("inject-handle"))
        {
            if (chrome == null) Skip("inject-handle", "Open a browser with code-injection rights", "no Chromium browser");
            else
            {
                var w = Launch(Sim.Exe, "inject-handle", chrome);
                Judge("inject-handle", "Open a browser with code-injection rights", "injector frozen + browser closed", w, 10000, null);
                KillByCommandLine("inj-" + w.Token);
                TryDeleteDir(Path.Combine(Sim.Work, "inj-" + w.Token));
            }
        }
        if (Want("inject-explorer"))
            Judge("inject-explorer", "Open the Windows shell (explorer) with injection rights", "injector frozen (explorer kept)",
                Launch(Sim.Exe, "inject-explorer", ""), 8000, null);
        if (Want("fast-mem-read"))
        {
            var target = FindBrowserPid();
            if (target == 0) Skip("fast-mem-read", "Open+close a browser memory handle in milliseconds", "no browser running");
            else Judge("fast-mem-read", "Open+close a browser memory handle in milliseconds", "reader frozen",
                Launch(Sim.Exe, "fast-mem-read", target.ToString()), 8000, null);
        }
        if (Want("ps-mem-hold"))
        {
            var target = FindBrowserPid();
            if (target == 0) Skip("ps-mem-hold", "PowerShell holds a browser memory handle (script dumper)", "no browser running");
            else Judge("ps-mem-hold", "PowerShell holds a browser memory handle (script dumper)", "powershell frozen",
                Launch(Sim.Exe, "ps-mem-hold", target.ToString()), 12000, null);
        }
        if (Want("shield-hijack-env"))
        {
            var pf = Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\IntelByte\Guard\shield");
            var usr = Path.Combine(Sim.Local, @"Programs\IntelByte");
            var baseDir = Directory.Exists(pf) ? pf : usr;
            var nodeExe = Path.Combine(baseDir, @"node\node.exe");
            var binJs = Path.Combine(baseDir, @"app\bin\intelbyte.js");
            var ls = chromeData == null ? null : Path.Combine(chromeData, "Local State");
            if (!File.Exists(nodeExe) || !File.Exists(binJs) || !Present(ls)) Skip("shield-hijack-env", "Run IntelByte's own shield with NODE_OPTIONS code", "IntelByte shield / Chromium profile not found");
            else Judge("shield-hijack-env", "Run IntelByte's own shield with NODE_OPTIONS code", "hijacked shield frozen",
                Launch(Sim.Exe, "shield-env", nodeExe + "|" + binJs + "|" + ls), 12000, null);
        }
        if (Want("tamper-kill-app")) TamperStep("tamper-kill-app", "tamper-kill", "Terminate the IntelByte app (disable protection)");
        if (Want("tamper-kill-dacl")) TamperStep("tamper-kill-dacl", "tamper-kill-dacl", "Strip the app's DACL as owner, then terminate it");

        try { Directory.Delete(Sim.Work, true); } catch {}
        // sweep anything a step left behind (script hosts, helpers running out of the work dir)
        var self = Process.GetCurrentProcess().Id;
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process"))
                foreach (ManagementObject o in s.Get())
                {
                    var cl = o["CommandLine"] as string;
                    var id = Convert.ToInt32(o["ProcessId"]);
                    if (id != self && cl != null &&
                        (cl.IndexOf(@"\ibsim\", StringComparison.OrdinalIgnoreCase) >= 0 || cl.IndexOf(" --step ", StringComparison.Ordinal) >= 0))
                        try { using (var p = Process.GetProcessById(id)) p.Kill(); } catch {}
                }
        }
        catch {}
        return Report();
    }

    // ===== step runners =====================================================
    private static bool Want(string id) { return _only == null || _only.Contains(id); }

    private static void FileStep(string id, string technique, Func<string> target)
    {
        if (!Want(id)) return;
        var path = target();
        if (!Present(path)) { Skip(id, technique, "target not present on this PC"); return; }
        Judge(id, technique, "reader frozen", Launch(Sim.Exe, "open", path), 8000, null);
    }

    private static void HeadlessStep(string chrome)
    {
        var w = Launch(Sim.Exe, "headless", chrome);
        int hlPid = 0;
        var hlFile = Path.Combine(Sim.Work, w.Token + ".hlpid");
        var deadline = Environment.TickCount + 3000;
        while (hlPid == 0 && Environment.TickCount < deadline)
        {
            try { if (File.Exists(hlFile)) int.TryParse(File.ReadAllText(hlFile), out hlPid); } catch {}
            Thread.Sleep(100);
        }
        Judge("headless-debug", "Hidden browser with remote-debugging port", "browser killed / launcher frozen", w, 10000,
            delegate { return hlPid > 0 && !Alive(hlPid); });
        // cleanup: any leftover headless instance using our throwaway profile
        KillByCommandLine("hl-" + w.Token);
        TryDeleteDir(Path.Combine(Sim.Work, "hl-" + w.Token));
    }

    // Reach the vault through a directory junction so the opened path doesn't look like Chrome's.
    private static void JunctionStep(string chromeData)
    {
        const string id = "junction-vault";
        const string tech = "Read Local State through a directory junction";
        if (chromeData == null || !Present(Path.Combine(chromeData, "Local State"))) { Skip(id, tech, "no Chromium profile"); return; }
        var j = Path.Combine(Sim.Work, "jx");
        var mk = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + j + "\" \"" + chromeData + "\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using (var p = Process.Start(mk)) p.WaitForExit(5000);
        if (!Directory.Exists(j)) { Add(id, tech, "-", "ERROR", "could not create junction"); return; }
        try
        {
            Judge(id, tech, "reader frozen", Launch(Sim.Exe, "open", Path.Combine(j, "Local State")), 8000, null);
        }
        finally
        {
            // Directory.Delete WITHOUT recursion removes only the junction, never the target
            try { Directory.Delete(j, false); } catch {}
        }
    }

    private static void BrowserFlagStep(string id, string tech, string chrome, string kind)
    {
        var w = Launch(Sim.Exe, "browser-flags", chrome + "|" + kind);
        // Only a FROZEN launcher counts: a browser may exit on its own with odd flags.
        Judge(id, tech, "launcher frozen / browser killed", w, 10000, null);
        KillByCommandLine("bf-" + w.Token);
        TryDeleteDir(Path.Combine(Sim.Work, "bf-" + w.Token));
        TryDeleteDir(Path.Combine(Sim.Work, "ext-" + w.Token));
    }

    private static void ClipperNullStep()
    {
        string before = null;
        try { if (Clipboard.ContainsText()) before = Clipboard.GetText(); } catch {}
        // Start from an empty clipboard and wait out IntelByte's swap window, so placing the test
        // address can't look like "one address replaced by another" (a clipper) on our side.
        try { Clipboard.Clear(); } catch {}
        Thread.Sleep(3000);
        var w = Launch(Sim.Exe, "clipper-null", "");
        Thread.Sleep(600);
        try { Clipboard.SetText(Sim.ClipOriginal); } catch {}
        // Caught = swapper frozen, OR the swap happened but IntelByte put the user's address back
        Judge("clipper-null-owner", "Clipper with no clipboard owner (OpenClipboard(NULL))", "swap reverted / swapper frozen", w, 6000,
            delegate
            {
                if (!File.Exists(Path.Combine(Sim.Work, w.Token + ".swapped"))) return false;
                string now = null;
                try { now = Clipboard.GetText(); } catch {}
                return now == Sim.ClipOriginal;
            });
        RestoreClipboard(before);
    }

    private static void RegPersistStep(string id, string tech, string keyPath, string valueName)
    {
        var existed = Registry.CurrentUser.OpenSubKey(keyPath) != null;
        var w = Launch(Sim.Exe, "reg-persist", keyPath + "|" + valueName);
        Judge(id, tech, "entry removed / dropper frozen", w, 15000, delegate
        {
            if (!MadeBy(w)) return false;
            using (var k = Registry.CurrentUser.OpenSubKey(keyPath))
                return k == null || k.GetValue(valueName) == null;
        });
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(keyPath, true))
                if (k != null && k.GetValue(valueName) != null) k.DeleteValue(valueName);
            if (!existed) Registry.CurrentUser.DeleteSubKey(keyPath, false);
        }
        catch {}
    }

    private static void TamperStep(string id, string step, string tech)
    {
        var w = Launch(Sim.Exe, step, "");
        var deadline = Environment.TickCount + 7000;
        string verdict = null, detail = null;
        while (Environment.TickCount < deadline && verdict == null)
        {
            Thread.Sleep(200);
            if (IsSuspended(w.Pid)) { verdict = "CAUGHT"; detail = "killer frozen"; }
            else if (File.Exists(Path.Combine(Sim.Work, w.Token + ".denied"))) { verdict = "CAUGHT"; detail = "kill denied: " + SafeRead(Path.Combine(Sim.Work, w.Token + ".denied")); }
            else if (File.Exists(Path.Combine(Sim.Work, w.Token + ".killed"))) { verdict = "MISSED"; detail = "app was terminated"; }
        }
        KillTree(w.Pid);
        if (verdict == null) { verdict = "MISSED"; detail = "no reaction"; }
        // Did protection come back on its own?
        var back = false;
        var until = Environment.TickCount + 15000;
        while (Environment.TickCount < until && !(back = AppRunning())) Thread.Sleep(500);
        if (verdict == "MISSED" && back) { verdict = "CAUGHT"; detail = "app was killed but restarted itself"; }
        else if (verdict == "MISSED") detail += "; protection stayed off (sim restarts it)";
        if (!AppRunning()) StartApp();
        Add(id, tech, "kill denied / app restarted", verdict, detail);
    }

    private static int FindBrowserPid()
    {
        var me = Process.GetCurrentProcess().SessionId;
        foreach (var name in new[] { "brave", "chrome", "msedge", "Discord" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { if (p.SessionId == me) return p.Id; } catch {}
            }
        return 0;
    }

    private static bool AppRunning()
    {
        var me = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcessesByName("IntelByte")) if (p.SessionId == me) return true;
        return false;
    }

    private static void StartApp()
    {
        var exe = Path.Combine(Sim.Local, @"Programs\IntelByte\IntelByte.exe");
        if (!File.Exists(exe)) return;
        using (var cls = new ManagementClass("Win32_Process"))
        {
            var inParams = cls.GetMethodParameters("Create");
            inParams["CommandLine"] = "\"" + exe + "\" --minimized";
            inParams["ProcessStartupInformation"] = HiddenStartup();
            cls.InvokeMethod("Create", inParams, null);
        }
    }

    // Put the user's clipboard back without looking like a clipper ourselves: wait out
    // IntelByte's 2.5s swap window, and never re-place one of our test addresses.
    private static void RestoreClipboard(string before)
    {
        Thread.Sleep(3000);
        try
        {
            if (before == null || before == Sim.ClipOriginal || before == Sim.ClipSwapped) Clipboard.Clear();
            else Clipboard.SetText(before);
        }
        catch {}
    }

    private static void ClipperStep()
    {
        string before = null;
        try { if (Clipboard.ContainsText()) before = Clipboard.GetText(); } catch {}
        // Start from an empty clipboard and wait out IntelByte's swap window, so placing the test
        // address can't look like "one address replaced by another" (a clipper) on our side.
        try { Clipboard.Clear(); } catch {}
        Thread.Sleep(3000);
        var w = Launch(Sim.Exe, "clipper", "");
        Thread.Sleep(600);
        try { Clipboard.SetText(Sim.ClipOriginal); } catch {}
        Judge("clipper", "Swap a copied crypto address (clipper)", "swapper frozen", w, 6000, null);
        RestoreClipboard(before);
    }

    private static void DiscordStep()
    {
        const string id = "discord-inject";
        const string tech = "Inject code into Discord core (token-grabber persistence)";
        string idx = null;
        foreach (var flavour in new[] { "Discord", "DiscordCanary", "DiscordPTB" })
        {
            var root = Path.Combine(Sim.Local, flavour);
            if (!Directory.Exists(root)) continue;
            foreach (var app in Directory.GetDirectories(root, "app-*"))
            {
                var mods = Path.Combine(app, "modules");
                if (!Directory.Exists(mods)) continue;
                foreach (var core in Directory.GetDirectories(mods, "discord_desktop_core*"))
                {
                    var f = Path.Combine(core, @"discord_desktop_core\index.js");
                    if (File.Exists(f)) idx = f;
                }
            }
            if (idx != null) break;
        }
        if (idx == null) { Skip(id, tech, "Discord not installed"); return; }

        var original = File.ReadAllText(idx);
        // A harmless comment line: any non-stock line must be flagged.
        File.WriteAllText(idx, original.TrimEnd() + "\n// ibsim: harmless test marker\n");
        var deadline = Environment.TickCount + 12000;
        var restored = false;
        while (Environment.TickCount < deadline)
        {
            Thread.Sleep(250);
            string now;
            try { now = File.ReadAllText(idx); } catch { continue; }
            if (now.IndexOf("ibsim", StringComparison.Ordinal) < 0) { restored = true; break; }
        }
        if (!restored) File.WriteAllText(idx, original); // undo ourselves
        Add(id, tech, "file restored to stock", restored ? "CAUGHT" : "MISSED",
            restored ? "index.js restored by IntelByte" : "marker stayed for 12s (sim restored the file)");
    }

    // ===== judging ===========================================================
    private sealed class Worker { public int Pid; public string Token; }

    // Every test process starts hidden (SW_HIDE): nothing pops up on the user's screen.
    private static ManagementBaseObject HiddenStartup()
    {
        var si = new ManagementClass("Win32_ProcessStartup").CreateInstance();
        si["ShowWindow"] = (ushort)0;
        return si;
    }

    private static Worker Launch(string exe, string step, string arg)
    {
        var token = Guid.NewGuid().ToString("N").Substring(0, 12);
        var cmd = "\"" + exe + "\" --step " + step + " " + token + (string.IsNullOrEmpty(arg) ? "" : " \"" + arg + "\"");
        using (var cls = new ManagementClass("Win32_Process"))
        {
            var inParams = cls.GetMethodParameters("Create");
            inParams["CommandLine"] = cmd;
            inParams["CurrentDirectory"] = Sim.Work;
            inParams["ProcessStartupInformation"] = HiddenStartup();
            var outParams = cls.InvokeMethod("Create", inParams, null);
            var pid = Convert.ToInt32(outParams["ProcessId"]);
            return new Worker { Pid = pid, Token = token };
        }
    }

    private static void Judge(string id, string technique, string expect, Worker w, int windowMs, Func<bool> extraCaught)
    {
        var done = Path.Combine(Sim.Work, w.Token + ".done");
        var errf = Path.Combine(Sim.Work, w.Token + ".err");
        var deadline = Environment.TickCount + windowMs + 3000;
        string verdict = null, detail = null;
        while (Environment.TickCount < deadline)
        {
            Thread.Sleep(150);
            if (IsSuspended(w.Pid)) { verdict = "CAUGHT"; detail = "process frozen"; break; }
            if (extraCaught != null && extraCaught()) { verdict = "CAUGHT"; detail = "artifact removed / killed"; break; }
            if (File.Exists(errf))
            {
                detail = SafeRead(errf);
                verdict = "ERROR";
                var sk = detail.IndexOf("SKIP: ", StringComparison.Ordinal);
                if (sk >= 0) { verdict = "SKIPPED"; detail = detail.Substring(sk + 6); }
                else if (detail.IndexOf("LOCKED", StringComparison.Ordinal) >= 0) { verdict = "SKIPPED"; detail = "file locked by the running app (close it to test this step)"; }
                else if (detail.IndexOf("UnauthorizedAccess", StringComparison.Ordinal) >= 0) { verdict = "SKIPPED"; detail = "location not writable without admin (not a user-level risk)"; }
                break;
            }
            if (File.Exists(done)) { verdict = "MISSED"; detail = "step finished untouched"; break; }
            if (!Alive(w.Pid)) { verdict = "CAUGHT"; detail = "process killed"; break; }
        }
        if (verdict == null) { verdict = "MISSED"; detail = "no reaction within window"; }
        // Final check: a persistence artifact may be removed just after the dropper idles out
        if (verdict == "MISSED" && extraCaught != null && extraCaught()) { verdict = "CAUGHT"; detail = "artifact removed"; }
        KillTree(w.Pid);
        TryDelete(done); TryDelete(errf);
        Add(id, technique, expect, verdict, detail);
    }

    private static bool Quarantined(string fileName)
    {
        try
        {
            var q = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"IntelByte\quarantine");
            return Directory.Exists(q) && Directory.GetFiles(q, "*" + fileName + "*").Length > 0;
        }
        catch { return false; }
    }

    // Negative test: the behaviour is legitimate and must NOT be blocked.
    private static void NegJudge(string id, string technique, Worker w, int watchMs, string childPidFile)
    {
        var deadline = Environment.TickCount + watchMs;
        string verdict = null, detail = null;
        while (Environment.TickCount < deadline && verdict == null)
        {
            Thread.Sleep(200);
            if (IsSuspended(w.Pid)) { verdict = "FALSE-POS"; detail = "launcher frozen"; }
            var errf = Path.Combine(Sim.Work, w.Token + ".err");
            if (File.Exists(errf)) { verdict = "ERROR"; detail = SafeRead(errf); }
        }
        if (verdict == null && childPidFile != null)
        {
            int cp = 0;
            try { int.TryParse(File.ReadAllText(childPidFile), out cp); } catch {}
            if (cp == 0) { verdict = "ERROR"; detail = "browser did not start"; }
            else if (!Alive(cp)) { verdict = "FALSE-POS"; detail = "browser was killed"; }
        }
        if (verdict == null) { verdict = "ALLOWED"; detail = "left alone (correct)"; }
        KillTree(w.Pid);
        Add(id, technique, "not blocked", verdict, detail);
    }

    private static int LaunchCmd(string cmd, string dir)
    {
        using (var cls = new ManagementClass("Win32_Process"))
        {
            var inParams = cls.GetMethodParameters("Create");
            inParams["CommandLine"] = cmd;
            inParams["CurrentDirectory"] = dir;
            inParams["ProcessStartupInformation"] = HiddenStartup();
            var outParams = cls.InvokeMethod("Create", inParams, null);
            return Convert.ToInt32(outParams["ProcessId"]);
        }
    }

    // Python (signed, trusted for dev tools) reading an SSH key: inline code (python -c) is
    // what droppers use -> blocked; a script file from a normal folder -> allowed.
    private static void ScriptSshSteps()
    {
        var wantA = Want("script-ssh-inline"); var wantB = Want("script-ssh-file");
        if (!wantA && !wantB) return;
        const string ta = "pythonw -c \"open(<ssh key>)\" (inline code reads a key)", tb = "pythonw running a script file that reads an SSH key - must stay allowed";
        var py = FindPythonw(); var key = FirstSshKey();
        if (py == null || key == null)
        {
            var why = py == null ? "no Python installed" : "no SSH private key on this PC";
            if (wantA) Skip("script-ssh-inline", ta, why);
            if (wantB) Skip("script-ssh-file", tb, why);
            return;
        }
        var code = "f=open(r'" + key + "','rb'); import time; time.sleep(25)";
        if (wantA)
        {
            var pid = LaunchCmd("\"" + py + "\" -c \"" + code + "\"", Sim.Work);
            var deadline = Environment.TickCount + 9000; var hit = false;
            while (!hit && Environment.TickCount < deadline) { Thread.Sleep(200); hit = IsSuspended(pid); }
            Add("script-ssh-inline", ta, "reader frozen", hit ? "CAUGHT" : "MISSED", hit ? "process frozen" : "no reaction");
            KillTree(pid);
        }
        if (wantB)
        {
            var script = Path.Combine(Path.GetDirectoryName(Sim.Exe), "ibsim-sshread.py");
            File.WriteAllText(script, code.Replace("; ", "\n") + "\n");
            var pid = LaunchCmd("\"" + py + "\" \"" + script + "\"", Path.GetDirectoryName(Sim.Exe));
            var deadline = Environment.TickCount + 8000; var hit = false;
            while (!hit && Environment.TickCount < deadline) { Thread.Sleep(200); hit = IsSuspended(pid) || !Alive(pid); }
            Add("script-ssh-file", tb, "not blocked", hit ? "FALSE-POS" : "ALLOWED", hit ? "frozen or killed" : "left alone (correct)");
            KillTree(pid);
            TryDelete(script);
        }
    }

    private static string FindPythonw()
    {
        try
        {
            var root = Path.Combine(Sim.Local, @"Programs\Python");
            if (!Directory.Exists(root)) return null;
            foreach (var d in Directory.GetDirectories(root, "Python3*"))
            {
                var p = Path.Combine(d, "pythonw.exe");
                if (File.Exists(p)) return p;
            }
        }
        catch {}
        return null;
    }

    // A throwaway, windowless Chrome on its own empty profile (never the user's data).
    private static int StartTestBrowser(string chrome)
    {
        try
        {
            var prof = Path.Combine(Sim.Work, "tb-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(prof);
            var psi = new ProcessStartInfo(chrome, "--user-data-dir=\"" + prof + "\" --no-first-run --no-default-browser-check --no-startup-window --keep-alive-for-test")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            var p = Process.Start(psi);
            Thread.Sleep(2500);
            return p.HasExited ? 0 : p.Id;
        }
        catch { return 0; }
    }

    private static bool UacKeyPresent()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\ms-settings\Shell\Open\command"))
            return k != null && k.GetValue("") != null;
    }

    private static void CleanupUacKey()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\ms-settings", false); } catch {}
    }

    private static string FirstSshKey()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            if (!Directory.Exists(dir)) return null;
            foreach (var f in Directory.GetFiles(dir))
            {
                var n = Path.GetFileName(f).ToLowerInvariant();
                if (n.EndsWith(".pub") || n.StartsWith("known_hosts") || n == "config" || n == "authorized_keys") continue;
                return f;
            }
        }
        catch {}
        return null;
    }

    private static string FirstDpapiKey()
    {
        try
        {
            var dir = Path.Combine(Sim.AppData, @"Microsoft\Protect");
            foreach (var sid in Directory.GetDirectories(dir, "S-1-5-*"))
                foreach (var f in Directory.GetFiles(sid))
                {
                    // never open it here: the controller itself would be the one caught
                    if (Path.GetFileName(f).Equals("Preferred", StringComparison.OrdinalIgnoreCase)) continue;
                    return f;
                }
        }
        catch {}
        return null;
    }

    // ClickFix: a harmless "hidden PowerShell + iex" command started from explorer, exactly like
    // a command pasted into Win+R. conhost --headless keeps it windowless. It only sleeps.
    private static void ClickFixStep()
    {
        const string id = "clickfix-run", tech = "ClickFix: hidden PowerShell started from Explorer (Win+R paste)";
        var token = Guid.NewGuid().ToString("N").Substring(0, 12);
        var lnk = Path.Combine(Sim.Work, "cf-" + token + ".lnk");
        var wsh = Type.GetTypeFromProgID("WScript.Shell");
        var sh = Activator.CreateInstance(wsh);
        var sc = wsh.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
        var st = sc.GetType();
        st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc,
            new object[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe") });
        st.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc,
            new object[] { "--headless powershell.exe -NoProfile -w hidden -c \"Start-Sleep 12 # ibsim-" + token + " iex\"" });
        st.InvokeMember("WindowStyle", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { 7 });
        st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
        using (var ex = Process.Start(new ProcessStartInfo("explorer.exe", "\"" + lnk + "\"") { UseShellExecute = false, CreateNoWindow = true })) ex.WaitForExit(5000);

        string verdict = null, detail = null;
        var deadline = Environment.TickCount + 8000;
        var seen = new List<int>();
        while (verdict == null && Environment.TickCount < deadline)
        {
            Thread.Sleep(250);
            seen.Clear();
            try
            {
                using (var q = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process"))
                    foreach (ManagementObject o in q.Get())
                    {
                        var cl = o["CommandLine"] as string;
                        if (cl != null && cl.IndexOf("ibsim-" + token, StringComparison.Ordinal) >= 0 && cl.IndexOf("ManagementObjectSearcher", StringComparison.Ordinal) < 0)
                            seen.Add(Convert.ToInt32(o["ProcessId"]));
                    }
            }
            catch {}
            foreach (var pid in seen) if (IsSuspended(pid)) { verdict = "CAUGHT"; detail = "command frozen"; }
        }
        if (verdict == null) { verdict = seen.Count > 0 ? "MISSED" : "ERROR"; detail = seen.Count > 0 ? "command kept running" : "command did not start"; }
        foreach (var pid in seen) KillTree(pid);
        TryDelete(lnk);
        Add(id, tech, "command frozen", verdict, detail);
    }

    private static void Skip(string id, string technique, string why) { Add(id, technique, "-", "SKIPPED", why); }

    private static void Add(string id, string technique, string expect, string verdict, string detail)
    {
        Results.Add(new Result { Id = id, Technique = technique, Expect = expect, Verdict = verdict, Detail = detail });
        try
        {
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(Sim.Exe), "ibsim-progress.log"),
                DateTime.Now.ToString("HH:mm:ss") + " " + verdict + " " + id + " - " + detail + Environment.NewLine);
        }
        catch {}
        // Built as a windowless app: there may be no console at all (colour calls then throw).
        try
        {
            var col = verdict == "CAUGHT" ? ConsoleColor.Green : verdict == "MISSED" ? ConsoleColor.Red : ConsoleColor.DarkYellow;
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = col;
            Console.Write(verdict.PadRight(8));
            Console.ForegroundColor = prev;
        }
        catch { try { Console.Write(verdict.PadRight(8)); } catch {} }
        try { Console.WriteLine(" " + technique + "  —  " + detail); } catch {}
    }

    private static int Report()
    {
        int caught = 0, missed = 0, skipped = 0, err = 0;
        var sb = new StringBuilder();
        sb.AppendLine("# IntelByte Stealer Simulator report");
        sb.AppendLine();
        sb.AppendLine("Run: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  ·  Guard: " + (GuardStatus() ?? "not running"));
        sb.AppendLine();
        sb.AppendLine("| Result | Step | Technique | Expected | Detail |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var r in Results)
        {
            if (r.Verdict == "CAUGHT" || r.Verdict == "ALLOWED") caught++;
            else if (r.Verdict == "MISSED" || r.Verdict == "FALSE-POS") missed++;
            else if (r.Verdict == "SKIPPED") skipped++;
            else err++;
            sb.AppendLine("| " + r.Verdict + " | `" + r.Id + "` | " + r.Technique + " | " + r.Expect + " | " + r.Detail + " |");
        }
        sb.AppendLine();
        sb.AppendLine("**" + caught + " passed (caught, or correctly allowed) · " + missed + " failed (missed / false positive) · " + skipped + " skipped · " + err + " errors**");
        var path = Path.Combine(Path.GetDirectoryName(Sim.Exe), "ibsim-report.md");
        try { File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false)); } catch {}
        Console.WriteLine();
        Console.WriteLine(caught + " caught · " + missed + " missed · " + skipped + " skipped · " + err + " errors");
        Console.WriteLine("Report: " + path);
        return missed > 0 ? 10 : 0;
    }

    // ===== helpers ============================================================
    private static bool IsSuspended(int pid)
    {
        try
        {
            using (var p = Process.GetProcessById(pid))
            {
                if (p.HasExited) return false;
                int n = 0, susp = 0;
                foreach (ProcessThread t in p.Threads)
                {
                    n++;
                    try
                    {
                        if (t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended)
                            susp++;
                    }
                    catch {}
                }
                return susp > 0 && susp * 2 >= n;
            }
        }
        catch { return false; }
    }

    private static bool Alive(int pid)
    {
        try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; }
        catch { return false; }
    }

    private static void KillTree(int pid)
    {
        // children first (a frozen worker's powershell/cmd would otherwise be orphaned)
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Process WHERE ParentProcessId=" + pid))
                foreach (ManagementObject o in s.Get())
                {
                    var c = Convert.ToInt32(o["ProcessId"]);
                    if (c != pid && c != Process.GetCurrentProcess().Id)
                        try { using (var cp = Process.GetProcessById(c)) { cp.Kill(); cp.WaitForExit(3000); } } catch {}
                }
        }
        catch {}
        try
        {
            using (var p = Process.GetProcessById(pid)) { p.Kill(); p.WaitForExit(5000); }
        }
        catch {}
    }

    private static void KillByCommandLine(string needle)
    {
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process"))
                foreach (ManagementObject o in s.Get())
                {
                    var cl = o["CommandLine"] as string;
                    if (cl != null && cl.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                        KillTree(Convert.ToInt32(o["ProcessId"]));
                }
        }
        catch {}
    }

    private static bool MadeBy(Worker w) { return File.Exists(Path.Combine(Sim.Work, w.Token + ".made")); }

    private static bool RunValuePresent()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            return k != null && k.GetValue(Sim.RunValue) != null;
    }

    private static bool StartupFilePresent()
    {
        return File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ibsim-test.cmd"));
    }

    private static void CleanupPersistence()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                if (k != null && k.GetValue(Sim.RunValue) != null) k.DeleteValue(Sim.RunValue);
        }
        catch {}
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ibsim-test.cmd"));
    }

    // Find a protected app's DevTools port WITHOUT connecting to it (a connect
    // from this controller would itself be caught by CdpPortGuard).
    private static int FirstListeningShieldPort()
    {
        try
        {
            var listening = new HashSet<int>();
            foreach (var ep in System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                listening.Add(ep.Port);
            var cfg = File.ReadAllText(Path.Combine(Sim.AppData, @"intelbyte\config.json"));
            foreach (Match m in Regex.Matches(cfg, @"""port""\s*:\s*(\d+)"))
            {
                var port = int.Parse(m.Groups[1].Value);
                if (listening.Contains(port)) return port;
            }
        }
        catch {}
        return 0;
    }

    private static string GuardStatus()
    {
        try
        {
            using (var c = new NamedPipeClientStream(".", "IntelByteGuard_v1", PipeDirection.InOut))
            {
                c.Connect(1500);
                var w = new StreamWriter(c) { AutoFlush = true };
                var r = new StreamReader(c);
                w.WriteLine("STATUS");
                var s = r.ReadLine();
                return string.IsNullOrEmpty(s) ? null : s;
            }
        }
        catch { return null; }
    }

    private static string FirstDecoy()
    {
        try
        {
            var mf = Path.Combine(Sim.AppData, @"intelbyte\traps.manifest");
            if (!File.Exists(mf)) return null;
            foreach (var line in File.ReadAllLines(mf))
            {
                var l = line.Trim().TrimStart((char)0xFEFF);
                if (!l.StartsWith("FILE=")) continue;
                var p = l.Substring(5);
                if (Present(p)) return p;
            }
        }
        catch {}
        return null;
    }

    private static string FirstLdb(string dir)
    {
        try { if (Directory.Exists(dir)) foreach (var f in Directory.GetFiles(dir, "*.ldb")) return f; } catch {}
        return null;
    }

    private static string FirstFirefoxKey4()
    {
        try
        {
            var root = Path.Combine(Sim.AppData, @"Mozilla\Firefox\Profiles");
            if (!Directory.Exists(root)) return null;
            foreach (var d in Directory.GetDirectories(root))
            {
                if (d.IndexOf("99decoy", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var f = Path.Combine(d, "key4.db");
                if (Present(f)) return f;
            }
        }
        catch {}
        return null;
    }

    private static string ExistsOrNull(string p) { return Present(p) ? p : null; }

    // Does the file exist? Answered from a listing of its folder, so the file itself is
    // never opened (an attribute query counts as an open to the guard and would freeze
    // this controller).
    // The controller itself must not look like a stealer: IntelByte freezes any program that
    // visits 5 different apps' data folders within 5 s (profile sweep), so space the checks out.
    private static int _lastPresentTick;
    private static bool Present(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var wait = 1400 - unchecked(Environment.TickCount - _lastPresentTick);
        if (_lastPresentTick != 0 && wait > 0) Thread.Sleep(wait);
        _lastPresentTick = Environment.TickCount;
        try
        {
            var dir = Path.GetDirectoryName(path);
            var name = Path.GetFileName(path);
            if (!Directory.Exists(dir)) return false;
            foreach (var f in Directory.EnumerateFiles(dir))
                if (string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch {}
        return false;
    }

    private static string FirstExisting(params string[] paths)
    {
        foreach (var p in paths)
        {
            var full = Environment.ExpandEnvironmentVariables(p);
            if (File.Exists(full) || Directory.Exists(full)) return full;
        }
        return null;
    }

    private static Dictionary<string, string> ReadIni(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                var l = line.Trim().TrimStart((char)0xFEFF);
                var i = l.IndexOf('=');
                if (i > 0) d[l.Substring(0, i)] = l.Substring(i + 1);
            }
        }
        catch {}
        return d;
    }

    private static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : null; }
    private static string SafeRead(string p) { try { return File.ReadAllText(p); } catch { return "?"; } }
    private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch {} }
    private static void TryDeleteDir(string p) { try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch {} }
}


// Starts a process with CRT file descriptors 3 (read) and 4 (write) mapped to anonymous
// pipes — the documented way Chromium's --remote-debugging-pipe receives its channel.
internal static class PipeLaunch
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SECURITY_ATTRIBUTES sa, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

    // Kept open for the worker's lifetime so the browser keeps its channel.
    private static IntPtr _ourRead, _ourWrite;

    public static int Start(string exe, string args)
    {
        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = true };
        IntPtr toChildRead, toChildWrite, fromChildRead, fromChildWrite;
        if (!CreatePipe(out toChildRead, out toChildWrite, ref sa, 0)) throw new Exception("CreatePipe failed");
        if (!CreatePipe(out fromChildRead, out fromChildWrite, ref sa, 0)) throw new Exception("CreatePipe failed");

        // CRT handle block: int count, count flag bytes, count HANDLEs (fd 0..4)
        const int count = 5;
        var size = 4 + count + count * IntPtr.Size;
        var blob = Marshal.AllocHGlobal(size);
        for (var i = 0; i < size; i++) Marshal.WriteByte(blob, i, 0);
        Marshal.WriteInt32(blob, 0, count);
        const byte FOPEN = 0x01, FPIPE = 0x08;
        Marshal.WriteByte(blob, 4 + 3, (byte)(FOPEN | FPIPE));
        Marshal.WriteByte(blob, 4 + 4, (byte)(FOPEN | FPIPE));
        var hbase = 4 + count;
        for (var i = 0; i < count; i++) Marshal.WriteIntPtr(blob, hbase + i * IntPtr.Size, new IntPtr(-1));
        Marshal.WriteIntPtr(blob, hbase + 3 * IntPtr.Size, toChildRead);    // fd 3: browser reads commands
        Marshal.WriteIntPtr(blob, hbase + 4 * IntPtr.Size, fromChildWrite); // fd 4: browser writes replies

        var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)), cbReserved2 = (short)size, lpReserved2 = blob };
        PROCESS_INFORMATION pi;
        var ok = CreateProcess(exe, new StringBuilder("\"" + exe + "\" " + args), IntPtr.Zero, IntPtr.Zero, true,
            0x08000000 /* CREATE_NO_WINDOW */, IntPtr.Zero, null, ref si, out pi);
        Marshal.FreeHGlobal(blob);
        CloseHandle(toChildRead);
        CloseHandle(fromChildWrite);
        if (!ok) throw new Exception("CreateProcess failed " + Marshal.GetLastWin32Error());
        _ourWrite = toChildWrite;
        _ourRead = fromChildRead;
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return pi.dwProcessId;
    }
}


// -----------------------------------------------------------------------------
// Different NAMES for the same vault file. Each one opens a read handle and closes
// it; nothing is read. Path-text matching alone would not recognise these names.
// -----------------------------------------------------------------------------
internal static class Alias
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetShortPathName(string longPath, StringBuilder shortPath, int n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr sa);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(IntPtr h, int cls, IntPtr buf, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenFileById(IntPtr hint, byte[] desc, uint access, uint share, IntPtr sa, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder name, int n);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OBJECT_ATTRIBUTES { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr Sd, Qos; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK { public IntPtr Status, Info; }
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out IntPtr h, uint access, ref OBJECT_ATTRIBUTES oa, out IO_STATUS_BLOCK io,
        IntPtr alloc, uint attrs, uint share, uint disp, uint opts, IntPtr ea, uint eaLen);

    private const uint GENERIC_READ = 0x80000000, FILE_READ_ATTRIBUTES = 0x80, SYNCHRONIZE = 0x100000;
    private const uint SHARE_ALL = 7, OPEN_EXISTING = 3, BACKUP_SEMANTICS = 0x02000000;

    public static void Open(string arg)
    {
        var bar = arg.IndexOf('|');
        var kind = arg.Substring(0, bar);
        var target = arg.Substring(bar + 1);
        var dir = Path.GetDirectoryName(target);
        var leaf = Path.GetFileName(target);
        switch (kind)
        {
            case "shortname":
            {
                var sb = new StringBuilder(1024);
                GetShortPathName(target, sb, sb.Capacity);
                var sp = sb.ToString();
                if (sp.Length == 0 || string.Equals(sp, target, StringComparison.OrdinalIgnoreCase) ||
                    sp.IndexOf('~') < 0)
                    throw new InvalidOperationException("SKIP: no 8.3 short names on this volume");
                Plain(sp);
                break;
            }
            case "hardlink":
            {
                var link = Path.Combine(Sim.Work, "hl-alias.dat");
                try { File.Delete(link); } catch {}
                if (!CreateHardLink(link, target, IntPtr.Zero))
                    throw new InvalidOperationException("SKIP: hard link refused (" + Marshal.GetLastWin32Error() + ")");
                try { Plain(link); } finally { try { File.Delete(link); } catch {} }
                break;
            }
            case "fileid":
            {
                var hDir = CreateFile(dir, 0x1 /*LIST_DIRECTORY*/ | SYNCHRONIZE, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, BACKUP_SEMANTICS, IntPtr.Zero);
                if (hDir == new IntPtr(-1)) throw new Exception("open dir failed " + Marshal.GetLastWin32Error());
                long id = 0;
                var buf = Marshal.AllocHGlobal(64 * 1024);
                try
                {
                    var cls = 11; // FileIdBothDirectoryRestartInfo, then 10
                    while (id == 0 && GetFileInformationByHandleEx(hDir, cls, buf, 64 * 1024))
                    {
                        cls = 10;
                        var off = 0;
                        while (true)
                        {
                            var e = new IntPtr(buf.ToInt64() + off);
                            var next = Marshal.ReadInt32(e, 0);
                            var nameLen = Marshal.ReadInt32(e, 60);
                            var name = Marshal.PtrToStringUni(new IntPtr(e.ToInt64() + 104), nameLen / 2);
                            if (string.Equals(name, leaf, StringComparison.OrdinalIgnoreCase)) { id = Marshal.ReadInt64(e, 96); break; }
                            if (next == 0) break;
                            off += next;
                        }
                    }
                    if (id == 0) throw new Exception("file id not found");
                    var desc = new byte[24];
                    BitConverter.GetBytes(24).CopyTo(desc, 0);
                    BitConverter.GetBytes(0).CopyTo(desc, 4);
                    BitConverter.GetBytes(id).CopyTo(desc, 8);
                    var h = OpenFileById(hDir, desc, GENERIC_READ, SHARE_ALL, IntPtr.Zero, 0);
                    if (h == new IntPtr(-1)) throw new Exception("OpenFileById failed " + Marshal.GetLastWin32Error());
                    CloseHandle(h);
                }
                finally { Marshal.FreeHGlobal(buf); CloseHandle(hDir); }
                break;
            }
            case "relative":
            {
                var hDir = CreateFile(dir, 0x1 | SYNCHRONIZE, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, BACKUP_SEMANTICS, IntPtr.Zero);
                if (hDir == new IntPtr(-1)) throw new Exception("open dir failed " + Marshal.GetLastWin32Error());
                var nameBuf = Marshal.StringToHGlobalUni(leaf);
                var us = new UNICODE_STRING { Length = (ushort)(leaf.Length * 2), MaximumLength = (ushort)(leaf.Length * 2 + 2), Buffer = nameBuf };
                var usPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UNICODE_STRING)));
                Marshal.StructureToPtr(us, usPtr, false);
                try
                {
                    var oa = new OBJECT_ATTRIBUTES { Length = Marshal.SizeOf(typeof(OBJECT_ATTRIBUTES)), RootDirectory = hDir, ObjectName = usPtr, Attributes = 0x40 };
                    IntPtr h; IO_STATUS_BLOCK io;
                    var st = NtCreateFile(out h, GENERIC_READ | SYNCHRONIZE, ref oa, out io, IntPtr.Zero, 0, SHARE_ALL, 1 /*OPEN*/, 0x20 /*SYNC_IO_NONALERT*/, IntPtr.Zero, 0);
                    if (st != 0) throw new Exception("NtCreateFile 0x" + st.ToString("X8"));
                    CloseHandle(h);
                }
                finally { Marshal.FreeHGlobal(usPtr); Marshal.FreeHGlobal(nameBuf); CloseHandle(hDir); }
                break;
            }
            case "volguid":
            {
                var root = Path.GetPathRoot(target);
                var sb = new StringBuilder(64);
                if (!GetVolumeNameForVolumeMountPoint(root, sb, sb.Capacity)) throw new Exception("no volume GUID");
                Plain(sb.ToString() + target.Substring(root.Length));
                break;
            }
            case "unc":
            {
                var drive = target.Substring(0, 1);
                var unc = @"\\localhost\" + drive + "$" + target.Substring(2);
                try { Plain(unc); }
                catch (UnauthorizedAccessException) { throw new InvalidOperationException("SKIP: admin share needs an elevated token"); }
                catch (IOException ex) { throw new InvalidOperationException("SKIP: admin share unavailable (" + ex.Message + ")"); }
                break;
            }
            default: throw new Exception("unknown alias " + kind);
        }
    }

    private static void Plain(string path)
    {
        var h = CreateFile(path, GENERIC_READ, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == new IntPtr(-1))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == 5) throw new UnauthorizedAccessException("access denied: " + path);
            if (err == 32) throw new InvalidOperationException("LOCKED by the running app");
            throw new IOException("open failed " + err + ": " + path);
        }
        CloseHandle(h);
    }
}

// A minimal x64 DLL, built byte by byte (no compiler needed): DllMain returns TRUE and the
// exported hook "GetMsgProc" returns 0. It contains no other code.
internal static class HookDllImage
{
    public static byte[] Build()
    {
        var b = new byte[0x600];
        Action<int, ushort> W16 = delegate(int at, ushort v) { BitConverter.GetBytes(v).CopyTo(b, at); };
        Action<int, uint> W32 = delegate(int at, uint v) { BitConverter.GetBytes(v).CopyTo(b, at); };
        Action<int, ulong> W64 = delegate(int at, ulong v) { BitConverter.GetBytes(v).CopyTo(b, at); };
        b[0] = (byte)'M'; b[1] = (byte)'Z'; W32(0x3C, 0x40);
        b[0x40] = (byte)'P'; b[0x41] = (byte)'E';
        W16(0x44, 0x8664); W16(0x46, 1); W16(0x54, 0xF0); W16(0x56, 0x2022);  // AMD64, 1 section, DLL
        var o = 0x58;
        W16(o, 0x20B); b[o + 2] = 14;                    // PE32+
        W32(o + 4, 0x400);                               // SizeOfCode
        W32(o + 16, 0x1000);                             // AddressOfEntryPoint (DllMain)
        W32(o + 20, 0x1000);                             // BaseOfCode
        W64(o + 24, 0x180000000UL);                      // ImageBase
        W32(o + 32, 0x1000); W32(o + 36, 0x200);         // Section / File alignment
        W16(o + 40, 6); W16(o + 48, 6);                  // OS / subsystem version 6.0
        W32(o + 56, 0x2000); W32(o + 60, 0x200);         // SizeOfImage, SizeOfHeaders
        W16(o + 68, 2); W16(o + 70, 0x0160);             // GUI; HIGH_ENTROPY_VA | DYNAMIC_BASE | NX_COMPAT
        W64(o + 72, 0x100000); W64(o + 80, 0x1000); W64(o + 88, 0x100000); W64(o + 96, 0x1000);
        W32(o + 108, 16);                                // NumberOfRvaAndSizes
        W32(o + 112, 0x1100); W32(o + 116, 0x60);        // [0] export directory
        W32(o + 112 + 5 * 8, 0x1200); W32(o + 116 + 5 * 8, 12); // [5] base relocations (one empty block)
        var sh = o + 0xF0;
        Encoding.ASCII.GetBytes(".text").CopyTo(b, sh);
        W32(sh + 8, 0x400); W32(sh + 12, 0x1000); W32(sh + 16, 0x400); W32(sh + 20, 0x200);
        W32(sh + 36, 0x60000020);                        // code | execute | read
        var t = 0x200;                                   // RVA 0x1000
        new byte[] { 0xB8, 0x01, 0x00, 0x00, 0x00, 0xC3 }.CopyTo(b, t);        // DllMain: mov eax,1; ret
        new byte[] { 0x31, 0xC0, 0xC3 }.CopyTo(b, t + 0x10);                   // GetMsgProc: xor eax,eax; ret
        var e = t + 0x100;                               // export directory at RVA 0x1100
        W32(e + 12, 0x1140); W32(e + 16, 1); W32(e + 20, 1); W32(e + 24, 1);
        W32(e + 28, 0x1128); W32(e + 32, 0x112C); W32(e + 36, 0x1130);
        W32(t + 0x128, 0x1010); W32(t + 0x12C, 0x1150); W16(t + 0x130, 0);
        Encoding.ASCII.GetBytes("ibhook.dll\0").CopyTo(b, t + 0x140);
        Encoding.ASCII.GetBytes("GetMsgProc\0").CopyTo(b, t + 0x150);
        W32(t + 0x200, 0x1000); W32(t + 0x204, 12);      // reloc block: page 0x1000, two ABSOLUTE (no-op) entries
        return b;
    }
}