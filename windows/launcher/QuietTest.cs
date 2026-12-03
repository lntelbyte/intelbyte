using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

// -----------------------------------------------------------------------------
// Quiet test mode: while the IntelByte stealer simulator runs, alerts are still
// enforced (freeze / kill / restore) and written to alerts.log, but no popup or tray
// balloon is shown, so a test run doesn't flood the user's screen.
//
// Only a simulator whose SHA-256 is listed in the ADMIN-ONLY guard folder counts
// (Program Files\IntelByte\Guard\test-tools.sha256, written by the elevated
// "--register-test-tool <exe>" command). A stealer that merely names itself
// IntelByteSim.exe, or edits a user-writable file, cannot silence its own alerts.
// -----------------------------------------------------------------------------
internal static class QuietTest
{
    private const string SimProcessName = "IntelByteSim";
    private static string HashFile { get { return Path.Combine(NetGuard.GuardInstallDir, "test-tools.sha256"); } }
    // Maintenance window set by an administrator ("--quiet-for <minutes>", max 12 h): same
    // rules as a simulator run - everything enforced and logged, nothing popped up.
    private static string QuietFile { get { return Path.Combine(NetGuard.GuardInstallDir, "quiet-until.txt"); } }
    private const int MaxQuietMinutes = 720;

    private static readonly object _lock = new object();
    private static int _checkedTick;
    private static bool _active;
    private static int _lastSeenTick;
    // Alerts queued during a run can arrive after it ends (e.g. the tamper test restarts the
    // app and the guard delivers the tamper alert to the new instance): stay quiet a minute.
    private const int GraceMs = 60000;
    private static readonly Dictionary<string, string> _hashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static bool IsActive()
    {
        lock (_lock)
        {
            if (_checkedTick != 0 && unchecked(Environment.TickCount - _checkedTick) < 1500) return _active;
            _checkedTick = Environment.TickCount;
            if (Compute()) _lastSeenTick = Environment.TickCount;
            _active = _lastSeenTick != 0 && unchecked(Environment.TickCount - _lastSeenTick) < GraceMs;
            return _active;
        }
    }

    public static bool InQuietWindow()
    {
        try
        {
            if (!File.Exists(QuietFile)) return false;
            long ticks;
            if (!long.TryParse(File.ReadAllText(QuietFile).Trim(), out ticks)) return false;
            var left = new DateTime(ticks, DateTimeKind.Utc) - DateTime.UtcNow;
            return left > TimeSpan.Zero && left.TotalMinutes <= MaxQuietMinutes + 1;
        }
        catch { return false; }
    }

    // Elevated: start (minutes > 0) or end (0) a quiet maintenance window.
    public static int SetQuietFor(string minutesText)
    {
        try
        {
            if (!NetGuard.IsElevated()) return 5;
            int minutes;
            if (!int.TryParse(minutesText ?? "", out minutes) || minutes < 0) return 2;
            if (minutes == 0) { if (File.Exists(QuietFile)) File.Delete(QuietFile); return 0; }
            if (minutes > MaxQuietMinutes) minutes = MaxQuietMinutes;
            Directory.CreateDirectory(NetGuard.GuardInstallDir);
            File.WriteAllText(QuietFile, DateTime.UtcNow.AddMinutes(minutes).Ticks.ToString());
            return 0;
        }
        catch { return 1; }
    }

    private static bool Compute()
    {
        if (InQuietWindow()) return true;
        try
        {
            if (!File.Exists(HashFile)) return false;
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadAllLines(HashFile))
            {
                var t = line.Trim();
                if (t.Length == 64) allowed.Add(t);
            }
            if (allowed.Count == 0) return false;
            foreach (var p in Process.GetProcessesByName(SimProcessName))
            {
                try
                {
                    var info = NetGuard.DescribePid(p.Id, "quiet-test");
                    if (info == null || string.IsNullOrEmpty(info.Path)) continue;
                    var h = HashOf(info.Path);
                    if (h != null && allowed.Contains(h)) return true;
                }
                catch {}
                finally { p.Dispose(); }
            }
        }
        catch {}
        return false;
    }

    private static string HashOf(string path)
    {
        var key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
        string h;
        if (_hashCache.TryGetValue(key, out h)) return h;
        using (var sha = SHA256.Create())
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            h = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        if (_hashCache.Count > 32) _hashCache.Clear();
        _hashCache[key] = h;
        return h;
    }

    // Elevated: add a simulator build to the allow-list (keeps the newest 8 entries).
    public static int Register(string exePath)
    {
        try
        {
            if (!NetGuard.IsElevated()) return 5;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return 2;
            if (!string.Equals(Path.GetFileNameWithoutExtension(exePath), SimProcessName, StringComparison.OrdinalIgnoreCase)) return 3;
            string h;
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(exePath))
                h = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            var list = new List<string>();
            if (File.Exists(HashFile))
                foreach (var l in File.ReadAllLines(HashFile)) { var t = l.Trim(); if (t.Length == 64 && !t.Equals(h, StringComparison.OrdinalIgnoreCase)) list.Add(t); }
            list.Add(h);
            while (list.Count > 8) list.RemoveAt(0);
            Directory.CreateDirectory(NetGuard.GuardInstallDir);
            File.WriteAllLines(HashFile, list.ToArray());
            return 0;
        }
        catch { return 1; }
    }
}
