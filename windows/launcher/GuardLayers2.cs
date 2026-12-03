using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// =============================================================================
// DevicePaths: kernel events name files "\Device\HarddiskVolume3\Users\...". File APIs
// need "C:\Users\...". (File.Exists on a device path just says "no" — which made the
// DropWatch quarantine believe a planted DLL was already gone.)
// =============================================================================
internal static class DevicePaths
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int max);

    private static readonly object _lock = new object();
    private static List<KeyValuePair<string, string>> _map;
    private static int _builtTick;

    // A \Device\HarddiskVolumeN without a drive letter is not the user's live disk: Windows Sandbox / container
    // base layers, mounted VHDs, recovery partitions. Hyper-V's vmwp.exe serves such files to a VM, so a program
    // inside the VM scanning ITS profiles must not look like vmwp.exe reading the host's vaults.
    public static bool IsDetachedVolume(string path)
    {
        const string prefix = @"\Device\HarddiskVolume";
        if (string.IsNullOrEmpty(path) || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        // \Device\HarddiskVolumeShadowCopyN is a snapshot OF the live disk (a known stealer route): never "detached".
        if (path.Length <= prefix.Length || !char.IsDigit(path[prefix.Length])) return false;
        return ToDos(path) == null;
    }

    public static string ToDos(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.Length > 2 && path[1] == ':') return path;
        if (!path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return path;
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var kv in Map(pass == 1))
            {
                if (path.Length > kv.Key.Length && path[kv.Key.Length] == '\\' &&
                    path.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value + path.Substring(kv.Key.Length);
            }
        }
        return null;
    }

    private static List<KeyValuePair<string, string>> Map(bool rebuild)
    {
        lock (_lock)
        {
            if (_map != null && !rebuild && unchecked(Environment.TickCount - _builtTick) < 300000) return _map;
            if (_map != null && rebuild && unchecked(Environment.TickCount - _builtTick) < 5000) return _map;
            var list = new List<KeyValuePair<string, string>>();
            var sb = new StringBuilder(1024);
            for (var c = 'A'; c <= 'Z'; c++)
            {
                sb.Length = 0;
                var drive = c + ":";
                if (QueryDosDevice(drive, sb, sb.Capacity) == 0) continue;
                var target = sb.ToString();
                if (target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
                    list.Add(new KeyValuePair<string, string>(target, drive));
            }
            _map = list;
            _builtTick = Environment.TickCount;
            return _map;
        }
    }
}

// =============================================================================
// FreshBinaries: "signed" is not "trusted" for a program that appeared in the user's
// profile within the last day. Stealers signed with stolen / cheap certificates are
// dropped into AppData and run at once; installed software has been there longer.
// The guard also remembers executables it SAW being written (so back-dating the file's
// timestamps doesn't help).
// =============================================================================
internal static class FreshBinaries
{
    private const int FreshMs = 24 * 60 * 60 * 1000;
    private static readonly object _lock = new object();
    private sealed class WriteRec { public int Tick; public string Writer; }
    private static readonly Dictionary<string, WriteRec> _written = new Dictionary<string, WriteRec>(StringComparer.Ordinal);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

