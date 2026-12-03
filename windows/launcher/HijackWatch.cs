using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// =============================================================================
// Browser takeover (guard side, SYSTEM). Since Chrome bound its keys to the browser
// (App-Bound Encryption) and to the device (DBSC), stealers run their code INSIDE a
// real browser instead of reading its files. Three ways in that OpenProcess
// auditing alone does not see:
//
// 1. Cross-process threads (Kernel-Process ThreadStart): a thread created in a
//    browser / Discord / Telegram / wallet / explorer by another program
//    (CreateRemoteThread, RtlCreateUserThread, NtCreateThreadEx).
// 2. Thread hijack / APC: OpenThread with SET_CONTEXT / SUSPEND rights on a thread of
//    a protected process (Kernel-Audit-API-Calls event 6).
// 3. Hijacked launches: the stealer starts the browser itself, so CreateProcess hands
//    it a full-access handle without any OpenProcess. Such a browser on the user's
//    real profile that stays suspended, or is started under a debugger, is killed and
//    its launcher frozen.
// A periodic check also catches a debugger attached to a protected process.
// =============================================================================
internal static class HijackWatch
{
    private const uint ThreadSetContext = 0x0010, ThreadSuspendResume = 0x0002, ThreadSetInformation = 0x0020;

    private static readonly Dictionary<int, int> _cooldown = new Dictionary<int, int>();
    private static int _rawThreadNotes;
    private static int _ignoredNotes;

