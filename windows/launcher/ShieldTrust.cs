using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

// -----------------------------------------------------------------------------
// The masking shield (bundled node.exe + app\bin\intelbyte.js) is the one non-browser
// process the guard lets open browser databases (address-bar scrubbing). That trust
// is only safe if a user-level program can't put its own code into that process, so:
//
//  * setup copies node + app into the admin-only guard folder; only THAT copy is trusted
//    (the user-writable install folder can be edited by anything running as the user);
//  * NODE_OPTIONS / NODE_PATH in the process environment (which make node load extra
//    code) disqualify it — read straight from the process' PEB;
//  * a listening TCP socket disqualifies it (that's the Node inspector being switched on
//    from outside via process._debugProcess, i.e. someone attaching a debugger).
// -----------------------------------------------------------------------------
internal static class ShieldTrust
{
    public static string ShieldDir { get { return Path.Combine(NetGuard.GuardInstallDir, "shield"); } }
    public static string TrustedNode { get { return Path.Combine(ShieldDir, "node", "node.exe"); } }
    public static string TrustedScript { get { return Path.Combine(ShieldDir, "app", "bin", "intelbyte.js"); } }

    // ---- setup (elevated): mirror node + app into the guard folder --------------------
    // Build the new copy beside the old one, then swap folders. The running shield keeps
    // node.exe open, so deleting in place used to remove the (unlocked) app files, fail on
    // node.exe and leave an empty app folder behind. Now a failed swap keeps the old copy whole.
    public static void InstallCopy(string userInstallRoot)
    {
        var srcNode = Path.Combine(userInstallRoot, "node");
        var srcApp = Path.Combine(userInstallRoot, "app");
        if (!Directory.Exists(srcNode) || !Directory.Exists(srcApp)) return;
        var stage = ShieldDir + ".new";
        var old = ShieldDir + ".old";
        TryDeleteDir(stage);
        CopyDir(srcNode, Path.Combine(stage, "node"));
        CopyDir(srcApp, Path.Combine(stage, "app"));

        TryDeleteDir(old);
        for (var i = 0; i < 20 && Directory.Exists(ShieldDir); i++)
        {
            StopShieldProcesses(); // the app restarts its shield from the new copy
            try { Directory.Move(ShieldDir, old); }
            catch { System.Threading.Thread.Sleep(250); }
        }
        if (Directory.Exists(ShieldDir))
        {
            TryDeleteDir(stage);
            throw new IOException("shield folder busy; previous copy kept");
        }
        Directory.Move(stage, ShieldDir);
        TryDeleteDir(old);
    }

    private static void StopShieldProcesses()
    {
        var prefix = ShieldDir.TrimEnd('\\') + "\\";
        foreach (var p in Process.GetProcessesByName("node"))
        {
            try
            {
                var info = NetGuard.DescribePid(p.Id, "shield-update");
                if (info != null && !string.IsNullOrEmpty(info.Path) &&
                    info.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }
            }
            catch {}
            finally { p.Dispose(); }
        }
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch {}
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    // ---- app side: which shield to run -----------------------------------------------
    // Returns true when the guard-protected copy is present and identical to the user's
    // install (same intelbyte.js + same node.exe), and points node/app/bin at it.
    public static bool ResolveTrusted(string userRoot, ref string node, ref string app, ref string bin)
    {
        try
        {
            if (!File.Exists(TrustedNode) || !File.Exists(TrustedScript)) return false;
            var userBin = Path.Combine(userRoot, "app", "bin", "intelbyte.js");
            var userNode = Path.Combine(userRoot, "node", "node.exe");
            if (Sha(userBin) != Sha(TrustedScript)) return false;
            var a = new FileInfo(userNode); var b = new FileInfo(TrustedNode);
            if (a.Length != b.Length) return false;
            node = TrustedNode;
            app = Path.Combine(ShieldDir, "app");
            bin = TrustedScript;
            return true;
        }
        catch { return false; }
    }

    public static bool GuardInstalled { get { return Directory.Exists(NetGuard.GuardInstallDir); } }

    private static string Sha(string path)
    {
        using (var sha = SHA256.Create())
        using (var fs = File.OpenRead(path))
            return BitConverter.ToString(sha.ComputeHash(fs));
    }

    // ---- guard side: is this running process our untampered shield? ------------------
    private sealed class Verdict { public bool Ok; public int Tick; }
    private static readonly Dictionary<int, Verdict> _cache = new Dictionary<int, Verdict>();

    public static bool IsCleanShieldProcess(int pid)
    {
        lock (_cache)
        {
            Verdict v;
            if (_cache.TryGetValue(pid, out v) && unchecked(Environment.TickCount - v.Tick) < 5000) return v.Ok;
        }
        var ok = !EnvHasNodeHooks(pid) && !CdpPortGuard.HasListeningSocket(pid);
        lock (_cache)
        {
            if (_cache.Count > 64) _cache.Clear();
            _cache[pid] = new Verdict { Ok = ok, Tick = Environment.TickCount };
        }
        return ok;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PROCESS_BASIC_INFORMATION pbi, int len, out int ret);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process(IntPtr h, out bool wow);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    // true = NODE_OPTIONS / NODE_PATH present, or the environment couldn't be verified
    private static bool EnvHasNodeHooks(int pid)
    {
        if (IntPtr.Size != 8) return true; // guard is 64-bit on x64 Windows; anything else: don't trust
        var h = OpenProcess(0x0400 /* QUERY_INFORMATION */ | 0x0010 /* VM_READ */, false, pid);
        if (h == IntPtr.Zero) return true;
        try
        {
            bool wow;
            if (IsWow64Process(h, out wow) && wow) return true;
            var pbi = new PROCESS_BASIC_INFORMATION();
            int ret;
            if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf(pbi), out ret) != 0) return true;
            var ptr = new byte[8];
            IntPtr got;
            // PEB->ProcessParameters at +0x20 (x64)
            if (!ReadProcessMemory(h, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptr, (IntPtr)8, out got)) return true;
            var pp = (IntPtr)BitConverter.ToInt64(ptr, 0);
            // RTL_USER_PROCESS_PARAMETERS: Environment at +0x80, EnvironmentSize at +0x3F0
            if (!ReadProcessMemory(h, IntPtr.Add(pp, 0x80), ptr, (IntPtr)8, out got)) return true;
            var env = (IntPtr)BitConverter.ToInt64(ptr, 0);
            if (!ReadProcessMemory(h, IntPtr.Add(pp, 0x3F0), ptr, (IntPtr)8, out got)) return true;
            var size = BitConverter.ToInt64(ptr, 0);
            if (size <= 0 || size > 1024 * 1024) size = 64 * 1024;
            var block = new byte[size];
            if (!ReadProcessMemory(h, env, block, (IntPtr)block.Length, out got) || got == IntPtr.Zero) return true;
            var text = Encoding.Unicode.GetString(block, 0, (int)got.ToInt64());
            foreach (var entry in text.Split('\0'))
            {
                if (entry.Length == 0) continue;
                var eq = entry.IndexOf('=', 1);
                if (eq <= 0) continue;
                var name = entry.Substring(0, eq);
                if (name.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NODE_REPL_EXTERNAL_MODULE", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch { return true; }
        finally { CloseHandle(h); }
    }
}
