using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

// =============================================================================
// ClickFixWatch: the "verify you are human: press Win+R, paste, Enter" trick. The command
// a site placed on the clipboard runs from the Run dialog, i.e. as a child of
// explorer.exe, and always looks the same: a hidden PowerShell that downloads and runs
// code, mshta with a URL, cmd piping curl into a shell... A user typing "powershell" or
// "cmd" into Run has none of those markers.
// =============================================================================
internal static class ClickFixWatch
{
    private static readonly HashSet<string> Launchers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "mshta", "wscript", "cscript", "msiexec", "rundll32", "regsvr32",
        "curl", "certutil", "bitsadmin", "conhost", "forfiles", "finger", "wmic",
    };

    internal static readonly Regex Markers = new Regex(
        @"(-e(nc(odedcommand)?)?\s+[A-Za-z0-9+/=]{16,})" +
        @"|(-w(in(dow(style)?)?)?\s+h(id(den)?)?\b)" +
        @"|(\biex\b|invoke-expression)" +
        @"|(\birm\b|invoke-restmethod|\biwr\b|invoke-webrequest|downloadstring|downloadfile|downloaddata|net\.webclient|start-bitstransfer)" +
        @"|(frombase64string)" +
        @"|(https?://)" +
        @"|(\\\\[a-z0-9.\-]+(@ssl)?(@\d+)?\\)" +              // \\host\share or \\host@SSL\ (WebDAV)
        @"|(\|\s*(iex|powershell|pwsh|cmd|sh|bash)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool LooksLikeClickFix(string cmdLine)
    {
        return !string.IsNullOrEmpty(cmdLine) && Markers.IsMatch(cmdLine);
    }

    private static readonly Regex BenignCmdStartRx = new Regex(
        @"^\s*/[ck]\s+start\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DangerCmdTokensRx = new Regex(
        @"\b(powershell|pwsh|mshta|curl|certutil|bitsadmin|msiexec|rundll32|regsvr32|iex|irm|iwr|invoke-expression|downloadstring|downloadfile|frombase64string)\b|\||&&|&|;|>|`|\^",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool IsBenignCmdUrlOpen(string args)
    {
        return !string.IsNullOrEmpty(args) && BenignCmdStartRx.IsMatch(args) && !DangerCmdTokensRx.IsMatch(args);
    }

    private static readonly Regex MsiExecRemoteRx = new Regex(
        @"(https?://)|(\\\\[a-z0-9.\-]+@ssl)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static void OnProcessStart(EtwFileTracer tracer, int childPid, int parentPid)
    {
        try
        {
            if (!tracer.VaultGuardEnabled || parentPid <= 4) return;
            var info = NetGuard.DescribePid(childPid, "clickfix");
            if (info == null || string.IsNullOrEmpty(info.Path)) return;
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            if (!Launchers.Contains(stem)) return;
            var parent = NetGuard.DescribePid(parentPid, "clickfix-parent");
            if (parent == null || !string.Equals(parent.Name, "explorer.exe", StringComparison.OrdinalIgnoreCase)) return;
            var cmd = NetGuard.GetProcessCommandLine(childPid) ?? "";
            // drop the program path itself (a \\server\share path to the exe isn't a marker)
            var args = cmd;
            if (args.StartsWith("\"")) { var q = args.IndexOf('"', 1); if (q > 0) args = args.Substring(q + 1); }
            else { var sp = args.IndexOf(' '); args = sp > 0 ? args.Substring(sp) : ""; }
            if (!LooksLikeClickFix(args)) return;
            // Allow benign "cmd /c start "" https://..." shortcuts that merely open a URL in the default browser
            if (string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase) && IsBenignCmdUrlOpen(args)) return;
            // Allow LAN SMB MSI installs (msiexec /i "\\nas\share\app.msi"): only flag http(s) or WebDAV (@ssl)
            if (string.Equals(stem, "msiexec", StringComparison.OrdinalIgnoreCase) && !MsiExecRemoteRx.IsMatch(args)) return;

            var frozen = NetGuard.SuspendProcessTreeDirect(childPid, tracer.TrustedControllerPid) > 0;
            var shown = cmd.Length > 160 ? cmd.Substring(0, 160) + "…" : cmd;
            tracer.EnqueueAlert("ClickFix Command Blocked", shown, childPid, info.Name ?? "?", info.Path, false, frozen);
        }
        catch {}
    }
}

// =============================================================================
// DropWatch: planting a DLL/EXE inside an app's own folder (DLL sideloading). Per-user
// installs (Discord, Telegram, Chrome/Brave/Opera per-user, desktop wallets) live in
// AppData, which any program the user runs can write to. Code dropped there runs INSIDE
// the trusted app on its next start, with the app's trust (and, for Chromium, it is how
// the elevation service is fooled). Only the app's own signed updater may write there.
// =============================================================================
internal static class DropWatch
{
    // folder marker -> vendor root (an updater anywhere under the vendor root is the app's own)
    private static readonly string[][] Roots =
    {
        new[] { @"\appdata\local\discord\", @"\appdata\local\discord\", "Discord" },
        new[] { @"\appdata\local\discordptb\", @"\appdata\local\discordptb\", "Discord PTB" },
        new[] { @"\appdata\local\discordcanary\", @"\appdata\local\discordcanary\", "Discord Canary" },
        new[] { @"\appdata\local\google\chrome\application\", @"\appdata\local\google\", "Chrome" },
        new[] { @"\appdata\local\bravesoftware\brave-browser\application\", @"\appdata\local\bravesoftware\", "Brave" },
        new[] { @"\appdata\local\programs\opera", @"\appdata\local\programs\opera", "Opera" },
        new[] { @"\appdata\local\yandex\yandexbrowser\application\", @"\appdata\local\yandex\", "Yandex Browser" },
        new[] { @"\appdata\local\vivaldi\application\", @"\appdata\local\vivaldi\", "Vivaldi" },
        new[] { @"\appdata\local\chromium\application\", @"\appdata\local\chromium\", "Chromium" },
        new[] { @"\appdata\local\mozilla firefox\", @"\appdata\local\mozilla firefox\", "Firefox" },
        new[] { @"\appdata\roaming\telegram desktop\", @"\appdata\roaming\telegram desktop\", "Telegram" },
        new[] { @"\appdata\local\exodus\", @"\appdata\local\exodus\", "Exodus" },
        new[] { @"\appdata\local\programs\atomic\", @"\appdata\local\programs\atomic\", "Atomic Wallet" },
        new[] { @"\appdata\local\programs\electrum", @"\appdata\local\programs\electrum", "Electrum" },
        new[] { @"\appdata\local\programs\ledger live\", @"\appdata\local\programs\ledger live\", "Ledger Live" },
    };

    private static readonly Dictionary<int, int> _cooldown = new Dictionary<int, int>();

    // Hot path guard: cheap string tests only.
    public static bool IsCandidate(string low)
    {
        return (low.EndsWith(".dll", StringComparison.Ordinal) || low.EndsWith(".exe", StringComparison.Ordinal)) &&
               low.IndexOf(@"\appdata\", StringComparison.Ordinal) >= 0;
    }

    public static void Check(EtwFileTracer tracer, int pid, string low, string path)
    {
        string[] root = null;
        foreach (var r in Roots) if (low.IndexOf(r[0], StringComparison.Ordinal) >= 0) { root = r; break; }
        if (root == null) return;
        var p = pid; var l = low; var full = path; var rt = root;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, p, l, full, rt); });
    }

    private static void Judge(EtwFileTracer tracer, int pid, string low, string path, string[] root)
    {
        try
        {
            if (pid == tracer.TrustedControllerPid) return;
            var info = NetGuard.DescribePid(pid, "drop");
            if (info == null) return;
            if (string.IsNullOrEmpty(info.Path))
            {
                var rec = NetGuard.GetRecordedImage(pid);
                if (rec == null) return;
                info.Path = rec.Path; info.Name = Path.GetFileName(rec.Path);
            }
            if (info.IsAllowlisted) return;
            var wlow = info.Path.ToLowerInvariant();
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            var signed = NetGuard.IsExecutableTrusted(info.Path) && !NetGuard.ScriptRuntimes.Contains(stem);
            // the app's own (signed) updater/installer, anywhere under the vendor's folder
            if (signed && wlow.IndexOf(root[1], StringComparison.Ordinal) >= 0) return;
            // signed software installed for all users (e.g. Google Updater in Program Files)
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant();
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant();
            if (signed && (wlow.StartsWith(pf + @"\", StringComparison.Ordinal) || (pf86.Length > 0 && wlow.StartsWith(pf86 + @"\", StringComparison.Ordinal)))) return;
            // official browser vendor signed updater/uninstaller running from %TEMP%
            if (signed && NetGuard.IsSignedBrowserVendorBinary(info.Path)) return;
            // catalog-signed Windows Installer (msiexec.exe in System32/SysWOW64)
            if (string.Equals(stem, "msiexec", StringComparison.OrdinalIgnoreCase) && NetGuard.IsWindowsSystemBinary(info.Path)) return;
            // signed wallet vendor installers updating their OWN folder only
            if (IsSignedOwnWalletInstaller(info.Path, root[2])) return;
            // the user copying files by hand in Explorer
            if (string.Equals(stem, "explorer", StringComparison.OrdinalIgnoreCase) && NetGuard.IsExecutableTrusted(info.Path)) return;

            lock (_cooldown)
            {
                int prev;
                if (_cooldown.TryGetValue(pid, out prev) && unchecked(Environment.TickCount - prev) < 10000) { Quarantine(tracer, pid, path); return; }
                if (_cooldown.Count > 128) _cooldown.Clear();
                _cooldown[pid] = Environment.TickCount;
            }
            var frozen = NetGuard.SuspendProcessTreeDirect(pid, tracer.TrustedControllerPid) > 0;
            var moved = Quarantine(tracer, pid, path);
            tracer.EnqueueAlert("Planted File Blocked", root[2] + ": " + path + (moved ? " (quarantined)" : ""),
                pid, info.Name ?? "?", info.Path, false, frozen);
        }
        catch {}
    }

    // Move the planted file out of the app folder. The frozen writer may still hold it open;
    // keep trying, and if it never lets go, end the writer and move it then.
    private static bool Quarantine(EtwFileTracer tracer, int writerPid, string path)
    {
        // ETW names the file by its device path; File.* needs the drive letter (File.Exists on a
        // device path is simply false, which used to look like "already gone").
        path = DevicePaths.ToDos(path);
        if (string.IsNullOrEmpty(path)) return false;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"IntelByte\quarantine");
        try { Directory.CreateDirectory(dir); } catch {}
        var dest = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + Path.GetFileName(path) + ".blocked");
        if (TryMove(path, dest)) return true;
        var w = writerPid; var src = path; var dst = dest;
        ThreadPool.QueueUserWorkItem(delegate(object _)
        {
            for (var i = 0; i < 20; i++)
            {
                Thread.Sleep(500);
                if (!File.Exists(src)) { NetGuard.GuardNote("QUARANTINE file vanished before it could be moved: " + src); return; }
                if (TryMove(src, dst)) { NetGuard.GuardNote("QUARANTINE moved " + src); return; }
                if (i == 10) { try { NetGuard.KillProcessTreeDirect(w, tracer.TrustedControllerPid); } catch {} }
            }
        });
        return false;
    }

    private static bool IsSignedOwnWalletInstaller(string exePath, string appLabel)
    {
        if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(appLabel)) return false;
        var stem = Path.GetFileNameWithoutExtension(exePath);
        if (NetGuard.ScriptRuntimes.Contains(stem) || BrowserMemoryWatch.DumpLolbins.Contains(stem)) return false;
        if (appLabel == "Exodus") return NetGuard.VerifyAuthenticodePublisher(exePath, new[] { "Exodus" });
        if (appLabel == "Ledger Live") return NetGuard.VerifyAuthenticodePublisher(exePath, new[] { "Ledger" });
        if (appLabel == "Atomic Wallet") return NetGuard.VerifyAuthenticodePublisher(exePath, new[] { "Atomic" });
        if (appLabel == "Electrum") return NetGuard.VerifyAuthenticodePublisher(exePath, new[] { "Electrum" });
        return false;
    }

    private static bool TryMove(string src, string dst)
    {
        try { if (!File.Exists(src)) return false; File.Move(src, dst); return true; } catch { return false; }
    }
}

// =============================================================================
// PolicyWatch: browser policies that switch protections off. Writing them needs admin
// (HKLM, or HKCU\Software\Policies which users can't write), so this runs in the guard.
//  * ApplicationBoundEncryptionEnabled = 0 turns Chrome/Edge cookie key binding off;
//  * new ExtensionInstallForcelist entries silently force-install an extension (a
//    cookie-stealing extension survives reinstalls and can't be removed by the user).
// =============================================================================
internal static class PolicyWatch
{
    private static readonly string[] PolicyKeys =
    {
        @"Software\Policies\Google\Chrome", @"Software\Policies\Microsoft\Edge", @"Software\Policies\BraveSoftware\Brave",
        @"Software\Policies\Chromium", @"Software\Policies\Yandex\YandexBrowser",
    };

    private static Thread _thread;
    private static HashSet<string> _baseline;
    private static readonly HashSet<string> _reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static void Start(EtwFileTracer tracer)
    {
        if (_thread != null) return;
        _thread = new Thread(delegate()
        {
            while (true)
            {
                try { Scan(tracer); } catch {}
                Thread.Sleep(4000);
            }
        }) { IsBackground = true, Name = "IntelByte-PolicyWatch", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private static IEnumerable<KeyValuePair<string, RegistryKey>> Roots()
    {
        yield return new KeyValuePair<string, RegistryKey>("HKLM", Registry.LocalMachine);
        string[] users;
        try { users = Registry.Users.GetSubKeyNames(); } catch { users = new string[0]; }
        foreach (var sid in users)
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.EndsWith("_Classes", StringComparison.Ordinal)) continue;
            RegistryKey k = null;
            try { k = Registry.Users.OpenSubKey(sid); } catch {}
            if (k != null) yield return new KeyValuePair<string, RegistryKey>(@"HKU\" + sid, k);
        }
    }

    private static void Scan(EtwFileTracer tracer)
    {
        var first = _baseline == null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in Roots())
        {
            foreach (var pk in PolicyKeys)
            {
                try
                {
                    using (var k = root.Value.OpenSubKey(pk, true))
                    {
                        if (k == null) continue;
                        var abe = k.GetValue("ApplicationBoundEncryptionEnabled");
                        var abeId = root.Key + @"\" + pk + "|ABE=0";
                        if (abe is int && (int)abe == 0 && tracer.VaultGuardEnabled)
                        {
                            seen.Add(abeId);
                            if (!_reported.Contains(abeId))
                            {
                                var deleted = false;
                                try { k.DeleteValue("ApplicationBoundEncryptionEnabled", false); deleted = true; } catch {}
                                if (!deleted || k.GetValue("ApplicationBoundEncryptionEnabled") != null)
                                    _reported.Add(abeId);
                                else
                                    seen.Remove(abeId);
                                tracer.EnqueueAlert("Browser Policy Tampering",
                                    root.Key + @"\" + pk + @"\ApplicationBoundEncryptionEnabled=0" + (deleted ? " (removed)" : " (read-only)"),
                                    0, "unknown", "", false, false);
                            }
                        }
                        else
                        {
                            _reported.Remove(abeId);
                        }
                        using (var fl = k.OpenSubKey("ExtensionInstallForcelist", true))
                        {
                            if (fl == null) continue;
                            foreach (var vn in fl.GetValueNames())
                            {
                                var data = Convert.ToString(fl.GetValue(vn));
                                var id = root.Key + @"\" + pk + "|" + vn + "|" + data;
                                seen.Add(id);
                                if (first || _baseline.Contains(id) || _reported.Contains(id) || !tracer.VaultGuardEnabled) continue;
                                var deleted = false;
                                try { fl.DeleteValue(vn, false); deleted = true; } catch {}
                                if (!deleted || fl.GetValue(vn) != null) _reported.Add(id);
                                else seen.Remove(id);
                                tracer.EnqueueAlert("Browser Policy Tampering",
                                    root.Key + @"\" + pk + @"\ExtensionInstallForcelist: " + data + (deleted ? " (removed)" : " (read-only)"),
                                    0, "unknown", "", false, false);
                            }
                        }
                    }
                }
                catch {}
            }
            // Policy-level autostart (Policies\Explorer\Run): admin-only to write, invisible in
            // Task Manager's startup list, survives the user deleting normal Run entries.
            try
            {
                using (var rk = root.Value.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", true))
                {
                    if (rk != null)
                    {
                        foreach (var vn in rk.GetValueNames())
                        {
                            var data = Convert.ToString(rk.GetValue(vn));
                            var id = root.Key + @"\PolRun|" + vn + "|" + data;
                            seen.Add(id);
                            if (first || _baseline.Contains(id) || _reported.Contains(id) || !tracer.VaultGuardEnabled) continue;
                            var exe = ExePathOf(data);
                            if (!string.IsNullOrEmpty(exe) && !NetGuard.IsInTransientUserDir(exe) && !FreshBinaries.IsFresh(exe) &&
                                !NetGuard.ScriptRuntimes.Contains(Path.GetFileNameWithoutExtension(exe)) && NetGuard.IsExecutableTrusted(exe))
                            {
                                _baseline.Add(id); // installed, signed software
                                continue;
                            }
                            var deleted = false;
                            try { rk.DeleteValue(vn, false); deleted = true; } catch {}
                            if (!deleted || rk.GetValue(vn) != null) _reported.Add(id);
                            else seen.Remove(id);
                            tracer.EnqueueAlert("Persistence Shield (Policies Run)",
                                root.Key + @"\...\Policies\Explorer\Run\" + vn + " = " + data + (deleted ? " (removed)" : " (read-only)"),
                                0, Path.GetFileName(exe ?? "?"), exe ?? "", false, false);
                        }
                    }
                }
            }
            catch {}
            if (root.Value != Registry.LocalMachine) { try { root.Value.Dispose(); } catch {} }
        }
        if (first) _baseline = seen;
    }

    private static string ExePathOf(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return null;
        var c = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (c.StartsWith("\"")) { var q = c.IndexOf('"', 1); return q > 1 ? c.Substring(1, q - 1) : null; }
        var i = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? c.Substring(0, i + 4) : c.Split(' ')[0];
    }
}
