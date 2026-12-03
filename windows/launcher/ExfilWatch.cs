using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// =============================================================================
// Last line: data leaving the PC. Stealers ship their loot to a Telegram bot, a Discord
// webhook, a file-drop / paste site, and look up the victim's IP first. The DNS lookup
// happens BEFORE the connection and is logged by Microsoft-Windows-DNS-Client in the
// context of the asking process (event 3006: "query called"), so an untrusted program
// can be frozen before a single byte is sent.
//
// Who is left alone: Windows / allowlisted processes, browsers, the official Telegram and
// Discord apps, IntelByte, and signed installed software. Script engines (node, python…)
// and network LOLBins (curl, certutil…) are only logged: developers' own bots and tools
// talk to these APIs all day, and a script that reads a vault is already stopped there.
// =============================================================================
internal static class ExfilWatch
{
    public static readonly Guid Provider = new Guid("1C95126E-7EEA-49A9-A3FE-A378B03DDB4D");

    // High-confidence exfil endpoints (almost exclusively bot uploads / disposable file drops)
    private static readonly string[] HighRiskDomains =
    {
        "api.telegram.org",
        "gofile.io", "file.io", "transfer.sh", "temp.sh", "tmpfiles.org", "paste.ee",
        "hastebin.com", "anonfiles.com", "bayfiles.com", "filebin.net", "ufile.io", "0x0.st", "sendspace.com",
        "webhook.site", "pipedream.net", "iplogger.org",
    };

    // Common legitimate services also abused by stealers (Discord Rich Presence, IP/region lookups,
    // dev tunnels, pastebin). Only freeze unsigned processes from transient/fresh locations; otherwise log only.
    private static readonly string[] CommonDomains =
    {
        "discord.com", "discordapp.com", "catbox.moe", "pastebin.com",
        "ngrok.io", "ngrok-free.app", "trycloudflare.com",
        "ip-api.com", "ipinfo.io", "api.ipify.org", "ipwho.is", "ipapi.co", "icanhazip.com", "ifconfig.me",
        "myexternalip.com", "checkip.amazonaws.com", "freegeoip.app", "wtfismyip.com", "api.myip.com",
        "checkip.dyndns.org", "checkip.dyndns.com", "reallyfreegeoip.org", "ipify.org", "ipwhois.app", "ipwho.org",
        "geoplugin.net", "ip.sb", "ipapi.com", "extreme-ip-lookup.com", "seeip.org", "ident.me", "ipecho.net",
        "2ip.ua", "2ip.ru", "ipgeolocation.io", "db-ip.com", "myip.dnsomatic.com", "ip-api.io",
    };