    private static string ImageOf(int pid)
    {
        if (pid <= 4) return pid == 4 ? "System" : null;
        var h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var n = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    // Hot path (Kernel-File create with a write disposition): cheap string tests first; only an
    // executable written into a user profile costs one image-name lookup of the WRITER.
    public static void NoteWrite(string low, int writerPid)
    {
        if (!(low.EndsWith(".exe", StringComparison.Ordinal) || low.EndsWith(".dll", StringComparison.Ordinal) ||
              low.EndsWith(".scr", StringComparison.Ordinal) || low.EndsWith(".com", StringComparison.Ordinal))) return;
        var u = low.IndexOf(@"\users\", StringComparison.Ordinal);
        if (u < 0) return;
        var key = low.Substring(u);
        string writer = null;
        try { writer = ImageOf(writerPid); } catch {}
        lock (_lock)
        {
            if (_written.Count > 1024)
            {
                var now = Environment.TickCount;
                var old = new List<string>();
                foreach (var kv in _written) if (unchecked(now - kv.Value.Tick) > FreshMs) old.Add(kv.Key);
                foreach (var k in old) _written.Remove(k);
                if (_written.Count > 1024) _written.Clear();
            }
            _written[key] = new WriteRec { Tick = Environment.TickCount, Writer = writer };
        }
    }

    // A fresh executable is an UPDATE (not a drop) when we saw who wrote it and that writer is itself
    // part of the system or of installed, signed software: Windows Installer / TrustedInstaller, an
    // updater under Program Files, or a mainstream-signed updater outside the throwaway folders.
    // seen = false when the write happened while IntelByte wasn't watching (then judge by location).
    public static bool WrittenByUpdater(string path, out bool seen)
    {
        seen = false;
        if (string.IsNullOrEmpty(path)) return false;
        var low = path.ToLowerInvariant();
        var u = low.IndexOf(@"\users\", StringComparison.Ordinal);
        if (u < 0) return false;
        WriteRec rec;
        lock (_lock)
        {
            if (!_written.TryGetValue(low.Substring(u), out rec) || unchecked(Environment.TickCount - rec.Tick) >= FreshMs) return false;
        }
        seen = true;
        var w = rec.Writer;
        if (string.IsNullOrEmpty(w)) return false;
        if (w == "System") return true;
        var wl = w.ToLowerInvariant();
        // From Windows itself only the installer engines count; cmd / PowerShell / robocopy also live in
        // System32 and are exactly what a dropper uses to copy a signed binary into place.
        if (NetGuard.IsWindowsSystemBinary(w))
        {
            var wn = Path.GetFileNameWithoutExtension(wl);
            return wn == "msiexec" || wn == "trustedinstaller" || wn == "tiworker";
        }
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant() + "\\";
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant() + "\\";
        if (wl.StartsWith(pf, StringComparison.Ordinal) || wl.StartsWith(pf86, StringComparison.Ordinal)) return true;
        if (NetGuard.IsInTransientUserDir(w) || IsFresh(w)) return false;
        return NetGuard.VerifyAuthenticodePublisher(w, NetGuard.TrustedMainstreamPublishers);
    }

    // Write not observed: a fresh signed binary still counts as an update when it sits in its own
    // publisher's home (AppData\Local\Google\..., AppData\Local\Discord\..., AppData\Local\Programs\...),
    // not in some random profile folder a dropper picked.
    public static bool InPublisherHome(string path)
    {
        if (string.IsNullOrEmpty(path) || NetGuard.IsInTransientUserDir(path)) return false;
        var low = path.ToLowerInvariant();
        string rest = null;
        foreach (var root in new[] { @"\appdata\local\", @"\appdata\roaming\" })
        {
            var i = low.IndexOf(root, StringComparison.Ordinal);
            if (i >= 0) { rest = low.Substring(i + root.Length); break; }
        }
        if (rest == null) return false;
        var slash = rest.IndexOf('\\');
        if (slash <= 0) return false;
        var top = rest.Substring(0, slash);
        if (top == "programs")
            return NetGuard.VerifyAuthenticodePublisher(path, NetGuard.TrustedMainstreamPublishers);
        var squeezed = top.Replace(" ", "").Replace("-", "").Replace("_", "");
        foreach (var pub in NetGuard.TrustedMainstreamPublishers)
        {
            var word = pub.Split(' ')[0].ToLowerInvariant();
            if (word.Length < 3 || squeezed.IndexOf(word, StringComparison.Ordinal) < 0) continue;
            if (NetGuard.VerifyAuthenticodePublisher(path, new[] { pub })) return true;
        }
        return false;
    }

    public static bool IsFresh(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var low = path.ToLowerInvariant();
        var u = low.IndexOf(@"\users\", StringComparison.Ordinal);
        if (u < 0) return false;
        // IntelByte's own install updates itself in place
        if (low.IndexOf(@"\appdata\local\programs\intelbyte\", StringComparison.Ordinal) >= 0) return false;
        lock (_lock)
        {
            WriteRec r;
            if (_written.TryGetValue(low.Substring(u), out r) && unchecked(Environment.TickCount - r.Tick) < FreshMs) return true;
        }
        try
        {
            var newest = File.GetCreationTimeUtc(path);
            var w = File.GetLastWriteTimeUtc(path);
            if (w > newest) newest = w;
            return (DateTime.UtcNow - newest).TotalMilliseconds < FreshMs;
        }
        catch { return false; }
    }
}

// =============================================================================
// ProfileSweepWatch: before stealing, an info-stealer walks a fixed list of 30-80 browser,
// wallet and chat-app data folders (most of which don't even exist on the PC). Normal
// software touches its own folder; nothing legitimate visits five of these within seconds.
// =============================================================================
internal static class ProfileSweepWatch
{
    private static readonly string[] Families =
    {
        @"\google\chrome\user data", @"\microsoft\edge\user data", @"\bravesoftware\brave-browser\user data",
        @"\opera software\opera", @"\yandex\yandexbrowser\user data", @"\vivaldi\user data", @"\chromium\user data",
        @"\mozilla\firefox\profiles", @"\thunderbird\profiles", @"\appdata\roaming\discord", @"\telegram desktop\tdata",
        @"\exodus\exodus.wallet", @"\atomic\local storage", @"\electrum\wallets", @"\ethereum\keystore", @"\coinomi\",
        @"\guarda\", @"\armory\", @"\bytecoin\", @"\jaxx\", @"\zcash\", @"\walletwasabi\", @"\ledger live\",
        @"\comodo\dragon\user data", @"\epic privacy browser\user data", @"\centbrowser\user data", @"\7star\7star\user data",
        @"\amigo\user data", @"\torch\user data", @"\kometa\user data", @"\orbitum\user data", @"\uran\user data",
    };
    private const int Threshold = 5;
    private const int WindowMs = 5000;

    private sealed class Track { public int First; public ulong Mask; public int Count; }
    private static readonly object _lock = new object();
    private static readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();
    private static readonly Dictionary<int, int> _judged = new Dictionary<int, int>();
    private static int _lastPid, _lastFamily = -1;

    // Hot path: called for every file create under AppData.
    public static void Note(EtwFileTracer tracer, int pid, string low)
    {
        if (low.IndexOf(@"\appdata\", StringComparison.Ordinal) < 0) return;
        // Skip MSIX / Store package virtualized mirrors
        if (low.IndexOf(@"\appdata\local\packages\", StringComparison.Ordinal) >= 0) return;
        var fam = -1;
        for (var i = 0; i < Families.Length; i++)
            if (low.IndexOf(Families[i], StringComparison.Ordinal) >= 0) { fam = i; break; }
        if (fam < 0) return;
        if (DevicePaths.IsDetachedVolume(low)) return;      // a VM / container layer, not this PC's profiles
        if (pid == _lastPid && fam == _lastFamily) return; // the app working in its own folder
        _lastPid = pid; _lastFamily = fam;
        var now = Environment.TickCount;
        string fire = null;
        lock (_lock)
        {
            Track t;
            if (!_tracks.TryGetValue(pid, out t) || unchecked(now - t.First) > WindowMs)
            {
                if (_tracks.Count > 256) _tracks.Clear();
                t = new Track { First = now };
                _tracks[pid] = t;
            }
            var bit = 1UL << fam;
            if ((t.Mask & bit) != 0) return;
            t.Mask |= bit;
            if (++t.Count < Threshold) return;
            int prev;
            if (_judged.TryGetValue(pid, out prev) && unchecked(now - prev) < 60000) return;
            if (_judged.Count > 128) _judged.Clear();
            _judged[pid] = now;
            var names = new List<string>();
            for (var i = 0; i < Families.Length; i++)
                if ((t.Mask & (1UL << i)) != 0) names.Add(Families[i].Trim('\\').Replace(@"\user data", ""));
            fire = string.Join(", ", names.ToArray());
        }
        var p = pid; var f = fire;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, p, f); });
    }

    private static void Judge(EtwFileTracer tracer, int pid, string what)
    {
        try
        {
            if (pid == tracer.TrustedControllerPid || !tracer.VaultGuardEnabled) return;
            var info = NetGuard.DescribePid(pid, "sweep");
            if (info == null) return;
            if (string.IsNullOrEmpty(info.Path))
            {
                var rec = NetGuard.GetRecordedImage(pid);
                if (rec == null) return;
                info.Path = rec.Path; info.Name = Path.GetFileName(rec.Path);
            }
            if (info.IsAllowlisted || NetGuard.IsIntelByteShieldNode(pid, info.Path)) return;
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            // Windows itself (search indexer, Explorer, Defender) and installed, signed software (backup, AV)
            if (NetGuard.IsVaultReaderAllowlisted(pid, info.Name, info.Path)) return;
            if (NetGuard.IsTrustedProcessToucher(info.Path) && !string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase)) return;
            var notShell = !NetGuard.ScriptRuntimes.Contains(stem) &&
                           !string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase) &&
                           !BrowserMemoryWatch.DumpLolbins.Contains(stem);
            if (notShell)
            {
                var plow = info.Path.ToLowerInvariant();
                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant() + "\\";
                var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant() + "\\";
                var inPf = plow.StartsWith(pf, StringComparison.Ordinal) || (pf86.Length > 1 && plow.StartsWith(pf86, StringComparison.Ordinal));
                var inUserProgs = plow.IndexOf(@"\appdata\local\programs\", StringComparison.Ordinal) >= 0;
                // Freshly updated signed tools in Program Files / AppData\Local\Programs (CCleaner, WizTree, WinRAR, backups)
                if ((inPf || inUserProgs) && NetGuard.IsExecutableTrusted(info.Path)) return;
                // Established unsigned tools in admin-only Program Files (7-Zip, BleachBit, LibreWolf, FreeFileSync)
                if (inPf && !NetGuard.IsInTransientUserDir(info.Path) && !FreshBinaries.IsFresh(info.Path)) return;
            }
            var frozen = NetGuard.SuspendProcessTreeDirect(pid, tracer.TrustedControllerPid) > 0;
            NetGuard.GuardNote("PROFILE-SWEEP " + info.Name + " (" + pid + ") " + info.Path + " -> " + what);
            tracer.EnqueueAlert("Profile Sweep Blocked", what, pid, info.Name ?? "?", info.Path, false, frozen);
        }
        catch {}
    }
}

// =============================================================================
// RawDiskWatch: an elevated stealer can skip every file check by reading the disk
// itself (\\.\C:, raw NTFS parsing) or a shadow-copy volume. Opening a raw volume for
// reading needs admin; an unsigned / freshly dropped elevated program doing it is frozen.
// (Reads THROUGH a shadow copy — \Device\HarddiskVolumeShadowCopyN\Users\... — are
// already caught by the vault rules, which match the path tail.)
// =============================================================================
internal static class RawDiskWatch
{
    private static readonly Dictionary<int, int> _cooldown = new Dictionary<int, int>();
    private static int _seen;

    // Hot path: a raw volume open names the device and nothing after it.
    public static bool IsCandidate(string low)
    {
        if (!low.StartsWith(@"\device\harddiskvolume", StringComparison.Ordinal)) return false;
        for (var i = 22; i < low.Length; i++)
        {
            var ch = low[i];
            if (ch == '\\') return false;
        }
        return true;
    }

    public static void Check(EtwFileTracer tracer, int pid, string low)
    {
        lock (_cooldown)
        {
            int prev;
            if (_cooldown.TryGetValue(pid, out prev) && unchecked(Environment.TickCount - prev) < 30000) return;
            if (_cooldown.Count > 128) _cooldown.Clear();
            _cooldown[pid] = Environment.TickCount;
        }
        var p = pid; var l = low;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, p, l); });
    }

    private static void Judge(EtwFileTracer tracer, int pid, string low)
    {
        try
        {
            if (pid == tracer.TrustedControllerPid || !tracer.VaultGuardEnabled) return;
            var info = NetGuard.DescribePid(pid, "rawdisk");
            if (info == null || string.IsNullOrEmpty(info.Path)) return;
            if (Interlocked.Increment(ref _seen) <= 5) NetGuard.GuardNote("RAWVOL-SEEN " + info.Name + " (" + pid + ") " + low);
            if (info.IsAllowlisted || !NetGuard.IsPidElevated(pid)) return; // without admin a volume handle can't read data
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            var notScriptOrLolbin = !NetGuard.ScriptRuntimes.Contains(stem) && !BrowserMemoryWatch.DumpLolbins.Contains(stem);
            var plow = info.Path.ToLowerInvariant();
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).ToLowerInvariant() + "\\";
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant() + "\\";
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant() + "\\";
            var inAdminDir = plow.StartsWith(win, StringComparison.Ordinal) ||
                             plow.StartsWith(pf, StringComparison.Ordinal) ||
                             (pf86.Length > 1 && plow.StartsWith(pf86, StringComparison.Ordinal));
            // Signed binaries in admin-only dirs (Windows / Program Files) are allowed even right after install/update
            // (WizTree, Everything, CrystalDiskInfo, HWInfo, VeraCrypt, VMware, VirtualBox, Macrium, Samsung Magician).
            var trusted = notScriptOrLolbin && !NetGuard.IsInTransientUserDir(info.Path) &&
                          NetGuard.IsExecutableTrusted(info.Path) &&
                          (inAdminDir || !FreshBinaries.IsFresh(info.Path));
            if (trusted) return; // chkdsk, defrag, backup and AV software
            var frozen = NetGuard.SuspendProcessTreeDirect(pid, tracer.TrustedControllerPid) > 0;
            tracer.EnqueueAlert("Raw Disk Access Blocked", low, pid, info.Name ?? "?", info.Path, false, frozen);
        }
        catch {}
    }
}

// =============================================================================
// ImageLoadWatch: code pushed into a browser without a remote thread — a Windows hook DLL
// (SetWindowsHookEx), AppInit/IFEO-style registry loading, a planted DLL — still has to
// be LOADED by the browser. A protected app loading an unsigned DLL from Temp, Downloads
// or another user-writable place is killed (its memory now runs foreign code) and the
// DLL is moved to quarantine.
// =============================================================================
internal static class ImageLoadWatch
{
    private static readonly Dictionary<string, int> _cooldown = new Dictionary<string, int>(StringComparer.Ordinal);
    private static int _raw;

    // Microsoft-Windows-Kernel-Process event 5 (ImageLoad):
    // ImageBase(P) ImageSize(P) ProcessID(4) ImageCheckSum(4) TimeDateStamp(4) DefaultBase(P) ImageName(UTF-16)
    public static void OnEvent(EtwFileTracer tracer, IntPtr data, int len, int ptrSize)
    {
        if (!tracer.VaultGuardEnabled) return;
        var pidOff = ptrSize * 2;
        var nameOff = ptrSize * 3 + 12;
        if (len <= nameOff + 8) return;
        var pid = Marshal.ReadInt32(data, pidOff);
        if (pid <= 4 || !ProcessAccessWatch.IsProtectedPid(pid)) return;
        var name = Marshal.PtrToStringUni(new IntPtr(data.ToInt64() + nameOff), (len - nameOff) / 2);
        var nul = name.IndexOf('\0');
        if (nul >= 0) name = name.Substring(0, nul);
        if (Interlocked.Increment(ref _raw) <= 3) NetGuard.GuardNote("IMGLOAD-RAW pid=" + pid + " " + name);
        var low = name.ToLowerInvariant();
        // Fast exits: the OS and installed programs
        if (low.IndexOf(@"\windows\", StringComparison.Ordinal) >= 0 || low.IndexOf(@"\program files", StringComparison.Ordinal) >= 0) return;
        // ProgramData holds legitimate system-wide injectors (e.g. Windhawk mods, AV hooks): user folders only
        if (low.IndexOf(@"\users\", StringComparison.Ordinal) < 0) return;
        var p = pid; var n = name;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, p, n); });
    }

    private static void Judge(EtwFileTracer tracer, int pid, string devPath)
    {
        try
        {
            var path = DevicePaths.ToDos(devPath) ?? devPath;
            var low = path.ToLowerInvariant();
            lock (_cooldown)
            {
                int prev;
                var key = pid + "|" + low;
                if (_cooldown.TryGetValue(key, out prev) && unchecked(Environment.TickCount - prev) < 60000) return;
                if (_cooldown.Count > 512) _cooldown.Clear();
                _cooldown[key] = Environment.TickCount;
            }
            string tname;
            if (!ProcessAccessWatch.TryGetProtectedName(pid, out tname)) return;
            var target = NetGuard.DescribePid(pid, "imgload");
            if (target == null || string.IsNullOrEmpty(target.Path)) return;
            var transient = NetGuard.IsInTransientUserDir(path);
            // The app's own files (per-user installs: Chrome/Discord/Telegram in AppData) — planting
            // files there is DropWatch's job. (On a real PC every such module was signed anyway.)
            var appDir = (Path.GetDirectoryName(target.Path) ?? "").ToLowerInvariant();
            var appRoot = (Path.GetDirectoryName(appDir) ?? appDir).ToLowerInvariant();
            var own = appRoot.Length > 3 && low.StartsWith(appRoot + "\\", StringComparison.Ordinal);
            var signed = File.Exists(path) && NetGuard.IsExecutableTrusted(path);
            // Signed modules of installed software (password managers, IMEs, accessibility tools,
            // browser components such as Widevine) are fine; nothing untrusted loads from Temp/Downloads.
            if (!transient && (signed || own)) return;
            // Signed mainstream vendor DLLs even in Temp (e.g. installer/driver helpers) are safe;
            // ALL unsigned DLLs in Temp/Downloads/Desktop/Public (e.g. ibhook) stay 100% blocked.
            if (transient && signed && NetGuard.VerifyAuthenticodePublisher(path, NetGuard.TrustedMainstreamPublishers)) return;
            var stem = Path.GetFileNameWithoutExtension(target.Path);
            // Target app's own User Data / Roaming data folder (Chrome/Brave/Edge downloaded components
            // such as SODA/ScreenAI/Widevine, Firefox GMP, Discord mods, wallet Electron modules).
            if (!transient && IsTargetOwnDataDir(stem, low)) return;
            // Legitimate browser profile components / user-installed client mods
            if (!transient &&
                (low.IndexOf(@"\gmp-", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf(@"\widevinecdm\", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf(@"\betterdiscord\", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf(@"\vencord\", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf(@"\equicord\", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf(@"\appdata\roaming\discord\", StringComparison.Ordinal) >= 0))
                return;
            var isShell = string.Equals(stem, "explorer", StringComparison.OrdinalIgnoreCase);
            // Unsigned module from a normal user folder: act only if it appeared within the last day
            // (dropped by whatever is injecting it); older ones belong to installed tools -> note only.
            if (!transient && (isShell || !FreshBinaries.IsFresh(path)))
            {
                NetGuard.GuardNote("IMGLOAD-NOTE " + tname + " (" + pid + ") loaded unsigned " + path);
                return;
            }
            {
                // only the browser itself (its helpers exit with it), never whoever started it
                var killed = !isShell && NetGuard.KillProcessDirect(pid);
                var moved = QuarantineLater(path);
                NetGuard.GuardNote("IMGLOAD-BLOCK " + tname + " (" + pid + ") loaded " + path + " signed=" + signed + " killed=" + killed);
                tracer.EnqueueAlert("Foreign DLL Blocked", tname + " loaded " + path + (moved ? " (quarantined)" : ""),
                    pid, tname, path, false, false);
            }
        }
        catch {}
    }

    private static bool IsTargetOwnDataDir(string targetStem, string modLow)
    {
        if (string.IsNullOrEmpty(targetStem) || string.IsNullOrEmpty(modLow)) return false;
        var s = targetStem.ToLowerInvariant();
        if (s == "chrome") return modLow.IndexOf(@"\google\chrome\user data\", StringComparison.Ordinal) >= 0;
        if (s == "brave") return modLow.IndexOf(@"\bravesoftware\", StringComparison.Ordinal) >= 0;
        if (s == "msedge") return modLow.IndexOf(@"\microsoft\edge\", StringComparison.Ordinal) >= 0;
        if (s == "firefox") return modLow.IndexOf(@"\mozilla\firefox\", StringComparison.Ordinal) >= 0;
        if (s == "librewolf") return modLow.IndexOf(@"\librewolf\", StringComparison.Ordinal) >= 0;
        if (s == "waterfox") return modLow.IndexOf(@"\waterfox\", StringComparison.Ordinal) >= 0;
        if (s == "opera") return modLow.IndexOf(@"\opera software\", StringComparison.Ordinal) >= 0;
        if (s == "vivaldi") return modLow.IndexOf(@"\vivaldi\user data\", StringComparison.Ordinal) >= 0;
        if (s == "yandex") return modLow.IndexOf(@"\yandex\yandexbrowser\user data\", StringComparison.Ordinal) >= 0;
        if (s == "exodus") return modLow.IndexOf(@"\exodus\", StringComparison.Ordinal) >= 0;
        if (s == "ledger live") return modLow.IndexOf(@"\ledger live\", StringComparison.Ordinal) >= 0;
        if (s == "atomic wallet") return modLow.IndexOf(@"\atomic\", StringComparison.Ordinal) >= 0;
        if (s == "telegram") return modLow.IndexOf(@"\telegram desktop\", StringComparison.Ordinal) >= 0;
        if (s == "discord" || s == "discordptb" || s == "discordcanary")
            return modLow.IndexOf(@"\discord\", StringComparison.Ordinal) >= 0 ||
                   modLow.IndexOf(@"\discordptb\", StringComparison.Ordinal) >= 0 ||
                   modLow.IndexOf(@"\discordcanary\", StringComparison.Ordinal) >= 0;
        return false;
    }

    // The killed browser releases the file a moment later.
    private static bool QuarantineLater(string path)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"IntelByte\quarantine");
        try { Directory.CreateDirectory(dir); } catch {}
        var dest = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + Path.GetFileName(path) + ".blocked");
        for (var i = 0; i < 12; i++)
        {
            try { if (!File.Exists(path)) return false; File.Move(path, dest); return true; } catch {}
            Thread.Sleep(250);
        }
        var src = path; var dst = dest;
        ThreadPool.QueueUserWorkItem(delegate(object _)
        {
            for (var i = 0; i < 40; i++) { Thread.Sleep(1500); try { if (!File.Exists(src)) return; File.Move(src, dst); return; } catch {} }
        });
        return false;
    }
}
