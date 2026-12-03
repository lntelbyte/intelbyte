using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// -----------------------------------------------------------------------------
// Which profile does a browser process run on? A browser started by a tool on its own,
// separate --user-data-dir (Puppeteer / Playwright / Remotion / test runners) holds none
// of the user's passwords or cookies: since Chrome 136 even remote debugging is only
// allowed on such profiles. The real profile folder is resolved through junctions and
// symlinks so pointing a "separate" folder at the real one doesn't pass.
// -----------------------------------------------------------------------------
internal static class BrowserProfile
{
    private static readonly Regex UserDataDirRx = new Regex(
        "--user-data-dir=(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(IntPtr h, StringBuilder path, uint len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    public static string UserDataDir(string cmdLine)
    {
        if (string.IsNullOrEmpty(cmdLine)) return null;
        var m = UserDataDirRx.Match(cmdLine);
        if (!m.Success) return null;
        var v = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return string.IsNullOrEmpty(v) ? null : v.Trim().TrimEnd('\\', '/');
    }

    private static string FinalPath(string dir)
    {
        var h = CreateFile(dir, 0, 7, IntPtr.Zero, 3, 0x02000000 /* BACKUP_SEMANTICS */, IntPtr.Zero);
        if (h == new IntPtr(-1)) return null;
        try
        {
            var sb = new StringBuilder(1024);
            if (GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0) == 0) return null;
            var s = sb.ToString();
            if (s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return null;
            if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s.Substring(4);
            return s.TrimEnd('\\');
        }
        finally { CloseHandle(h); }
    }

    // True when the browser runs on a separate profile folder that is not (and does not lead
    // to) any browser's default user-data folder.
    public static bool IsSeparateProfile(string cmdLine)
    {
        var dir = UserDataDir(cmdLine);
        if (dir == null) return false;
        try
        {
            var real = FinalPath(dir);
            if (real == null) return false; // can't resolve -> don't assume it's harmless
            var low = real.ToLowerInvariant();
            if (low.EndsWith(@"\user data", StringComparison.Ordinal)) return false; // Chrome / Edge / Brave / Vivaldi / Yandex default
            if (low.IndexOf(@"\opera software\", StringComparison.Ordinal) >= 0) return false;
            if (low.IndexOf(@"\mozilla\firefox\", StringComparison.Ordinal) >= 0) return false;
            // the real profile's master key must not be sitting inside it either
            var ls = Path.Combine(real, "Local State");
            if (File.Exists(ls))
            {
                var fls = FinalPath(ls);
                if (fls != null && fls.ToLowerInvariant().EndsWith(@"\user data\local state", StringComparison.Ordinal)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    // Does a (separate) profile folder already hold logins at launch? An automation tool's
    // fresh profile is empty; a copy of the user's real profile carries Cookies / Login Data.
    // Automation browser on a throwaway profile that held no logins when it started?
    // Files the browser wrote itself after starting don't count; a copied profile keeps the
    // original files' (older) modification times.
    public static bool IsEmptyThrowawayProfile(string cmdLine, int browserPid)
    {
        if (!IsSeparateProfile(cmdLine)) return false;
        var cutoff = DateTime.UtcNow.AddSeconds(-2);
        try { using (var p = System.Diagnostics.Process.GetProcessById(browserPid)) cutoff = p.StartTime.ToUniversalTime().AddSeconds(-1); }
        catch {}
        return !HasUserData(UserDataDir(cmdLine), cutoff);
    }

    public static bool HasUserData(string dir, DateTime writtenBeforeUtc)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            if (!Directory.Exists(dir)) return false;
            var profiles = new System.Collections.Generic.List<string> { Path.Combine(dir, "Default") };
            foreach (var d in Directory.GetDirectories(dir, "Profile *")) profiles.Add(d);
            foreach (var p in profiles)
            {
                foreach (var f in new[] { @"Network\Cookies", "Cookies", "Login Data", "Web Data" })
                {
                    var fi = new FileInfo(Path.Combine(p, f));
                    if (fi.Exists && fi.Length > 0 && fi.LastWriteTimeUtc < writtenBeforeUtc) return true;
                }
            }
        }
        catch { return true; } // can't look inside -> don't assume it's harmless
        return false;
    }

    // A browser that this owner launched itself, on a separate profile (automation).
    public static bool IsAutomationChildOf(int ownerPid, int browserPid)
    {
        var b = NetGuard.DescribePid(browserPid, "automation");
        if (b == null || b.ParentPid != ownerPid) return false;
        return IsSeparateProfile(NetGuard.GetProcessCommandLine(browserPid));
    }
}
