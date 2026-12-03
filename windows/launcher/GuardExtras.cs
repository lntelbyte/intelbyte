using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// =============================================================================
// Guard-side (SYSTEM) protections that need no extra trace providers:
//
// 1. BrowserLaunchInspector — called for every ProcessStart event. A browser started
//    with remote-control or extension-sideload flags (--remote-debugging-pipe,
//    --load-extension, --headless, a debug port outside IntelByte's range) by an
//    untrusted launcher is how stealers pull decrypted cookies/passwords or plant a
//    malicious extension. The pipe variant never opens a TCP port, so the app's
//    CdpPortGuard cannot see it — this closes that gap.
//
// 2. AppWatchdog — if the IntelByte tray app (the "controller") dies without saying
//    BYE (i.e. it was killed, not quit), the guard restarts it in the user's session
//    and queues a tamper alert. Killing the tray app is the first thing many
//    stealers try, because it silently switches off the honeypot, clipper,
//    persistence and DevTools guards.
// =============================================================================
internal static class BrowserLaunchInspector
{
    private static readonly HashSet<string> Browsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "brave.exe", "opera.exe", "vivaldi.exe", "chromium.exe", "yandex.exe",
    };

    public static void Inspect(EtwFileTracer tracer, int childPid, int parentPid)
    {
        try
        {
            var info = NetGuard.DescribePid(childPid, "browser-launch");
            if (info == null || string.IsNullOrEmpty(info.Name) || !Browsers.Contains(info.Name)) return;
            var cmd = NetGuard.GetProcessCommandLine(childPid) ?? "";
            if (cmd.Length == 0 || cmd.IndexOf("--type=", StringComparison.OrdinalIgnoreCase) >= 0) return; // sub-process

            var pipe = cmd.IndexOf("--remote-debugging-pipe", StringComparison.OrdinalIgnoreCase) >= 0;
            var ext = cmd.IndexOf("--load-extension", StringComparison.OrdinalIgnoreCase) >= 0;
            var headless = cmd.IndexOf("--headless", StringComparison.OrdinalIgnoreCase) >= 0;
            var port = cmd.IndexOf("--remote-debugging-port", StringComparison.OrdinalIgnoreCase) >= 0 &&
                       !NetGuard.IsShieldDebugPortOnly(cmd);
            if (!pipe && !ext && !headless && !port) return;
            // An automation tool's own EMPTY profile holds nothing to steal. A profile that already
            // contains cookies / passwords at launch is a copy of the user's - stealers copy the
            // real profile and let the browser decrypt it for them over DevTools.
            if (BrowserProfile.IsEmptyThrowawayProfile(cmd, childPid))
            {
                NetGuard.GuardNote("BROWSER-LAUNCH allowed (empty throwaway profile) " + info.Name + " (" + childPid + ")");
                return;
            }

            var parent = parentPid > 4 ? NetGuard.DescribePid(parentPid, "browser-launcher") : null;
            var parentTrusted = parent == null || parent.IsAllowlisted ||
                                (!string.IsNullOrEmpty(parent.Name) && Browsers.Contains(parent.Name)) ||
                                NetGuard.IsIntelByteShieldNode(parent.Pid, parent.Path) ||
                                (!string.IsNullOrEmpty(parent.Path) && NetGuard.IsExecutableTrusted(parent.Path));

            // Signed IDEs / dev tools (VS Code, Visual Studio, JetBrains, Cursor) launching
            // headless or pipe-driven browsers on a reused separate dev profile must be allowed;
            // still block untrusted launchers and ANY headless/pipe targeting the user's real profile.
            if (parentTrusted && BrowserProfile.IsSeparateProfile(cmd))
            {
                NetGuard.GuardNote("BROWSER-LAUNCH allowed (trusted parent + separate profile) " + info.Name + " (" + childPid + ")");
                return;
            }

            // Hidden/remote-controlled instances are blocked whoever started them; extension
            // sideload / foreign debug port only when the launcher is untrusted (so a developer
            // starting a debug build from a signed IDE is left alone).
            var block = headless || pipe || !parentTrusted;
            if (!block) return;

            var what = pipe ? "--remote-debugging-pipe" : ext ? "--load-extension" : headless ? "--headless" : "--remote-debugging-port";
            NetGuard.KillProcessTreeDirect(childPid, tracer.TrustedControllerPid);
            var frozen = false;
            if (parent != null && !parentTrusted)
                frozen = NetGuard.SuspendProcessTreeDirect(parent.Pid, tracer.TrustedControllerPid) > 0;

            var who = (parent != null && !parentTrusted) ? parent : info;
            tracer.EnqueueAlert("Browser Remote-Control Blocked", info.Name + " " + what,
                who.Pid, who.Name ?? "?", who.Path ?? "", false, frozen);
        }
        catch {}
    }
}