    private static readonly HashSet<string> NetLolbins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "curl", "wget", "bitsadmin", "certutil", "ftp", "tftp", "finger",
    };

    private static readonly Dictionary<string, int> _cooldown = new Dictionary<string, int>();

    public static void OnEvent(EtwFileTracer tracer, int pid, int eventId, IntPtr data, int len)
    {
        if (eventId != 3006 || pid <= 4 || len < 4 || !tracer.VaultGuardEnabled) return;
        if (pid == tracer.TrustedControllerPid) return;
        var max = Math.Min(len, 512) / 2;
        var name = Marshal.PtrToStringUni(data, max);
        var nul = name.IndexOf('\0');
        if (nul >= 0) name = name.Substring(0, nul);
        name = name.Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length < 4) return;
        string hit = null;
        var highRisk = false;
        foreach (var d in HighRiskDomains)
        {
            if (name == d || name.EndsWith("." + d, StringComparison.Ordinal)) { hit = d; highRisk = true; break; }
        }
        if (hit == null)
        {
            foreach (var d in CommonDomains)
            {
                if (name == d || name.EndsWith("." + d, StringComparison.Ordinal)) { hit = d; break; }
            }
        }
        if (hit == null) return;
        var p = pid; var n = name; var hr = highRisk;
        ThreadPool.QueueUserWorkItem(delegate(object _) { Judge(tracer, p, n, hr); });
    }

    private static void Judge(EtwFileTracer tracer, int pid, string domain, bool highRisk)
    {
        try
        {
            var key = pid + "|" + domain;
            lock (_cooldown)
            {
                int prev;
                if (_cooldown.TryGetValue(key, out prev) && unchecked(Environment.TickCount - prev) < 60000) return;
                if (_cooldown.Count > 256) _cooldown.Clear();
                _cooldown[key] = Environment.TickCount;
            }
            var info = NetGuard.DescribePid(pid, "exfil");
            if (info == null) return;
            if (string.IsNullOrEmpty(info.Path))
            {
                var rec = NetGuard.GetRecordedImage(pid);
                if (rec == null) return;
                info.Path = rec.Path; info.Name = Path.GetFileName(rec.Path);
            }
            if (info.IsAllowlisted || NetGuard.IsIntelByteShieldNode(pid, info.Path)) return;
            var stem = Path.GetFileNameWithoutExtension(info.Path);
            var signed = NetGuard.IsExecutableTrusted(info.Path);

            // owners of these services, and browsers
            if (signed && BrowserMemoryWatch.Protected.Contains(stem)) return;
            // (by folder, not just by name: a signed stealer can call itself discord.exe / updater.exe)
            var plow = info.Path.ToLowerInvariant();
            var inPf = plow.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant() + "\\", StringComparison.Ordinal) ||
                       plow.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant() + "\\", StringComparison.Ordinal);
            var discordDir = plow.IndexOf(@"\appdata\local\discord", StringComparison.Ordinal) >= 0 || plow.IndexOf(@"\appdata\roaming\discord", StringComparison.Ordinal) >= 0;
            var telegramDir = plow.IndexOf(@"\telegram desktop\", StringComparison.Ordinal) >= 0;
            if (signed && !NetGuard.IsInTransientUserDir(info.Path) &&
                ((stem.StartsWith("discord", StringComparison.OrdinalIgnoreCase) && (discordDir || inPf)) ||
                 (stem.Equals("telegram", StringComparison.OrdinalIgnoreCase) && (telegramDir || inPf)) ||
                 ((stem.Equals("updater", StringComparison.OrdinalIgnoreCase) || stem.Equals("update", StringComparison.OrdinalIgnoreCase)) && (discordDir || telegramDir || inPf))))
                return;

            if (NetBroker(stem))
            {
                NetGuard.GuardNote("EXFIL-WATCH (log only) " + info.Name + " (" + pid + ") " + info.Path + " -> " + domain);
                return;
            }
            if (NetGuard.IsTrustedProcessToucher(info.Path)) return; // signed, installed software
            // Signed apps installed in Program Files or AppData\Local\Programs (even if updated today),
            // and established unsigned apps installed in admin-only Program Files (e.g. ShareX, qBittorrent).
            var inUserPrograms = plow.IndexOf(@"\appdata\local\programs\", StringComparison.Ordinal) >= 0;
            if (signed && (inPf || inUserPrograms)) return;
            if (inPf && !NetGuard.IsInTransientUserDir(info.Path) && !FreshBinaries.IsFresh(info.Path)) return;
            // Broadly used services (Discord SDK, IP geo-lookup, pastebin, dev tunnels): only block
            // unsigned binaries running from Temp/Downloads/Desktop/Public or freshly dropped (<24h);
            // established games, launchers, OBS plugins, and user utilities are logged without freezing.
            if (!highRisk && (signed || (!NetGuard.IsInTransientUserDir(info.Path) && !FreshBinaries.IsFresh(info.Path))))
            {
                NetGuard.GuardNote("EXFIL-WATCH (log only) " + info.Name + " (" + pid + ") " + info.Path + " -> " + domain);
                return;
            }

            var frozen = NetGuard.SuspendProcessTreeDirect(pid, tracer.TrustedControllerPid) > 0;
            tracer.EnqueueAlert("Data Exfiltration Blocked", domain, pid, info.Name ?? "?", info.Path, false, frozen);
        }
        catch {}
    }

    private static bool NetBroker(string stem)
    {
        return NetGuard.ScriptRuntimes.Contains(stem) || NetLolbins.Contains(stem);
    }
}
