using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

// -----------------------------------------------------------------------------
// All-users browser shortcut wiring
//
// The shield can only rewrite shortcuts the user owns. Browser installers put the
// main Start-menu entry in C:\ProgramData\...\Start Menu\Programs (admin-only), and
// Chrome rewrites it on every update. If the browser is started from that entry it
// runs without the debug port and nothing is masked.
//
// The elevated Admin Guard fixes those shortcuts through the WIRELNK pipe command.
// Because the guard runs with admin rights, the change it will make is locked down:
//   * only .lnk files under the all-users Start-menu Programs folder,
//   * only shortcuts whose target is a known browser exe (never Tor Browser),
//   * the arguments may differ ONLY by IntelByte's own debug flags
//     (--remote-debugging-port=9300..9399 and --remote-allow-origins=*).
// -----------------------------------------------------------------------------
internal static class ShortcutWiring
{
    private static readonly HashSet<string> BrowserImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "brave.exe", "opera.exe", "vivaldi.exe", "chromium.exe", "firefox.exe",
    };

    private static readonly Regex DebugTok = new Regex(
        @"(?<!\S)--remote-debugging-port=(\d+)(?!\S)|(?<!\S)--remote-allow-origins=\*(?!\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PortTok = new Regex(@"--remote-debugging-port=(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string AllUsersRoot
    {
        get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms).TrimEnd('\\'); }
    }

    public static string Strip(string args)
    {
        var s = DebugTok.Replace(args ?? "", " ");
        return Regex.Replace(s, @"\s{2,}", " ").Trim();
    }

    public static bool IsSafeArgsChange(string oldArgs, string newArgs, out string why)
    {
        why = null;
        if (!string.Equals(Strip(oldArgs), Strip(newArgs), StringComparison.Ordinal))
        {
            why = "args differ beyond debug flags";
            return false;
        }
        var ports = PortTok.Matches(newArgs ?? "");
        if (ports.Count > 1) { why = "more than one debug port"; return false; }
        foreach (Match m in ports)
        {
            int port;
            if (!int.TryParse(m.Groups[1].Value, out port) ||
                port < CdpPortGuard.FirstShieldPort || port > CdpPortGuard.LastShieldPort)
            {
                why = "port outside IntelByte range";
                return false;
            }
        }
        return true;
    }

    public static bool IsTorBrowser(string exe)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        if (exe.IndexOf("tor browser", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (exe.IndexOf("torbrowser", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        try
        {
            var dir = Path.GetDirectoryName(exe);
            return !string.IsNullOrEmpty(dir) && Directory.Exists(Path.Combine(dir, "TorBrowser"));
        }
        catch { return false; }
    }

    public static bool IsBrowserTarget(string target)
    {
        if (string.IsNullOrEmpty(target)) return false;
        string name;
        try { name = Path.GetFileName(target); } catch { return false; }
        return BrowserImages.Contains(name) && !IsTorBrowser(target);
    }

    public static bool IsUnderRoot(string lnk, string root)
    {
        try
        {
            if (string.IsNullOrEmpty(lnk) || string.IsNullOrEmpty(root)) return false;
            if (lnk.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            if (!lnk.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
            var full = Path.GetFullPath(lnk);
            var r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            if (!full.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return false;
            var rel = full.Substring(r.Length);
            return rel.Split('\\').Length <= 2; // Programs\X.lnk or Programs\Folder\X.lnk
        }
        catch { return false; }
    }

    // ---- WScript.Shell via late binding (no extra assembly references) ------
    private static object NewShell()
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        return t == null ? null : Activator.CreateInstance(t);
    }

    public static bool Read(string lnk, out string target, out string args)
    {
        target = null;
        args = null;
        try
        {
            var sh = NewShell();
            if (sh == null) return false;
            var sc = sh.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
            var t = sc.GetType();
            target = (string)t.InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null);
            args = (string)t.InvokeMember("Arguments", BindingFlags.GetProperty, null, sc, null);
            return true;
        }
        catch { return false; }
    }

    private static bool WriteArgs(string lnk, string args)
    {
        try
        {
            var sh = NewShell();
            if (sh == null) return false;
            var sc = sh.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
            var t = sc.GetType();
            t.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { args ?? "" });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            return true;
        }
        catch { return false; }
    }

    // Guard-side entry point (runs elevated). Returns "OK|..." or "ERR|reason".
    public static string Wire(string lnk, string newArgs, string root)
    {
        if (!IsUnderRoot(lnk, root)) return "ERR|path not allowed";
        if (!File.Exists(lnk)) return "ERR|missing";
        string target, oldArgs;
        if (!Read(lnk, out target, out oldArgs)) return "ERR|unreadable";
        if (!IsBrowserTarget(target)) return "ERR|not a browser shortcut";
        string why;
        if (!IsSafeArgsChange(oldArgs, newArgs, out why)) return "ERR|" + why;
        if (string.Equals(oldArgs ?? "", newArgs ?? "", StringComparison.Ordinal)) return "OK|UNCHANGED";
        return WriteArgs(lnk, newArgs) ? "OK|WIRED" : "ERR|write failed";
    }

    // Uninstall: strip IntelByte debug flags from all-users browser shortcuts.
    public static int UnwireAll(string root)
    {
        var n = 0;
        foreach (var lnk in EnumerateLnks(root))
        {
            string target, args;
            if (!Read(lnk, out target, out args) || !IsBrowserTarget(target)) continue;
            if (!DebugTok.IsMatch(args ?? "")) continue;
            if (WriteArgs(lnk, Strip(args))) n++;
        }
        return n;
    }

    public static IEnumerable<string> EnumerateLnks(string root)
    {
        var list = new List<string>();
        try
        {
            if (!Directory.Exists(root)) return list;
            list.AddRange(Directory.GetFiles(root, "*.lnk", SearchOption.TopDirectoryOnly));
            foreach (var d in Directory.GetDirectories(root))
            {
                try { list.AddRange(Directory.GetFiles(d, "*.lnk", SearchOption.TopDirectoryOnly)); } catch {}
            }
        }
        catch {}
        return list;
    }

    // ---- App-side: compute what each all-users browser shortcut should be ----
    // Port comes from the shield config (%APPDATA%\intelbyte\config.json) by exe path.
    public static int FindPortForExe(string configJson, string exe)
    {
        if (string.IsNullOrEmpty(configJson) || string.IsNullOrEmpty(exe)) return 0;
        var needle = "\"exe\": \"" + exe.Replace("\\", "\\\\") + "\"";
        var i = configJson.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (i < 0)
        {
            var m0 = Regex.Match(configJson, "\"exe\"\\s*:\\s*\"" + Regex.Escape(exe.Replace("\\", "\\\\")) + "\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!m0.Success) return 0;
            i = m0.Index;
        }
        var m = Regex.Match(configJson.Substring(i, Math.Min(800, configJson.Length - i)), "\"port\"\\s*:\\s*(\\d+)");
        int port;
        return m.Success && int.TryParse(m.Groups[1].Value, out port) ? port : 0;
    }

    public static string DesiredArgs(string currentArgs, string target, int port)
    {
        var flags = "--remote-debugging-port=" + port;
        var name = Path.GetFileName(target) ?? "";
        if (!name.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase))
            flags += " --remote-allow-origins=*";
        return (Strip(currentArgs) + " " + flags).Trim();
    }

    // Returns how many shortcuts the guard rewired.
    public static int WireAllViaGuard(string configJson)
    {
        var n = 0;
        foreach (var lnk in EnumerateLnks(AllUsersRoot))
        {
            string target, args;
            if (!Read(lnk, out target, out args) || !IsBrowserTarget(target)) continue;
            var port = FindPortForExe(configJson, target);
            if (port < CdpPortGuard.FirstShieldPort || port > CdpPortGuard.LastShieldPort) continue;
            if ((args ?? "").IndexOf("--remote-debugging-port=" + port, StringComparison.OrdinalIgnoreCase) >= 0) continue;
            var want = DesiredArgs(args, target, port);
            var resp = NetGuardClient.SendCommand("WIRELNK|" + lnk + "|" + want, 4000);
            if (resp != null && resp.StartsWith("OK|WIRED", StringComparison.Ordinal)) n++;
        }
        return n;
    }
}