    // ---- 1. ThreadStart (header pid = context the thread was created from, payload[0] = owner) ----
    // The header pid is NOT always a real "creator": Windows also starts thread-pool workers
    // of a process from the context of another process that queued work to it. So a
    // cross-process thread only counts with evidence (see HasInjectionEvidence).
    public static void OnThreadStart(EtwFileTracer tracer, int creatorPid, IntPtr data, int len, int ptrSize)
    {
        if (len < 8 || creatorPid <= 4) return;
        var targetPid = Marshal.ReadInt32(data, 0);
        if (targetPid == creatorPid || targetPid <= 4) return;            // the normal case: own thread
        if (!tracer.VaultGuardEnabled || creatorPid == tracer.TrustedControllerPid) return;
        var tid = Marshal.ReadInt32(data, 4);
        // ProcessID, ThreadID, StackBase, StackLimit, UserStackBase, UserStackLimit, StartAddr, Win32StartAddr
        var startOff = 8 + 5 * ptrSize;
        long start = 0;
        if (len >= startOff + ptrSize) start = ptrSize == 8 ? Marshal.ReadInt64(data, startOff) : (uint)Marshal.ReadInt32(data, startOff);
        if (Interlocked.Increment(ref _rawThreadNotes) <= 3)
        {
            var c0 = creatorPid; var t0 = targetPid; var d0 = tid; var s0 = start; var l0 = len;
            ThreadPool.QueueUserWorkItem(delegate(object _) { NetGuard.GuardNote("XTHREAD-RAW creator=" + c0 + " target=" + t0 + " tid=" + d0 + " len=" + l0 + " start=0x" + s0.ToString("X")); });
        }
        var c = creatorPid; var t = targetPid; var td = tid; var st = start;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, c, t, td, st, "a thread created in it by another program"); });
    }

    // ---- 2. OpenThread audit (event 6: TargetPid | TargetTid | DesiredAccess | ReturnCode) ----
    public static void OnOpenThread(EtwFileTracer tracer, int callerPid, IntPtr data, int len)
    {
        if (len < 16 || callerPid <= 4 || !tracer.VaultGuardEnabled) return;
        var target = Marshal.ReadInt32(data, 0);
        var access = (uint)Marshal.ReadInt32(data, 8);
        var rc = (uint)Marshal.ReadInt32(data, 12);
        if (rc != 0 || target <= 4 || target == callerPid || callerPid == tracer.TrustedControllerPid) return;
        if ((access & ~0x001FFFFFu) != 0) return; // layout sanity
        if ((access & (ThreadSetContext | ThreadSuspendResume | ThreadSetInformation)) == 0) return;
        if (!ProcessAccessWatch.IsProtectedPid(target)) return;
        var c = callerPid; var t = target;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, c, t, 0, 0, "a thread hijack / APC attempt"); });
    }

    // ---- 3. every new process: is it a browser hijacked at launch? ----
    public static void OnProcessStart(EtwFileTracer tracer, int childPid, int parentPid)
    {
        try
        {
            if (!tracer.VaultGuardEnabled || parentPid <= 4 || parentPid == tracer.TrustedControllerPid) return;
            var info = NetGuard.DescribePid(childPid, "hijack-launch");
            if (info == null || string.IsNullOrEmpty(info.Path)) return;
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            if (!BrowserMemoryWatch.Protected.Contains(stem)) return;
            var parent = NetGuard.DescribePid(parentPid, "hijack-launcher");
            if (parent == null || string.IsNullOrEmpty(parent.Path) || IsTrustedActor(parent, childPid)) return;

            // Check after a brief initial settle (30ms) and again shortly after: Windows can
            // still be initializing the child's first thread at 0ms, and legitimate launchers
            // briefly suspend to assign a job object. Require two consecutive suspended sightings
            // (30ms + 80ms) so benign unsigned launchers (Playnite/Flow Launcher/AHK) don't false-fire,
            // while still catching debuggers immediately on any pass.
            const int need = 2;
            var suspendedHits = 0;
            var waits = new[] { 30, 80, 120, 120 };
            for (var i = 0; i < waits.Length; i++)
            {
                Thread.Sleep(waits[i]);
                if (!Alive(childPid)) return;
                if (NetGuard.HasDebugPort(childPid))
                {
                    Block(tracer, parent, childPid, info.Name, "started under a debugger by another program");
                    return;
                }
                if (IsFullySuspended(childPid)) { if (++suspendedHits >= need) break; }
                else suspendedHits = 0;
            }
            if (suspendedHits < need) return;
            // a tool's own throwaway profile holds no user data
            if (BrowserProfile.IsSeparateProfile(NetGuard.GetProcessCommandLine(childPid))) return;
            Block(tracer, parent, childPid, info.Name, "started suspended by another program (code-injection setup)");
        }
        catch {}
    }

    // ---- 4. periodic: debugger attached to a protected process ----
    public static void CheckDebuggers(EtwFileTracer tracer, IEnumerable<int> protectedPids)
    {
        if (!tracer.VaultGuardEnabled) return;
        foreach (var pid in protectedPids)
        {
            try
            {
                if (!NetGuard.HasDebugPort(pid)) continue;
                var info = NetGuard.DescribePid(pid, "debugged");
                if (info == null) continue;
                var parent = info.ParentPid > 4 ? NetGuard.DescribePid(info.ParentPid, "debugger") : null;
                // An attach (DebugActiveProcess) by an untrusted program is already stopped by the
                // OpenProcess audit; what's left is a browser launched as a debuggee by its parent.
                if (parent == null || string.IsNullOrEmpty(parent.Path) || IsTrustedActor(parent, pid)) continue;
                Block(tracer, parent, pid, info.Name, "running under a debugger started by another program");
            }
            catch {}
        }
    }

    // ---- judgement shared by 1 and 2 ----
    private static void Judge(EtwFileTracer tracer, int creator, int target, int tid, long start, string how)
    {
        try
        {
            string tname;
            if (!IsProtectedTarget(target, out tname)) return;
            if (tid != 0 && IsInitialThread(target, tid)) return; // the process' first thread comes from its parent
            if (tid != 0)
            {
                string why;
                if (!HasInjectionEvidence(creator, target, start, out why))
                {
                    if (Interlocked.Increment(ref _ignoredNotes) <= 30) // diagnostics only; don't flood the log
                        NetGuard.GuardNote("XTHREAD-IGNORED creator=" + creator + " target=" + target + " (" + tname + ") start=0x" + start.ToString("X") + " no evidence");
                    return;
                }
                how += " (" + why + ")";
            }
            lock (_cooldown)
            {
                int prev;
                if (_cooldown.TryGetValue(creator, out prev) && unchecked(Environment.TickCount - prev) < 15000) return;
            }
            var c = NetGuard.DescribePid(creator, "hijack-creator");
            if (c == null) return;
            if (string.IsNullOrEmpty(c.Path))
            {
                var rec = NetGuard.GetRecordedImage(creator);
                if (rec == null) return;
                c.Path = rec.Path; c.Name = Path.GetFileName(rec.Path);
            }
            if (IsTrustedActor(c, target)) return;
            lock (_cooldown) { if (_cooldown.Count > 128) _cooldown.Clear(); _cooldown[creator] = Environment.TickCount; }

            var shell = tname.StartsWith("explorer", StringComparison.OrdinalIgnoreCase);
            var frozen = NetGuard.SuspendProcessTreeDirect(creator, tracer.TrustedControllerPid) > 0;
            var closed = false;
            if (!shell)
            {
                try { using (var p = Process.GetProcessById(target)) { p.Kill(); closed = true; } } catch {}
            }
            tracer.EnqueueAlert("Code Injection Blocked",
                tname + " (PID " + target + "): " + how + (closed ? " — process closed" : ""),
                creator, c.Name ?? "?", c.Path ?? "", false, frozen);
        }
        catch {}
    }

    private static void Block(EtwFileTracer tracer, ProcessHitInfo launcher, int browserPid, string browserName, string how)
    {
        lock (_cooldown)
        {
            int prev;
            if (_cooldown.TryGetValue(launcher.Pid, out prev) && unchecked(Environment.TickCount - prev) < 15000) return;
            if (_cooldown.Count > 128) _cooldown.Clear();
            _cooldown[launcher.Pid] = Environment.TickCount;
        }
        NetGuard.KillProcessTreeDirect(browserPid, tracer.TrustedControllerPid);
        var frozen = NetGuard.SuspendProcessTreeDirect(launcher.Pid, tracer.TrustedControllerPid) > 0;
        tracer.EnqueueAlert("Browser Hijack Blocked", browserName + " (PID " + browserPid + ") " + how,
            launcher.Pid, launcher.Name ?? "?", launcher.Path ?? "", false, frozen);
    }

    // Who may legitimately reach into a protected process: Windows / allowlisted processes,
    // signed installed software (not script engines, not from Temp/Downloads), the same
    // application family (a browser and its own helpers), IntelByte's shield, and a tool
    // driving a browser it started on its own empty profile.
    private static bool IsTrustedActor(ProcessHitInfo actor, int targetPid)
    {
        if (actor.IsAllowlisted) return true;
        if (NetGuard.IsIntelByteShieldNode(actor.Pid, actor.Path)) return true;
        var stem = Path.GetFileNameWithoutExtension(actor.Path ?? "");
        if (BrowserMemoryWatch.Protected.Contains(stem) && NetGuard.IsExecutableTrusted(actor.Path)) return true;
        if (NetGuard.IsTrustedProcessToucher(actor.Path)) return true;
        if (BrowserProfile.IsAutomationChildOf(actor.Pid, targetPid)) return true;
        return false;
    }

    // ---- evidence that a cross-process thread is an injection ----
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr mod, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibrary(string name);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] mods, int cb, out int needed, uint filter);
    [StructLayout(LayoutKind.Sequential)] private struct MODULEINFO { public IntPtr Base; public int Size; public IntPtr Entry; }
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetModuleInformation(IntPtr h, IntPtr mod, out MODULEINFO mi, int cb);

    private static HashSet<long> _loaderAddrs;
    private static HashSet<long> LoaderAddrs()
    {
        if (_loaderAddrs != null) return _loaderAddrs;
        var set = new HashSet<long>();
        foreach (var dll in new[] { "kernel32.dll", "kernelbase.dll", "ntdll.dll" })
        {
            var m = GetModuleHandle(dll);
            if (m == IntPtr.Zero) m = LoadLibrary(dll);
            if (m == IntPtr.Zero) continue;
            foreach (var fn in new[] { "LoadLibraryA", "LoadLibraryW", "LoadLibraryExA", "LoadLibraryExW", "LdrLoadDll" })
            {
                var a = GetProcAddress(m, fn);
                if (a != IntPtr.Zero) set.Add(a.ToInt64());
            }
        }
        _loaderAddrs = set;
        return set;
    }

    // A real injection shows at least one of: the new thread starts in a DLL loader
    // (classic DLL injection), starts outside every module of the target (shellcode), or
    // the "creator" really holds a handle to the target that allows creating threads.
    private static bool HasInjectionEvidence(int creator, int target, long start, out string why)
    {
        why = null;
        if (start != 0 && LoaderAddrs().Contains(start)) { why = "starts in LoadLibrary"; return true; }
        if (start != 0 && !InModules(target, start)) { why = "starts outside any loaded module"; return true; }
        if (HoldsHandle(creator, target, 0x0002 /* PROCESS_CREATE_THREAD */)) { why = "holds a create-thread handle"; return true; }
        return false;
    }

    private static bool InModules(int pid, long addr)
    {
        var h = OpenProcess(0x0410 /* QUERY_INFORMATION | VM_READ */, false, pid);
        if (h == IntPtr.Zero) return true; // can't check -> not evidence
        try
        {
            var mods = new IntPtr[1024];
            int needed;
            if (!EnumProcessModulesEx(h, mods, mods.Length * IntPtr.Size, out needed, 3 /* LIST_MODULES_ALL */)) return true;
            var n = Math.Min(mods.Length, needed / IntPtr.Size);
            for (var i = 0; i < n; i++)
            {
                MODULEINFO mi;
                if (!GetModuleInformation(h, mods[i], out mi, Marshal.SizeOf(typeof(MODULEINFO)))) continue;
                var b = mi.Base.ToInt64();
                if (addr >= b && addr < b + mi.Size) return true;
            }
            return false;
        }
        catch { return true; }
        finally { CloseHandle(h); }
    }

    // Does `owner` hold a handle to process `target` with any of `accessBits`?
    internal static bool HoldsHandle(int owner, int target, uint accessBits)
    {
        var ours = OpenProcess(0x1000, false, target);
        if (ours == IntPtr.Zero) return false;
        var buf = IntPtr.Zero;
        try
        {
            var len = 1 << 22;
            while (true)
            {
                buf = Marshal.AllocHGlobal(len);
                int ret;
                var st = NtQuerySystemInformation(64 /* SystemExtendedHandleInformation */, buf, len, out ret);
                if (st == 0) break;
                Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
                if ((uint)st != 0xC0000004 || len >= (1 << 28)) return false;
                len = Math.Max(len * 2, ret + (1 << 16));
            }
            var self = Process.GetCurrentProcess().Id;
            var count = Marshal.ReadIntPtr(buf).ToInt64();
            var entry = IntPtr.Size == 8 ? 40 : 28;
            var start = IntPtr.Add(buf, IntPtr.Size * 2);
            long obj = 0;
            var p0 = start;
            for (long i = 0; i < count; i++, p0 = IntPtr.Add(p0, entry))
            {
                if (Marshal.ReadIntPtr(p0, IntPtr.Size).ToInt64() != self) continue;
                if (Marshal.ReadIntPtr(p0, IntPtr.Size * 2).ToInt64() != ours.ToInt64()) continue;
                obj = Marshal.ReadIntPtr(p0).ToInt64();
                break;
            }
            if (obj == 0) return false;
            p0 = start;
            for (long i = 0; i < count; i++, p0 = IntPtr.Add(p0, entry))
            {
                if (Marshal.ReadIntPtr(p0).ToInt64() != obj) continue;
                if ((int)Marshal.ReadIntPtr(p0, IntPtr.Size).ToInt64() != owner) continue;
                var access = (uint)Marshal.ReadInt32(p0, IntPtr.Size * 3);
                if ((access & accessBits) != 0) return true;
            }
            return false;
        }
        catch { return false; }
        finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); CloseHandle(ours); }
    }

    private static bool IsProtectedTarget(int pid, out string name)
    {
        name = null;
        // What is this pid NOW? PIDs are reused within seconds, so the 1.5 s map and the image
        // recorded at start can describe an older process. A live process is judged by its
        // current image; the recording only fills in for one that already exited.
        string path = null;
        var d = NetGuard.DescribePid(pid, "hijack-target");
        if (d != null && !string.IsNullOrEmpty(d.Path)) path = d.Path;
        else
        {
            var rec = NetGuard.GetRecordedImage(pid);
            if (rec != null) path = rec.Path;
        }
        if (string.IsNullOrEmpty(path)) return false;
        var stem = Path.GetFileNameWithoutExtension(path);
        if (BrowserMemoryWatch.Protected.Contains(stem)) { name = Path.GetFileName(path); return true; }
        if (string.Equals(stem, "explorer", StringComparison.OrdinalIgnoreCase) && NetGuard.IsExecutableTrusted(path))
        { name = "explorer.exe (Windows shell)"; return true; }
        if (d != null && NetGuard.IsIntelByteShieldNode(pid, path)) { name = "IntelByte shield"; return true; }
        return false;
    }

    private static bool IsInitialThread(int pid, int tid)
    {
        try
        {
            using (var p = Process.GetProcessById(pid))
            {
                ProcessThread first = null;
                foreach (ProcessThread th in p.Threads)
                {
                    try { if (first == null || th.StartTime < first.StartTime) first = th; } catch {}
                }
                return first != null && first.Id == tid;
            }
        }
        catch { return false; }
    }

    private static bool IsFullySuspended(int pid)
    {
        try
        {
            using (var p = Process.GetProcessById(pid))
            {
                var n = 0;
                foreach (ProcessThread th in p.Threads)
                {
                    n++;
                    if (th.ThreadState != System.Diagnostics.ThreadState.Wait || th.WaitReason != ThreadWaitReason.Suspended) return false;
                }
                return n > 0;
            }
        }
        catch { return false; }
    }

    private static bool Alive(int pid)
    {
        try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; } catch { return false; }
    }
}