internal static class AppWatchdog
{
    public static volatile bool ByeReceived;
    private static long _upgradeGraceUntilUtcTicks;
    private static int _watchedPid;
    private static Thread _thread;

    public static void Start(EtwFileTracer tracer)
    {
        if (_thread != null || tracer == null) return;
        _thread = new Thread(delegate() { Loop(tracer); }) { IsBackground = true, Name = "IntelByte-AppWatchdog" };
        _thread.Start();
    }

    public static void NoteUpgrade(int seconds)
    {
        if (seconds < 10) seconds = 10;
        if (seconds > 300) seconds = 300;
        ByeReceived = true;
        Interlocked.Exchange(ref _upgradeGraceUntilUtcTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
    }

    private static bool InUpgradeGrace()
    {
        var until = Interlocked.Read(ref _upgradeGraceUntilUtcTicks);
        return until > 0 && DateTime.UtcNow.Ticks < until;
    }

    public static void OnNewController(int pid)
    {
        if (pid != _watchedPid)
        {
            ByeReceived = false;
            Interlocked.Exchange(ref _upgradeGraceUntilUtcTicks, 0);
        }
    }

    private static void Loop(EtwFileTracer tracer)
    {
        while (true)
        {
            Thread.Sleep(1000);
            try
            {
                var pid = tracer.TrustedControllerPid;
                if (pid <= 4 || !tracer.VaultGuardEnabled) { _watchedPid = pid; continue; }
                _watchedPid = pid;
                if (Alive(pid) || ByeReceived || InUpgradeGrace()) continue;

                // Give a normal restart (e.g. update) a moment to bring up the new instance.
                Thread.Sleep(2500);
                if (tracer.TrustedControllerPid != pid || ByeReceived || InUpgradeGrace() || GuiRunningInConsoleSession()) continue;

                // Relaunch the user's tray app (not the guard's Program Files copy), as the user.
                var exe = NetGuard.RegisteredAppExe;
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) continue;
                var ok = UserSession.Launch(exe, "\"" + exe + "\" --minimized --after-tamper");
                tracer.EnqueueAlert("Tamper Protection", "IntelByte app was terminated by another program",
                    0, "unknown", "", false, false);
                // Don't spin: wait for the new instance to re-arm (new controller pid)
                var waitUntil = Environment.TickCount + 20000;
                while (tracer.TrustedControllerPid == pid && Environment.TickCount < waitUntil) Thread.Sleep(500);
                if (!ok) Thread.Sleep(10000);
            }
            catch {}
        }
    }

    private static bool Alive(int pid)
    {
        try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; }
        catch { return false; }
    }

    private static bool GuiRunningInConsoleSession()
    {
        var session = UserSession.ActiveConsoleSessionId();
        foreach (var p in Process.GetProcessesByName("IntelByte"))
        {
            try { if (p.SessionId == session) return true; }
            catch {}
            finally { p.Dispose(); }
        }
        return false;
    }
}

