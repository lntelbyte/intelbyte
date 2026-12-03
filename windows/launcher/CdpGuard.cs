using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

// -----------------------------------------------------------------------------
// CDP (Chrome DevTools Protocol) Port Guard
//
// Why: modern infostealers no longer need to decrypt Chrome's cookie DB on disk
// (App-Bound Encryption made that hard). Instead they talk to the browser's
// DevTools port and ask it for every cookie in plaintext. File-based Vault Guard
// cannot see that, because no vault file is ever opened.
//
// IntelByte's shield itself opens DevTools ports (9300..9399) on the apps it
// protects, so this guard makes sure ONLY the shield talks to them, and also
// catches the other variant: a browser being (re)launched with a debug port or
// headless by an untrusted parent process.
// -----------------------------------------------------------------------------
internal sealed class CdpHit
{
    public string Label;
    public string Target;
    public ProcessHitInfo Process;
    public string Reason;
    public int KillPid;      // headless/debug browser instance to terminate (0 = none)
    public bool Silent;      // same client already alerted recently: re-freeze only, no new popup / net cut
}

internal static class CdpPortGuard
{
    public const int FirstShieldPort = 9300;
    public const int LastShieldPort = 9399;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
        int ulAf, int tableClass, uint reserved);

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const uint StateListen = 2;
    private const uint StateSynSent = 3;
    private const uint StateEstablished = 5;

    private struct Row
    {
        public uint State;
        public bool LocalLoopback;
        public int LocalPort;
        public bool RemoteLoopback;
        public int RemotePort;
        public int Pid;
    }

    private static readonly HashSet<string> BrowserNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "brave.exe", "opera.exe", "vivaldi.exe",
        "chromium.exe", "yandex.exe", "browser.exe", "discord.exe", "discordptb.exe", "discordcanary.exe",
    };

    private static readonly string InstallDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs\\IntelByte\\");
    private static readonly string ShieldPidFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "intelbyte\\shield.pid");

    private static readonly Dictionary<string, bool> _trustCache = new Dictionary<string, bool>(StringComparer.Ordinal);
    private static readonly Dictionary<string, bool> _listenerSeen = new Dictionary<string, bool>();
    private static readonly Dictionary<int, int> _cooldown = new Dictionary<int, int>();
    private static int _shieldPid;
    private static int _shieldPidTick;

    // ---- TCP table -----------------------------------------------------------
    private static List<Row> ReadTable(int af)
    {
        var rows = new List<Row>();
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TcpTableOwnerPidAll, 0);
        if (size <= 0) return rows;
        size += 4096;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, af, TcpTableOwnerPidAll, 0) != 0) return rows;
            var n = Marshal.ReadInt32(buf);
            var rowSz = af == AfInet ? 24 : 56;
            var p = IntPtr.Add(buf, 4);
            for (var i = 0; i < n; i++)
            {
                var r = new Row();
                if (af == AfInet)
                {
                    r.State = (uint)Marshal.ReadInt32(p, 0);
                    var la = (uint)Marshal.ReadInt32(p, 4);
                    r.LocalPort = NetPort(Marshal.ReadInt32(p, 8));
                    var ra = (uint)Marshal.ReadInt32(p, 12);
                    r.RemotePort = NetPort(Marshal.ReadInt32(p, 16));
                    r.Pid = Marshal.ReadInt32(p, 20);
                    r.LocalLoopback = (la & 0xFF) == 127 || la == 0;
                    r.RemoteLoopback = (ra & 0xFF) == 127;
                }
                else
                {
                    // ucLocalAddr[16], dwLocalScopeId, dwLocalPort, ucRemoteAddr[16], dwRemoteScopeId, dwRemotePort, dwState, dwOwningPid
                    r.LocalLoopback = IsV6LoopbackOrAny(p, 0);
                    r.LocalPort = NetPort(Marshal.ReadInt32(p, 20));
                    r.RemoteLoopback = IsV6LoopbackOrAny(p, 24);
                    r.RemotePort = NetPort(Marshal.ReadInt32(p, 44));
                    r.State = (uint)Marshal.ReadInt32(p, 48);
                    r.Pid = Marshal.ReadInt32(p, 52);
                }
                rows.Add(r);
                p = IntPtr.Add(p, rowSz);
            }
        }
        catch {}
        finally { Marshal.FreeHGlobal(buf); }
        return rows;
    }

    private static int NetPort(int raw)
    {
        return ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
    }

    private static bool IsV6LoopbackOrAny(IntPtr p, int off)
    {
        for (var i = 0; i < 15; i++)
            if (Marshal.ReadByte(p, off + i) != 0) return false;
        var last = Marshal.ReadByte(p, off + 15);
        return last == 1 || last == 0;
    }

    public static bool HasListeningSocket(int pid)
    {
        try
        {
            var rows = ReadTable(AfInet);
            rows.AddRange(ReadTable(AfInet6));
            foreach (var r in rows) if (r.State == StateListen && r.Pid == pid) return true;
        }
        catch {}
        return false;
    }

    // ---- Trust ---------------------------------------------------------------
    private static int ShieldPid()
    {
        var now = Environment.TickCount;
        if (_shieldPidTick != 0 && unchecked(now - _shieldPidTick) < 3000) return _shieldPid;
        _shieldPidTick = now;
        try
        {
            int pid;
            _shieldPid = File.Exists(ShieldPidFile) && int.TryParse(File.ReadAllText(ShieldPidFile).Trim(), out pid) ? pid : 0;
        }
        catch { _shieldPid = 0; }
        return _shieldPid;
    }

    // A dev checkout run via `node bin/intelbyte.js` is trusted only if the script really
    // is IntelByte's (sibling package.json named "intelbyte").
    private static readonly Regex ScriptRx = new Regex("\"?([^\"]*?bin[\\\\/]intelbyte\\.js)\"?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsTrustedClient(int pid, int serverPid)
    {
        if (pid <= 4 || pid == serverPid) return true;
        try { if (pid == Process.GetCurrentProcess().Id) return true; } catch {}
        if (pid == ShieldPid()) return true;

        var key = pid + ":" + NetGuard.ProcessCreateTime(pid) + ":" + serverPid;
        bool cached;
        lock (_trustCache)
        {
            if (_trustCache.TryGetValue(key, out cached)) return cached;
        }
        var ok = ComputeTrust(pid, serverPid);
        lock (_trustCache)
        {
            if (_trustCache.Count > 256) _trustCache.Clear();
            _trustCache[key] = ok;
        }
        return ok;
    }

    private static bool ComputeTrust(int pid, int serverPid)
    {
        var info = NetGuard.DescribePid(pid, "cdp");
        if (info == null || string.IsNullOrEmpty(info.Path)) return false;
        if (info.IsAllowlisted) return true;
        if (NetGuard.IsIntelByteShieldNode(pid, info.Path)) return true;
        var exe = info.Path.Replace('/', '\\');
        if (exe.StartsWith(InstallDir, StringComparison.OrdinalIgnoreCase)) return true;
        if (exe.StartsWith(ShieldTrust.ShieldDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (exe.StartsWith(NetGuard.GuardInstallDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(Path.GetFileName(exe), "IntelByte.exe", StringComparison.OrdinalIgnoreCase) &&
            NetGuard.IsExecutableTrusted(exe)) return true;

        // Automation tool (Playwright / Puppeteer / Remotion / IDE) talking to a browser on a separate profile
        if (BrowserProfile.IsAutomationChildOf(pid, serverPid)) return true;
        var serverCmd = NetGuard.GetProcessCommandLine(serverPid) ?? "";
        if (BrowserProfile.IsSeparateProfile(serverCmd)) return true;

        // Same binary as the browser that owns the port (e.g. its own utility processes)
        var server = NetGuard.DescribePid(serverPid, "cdp-server");
        if (server != null && !string.IsNullOrEmpty(server.Path) &&
            string.Equals(server.Path, info.Path, StringComparison.OrdinalIgnoreCase)) return true;

        if (string.Equals(Path.GetFileName(exe), "node.exe", StringComparison.OrdinalIgnoreCase))
        {
            var m = ScriptRx.Match(NetGuard.GetProcessCommandLine(pid) ?? "");
            if (m.Success)
            {
                try
                {
                    var script = Path.GetFullPath(m.Groups[1].Value);
                    var pkg = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(script)), "package.json");
                    if (File.Exists(script) && File.Exists(pkg) &&
                        Regex.IsMatch(File.ReadAllText(pkg), "\"name\"\\s*:\\s*\"intelbyte\""))
                        return true;
                }
                catch {}
            }
        }
        return false;
    }

    private static bool CoolingDown(int pid)
    {
        var now = Environment.TickCount;
        lock (_cooldown)
        {
            int prev;
            if (_cooldown.TryGetValue(pid, out prev) && unchecked(now - prev) < 15000) return true;
            if (_cooldown.Count > 64) _cooldown.Clear();
            _cooldown[pid] = now;
        }
        return false;
    }

    // A frozen client keeps its connection open, so it is found again every scan. Alert once per client per
    // 10 minutes (keyed by pid + start time so a reused pid alerts again); in between it is only re-frozen.
    private static readonly Dictionary<string, int> _alerted = new Dictionary<string, int>();

    private static bool AlertedRecently(int pid)
    {
        string key;
        try { key = pid + ":" + System.Diagnostics.Process.GetProcessById(pid).StartTime.Ticks; }
        catch { key = pid.ToString(); }
        var now = Environment.TickCount;
        lock (_alerted)
        {
            int prev;
            if (_alerted.TryGetValue(key, out prev) && unchecked(now - prev) < 600000) return true;
            if (_alerted.Count > 64) _alerted.Clear();
            _alerted[key] = now;
        }
        return false;
    }

    // ---- Scan ----------------------------------------------------------------
    public static List<CdpHit> Scan()
    {
        var hits = new List<CdpHit>();
        var rows = ReadTable(AfInet);
        rows.AddRange(ReadTable(AfInet6));

        // 1) Loopback DevTools listeners in the shield range → who owns them
        var shieldListeners = new Dictionary<int, int>();
        var liveListenerKeys = new HashSet<string>();
        foreach (var r in rows)
        {
            if (r.State != StateListen || !r.LocalLoopback || r.Pid <= 4) continue;
            if (r.LocalPort >= FirstShieldPort && r.LocalPort <= LastShieldPort)
            {
                // Only guard actual browsers/Discord listening on IntelByte's shield port range,
                // and ignore automation browsers running on an empty throwaway profile (e.g. Playwright/Remotion).
                var linfo = NetGuard.DescribePid(r.Pid, "cdp-shield-listener");
                if (linfo != null && !string.IsNullOrEmpty(linfo.Name) && BrowserNames.Contains(linfo.Name))
                {
                    var lcmd = NetGuard.GetProcessCommandLine(r.Pid) ?? "";
                    if (!BrowserProfile.IsEmptyThrowawayProfile(lcmd, r.Pid))
                        shieldListeners[r.LocalPort] = r.Pid;
                }
                continue;
            }
            // 2) A browser listening on some OTHER loopback port → maybe a relaunch with a debug port
            var key = r.Pid + ":" + r.LocalPort;
            liveListenerKeys.Add(key);
            lock (_listenerSeen)
            {
                if (_listenerSeen.ContainsKey(key)) continue;
                _listenerSeen[key] = true;
            }
            var hit = CheckForeignDebugListener(r.Pid, r.LocalPort);
            if (hit != null) hits.Add(hit);
        }
        lock (_listenerSeen)
        {
            if (_listenerSeen.Count > 512)
            {
                var keep = new Dictionary<string, bool>();
                foreach (var k in liveListenerKeys) keep[k] = true;
                _listenerSeen.Clear();
                foreach (var k in keep.Keys) _listenerSeen[k] = true;
            }
        }

        // 3) Untrusted clients connected to a shield DevTools port
        if (shieldListeners.Count > 0)
        {
            foreach (var r in rows)
            {
                if (r.State != StateEstablished && r.State != StateSynSent) continue;
                if (!r.RemoteLoopback || r.Pid <= 4) continue;
                int serverPid;
                if (!shieldListeners.TryGetValue(r.RemotePort, out serverPid)) continue;
                if (IsTrustedClient(r.Pid, serverPid)) continue;
                if (CoolingDown(r.Pid)) continue;

                var info = NetGuard.DescribePid(r.Pid, "cdp-client");
                var server = NetGuard.DescribePid(serverPid, "cdp-server");
                hits.Add(new CdpHit
                {
                    Silent = AlertedRecently(r.Pid),
                    Label = "DevTools Session Hijack",
                    Target = "127.0.0.1:" + r.RemotePort + " (" + (server != null ? server.Name : "pid " + serverPid) + ")",
                    Process = info ?? new ProcessHitInfo { Pid = r.Pid, Name = "unknown", Path = "", Source = "cdp-client" },
                    Reason = "An untrusted process connected to a protected app's DevTools port. This is how modern stealers dump live cookies and sessions without touching any file.",
                });
            }
        }
        return hits;
    }

    private static CdpHit CheckForeignDebugListener(int pid, int port)
    {
        var info = NetGuard.DescribePid(pid, "cdp-listener");
        if (info == null || string.IsNullOrEmpty(info.Name) || !BrowserNames.Contains(info.Name)) return null;
        var cmd = NetGuard.GetProcessCommandLine(pid) ?? "";
        if (!NetGuard.HasSuspiciousBrowserFlags(cmd)) return null;

        // Puppeteer / Playwright / Remotion on their own empty profile: nothing to steal there.
        if (BrowserProfile.IsEmptyThrowawayProfile(cmd, pid)) return null;
        var headless = cmd.IndexOf("--headless", StringComparison.OrdinalIgnoreCase) >= 0;
        var parent = info.ParentPid > 4 ? NetGuard.DescribePid(info.ParentPid, "cdp-launcher") : null;
        var parentUntrusted = parent != null && !string.IsNullOrEmpty(parent.Path) &&
                              !parent.IsAllowlisted && !IsTrustedClient(parent.Pid, pid) &&
                              !BrowserNames.Contains(parent.Name ?? "") &&
                              !NetGuard.IsExecutableTrusted(parent.Path);

        // A signed IDE / dev tool launching headless Chrome on its own reused separate dev profile
        // is normal development (not targeting the user's real default browser profile).
        if (parent != null && !parentUntrusted && BrowserProfile.IsSeparateProfile(cmd)) return null;

        // A developer opening DevTools-remote on purpose from a terminal/IDE is fine;
        // a hidden headless instance or one spawned by an unknown binary is not.
        if (!headless && !parentUntrusted) return null;
        if (CoolingDown(pid)) return null;

        return new CdpHit
        {
            Label = headless ? "Headless Browser Cookie Dump" : "Browser Relaunched With Debug Port",
            Target = info.Name + " 127.0.0.1:" + port,
            Process = parentUntrusted ? parent : info,
            KillPid = pid,
            Reason = parentUntrusted
                ? "An untrusted program started " + info.Name + " with a remote-debugging port. Stealers do this to pull decrypted cookies and passwords straight out of the browser."
                : "A hidden headless " + info.Name + " opened a remote-debugging port. Stealers use this to read decrypted cookies and passwords.",
        };
    }
}