// Start a process in the interactive user's session from the SYSTEM guard.
internal static class UserSession
{
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attrs, int impLevel, int tokenType, out IntPtr newToken);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr pa, IntPtr ta,
        bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    public static int ActiveConsoleSessionId()
    {
        try { return (int)WTSGetActiveConsoleSessionId(); } catch { return -1; }
    }

    public static bool Launch(string exe, string commandLine)
    {
        IntPtr userToken = IntPtr.Zero, primary = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF || !WTSQueryUserToken(session, out userToken)) return false;
            if (!DuplicateTokenEx(userToken, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2 /* Impersonation */, 1 /* Primary */, out primary))
                return false;
            CreateEnvironmentBlock(out env, primary, false);
            var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)), lpDesktop = "winsta0\\default" };
            PROCESS_INFORMATION pi;
            var ok = CreateProcessAsUser(primary, exe, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                0x00000400 /* CREATE_UNICODE_ENVIRONMENT */, env, Path.GetDirectoryName(exe), ref si, out pi);
            if (ok) { CloseHandle(pi.hThread); CloseHandle(pi.hProcess); }
            return ok;
        }
        catch { return false; }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (primary != IntPtr.Zero) CloseHandle(primary);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }
}


// -----------------------------------------------------------------------------
// BrowserMemoryWatch — memory cookie dumpers (ChromeKatz-style) never open the
// cookie DB: they OpenProcess(PROCESS_VM_READ) on the browser and read decrypted
// cookies straight out of its memory. File-based guards can't see that.
//
// Every 1.5s (guard runs as SYSTEM, so kernel object addresses are visible) we walk
// the system handle table and look for process handles that point at a browser /
// Discord / Telegram process with VM_READ access, held by an untrusted program.
// Windows components, signed software (task managers, AV, overlays) and the
// browsers themselves are exempt.
// -----------------------------------------------------------------------------
internal static class BrowserMemoryWatch
{
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    internal static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "opera", "vivaldi", "chromium", "firefox", "librewolf", "waterfox",
        "discord", "discordptb", "discordcanary", "telegram",
        "thunderbird", "exodus", "atomic wallet", "ledger live", "guarda", "coinomi", "bitcoin-qt", "wasabi wallet",
    };

    internal static readonly HashSet<string> DumpLolbins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "rundll32", "regsvr32", "mshta", "wscript", "cscript", "msbuild", "installutil", "regasm", "regsvcs",
        // signed dump tools that live outside \Windows (Sysinternals / .NET runtime)
        "procdump", "procdump64", "procdump64a", "createdump", "dotnet-dump",
    };

    private const int SystemExtendedHandleInformation = 64;
    private const uint ProcessVmRead = 0x0010;
    private static Thread _thread;
    private static readonly Dictionary<int, int> _cooldown = new Dictionary<int, int>();
    // owner pid -> creation time of processes this watcher already froze (one alert per incident)
    private static readonly Dictionary<int, long> _frozen = new Dictionary<int, long>();
    // first time (tick) a script host was seen holding a VM_READ handle on a browser
    private static readonly Dictionary<int, int> _heldSince = new Dictionary<int, int>();
    private static readonly HashSet<string> ScriptHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "powershell", "pwsh", "powershell_ise" };

    public static void Start(EtwFileTracer tracer)
    {
        if (_thread != null || tracer == null) return;
        _thread = new Thread(delegate() { Loop(tracer); }) { IsBackground = true, Name = "IntelByte-BrowserMemoryWatch", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private static void Loop(EtwFileTracer tracer)
    {
        while (true)
        {
            Thread.Sleep(1500);
            if (!tracer.VaultGuardEnabled) continue;
            try { ScanOnce(tracer); } catch {}
        }
    }

    private static bool IsAlive(int pid)
    {
        try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; } catch { return false; }
    }

    private static void ScanOnce(EtwFileTracer tracer)
    {
        // 1. Our own handles to every protected process -> their kernel object addresses
        var targets = new Dictionary<int, string>(); // pid -> name
        var ourHandles = new List<IntPtr>();
        var ourHandleToPid = new Dictionary<long, int>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!Protected.Contains(p.ProcessName)) continue;
                var h = OpenProcess(0x1000 /* QUERY_LIMITED */, false, p.Id);
                if (h == IntPtr.Zero) continue;
                ourHandles.Add(h);
                ourHandleToPid[h.ToInt64()] = p.Id;
                targets[p.Id] = p.ProcessName + ".exe";
            }
            catch {}
            finally { p.Dispose(); }
        }
        if (ourHandles.Count == 0) return;

        IntPtr buf = IntPtr.Zero;
        try
        {
            var len = 1 << 22;
            while (true)
            {
                buf = Marshal.AllocHGlobal(len);
                int ret;
                var st = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, len, out ret);
                if (st == 0) break;
                Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
                if ((uint)st != 0xC0000004 || len >= (1 << 28)) return; // not "length mismatch"
                len = Math.Max(len * 2, ret + (1 << 16));
            }

            var self = Process.GetCurrentProcess().Id;
            var count = Marshal.ReadIntPtr(buf).ToInt64();
            var entry = IntPtr.Size == 8 ? 40 : 28;
            var start = IntPtr.Add(buf, IntPtr.Size * 2);

            // object address -> target pid, from our own handle entries
            var objToPid = new Dictionary<long, int>();
            var p0 = start;
            for (long i = 0; i < count; i++, p0 = IntPtr.Add(p0, entry))
            {
                var owner = Marshal.ReadIntPtr(p0, IntPtr.Size).ToInt64();
                if (owner != self) continue;
                var hv = Marshal.ReadIntPtr(p0, IntPtr.Size * 2).ToInt64();
                int tpid;
                if (ourHandleToPid.TryGetValue(hv, out tpid))
                    objToPid[Marshal.ReadIntPtr(p0).ToInt64()] = tpid;
            }
            if (objToPid.Count == 0) return;

            // 2. Who else holds a VM_READ handle to one of those objects?
            var accessOff = IntPtr.Size * 3;
            var suspects = new Dictionary<int, int>(); // owner pid -> target pid
            p0 = start;
            for (long i = 0; i < count; i++, p0 = IntPtr.Add(p0, entry))
            {
                var obj = Marshal.ReadIntPtr(p0).ToInt64();
                int tpid;
                if (!objToPid.TryGetValue(obj, out tpid)) continue;
                var owner = (int)Marshal.ReadIntPtr(p0, IntPtr.Size).ToInt64();
                if (owner <= 4 || owner == self || targets.ContainsKey(owner)) continue;
                var access = (uint)Marshal.ReadInt32(p0, accessOff);
                if ((access & ProcessVmRead) == 0) continue;
                suspects[owner] = tpid;
            }

            lock (_heldSince)
            {
                var gone = new List<int>();
                foreach (var k in _heldSince.Keys) if (!suspects.ContainsKey(k)) gone.Add(k);
                foreach (var k in gone) _heldSince.Remove(k);
            }
            foreach (var kv in suspects)
            {
                var owner = kv.Key;
                if (owner == tracer.TrustedControllerPid) continue;
                // a tool holding the handle of a browser it started on its own empty profile
                if (BrowserProfile.IsAutomationChildOf(owner, kv.Value)) continue;
                // a handle to a browser process that has already exited exposes nothing
                if (!IsAlive(kv.Value)) continue;
                lock (_cooldown)
                {
                    int prev;
                    if (_cooldown.TryGetValue(owner, out prev) && unchecked(Environment.TickCount - prev) < 30000) continue;
                }
                long frozenCt;
                lock (_frozen) { if (!_frozen.TryGetValue(owner, out frozenCt)) frozenCt = 0; }
                if (frozenCt != 0 && frozenCt == NetGuard.ProcessCreateTime(owner)) continue; // same process, still held
                var info = NetGuard.DescribePid(owner, "mem-reader");
                if (info == null || string.IsNullOrEmpty(info.Path) || info.IsAllowlisted) continue;
                if (NetGuard.IsIntelByteShieldNode(owner, info.Path)) continue;
                var stem = Path.GetFileNameWithoutExtension(info.Path);
                if (NetGuard.ScriptRuntimes.Contains(stem))
                {
                    // A quick Get-Process -Module or psutil probe opens and closes; a memory dump
                    // keeps the handle for seconds. Only a handle held across >= 3s counts.
                    int first;
                    lock (_heldSince)
                    {
                        if (!_heldSince.TryGetValue(owner, out first)) { _heldSince[owner] = Environment.TickCount; continue; }
                    }
                    if (unchecked(Environment.TickCount - first) < 3000) continue;
                }
                else
                // Signed/Windows tools are exempt — EXCEPT loader LOLBins/dump tools: e.g.
                // "rundll32 comsvcs.dll,MiniDump <browser pid>" dumps a browser's memory with a
                // Microsoft-signed binary. (PowerShell is handled just above: only a handle
                // held for >= 3s counts, since normal admin work opens browsers briefly.)
                if (NetGuard.IsTrustedProcessToucher(info.Path)) continue;
                lock (_cooldown) { if (_cooldown.Count > 128) _cooldown.Clear(); _cooldown[owner] = Environment.TickCount; }

                var frozen = NetGuard.SuspendProcessTreeDirect(owner, tracer.TrustedControllerPid) > 0;
                if (frozen)
                {
                    var ct = NetGuard.ProcessCreateTime(owner);
                    lock (_frozen) { if (_frozen.Count > 128) _frozen.Clear(); if (ct != 0) _frozen[owner] = ct; }
                }
                string tname;
                targets.TryGetValue(kv.Value, out tname);
                tracer.EnqueueAlert("Browser Memory Read Blocked", (tname ?? "browser") + " (PID " + kv.Value + ") memory",
                    owner, info.Name ?? "?", info.Path, false, frozen);
            }
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            foreach (var h in ourHandles) CloseHandle(h);
        }
    }
}


// -----------------------------------------------------------------------------
// ProcessAccessWatch — instant version of the memory/injection check, fed by the
// Microsoft-Windows-Kernel-Audit-API-Calls ETW provider (OpenProcess event). The
// handle-table scan above only sees handles that are still open every 1.5s; this sees
// the open itself, so a fast read or an injection is caught as it starts.
//   * VM_READ on a browser by an untrusted program        -> freeze the reader
//   * VM_WRITE / CREATE_THREAD on a browser / our shield  -> freeze the injector AND
//     close the targeted process (injected code dies with it)
// -----------------------------------------------------------------------------
internal static class ProcessAccessWatch
{
    public static readonly Guid Provider = new Guid("E02A841C-75A3-4FA7-AFC8-AE09CF9B7F23");
    private const uint VmRead = 0x0010, VmWrite = 0x0020, VmOperation = 0x0008, CreateThread = 0x0002;

    private static readonly Dictionary<int, string> _protected = new Dictionary<int, string>();
    // Vault-trusted shell: injection into it would borrow its trust. Only injection rights
    // count here (plenty of legit taskbar tools READ explorer's memory).
    private static readonly HashSet<int> _injectOnly = new HashSet<int>();
    private static int _refreshTick;
    private static readonly Dictionary<int, int> _cooldown = new Dictionary<int, int>();
    private static readonly HashSet<int> _inFlight = new HashSet<int>();
    public static int EventsSeen;
    private static readonly Dictionary<int, int> _rawPerId = new Dictionary<int, int>();

    private static Thread _refresher;
    private static EtwFileTracer _tracer;

    public static bool IsProtectedPid(int pid)
    {
        lock (_protected) return _protected.ContainsKey(pid) || _injectOnly.Contains(pid);
    }

    public static bool TryGetProtectedName(int pid, out string name)
    {
        lock (_protected)
        {
            if (_protected.TryGetValue(pid, out name)) return true;
            if (_injectOnly.Contains(pid)) { name = "explorer.exe (Windows shell)"; return true; }
        }
        name = null;
        return false;
    }

    public static void Start()
    {
        if (_refresher != null) return;
        _refresher = new Thread(delegate()
        {
            while (true)
            {
                try { RefreshProtected(); } catch {}
                Thread.Sleep(1500);
            }
        }) { IsBackground = true, Name = "IntelByte-ProtectedPids", Priority = ThreadPriority.BelowNormal };
        _refresher.Start();
    }

    // Also called once synchronously from Handle() when a brand-new browser isn't in the map yet.
    private static void RefreshProtected()
    {
        _refreshTick = Environment.TickCount;
        var map = new Dictionary<int, string>();
        var inj = new HashSet<int>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (string.Equals(p.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase) && p.SessionId != 0) inj.Add(p.Id);
                if (BrowserMemoryWatch.Protected.Contains(p.ProcessName)) map[p.Id] = p.ProcessName + ".exe";
                else if (string.Equals(p.ProcessName, "node", StringComparison.OrdinalIgnoreCase))
                {
                    // our trusted shield is a high-value injection target too
                    var nd = NetGuard.DescribePid(p.Id, "shield-refresh");
                    var path = nd != null ? nd.Path : null;
                    if (!string.IsNullOrEmpty(path) && NetGuard.IsIntelByteShieldNode(p.Id, path)) map[p.Id] = "IntelByte shield";
                }
            }
            catch {}
            finally { p.Dispose(); }
        }
        lock (_protected)
        {
            _protected.Clear(); foreach (var kv in map) _protected[kv.Key] = kv.Value;
            _injectOnly.Clear(); foreach (var i in inj) _injectOnly.Add(i);
        }
        var tr = _tracer;
        if (tr != null) HijackWatch.CheckDebuggers(tr, map.Keys);
    }

    public static void OnEvent(EtwFileTracer tracer, int callerPid, IntPtr data, int len, int eventId, int version)
    {
        System.Threading.Interlocked.Increment(ref EventsSeen);
        _tracer = tracer;
        if (eventId == 6) { HijackWatch.OnOpenThread(tracer, callerPid, data, len); return; }
        int seenForId;
        lock (_rawPerId) { _rawPerId.TryGetValue(eventId, out seenForId); _rawPerId[eventId] = seenForId + 1; }
        if (seenForId < 3)
        {
            var n = Math.Min(len, 24);
            var tmp = new byte[n];
            Marshal.Copy(data, tmp, 0, n);
            var hex = BitConverter.ToString(tmp);
            ThreadPool.QueueUserWorkItem(delegate(object _) {
                NetGuard.GuardNote("AUDIT-RAW id=" + eventId + " v=" + version + " len=" + len + " caller=" + callerPid + " data=" + hex);
            });
        }
        if (eventId != 5 || len < 12 || !tracer.VaultGuardEnabled) return;
        var target = Marshal.ReadInt32(data, 0);
        var access = (uint)Marshal.ReadInt32(data, 4);
        var rc = (uint)Marshal.ReadInt32(data, 8);
        if (rc != 0 || callerPid <= 4 || callerPid == target) return;
        // Sanity: a real process-access mask fits in 0x1FFFFF and the target is a positive pid.
        // If the event layout ever differs from what we expect, events are ignored, never misread.
        if (target <= 4 || (access & ~0x001FFFFFu) != 0) return;
        if ((access & (VmRead | VmWrite | CreateThread)) == 0) return;

        string tname;
        var shellTarget = false;
        lock (_protected)
        {
            if (!_protected.TryGetValue(target, out tname))
            {
                if (!_injectOnly.Contains(target) || (access & (VmWrite | CreateThread)) == 0) return;
                tname = "explorer.exe (Windows shell)";
                shellTarget = true;
            }
        }
        lock (_protected) { if (_protected.ContainsKey(callerPid)) return; } // browser <-> its own helpers
        if (callerPid == tracer.TrustedControllerPid) return;
        lock (_cooldown)
        {
            int prev;
            if (_cooldown.TryGetValue(callerPid, out prev) && unchecked(Environment.TickCount - prev) < 15000) return;
            if (!_inFlight.Add(callerPid)) return;
        }
        var c = callerPid; var t = target; var a = access; var tn = tname; var keep = shellTarget;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Handle(tracer, c, t, a, tn, keep); });
    }

    private static void Handle(EtwFileTracer tracer, int caller, int target, uint access, string tname, bool keepTarget)
    {
        try
        {
            var info = NetGuard.DescribePid(caller, "open-process");
            if (info == null || string.IsNullOrEmpty(info.Path) || info.IsAllowlisted) return;
            if (NetGuard.IsIntelByteShieldNode(caller, info.Path)) return;
            if (BrowserProfile.IsAutomationChildOf(caller, target)) return;
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            // PowerShell is judged by the held-handle scan (normal admin work opens browsers briefly)
            if (stem.Equals("powershell", StringComparison.OrdinalIgnoreCase) || stem.Equals("pwsh", StringComparison.OrdinalIgnoreCase)) return;
            if (NetGuard.IsTrustedProcessToucher(info.Path)) return;

            var inject = (access & (VmWrite | CreateThread)) != 0;
            var isDumpLolbin = BrowserMemoryWatch.DumpLolbins.Contains(stem);
            // Process.MainModule / GetModuleFileNameEx / psutil / installers briefly open processes with
            // QUERY_INFORMATION | VM_READ (0x0410) for <1ms just to read the exe path, then close immediately.
            // Direct VM_READ without QUERY_INFORMATION (0x0010 / 0x1010), VM_OPERATION, DUP_HANDLE, ALL_ACCESS,
            // injection rights, and DumpLolbins stay 100% instant-blocked.
            var isMetaProbe = !inject && !isDumpLolbin &&
                              (access & 0x0400u) != 0 &&
                              (access & ~(0x0400u | 0x1000u | VmRead | 0x00020000u | 0x00100000u)) == 0;
            if (isMetaProbe)
            {
                Thread.Sleep(250);
                if (!HijackWatch.HoldsHandle(caller, target, VmRead))
                {
                    NetGuard.GuardNote("MEMPROBE-IGNORED " + info.Name + " (" + caller + ") -> " + tname + " access=0x" + access.ToString("X"));
                    return;
                }
            }

            lock (_cooldown)
            {
                int prev;
                if (_cooldown.TryGetValue(caller, out prev) && unchecked(Environment.TickCount - prev) < 15000) return;
                if (_cooldown.Count > 128) _cooldown.Clear();
                _cooldown[caller] = Environment.TickCount;
            }

            var frozen = NetGuard.SuspendProcessTreeDirect(caller, tracer.TrustedControllerPid) > 0;
            var closed = false;
            if (inject && !keepTarget) // never close the user's shell; freezing the injector is enough
            {
                // Whatever was injected runs inside the target: end that one process.
                try { using (var p = Process.GetProcessById(target)) { p.Kill(); closed = true; } } catch {}
            }
            tracer.EnqueueAlert(inject ? "Code Injection Blocked" : "Browser Memory Read Blocked",
                tname + " (PID " + target + ")" + (inject ? (closed ? " — process closed" : "") : " memory"),
                caller, info.Name ?? "?", info.Path, false, frozen);
        }
        catch {}
        finally
        {
            lock (_cooldown) { _inFlight.Remove(caller); }
        }
    }
}
