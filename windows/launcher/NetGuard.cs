using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal sealed class ProcessHitInfo
{
    public int Pid;
    public int ParentPid;
    public string Name;
    public string Path;
    public bool IsAllowlisted;
    public string Source;
}

internal static class NetGuard
{
    public const string PipeName = "IntelByteGuard_v1";
    public const string TaskName = "IntelByte_Guard";

    private static readonly string SharedDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "IntelByte");

    // The SYSTEM guard must never execute a user-writable file (that would let any
    // user-level program replace it and run as SYSTEM). Setup copies the exe here.
    public static string GuardInstallDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IntelByte", "Guard"); }
    }

    // Path of the tray app that registered with the guard (used to relaunch it and to
    // locate its bundled shield). Set when an authenticated controller arms the guard.
    public static volatile string RegisteredAppExe;

    private static readonly Dictionary<string, string> _hashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static string FileSha256(string path)
    {
        try
        {
            var key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" + new FileInfo(path).Length;
            lock (_hashCache)
            {
                string h;
                if (_hashCache.TryGetValue(key, out h)) return h;
            }
            string hex;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                hex = BitConverter.ToString(sha.ComputeHash(fs));
            lock (_hashCache) { if (_hashCache.Count > 64) _hashCache.Clear(); _hashCache[key] = hex; }
            return hex;
        }
        catch { return null; }
    }

    // Same build as the running guard: identical path, or byte-identical file.
    public static bool IsSameBinaryAsSelf(string callerPath)
    {
        if (string.IsNullOrEmpty(callerPath)) return false;
        var self = Assembly.GetExecutingAssembly().Location ?? "";
        var c = callerPath.Replace('/', '\\');
        if (string.Equals(c, self, StringComparison.OrdinalIgnoreCase)) return true;
        var a = FileSha256(c);
        var b = FileSha256(self);
        return a != null && b != null && a == b;
    }

    public static string KillStatePath
    {
        get { return Path.Combine(SharedDir, "killswitch-state.json"); }
    }

    public static string GuardInstallLogPath
    {
        get { return Path.Combine(SharedDir, "guard-install.log"); }
    }

    public static string VaultGuardIniPath
    {
        get { return Path.Combine(SharedDir, "vaultguard.ini"); }
    }

    private static readonly HashSet<string> TrustedSystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "msmpeng",
        "mpdefendercoreservice",
        "nissrv",
        "securityhealthservice",
        "searchindexer",
        "searchprotocolhost",
        "searchfilterhost",
        "svchost",
        "system",
        "tiworker",
        "trustedinstaller",
        "explorer",
        "wmiprvse",
        "lsass",
        "csrss",
        "services",
        "smss",
        "intelbyte",
        "avp",
        "avpui",
        "mbamservice",
        "bdagent",
        "vsserv",
        "ekrn",
    };

    public static bool IsProcessAllowlisted(int pid, string name, string exePath)
    {
        if (pid <= 4) return true;
        try
        {
            if (pid == Process.GetCurrentProcess().Id) return true;
        }
        catch {}

        var cleanName = (name ?? "").Trim();
        if (cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleanName = cleanName.Substring(0, cleanName.Length - 4);

        // A process merely NAMED IntelByte.exe (e.g. a renamed stealer in Temp) is not us:
        // only a byte-identical copy of this binary counts.
        if (string.Equals(cleanName, "IntelByte", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrEmpty(exePath) && IsSameBinaryAsSelf(exePath);

        // IntelByte's own masking shield (bundled node.exe running intelbyte.js) reads
        // browser History / Web Data / Login Data to scrub masked values.
        if (IsIntelByteShieldNode(pid, exePath))
            return true;

        if (UserWhitelist.IsWhitelisted(cleanName, exePath))
            return true;

        if (!string.IsNullOrEmpty(exePath) &&
            (IsTrustedAvBinary(cleanName, exePath) || IsTrustedCloudSyncBinary(cleanName, exePath)))
            return true;

        if (!TrustedSystemNames.Contains(cleanName))
            return false;

        if (string.IsNullOrEmpty(exePath))
            return false; // Fail-closed: cannot verify executable path

        var norm = exePath.Replace('/', '\\');
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\') + "\\";
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + "\\";
        var progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\') + "\\";

        if (norm.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progData + "Microsoft\\Windows Defender\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Windows Defender\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Malwarebytes\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "ESET\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Kaspersky", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Bitdefender\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(progFilesX86) && norm.StartsWith(progFilesX86 + "Kaspersky", StringComparison.OrdinalIgnoreCase)) return true;

        // If a process is named "svchost" or "explorer" but runs from Temp/Downloads/AppData, do NOT trust it!
        return false;
    }

    private static readonly HashSet<string> DecoyScannerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "msmpeng",
        "mpdefendercoreservice",
        "nissrv",
        "securityhealthservice",
        "searchindexer",
        "searchprotocolhost",
        "searchfilterhost",
        "intelbyte",
        "avp",
        "avpui",
        "mbamservice",
        "bdagent",
        "vsserv",
        "ekrn",
    };

    // Trusted only when ALL of these hold, so a stealer cannot borrow the bundled
    // interpreter to run its own code:
    //   * exe is exactly <install dir>\node\node.exe (install dir = this IntelByte.exe's folder)
    //   * the very first argument is exactly <install dir>\app\bin\intelbyte.js
    //     (no node flags such as -e / --require / --import before it)
    public static bool IsIntelByteShieldNode(int pid, string exePath)
    {
        try
        {
            if (pid <= 4 || string.IsNullOrEmpty(exePath)) return false;
            var fullExe = Path.GetFullPath(exePath);
            var args = SplitCommandLine(GetProcessCommandLine(pid));
            if (args.Count < 2) return false;

            // Accept the admin-protected copy OR the bundled node.exe running
            // app\bin\intelbyte.js from the same install folder (custom install paths).
            var matched = false;
            var node = ShieldTrust.TrustedNode;
            var script = ShieldTrust.TrustedScript;
            if (string.Equals(fullExe, node, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(args[0]), node, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(args[1]), script, StringComparison.OrdinalIgnoreCase))
            {
                matched = true;
            }
            else if (fullExe.EndsWith("\\node\\node.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Only trust the node.exe sitting inside THIS running IntelByte.exe's own install folder
                // (never an arbitrary folder like Temp/Downloads) and require a valid code signature.
                var selfDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                var installRoot = Path.GetDirectoryName(Path.GetDirectoryName(fullExe));
                if (!string.IsNullOrEmpty(selfDir) && !string.IsNullOrEmpty(installRoot) &&
                    string.Equals(Path.GetFullPath(selfDir), Path.GetFullPath(installRoot), StringComparison.OrdinalIgnoreCase) &&
                    IsExecutableTrusted(fullExe))
                {
                    var localScript = Path.GetFullPath(Path.Combine(installRoot, "app\\bin\\intelbyte.js"));
                    if (string.Equals(Path.GetFullPath(args[0]), fullExe, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFullPath(args[1]), localScript, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                    }
                }
            }
            if (!matched) return false;
            return ShieldTrust.IsCleanShieldProcess(pid);
        }
        catch { return false; }
    }

    private static List<string> SplitCommandLine(string cmd)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(cmd)) return list;
        var sb = new StringBuilder();
        var inQ = false;
        foreach (var ch in cmd)
        {
            if (ch == '"') { inQ = !inQ; continue; }
            if (char.IsWhiteSpace(ch) && !inQ)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Length = 0; }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    public static bool IsDecoyScannerAllowed(int pid, string name, string exePath)
    {
        if (IsIntelByteShieldNode(pid, exePath)) return true;
        if (pid <= 4) return true;
        try
        {
            if (pid == Process.GetCurrentProcess().Id) return true;
        }
        catch {}

        var cleanName = (name ?? "").Trim();
        if (cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleanName = cleanName.Substring(0, cleanName.Length - 4);

        // A process merely NAMED IntelByte.exe (e.g. a renamed stealer in Temp) is not us:
        // only a byte-identical copy of this binary counts.
        if (string.Equals(cleanName, "IntelByte", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrEmpty(exePath) && IsSameBinaryAsSelf(exePath);

        // Signed browser uninstallers/updaters (e.g. Chrome/Brave/Edge setup.exe, Firefox Au_.exe, msiexec)
        // legitimately delete ghost profiles (Profile 99 / 99decoy) when the user uninstalls a browser.
        if (!string.IsNullOrEmpty(exePath) && IsSignedBrowserUninstaller(exePath))
            return true;

        // Cryptographically verified cloud-sync engines (OneDrive, Google Drive, Dropbox, iCloud, Proton)
        // and major AV engines legitimately scan/sync Documents/Desktop/Pictures decoys & canaries.
        if (!string.IsNullOrEmpty(exePath) &&
            (IsTrustedAvBinary(cleanName, exePath) || IsTrustedCloudSyncBinary(cleanName, exePath)))
            return true;

        if (!DecoyScannerNames.Contains(cleanName))
            return false;

        if (string.IsNullOrEmpty(exePath))
            return false;

        var norm = exePath.Replace('/', '\\');
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\') + "\\";
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + "\\";
        var progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\') + "\\";

        if (norm.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progData + "Microsoft\\Windows Defender\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Windows Defender\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Malwarebytes\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "ESET\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Kaspersky", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith(progFiles + "Bitdefender\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(progFilesX86) && norm.StartsWith(progFilesX86 + "Kaspersky", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsUnderUserLocalApp(string normPath, string subPrefix)
    {
        if (string.IsNullOrEmpty(normPath) || normPath.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        if (normPath.Length < 12 || normPath[1] != ':') return false;
        if (string.Compare(normPath, 2, "\\Users\\", 0, 7, StringComparison.OrdinalIgnoreCase) != 0) return false;
        const string marker = "\\AppData\\Local\\";
        var idx = normPath.IndexOf(marker, 9, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        var rest = normPath.Substring(idx + marker.Length);
        return rest.StartsWith(subPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnderUsersDir(string normPath)
    {
        return !string.IsNullOrEmpty(normPath) && normPath.Length > 9 && normPath[1] == ':' &&
               string.Compare(normPath, 2, "\\Users\\", 0, 7, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsUnderUserRoamingApp(string normPath, string subPrefix)
    {
        if (string.IsNullOrEmpty(normPath) || normPath.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        if (normPath.Length < 12 || normPath[1] != ':') return false;
        if (string.Compare(normPath, 2, "\\Users\\", 0, 7, StringComparison.OrdinalIgnoreCase) != 0) return false;
        const string marker = "\\AppData\\Roaming\\";
        var idx = normPath.IndexOf(marker, 9, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        var rest = normPath.Substring(idx + marker.Length);
        return rest.StartsWith(subPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnderProgFiles(string normPath, string progFiles, string progFilesX86, string subPrefix)
    {
        if (!string.IsNullOrEmpty(progFiles) && normPath.StartsWith(progFiles + subPrefix, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(progFilesX86) && normPath.StartsWith(progFilesX86 + subPrefix, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    // -------------------------------------------------------------------------
    // Offline Authenticode Digital Signature Verification (WinVerifyTrust)
    // -------------------------------------------------------------------------

    private static readonly Guid WinTrustActionGenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    private sealed class SigCacheEntry
    {
        public bool IsValid;
        public string Subject;
    }

    private static readonly object _sigLock = new object();
    private static readonly Dictionary<string, SigCacheEntry> _sigCache = new Dictionary<string, SigCacheEntry>(StringComparer.OrdinalIgnoreCase);

    public static bool VerifyAuthenticodePublisher(string exePath, string[] expectedPublisherFragments)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        try
        {
            if (!File.Exists(exePath)) return false;
            var key = exePath.ToLowerInvariant() + "|" + File.GetLastWriteTimeUtc(exePath).Ticks;
            SigCacheEntry cached = null;
            lock (_sigLock)
            {
                _sigCache.TryGetValue(key, out cached);
            }
            if (cached == null)
            {
                var valid = false;
                var subj = "";
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
                    pcwszFilePath = exePath,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero,
                };
                var pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
                try
                {
                    Marshal.StructureToPtr(fileInfo, pFile, false);
                    var data = new WINTRUST_DATA
                    {
                        cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                        dwUIChoice = 2, // WTD_UI_NONE
                        fdwRevocationChecks = 0, // WTD_REVOKE_NONE (offline fast check)
                        dwUnionChoice = 1, // WTD_CHOICE_FILE
                        pFile = pFile,
                        dwStateAction = 1, // WTD_STATEACTION_VERIFY
                        dwProvFlags = 0x1000, // WTD_CACHE_ONLY_URL_RETRIEVAL
                    };
                    var action = WinTrustActionGenericVerifyV2;
                    var status = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                    valid = (status == 0);
                    data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                    WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                }
                finally
                {
                    Marshal.FreeHGlobal(pFile);
                }

                if (valid)
                {
                    try
                    {
                        var cert = X509Certificate.CreateFromSignedFile(exePath);
                        if (cert != null) subj = cert.Subject ?? "";
                    }
                    catch { subj = ""; }
                }

                cached = new SigCacheEntry { IsValid = valid, Subject = subj };
                lock (_sigLock)
                {
                    if (_sigCache.Count > 256) _sigCache.Clear();
                    _sigCache[key] = cached;
                }
            }

            if (!cached.IsValid) return false;
            if (expectedPublisherFragments == null || expectedPublisherFragments.Length == 0) return true;
            if (string.IsNullOrEmpty(cached.Subject)) return false;
            for (var i = 0; i < expectedPublisherFragments.Length; i++)
            {
                if (cached.Subject.IndexOf(expectedPublisherFragments[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    public static bool IsExecutableTrusted(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        if (UserWhitelist.IsWhitelisted(Path.GetFileNameWithoutExtension(exePath), exePath)) return true;
        var norm = exePath.Replace('/', '\\');
        if (norm.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        if (norm.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return true;
        return VerifyAuthenticodePublisher(norm, null);
    }

    // Script engines / runtimes: signed by their vendors, but they run whatever script they are
    // given (Python, Node, Deno and AutoIt stealers are common), so a signature says nothing.
    internal static readonly HashSet<string> ScriptRuntimes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "python", "pythonw", "py", "pyw", "node", "deno", "bun", "autoit3", "autoit3_x64", "autohotkey",
        "autohotkey64", "autohotkeyu64", "autohotkeyu32", "java", "javaw", "javaws", "ruby", "rubyw", "perl",
        "php", "php-cgi", "wscript", "cscript", "mshta", "pwsh", "powershell", "powershell_ise", "nim", "lua", "luajit",
    };

    // Signed programs started from download/temp folders are how stealers with stolen or cheap
    // code-signing certificates usually run; installed software lives elsewhere.
    public static bool IsInTransientUserDir(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var low = path.ToLowerInvariant();
        return low.IndexOf(@"\appdata\local\temp\", StringComparison.Ordinal) >= 0 ||
               low.IndexOf(@"\downloads\", StringComparison.Ordinal) >= 0 ||
               low.IndexOf(@"\desktop\", StringComparison.Ordinal) >= 0 ||
               low.IndexOf(@"\users\public\", StringComparison.Ordinal) >= 0 ||
               low.StartsWith(@"c:\windows\temp\", StringComparison.Ordinal);
    }

    private static readonly string[] BrowserVendorPublishers =
    {
        "Google", "Brave Software", "Mozilla", "Opera", "Vivaldi", "YANDEX", "Discord", "Telegram",
    };

    private static readonly HashSet<string> VendorInstallerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "installer", "uninstall", "uninst", "helper", "au_", "un_a", "un_b", "un_c",
        "updater", "googleupdate", "braveupdate", "opera_autoupdate", "microsoftedgeupdate",
        "maintenanceservice", "launcher", "msiexec",
    };

    // Cryptographically verified Tier-1 browser/app vendor binary (Authenticode publisher check).
    // Browser uninstallers/updaters copy themselves to %TEMP% (e.g. Firefox Au_.exe, Chrome/Brave/Opera setup.exe)
    // so they can close the running browser and delete Program Files cleanly.
    public static bool IsSignedBrowserVendorBinary(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        var stem = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(stem) || ScriptRuntimes.Contains(stem) || BrowserMemoryWatch.DumpLolbins.Contains(stem))
            return false;
        if (!File.Exists(exePath)) return false;
        if (VerifyAuthenticodePublisher(exePath, BrowserVendorPublishers)) return true;
        if ((stem.Equals("setup", StringComparison.OrdinalIgnoreCase) ||
             stem.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
             stem.Equals("microsoftedgeupdate", StringComparison.OrdinalIgnoreCase) ||
             stem.Equals("msiexec", StringComparison.OrdinalIgnoreCase)) &&
            VerifyAuthenticodePublisher(exePath, new[] { "Microsoft" }))
            return true;
        return false;
    }

    public static bool IsSignedBrowserUninstaller(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        var stem = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(stem)) return false;
        var lowStem = stem.ToLowerInvariant();
        var looksInstaller = VendorInstallerNames.Contains(lowStem) ||
                             lowStem.StartsWith("un_", StringComparison.Ordinal) ||
                             lowStem.StartsWith("au_", StringComparison.Ordinal) ||
                             lowStem.IndexOf("uninst", StringComparison.Ordinal) >= 0 ||
                             lowStem.IndexOf("setup", StringComparison.Ordinal) >= 0 ||
                             lowStem.IndexOf("installer", StringComparison.Ordinal) >= 0;
        if (!looksInstaller) return false;
        if (lowStem == "msiexec")
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            return exePath.Replace('/', '\\').StartsWith(winDir, StringComparison.OrdinalIgnoreCase);
        }
        return IsSignedBrowserVendorBinary(exePath);
    }

    private static bool IsTrustedCloudSyncBinary(string cleanName, string exePath)
    {
        if (string.IsNullOrEmpty(cleanName) || string.IsNullOrEmpty(exePath)) return false;
        var norm = exePath.Replace('/', '\\');
        if (norm.IndexOf("..", StringComparison.Ordinal) >= 0 || IsInTransientUserDir(norm)) return false;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + "\\";
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\') + "\\";
        var inPf = IsUnderProgFiles(norm, pf, pf86, "");
        var lowName = cleanName.ToLowerInvariant();

        if (lowName == "onedrive" || lowName == "onedrivestandaloneupdater")
        {
            if ((inPf || IsUnderUserLocalApp(norm, "Microsoft\\OneDrive\\")) &&
                VerifyAuthenticodePublisher(norm, new[] { "Microsoft" }))
                return true;
        }
        else if (lowName == "googledrivefs")
        {
            if (inPf && VerifyAuthenticodePublisher(norm, new[] { "Google" })) return true;
        }
        else if (lowName == "dropbox" || lowName == "dropboxupdate")
        {
            if (inPf && VerifyAuthenticodePublisher(norm, new[] { "Dropbox" })) return true;
        }
        else if (lowName == "iclouddrive" || lowName == "icloudservices" || lowName == "icloudphotos")
        {
            if (inPf && VerifyAuthenticodePublisher(norm, new[] { "Apple" })) return true;
        }
        else if (lowName == "protondrive" || lowName == "proton.drive.app")
        {
            if ((inPf || IsUnderUserLocalApp(norm, "Programs\\")) &&
                VerifyAuthenticodePublisher(norm, new[] { "Proton" }))
                return true;
        }
        return false;
    }

    private static bool IsTrustedAvBinary(string cleanName, string exePath)
    {
        if (string.IsNullOrEmpty(cleanName) || string.IsNullOrEmpty(exePath)) return false;
        var norm = exePath.Replace('/', '\\');
        if (norm.IndexOf("..", StringComparison.Ordinal) >= 0 || IsInTransientUserDir(norm)) return false;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + "\\";
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\') + "\\";
        var progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\') + "\\";
        var inAdmin = IsUnderProgFiles(norm, pf, pf86, "") ||
                      norm.StartsWith(progData, StringComparison.OrdinalIgnoreCase);
        if (!inAdmin) return false;
        var lowName = cleanName.ToLowerInvariant();

        if (lowName == "avastsvc" || lowName == "avastui" || lowName == "avgsvc" || lowName == "avgui")
            return VerifyAuthenticodePublisher(norm, new[] { "Avast", "AVG", "Gen Digital" });
        if (lowName == "nortonsecurity" || lowName == "ns" || lowName == "nswscsvc" || lowName == "norton360")
            return VerifyAuthenticodePublisher(norm, new[] { "Norton", "Gen Digital", "Symantec" });
        if (lowName == "mcshield" || lowName == "mfemms" || lowName == "mfefire" || lowName == "mcapexe")
            return VerifyAuthenticodePublisher(norm, new[] { "McAfee", "Trellix" });
        if (lowName == "sophosfs" || lowName == "savservice" || lowName == "sophoshealth" || lowName == "sspservice" || lowName == "sedservice")
            return VerifyAuthenticodePublisher(norm, new[] { "Sophos" });
        if (lowName == "csfalconservice" || lowName == "csfalconcontainer")
            return VerifyAuthenticodePublisher(norm, new[] { "CrowdStrike" });
        if (lowName == "sentinelagent" || lowName == "sentinelone" || lowName == "sentinelservicehost")
            return VerifyAuthenticodePublisher(norm, new[] { "SentinelOne", "Sentinel Labs" });
        if (lowName == "wrsa")
            return VerifyAuthenticodePublisher(norm, new[] { "Webroot" });
        if (lowName == "fshoster32" || lowName == "fshoster64" || lowName == "fsav32")
            return VerifyAuthenticodePublisher(norm, new[] { "F-Secure", "WithSecure" });
        if (lowName == "avguard" || lowName == "avgnt" || lowName == "avshadow")
            return VerifyAuthenticodePublisher(norm, new[] { "Avira", "Gen Digital" });
        return false;
    }

    internal static readonly string[] TrustedMainstreamPublishers =
    {
        "Microsoft", "Google", "Mozilla", "Brave Software", "Opera", "Vivaldi", "YANDEX",
        "Discord", "Telegram", "Valve", "Epic Games", "Riot Games", "NVIDIA",
        "Advanced Micro Devices", "AMD", "Intel Corporation", "Blizzard", "Electronic Arts",
        "Overwolf", "OBS", "Spotify", "AgileBits", "1Password", "Bitwarden", "GitHub", "Zoom", "Slack",
        "Logitech", "Razer", "SteelSeries", "Corsair", "ASUSTeK", "Micro-Star", "Gigabyte", "Realtek",
        "ByteDance", "JetBrains", "Adobe", "Oracle", "Docker", "Cloudflare", "Tailscale", "Proton",
        "Elgato", "Apple", "Samsung", "HP Inc", "Dell", "Lenovo", "Anthropic", "OpenAI", "Anysphere",
        "Cursor", "Ubisoft", "Rockstar", "BattlEye", "Easy Anti-Cheat", "Medal", "NZXT",
    };

    // May this program look inside (or write into) a browser / wallet / chat process?
    public static bool IsTrustedProcessToucher(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var stem = Path.GetFileNameWithoutExtension(path);
        if (ScriptRuntimes.Contains(stem) || BrowserMemoryWatch.DumpLolbins.Contains(stem)) return false;
        // Browser vendors' own installers / updaters / uninstallers (Firefox Au_.exe, Chrome/Brave/Opera
        // setup.exe, even from %TEMP%) must be able to close or remove their browser.
        if (IsSignedBrowserUninstaller(path)) return true;
        // Temp folders only hold things that run once (droppers, installers): never trusted.
        var low = path.ToLowerInvariant();
        if (low.IndexOf(@"\appdata\local\temp\", StringComparison.Ordinal) >= 0 || low.StartsWith(@"c:\windows\temp\", StringComparison.Ordinal)) return false;
        // A binary that appeared in the profile within the last day: a valid signature alone proves
        // nothing (a stealer can carry any vendor-signed program and side-load its DLL next to it).
        // It is an update only if it came the way updates come: written by Windows / an installed,
        // signed updater (seen live), or - written before we were watching - sitting in its own
        // publisher's folder. Protected apps updating themselves are judged by their own rules.
        if (!BrowserMemoryWatch.Protected.Contains(stem) && FreshBinaries.IsFresh(path))
        {
            bool seen;
            var update = FreshBinaries.WrittenByUpdater(path, out seen);
            if (seen ? !update : !FreshBinaries.InPublisherHome(path)) return false;
        }
        // Installed / updated mainstream signed apps (VS Code, Discord, Steam, Epic/EAC, NVIDIA/AMD
        // overlays, 1Password, OBS, etc.) outside the throwaway folders.
        if (!IsInTransientUserDir(path) && VerifyAuthenticodePublisher(path, TrustedMainstreamPublishers))
            return true;
        // Desktop / Downloads also hold portable apps people use for months (e.g. a video editor
        // that enumerates windows and opens browser processes to read their names). A SIGNED one
        // that has been there for over a day is treated like installed software (IsExecutableTrusted).
        if (IsInTransientUserDir(path) && !File.Exists(path)) return false;
        return IsExecutableTrusted(path);
    }

    // Who may open browser/wallet credential files besides the owning app. Generic system
    // hosts (svchost, wmiprvse, dllhost...) have no reason to, and are exactly what process
    // hollowing disguises itself as — so they are NOT on this list.
    private static readonly HashSet<string> VaultReaderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "system", "explorer", "searchindexer", "searchprotocolhost", "searchfilterhost",
        "msmpeng", "mpdefendercoreservice", "nissrv",
        "avp", "avpui", "mbamservice", "bdagent", "vsserv", "ekrn", "intelbyte",
    };

    public static bool IsVaultReaderAllowlisted(int pid, string name, string exePath)
    {
        if (pid <= 4) return true;
        if (IsIntelByteShieldNode(pid, exePath)) return true;
        var cleanName = (name ?? "").Trim();
        if (cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) cleanName = cleanName.Substring(0, cleanName.Length - 4);
        if (!string.IsNullOrEmpty(exePath) && IsTrustedAvBinary(cleanName, exePath)) return true;
        if (!VaultReaderNames.Contains(cleanName)) return false;
        if (!IsProcessAllowlisted(pid, name, exePath)) return false; // path / binary checks
        // A fresh explorer.exe started (and hollowed) by some program isn't the user's shell.
        if (string.Equals(cleanName, "explorer", StringComparison.OrdinalIgnoreCase) && HasLiveUntrustedParent(pid)) return false;
        return true;
    }

    private static bool HasLiveUntrustedParent(int pid)
    {
        var me = DescribePid(pid, "vault-parent");
        if (me == null || me.ParentPid <= 4) return false;
        var parent = DescribePid(me.ParentPid, "vault-parent");
        if (parent == null || string.IsNullOrEmpty(parent.Path)) return false; // parent gone
        if (parent.IsAllowlisted) return false;
        return !IsExecutableTrusted(parent.Path);
    }

    public static bool IsBrowserAllowedForVault(string vaultKind, int pid, string name, string exePath)
    {
        if (IsVaultReaderAllowlisted(pid, name, exePath)) return true;
        if (string.IsNullOrEmpty(exePath)) return false;
        if (vaultKind == "devsecret") return IsDevSecretReaderAllowed(pid, name, exePath);
        if (vaultKind == "credman") return IsCredStoreReaderAllowed(pid, name, exePath);

        var norm = exePath.Replace('/', '\\');
        if (norm.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        var cleanName = (name ?? "").Trim();
        if (cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleanName = cleanName.Substring(0, cleanName.Length - 4);
        cleanName = cleanName.ToLowerInvariant();

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + "\\";
        var progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\') + "\\";

        var pathOk = false;
        string[] expectedPubs = null;
        string[] userDirPubs = null;   // signature required only when installed under \Users\
        var unsignedUserApp = false;   // known-unsigned app: path + name pinning is all we have

        if (vaultKind == "chrome")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Google\\") ||
                     IsUnderUserLocalApp(norm, "Google\\Chrome\\Application\\") ||
                     IsUnderUserLocalApp(norm, "Google\\Chrome SxS\\Application\\") ||
                     IsUnderUserLocalApp(norm, "Google\\Chrome Beta\\Application\\") ||
                     IsUnderUserLocalApp(norm, "Google\\Chrome Dev\\Application\\");
            expectedPubs = new[] { "Google" };
            if (!pathOk && cleanName == "msedge")
            {
                pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Microsoft\\Edge");
                expectedPubs = new[] { "Microsoft" };
            }
        }
        else if (vaultKind == "edge")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Microsoft\\Edge") ||
                     norm.StartsWith(winDir + "SystemApps\\", StringComparison.OrdinalIgnoreCase);
            expectedPubs = new[] { "Microsoft" };
        }
        else if (vaultKind == "brave")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "BraveSoftware\\") ||
                     IsUnderUserLocalApp(norm, "BraveSoftware\\Brave-Browser\\Application\\") ||
                     IsUnderUserLocalApp(norm, "BraveSoftware\\Brave-Browser-Beta\\Application\\") ||
                     IsUnderUserLocalApp(norm, "BraveSoftware\\Brave-Browser-Nightly\\Application\\");
            expectedPubs = new[] { "Brave Software" };
        }
        else if (vaultKind == "opera")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Opera") ||
                     IsUnderUserLocalApp(norm, "Programs\\Opera");
            expectedPubs = new[] { "Opera" };
        }
        else if (vaultKind == "vivaldi")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Vivaldi") ||
                     IsUnderUserLocalApp(norm, "Vivaldi\\Application\\");
            expectedPubs = new[] { "Vivaldi" };
        }
        else if (vaultKind == "yandex")
        {
            pathOk = IsUnderUserLocalApp(norm, "Yandex\\YandexBrowser\\Application\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Yandex\\");
            expectedPubs = new[] { "YANDEX" };
        }
        else if (vaultKind == "chromium")
        {
            // Chromium builds are normally unsigned, so this one is pinned by install path + name.
            pathOk = (IsUnderUserLocalApp(norm, "Chromium\\Application\\") ||
                      IsUnderProgFiles(norm, progFiles, progFilesX86, "Chromium\\")) && cleanName == "chrome";
            unsignedUserApp = true;
        }
        else if (vaultKind == "firefox")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Mozilla Firefox\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Firefox Developer Edition\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Firefox Nightly\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Mozilla Maintenance Service\\") ||
                     IsUnderUserLocalApp(norm, "Mozilla Firefox\\") ||
                     IsUnderUserLocalApp(norm, "Firefox Developer Edition\\") ||
                     IsUnderUserLocalApp(norm, "Firefox Nightly\\"); // per-user install (signature pinned below)
            expectedPubs = new[] { "Mozilla" };
        }
        else if (vaultKind == "thunderbird")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Mozilla Thunderbird\\") ||
                     IsUnderUserLocalApp(norm, "Mozilla Thunderbird\\");
            expectedPubs = new[] { "Mozilla" };
        }
        else if (vaultKind == "discord")
        {
            pathOk = IsUnderUserLocalApp(norm, "Discord\\");
            expectedPubs = new[] { "Discord" };
        }
        else if (vaultKind == "telegram")
        {
            // Telegram Desktop is frequently run portable from any non-transient drive/folder;
            // Authenticode publisher verification ("Telegram") below pins it cryptographically.
            pathOk = !IsInTransientUserDir(norm) &&
                     (IsUnderUserRoamingApp(norm, "Telegram Desktop\\") ||
                      IsUnderUserLocalApp(norm, "Telegram Desktop\\") ||
                      IsUnderProgFiles(norm, progFiles, progFilesX86, "Telegram Desktop\\") ||
                      (cleanName == "telegram" && VerifyAuthenticodePublisher(norm, new[] { "Telegram" })));
            expectedPubs = new[] { "Telegram" };
        }
        else if (vaultKind == "steam")
        {
            // Many gamers install Steam on D:\Steam, E:\Games\Steam, etc.; Authenticode publisher
            // verification ("Valve") below pins the binary cryptographically regardless of drive.
            pathOk = !IsInTransientUserDir(norm) &&
                     (IsUnderProgFiles(norm, progFiles, progFilesX86, "Steam\\") ||
                      VerifyAuthenticodePublisher(norm, new[] { "Valve" }));
            expectedPubs = new[] { "Valve" };
        }
        // Desktop wallets / FTP: only the owning app may read its own vault. Publisher names vary
        // between releases, so these use install-path pinning only (no Authenticode pinning).
        // A per-user install folder (AppData) is writable by ANY program the user runs, so a
        // stealer can simply copy itself there. Inside AppData the binary must also carry the
        // vendor's signature (userDirPubs); Program Files needs admin, so the path is enough.
        else if (vaultKind == "exodus")
        {
            pathOk = IsUnderUserLocalApp(norm, "exodus\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Exodus\\");
            userDirPubs = new[] { "Exodus" };
        }
        else if (vaultKind == "electrum")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Electrum\\") ||
                     IsUnderUserLocalApp(norm, "Programs\\Electrum\\");
            userDirPubs = new[] { "Electrum" };
        }
        else if (vaultKind == "atomic")
        {
            pathOk = IsUnderUserLocalApp(norm, "Programs\\atomic\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Atomic Wallet\\");
            userDirPubs = new[] { "Atomic" };
        }
        else if (vaultKind == "bitcoin")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "Bitcoin\\");
        }
        else if (vaultKind == "ledger")
        {
            pathOk = IsUnderUserLocalApp(norm, "Programs\\Ledger Live\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Ledger Live\\");
            userDirPubs = new[] { "Ledger" };
        }
        else if (vaultKind == "coinomi")
        {
            pathOk = IsUnderUserLocalApp(norm, "Coinomi\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Coinomi\\");
            userDirPubs = new[] { "Coinomi" };
        }
        else if (vaultKind == "guarda")
        {
            pathOk = IsUnderUserLocalApp(norm, "Programs\\Guarda\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Guarda\\");
            userDirPubs = new[] { "Guarda" };
        }
        else if (vaultKind == "bitwarden")
        {
            pathOk = IsUnderUserLocalApp(norm, "Programs\\Bitwarden\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Bitwarden\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "WindowsApps\\8bitSolutionsLLC.bitwardendesktop");
            userDirPubs = new[] { "Bitwarden", "8bit Solutions" };
        }
        else if (vaultKind == "nordvpn")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "NordVPN\\");
        }
        else if (vaultKind == "wasabi")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "WasabiWallet\\") ||
                     IsUnderProgFiles(norm, progFiles, progFilesX86, "Wasabi Wallet\\");
        }
        else if (vaultKind == "filezilla")
        {
            pathOk = IsUnderProgFiles(norm, progFiles, progFilesX86, "FileZilla");
        }

        if (!pathOk)
        {
            // Allow a browser's own cryptographically signed uninstaller/updater (even when copied to %TEMP%
            // during uninstall, e.g. Firefox Au_.exe or Opera/Brave/Chrome setup.exe) for its OWN vault only.
            if (expectedPubs != null && IsSignedBrowserUninstaller(norm) && VerifyAuthenticodePublisher(norm, expectedPubs))
            {
                pathOk = true;
            }
            // Allow cryptographically signed Tier-1 browsers installed in Program Files / AppData\Local
            // to read another browser's vault during official bookmark/password import (when not launched
            // with suspicious headless/DevTools flags).
            else if (IsBrowserVaultKind(vaultKind) && IsOfficialTier1BrowserBinary(cleanName, norm, progFiles, progFilesX86))
            {
                var importCmd = GetProcessCommandLine(pid);
                if (!HasSuspiciousBrowserFlags(importCmd)) return true;
                return false;
            }
            else
                return false;
        }
        // Reject Chromium/browser instances abused via headless or DevTools remote-debugging flags to dump cookies/keys
        var cmdLine = GetProcessCommandLine(pid);
        if (HasSuspiciousBrowserFlags(cmdLine))
            return false;

        if (expectedPubs == null && !unsignedUserApp && IsUnderUsersDir(norm))
        {
            // user-writable install dir with no publisher to pin -> anyone could be "the app"
            if (userDirPubs == null) return false;
            return VerifyAuthenticodePublisher(norm, userDirPubs);
        }

        // Cryptographic Authenticode check for any actual binary on disk (rejects unsigned forged binaries in Program Files!)
        if (expectedPubs == null) return true;
        if (File.Exists(norm))
            return VerifyAuthenticodePublisher(norm, expectedPubs);
        return true;
    }

    private static bool IsBrowserVaultKind(string vaultKind)
    {
        return vaultKind == "chrome" || vaultKind == "edge" || vaultKind == "brave" ||
               vaultKind == "opera" || vaultKind == "vivaldi" || vaultKind == "yandex" ||
               vaultKind == "chromium" || vaultKind == "firefox";
    }

    private static bool IsOfficialTier1BrowserBinary(string cleanName, string norm, string progFiles, string progFilesX86)
    {
        if (string.IsNullOrEmpty(cleanName) || string.IsNullOrEmpty(norm) || IsInTransientUserDir(norm)) return false;
        var inInstallDir = IsUnderProgFiles(norm, progFiles, progFilesX86, "") ||
                           IsUnderUserLocalApp(norm, "");
        if (!inInstallDir) return false;
        if (cleanName == "chrome" || cleanName == "msedge" || cleanName == "brave" ||
            cleanName == "opera" || cleanName == "vivaldi" || cleanName == "firefox" || cleanName == "browser")
        {
            return VerifyAuthenticodePublisher(norm, new[] { "Google", "Microsoft", "Brave Software", "Mozilla", "Opera", "Vivaldi" });
        }
        return false;
    }

    // SSH keys / cloud CLI credentials are read all day by developer tools (ssh, git, IDEs,
    // aws/kubectl, Python/Node scripts). Signed or installed software may read them; an
    // unsigned program, or anything running from Temp / Downloads / Desktop / plain AppData
    // (where stealers run), may not.
    private static bool IsDevSecretReaderAllowed(int pid, string name, string exePath)
    {
        if (IsProcessAllowlisted(pid, name, exePath)) return true;
        if (IsInTransientUserDir(exePath)) return false;
        // Script engines are signed but run anything: judge the SCRIPT (and who started it).
        if (ScriptRuntimes.Contains(Path.GetFileNameWithoutExtension(exePath)) && IsShadyScriptRun(pid)) return false;
        var low = exePath.ToLowerInvariant();
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant() + "\\";
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant() + "\\";
        var inPf = low.StartsWith(pf, StringComparison.Ordinal) || (pf86.Length > 1 && low.StartsWith(pf86, StringComparison.Ordinal));
        var inUserProgs = low.IndexOf("\\appdata\\local\\programs\\", StringComparison.Ordinal) >= 0;

        if (IsExecutableTrusted(exePath))
        {
            // Freshly updated signed tools in Program Files / AppData\Local\Programs or from
            // mainstream publishers (VS Code, Git, gh, AWS CLI, Docker, Claude, Cursor, PuTTY, WinSCP)
            // must not be blocked for 24h after an update.
            if (inPf || inUserProgs || VerifyAuthenticodePublisher(exePath, TrustedMainstreamPublishers))
                return true;
            return !FreshBinaries.IsFresh(exePath);
        }
        if (FreshBinaries.IsFresh(exePath)) return false;
        if (inPf || inUserProgs) return true; // e.g. Git's bundled ssh, per-user installs
        // Established unsigned developer CLI tools installed via standard package managers
        if (low.IndexOf("\\.cargo\\bin\\", StringComparison.Ordinal) >= 0 ||
            low.IndexOf("\\go\\bin\\", StringComparison.Ordinal) >= 0 ||
            low.IndexOf("\\scoop\\apps\\", StringComparison.Ordinal) >= 0 ||
            low.IndexOf("\\scoop\\shims\\", StringComparison.Ordinal) >= 0 ||
            low.IndexOf("\\.local\\bin\\", StringComparison.Ordinal) >= 0 ||
            low.IndexOf("\\programdata\\chocolatey\\", StringComparison.Ordinal) >= 0)
            return true;
        return false;
    }

    // A script engine running code from Temp / Downloads, inline code (python -c, node -e,
    // powershell -enc), or started by an untrusted program from such a folder.
    private static readonly HashSet<string> InlineCodeFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "-c", "-e", "--eval", "-p", "--print", "-enc", "-ec", "-en", "-encodedcommand", "-command", "/c", "/e",
    };
    private static readonly HashSet<string> FlagsWithValue = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "-executionpolicy", "-ep", "-ex", "-windowstyle", "-w", "-win", "-x", "-o", "-m",
    };
    internal static bool IsShadyScriptCommandLine(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return false;
        var low = cmd.ToLowerInvariant().Replace('/', '\\');
        if (low.IndexOf(@"\appdata\local\temp\", StringComparison.Ordinal) >= 0 || low.IndexOf(@"\downloads\", StringComparison.Ordinal) >= 0 ||
            low.IndexOf(@"\users\public\", StringComparison.Ordinal) >= 0 || low.IndexOf(@"\windows\temp\", StringComparison.Ordinal) >= 0)
            return true;
        // inline code: an "-c/-e/-enc/-command" switch BEFORE the script name (later ones belong to the script)
        var rest = cmd.TrimStart();
        if (rest.StartsWith("\"")) { var q = rest.IndexOf('"', 1); rest = q > 0 ? rest.Substring(q + 1) : ""; }
        else { var sp = rest.IndexOf(' '); rest = sp > 0 ? rest.Substring(sp) : ""; }
        var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < toks.Length; i++)
        {
            var t = toks[i];
            if (!(t.StartsWith("-") || t.StartsWith("/"))) return false; // reached the script / file argument
            if (InlineCodeFlags.Contains(t)) return true;
            if (FlagsWithValue.Contains(t)) i++;
        }
        return false;
    }

    private static bool IsShadyScriptRun(int pid)
    {
        try
        {
            if (IsShadyScriptCommandLine(GetProcessCommandLine(pid))) return true;
            var me = DescribePid(pid, "devsecret-parent");
            if (me == null || me.ParentPid <= 4) return false;
            var parent = DescribePid(me.ParentPid, "devsecret-parent");
            if (parent == null || string.IsNullOrEmpty(parent.Path)) return false;
            return !IsExecutableTrusted(parent.Path) && (IsInTransientUserDir(parent.Path) || FreshBinaries.IsFresh(parent.Path));
        }
        catch { return false; }
    }

    // Credential Manager files and DPAPI master keys are read by Windows itself (lsass,
    // services) through the API, never by user programs. Windows command-line tools are NOT
    // allowed (cmd /c copy of a master key is a classic), signed installed software is
    // (backup tools).
    private static bool IsCredStoreReaderAllowed(int pid, string name, string exePath)
    {
        if (IsProcessAllowlisted(pid, name, exePath)) return true;
        var stem = Path.GetFileNameWithoutExtension(exePath);
        if (ScriptRuntimes.Contains(stem) || BrowserMemoryWatch.DumpLolbins.Contains(stem)) return false;
        if (string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase) || string.Equals(stem, "xcopy", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(stem, "robocopy", StringComparison.OrdinalIgnoreCase) || string.Equals(stem, "esentutl", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(stem, "certutil", StringComparison.OrdinalIgnoreCase) || string.Equals(stem, "findstr", StringComparison.OrdinalIgnoreCase))
            return false;
        var low = exePath.ToLowerInvariant();
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).ToLowerInvariant() + "\\";
        if (low.StartsWith(win, StringComparison.Ordinal)) return true; // other Windows components
        if (IsInTransientUserDir(exePath)) return false;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant() + "\\";
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant() + "\\";
        var inPf = low.StartsWith(pf, StringComparison.Ordinal) || (pf86.Length > 1 && low.StartsWith(pf86, StringComparison.Ordinal));
        var inSafeUserInstall = low.IndexOf("\\appdata\\local\\programs\\", StringComparison.Ordinal) >= 0 ||
                                low.IndexOf("\\appdata\\local\\microsoft\\", StringComparison.Ordinal) >= 0;
        if ((inPf || inSafeUserInstall) && IsExecutableTrusted(exePath)) return true;
        return VerifyAuthenticodePublisher(exePath, TrustedMainstreamPublishers);
    }

    public static bool IsNetworkKilledFlag()
    {
        try { return File.Exists(KillStatePath); }
        catch { return false; }
    }

    // %windir%\System32 or SysWOW64 (only administrators can write there).
    public static bool IsWindowsSystemBinary(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        return path.StartsWith(win + @"\System32\", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(win + @"\SysWOW64\", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsElevated()
    {
        try
        {
            using (var id = WindowsIdentity.GetCurrent())
            {
                var p = new WindowsPrincipal(id);
                return p.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
        catch { return false; }
    }

    // -------------------------------------------------------------------------
    // Process Inspection & Control (QueryFullProcessImageName, NtSuspendProcess, Restart Manager)
    // -------------------------------------------------------------------------

    private const uint ProcessQueryLimitedInfo = 0x1000;
    private const uint ProcessSuspendResume = 0x0800;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING_RAW
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass, IntPtr processInformation,
        int processInformationLength, out int returnLength);

    // Is the process being debugged (has a debug port)? Needs QUERY_INFORMATION (guard = SYSTEM).
    public static bool HasDebugPort(int pid)
    {
        if (pid <= 4) return false;
        var h = OpenProcess(0x0400, false, pid);
        if (h == IntPtr.Zero) return false;
        var buf = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            int ret;
            if (NtQueryInformationProcess(h, 7 /* ProcessDebugPort */, buf, IntPtr.Size, out ret) != 0) return false;
            return Marshal.ReadIntPtr(buf) != IntPtr.Zero;
        }
        catch { return false; }
        finally { Marshal.FreeHGlobal(buf); CloseHandle(h); }
    }

    private static readonly object _parentCacheLock = new object();
    private static readonly Dictionary<int, int> _procParentCache = new Dictionary<int, int>();

    public static void RecordProcessParent(int childPid, int parentPid)
    {
        if (childPid <= 4 || parentPid <= 4 || childPid == parentPid) return;
        lock (_parentCacheLock)
        {
            if (_procParentCache.Count > 2048) _procParentCache.Clear();
            _procParentCache[childPid] = parentPid;
        }
    }

    // Image of each process, captured the moment it starts. A stealer that reads a vault and
    // exits before the guard looks at it can then still be judged by WHAT it was, instead of
    // falling back to its parent (explorer for a double-clicked program = silently trusted).
    internal sealed class RecordedImage { public string Path; public bool ShieldClean; }
    private static readonly Dictionary<int, RecordedImage> _imageByPid = new Dictionary<int, RecordedImage>();

    public static void RecordProcessImage(int pid)
    {
        if (pid <= 4) return;
        try
        {
            var info = DescribePid(pid, "proc-start");
            if (info == null || string.IsNullOrEmpty(info.Path)) return;
            var rec = new RecordedImage { Path = info.Path };
            // our shield's environment can only be checked while it runs, so decide now
            if (string.Equals(info.Path, ShieldTrust.TrustedNode, StringComparison.OrdinalIgnoreCase))
                rec.ShieldClean = IsIntelByteShieldNode(pid, info.Path);
            lock (_imageByPid)
            {
                if (_imageByPid.Count > 4096) _imageByPid.Clear();
                _imageByPid[pid] = rec;
            }
        }
        catch {}
    }

    public static RecordedImage GetRecordedImage(int pid)
    {
        lock (_imageByPid)
        {
            RecordedImage r;
            return _imageByPid.TryGetValue(pid, out r) ? r : null;
        }
    }

    // Windows processes that start other programs. A program they launched that touched a
    // vault and already exited must never be blamed on (or freeze) the host itself.
    private static readonly HashSet<string> LaunchHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "wmiprvse.exe", "svchost.exe", "taskhostw.exe", "runtimebroker.exe", "sihost.exe",
        "userinit.exe", "services.exe", "wininit.exe", "dllhost.exe", "taskeng.exe",
    };

    public static bool IsLaunchHost(ProcessHitInfo p)
    {
        return p != null && !string.IsNullOrEmpty(p.Path) && LaunchHosts.Contains(p.Name ?? "") && IsExecutableTrusted(p.Path);
    }

    public static int GetCachedParentPid(int childPid)
    {
        if (childPid <= 4) return 0;
        lock (_parentCacheLock)
        {
            int ppid;
            return _procParentCache.TryGetValue(childPid, out ppid) ? ppid : 0;
        }
    }

    public static int GetParentPidFast(IntPtr hProcess)
    {
        if (hProcess == IntPtr.Zero) return 0;
        var sz = Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION));
        var ptr = Marshal.AllocHGlobal(sz);
        try
        {
            int retLen;
            if (NtQueryInformationProcess(hProcess, 0, ptr, sz, out retLen) == 0)
            {
                var pbi = (PROCESS_BASIC_INFORMATION)Marshal.PtrToStructure(ptr, typeof(PROCESS_BASIC_INFORMATION));
                return (int)pbi.InheritedFromUniqueProcessId.ToInt64();
            }
        }
        catch {}
        finally { Marshal.FreeHGlobal(ptr); }
        return 0;
    }

    public static string GetProcessCommandLine(int pid)
    {
        if (pid <= 4) return "";
        var h = OpenProcess(ProcessQueryLimitedInfo, false, pid);
        if (h == IntPtr.Zero) return "";
        var bufSz = 4096;
        var ptr = Marshal.AllocHGlobal(bufSz);
        try
        {
            int retLen;
            // ProcessCommandLineInformation = 60 (Windows 8.1 / 10 / 11 kernel query, requires only ProcessQueryLimitedInfo)
            var status = NtQueryInformationProcess(h, 60, ptr, bufSz, out retLen);
            if (status == 0 && retLen >= Marshal.SizeOf(typeof(UNICODE_STRING_RAW)))
            {
                var us = (UNICODE_STRING_RAW)Marshal.PtrToStructure(ptr, typeof(UNICODE_STRING_RAW));
                if (us.Length > 0 && us.Buffer != IntPtr.Zero && us.Length <= bufSz)
                {
                    return Marshal.PtrToStringUni(us.Buffer, us.Length / 2) ?? "";
                }
            }
        }
        catch {}
        finally
        {
            Marshal.FreeHGlobal(ptr);
            CloseHandle(h);
        }
        return "";
    }

    // IntelByte's own shield launches browsers/Discord with --remote-debugging-port in 9300..9399.
    // Those are NOT stealer flags by themselves — abuse of those ports is caught by CdpPortGuard instead.
    private static readonly System.Text.RegularExpressions.Regex DebugPortRx =
        new System.Text.RegularExpressions.Regex(@"--remote-debugging-port[=\s]+(\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsShieldDebugPortOnly(string cmdLine)
    {
        if (string.IsNullOrEmpty(cmdLine)) return false;
        var ms = DebugPortRx.Matches(cmdLine);
        if (ms.Count == 0) return false;
        foreach (System.Text.RegularExpressions.Match m in ms)
        {
            int port;
            if (!int.TryParse(m.Groups[1].Value, out port)) return false;
            if (port < CdpPortGuard.FirstShieldPort || port > CdpPortGuard.LastShieldPort) return false;
        }
        return true;
    }

    public static bool HasSuspiciousBrowserFlags(string cmdLine)
    {
        if (string.IsNullOrEmpty(cmdLine)) return false;
        if (cmdLine.IndexOf("--remote-debugging-port", StringComparison.OrdinalIgnoreCase) >= 0 &&
            !IsShieldDebugPortOnly(cmdLine)) return true;
        if (cmdLine.IndexOf("--remote-debugging-pipe", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (cmdLine.IndexOf("--remote-debugging-targets", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (cmdLine.IndexOf("--headless", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (cmdLine.IndexOf("--dump-dom", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    public static ProcessHitInfo DescribePid(int pid, string source)
    {
        if (pid <= 0) return null;
        string name = "";
        string path = "";
        int parentPid = 0;
        var h = OpenProcess(ProcessQueryLimitedInfo, false, pid);
        if (h != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(1024);
                var len = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref len))
                    path = sb.ToString();
                parentPid = GetParentPidFast(h);
            }
            catch {}
            finally { CloseHandle(h); }
        }
        if (!string.IsNullOrEmpty(path))
        {
            try { name = Path.GetFileName(path); } catch {}
        }
        if (string.IsNullOrEmpty(name))
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    name = p.ProcessName + ".exe";
            }
            catch {}
        }
        if (parentPid <= 4)
        {
            parentPid = GetCachedParentPid(pid);
        }
        else
        {
            RecordProcessParent(pid, parentPid);
        }
        return new ProcessHitInfo
        {
            Pid = pid,
            ParentPid = parentPid,
            Name = name,
            Path = path,
            IsAllowlisted = IsProcessAllowlisted(pid, name, path),
            Source = source,
        };
    }

    public static bool SuspendProcessDirect(int pid)
    {
        var info = DescribePid(pid, "suspend");
        if (info == null || info.IsAllowlisted) return false;
        var h = OpenProcess(ProcessSuspendResume, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            return NtSuspendProcess(h) == 0;
        }
        catch { return false; }
        finally { CloseHandle(h); }
    }

    public static bool KillProcessDirect(int pid)
    {
        var info = DescribePid(pid, "kill");
        if (info == null || info.IsAllowlisted) return false;
        try
        {
            using (var p = Process.GetProcessById(pid))
            {
                p.Kill();
                return true;
            }
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    private static readonly HashSet<string> LolbinProxyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cmd",
        "powershell",
        "pwsh",
        "conhost",
        "xcopy",
        "robocopy",
        "esentutl",
        "makecab",
        "tar",
        "certutil",
        "wscript",
        "cscript",
        "mshta",
        "rundll32",
        "regsvr32",
    };

    internal static bool IsLolbinProxyProcess(string name)
    {
        var clean = (name ?? "").Trim();
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            clean = clean.Substring(0, clean.Length - 4);
        return LolbinProxyNames.Contains(clean);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

    // Creation time (FILETIME) of a live process, 0 if unknown/dead.
    internal static long ProcessCreateTime(int pid)
    {
        if (pid <= 4) return 0;
        var h = OpenProcess(ProcessQueryLimitedInfo, false, pid);
        if (h == IntPtr.Zero) return 0;
        try
        {
            long c, e, k, u;
            return GetProcessTimes(h, out c, out e, out k, out u) ? c : 0;
        }
        catch { return 0; }
        finally { CloseHandle(h); }
    }

    // PIDs are reused quickly. A process keeps its parent's PID after that parent exits,
    // so the "parent" PID may now belong to an unrelated, newer process. A link is only
    // real if the parent was created before the child. Unknown times (dead child) are
    // accepted so short-lived LOLBin chains still resolve.
    private static bool IsRealParent(int parentPid, int childPid, Dictionary<int, long> cache)
    {
        long pc, cc;
        if (!cache.TryGetValue(parentPid, out pc)) { pc = ProcessCreateTime(parentPid); cache[parentPid] = pc; }
        if (!cache.TryGetValue(childPid, out cc)) { cc = ProcessCreateTime(childPid); cache[childPid] = cc; }
        if (pc == 0 || cc == 0) return pc != 0 || cc == 0; // parent alive + child dead = ok; parent unknown = not ok
        return pc <= cc;
    }

    private static List<int> CollectUntrustedProcessTree(int rootPid, int excludePid, int knownParentPid)
    {
        var ctimes = new Dictionary<int, long>();
        var result = new List<int>();
        if (rootPid <= 4) return result;
        var selfPid = 0;
        try { selfPid = Process.GetCurrentProcess().Id; } catch {}

        var parentMap = new Dictionary<int, int>();
        var childrenMap = new Dictionary<int, List<int>>();
        var snap = CreateToolhelp32Snapshot(0x00000002 /* TH32CS_SNAPPROCESS */, 0);
        if (snap != IntPtr.Zero && snap != new IntPtr(-1))
        {
            try
            {
                var pe = new PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (Process32First(snap, ref pe))
                {
                    do
                    {
                        var pid = (int)pe.th32ProcessID;
                        var ppid = (int)pe.th32ParentProcessID;
                        parentMap[pid] = ppid;
                        List<int> list;
                        if (!childrenMap.TryGetValue(ppid, out list))
                        {
                            list = new List<int>();
                            childrenMap[ppid] = list;
                        }
                        list.Add(pid);
                    } while (Process32Next(snap, ref pe));
                }
            }
            catch {}
            finally { CloseHandle(snap); }
        }

        // Preserve parent link even if a short-lived LOLBin child (e.g. cmd.exe /c copy) exited right after NtCreateFile
        if (knownParentPid > 4 && knownParentPid != rootPid)
        {
            parentMap[rootPid] = knownParentPid;
            List<int> klist;
            if (!childrenMap.TryGetValue(knownParentPid, out klist))
            {
                klist = new List<int>();
                childrenMap[knownParentPid] = klist;
            }
            if (!klist.Contains(rootPid)) klist.Add(rootPid);
        }

        // Walk up to 4 ancestor levels while parent is untrusted or a LOLBin proxy shell (catches Stealer -> cmd.exe -> xcopy.exe chains!)
        var topSeed = rootPid;
        for (var hop = 0; hop < 4; hop++)
        {
            int ppid;
            if (!parentMap.TryGetValue(topSeed, out ppid) || ppid <= 4 || ppid == selfPid || ppid == excludePid || ppid == topSeed)
                break;
            if (!IsRealParent(ppid, topSeed, ctimes))
                break; // stale PID: that "parent" is a newer, unrelated process
            var pInfo = DescribePid(ppid, "tree-parent");
            if (pInfo == null || pInfo.IsAllowlisted) break;
            if (!string.IsNullOrEmpty(pInfo.Path) && !IsLolbinProxyProcess(pInfo.Name))
            {
                var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
                if (pInfo.Path.Replace('/', '\\').StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
                    break;
                // A validly signed parent that isn't a LOLBin (terminal, IDE, git-bash, launcher)
                // is where the user started things from, not a dropper: stop climbing here so we
                // never freeze the user's shell/editor along with the culprit.
                if (VerifyAuthenticodePublisher(pInfo.Path, null))
                    break;
            }
            topSeed = ppid;
        }

        var seen = new HashSet<int>();
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        seen.Add(rootPid);
        if (topSeed != rootPid && seen.Add(topSeed)) queue.Enqueue(topSeed);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur <= 4 || cur == selfPid || cur == excludePid) continue;
            var info = DescribePid(cur, "tree");
            if (info == null || info.IsAllowlisted) continue;
            // Never freeze/kill a console host: it's Windows' own, does nothing on its own,
            // and a frozen conhost outlives its (killed) client forever.
            if (cur != rootPid && string.Equals(info.Name, "conhost.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (!result.Contains(cur)) result.Add(cur);

            List<int> kids;
            if (childrenMap.TryGetValue(cur, out kids))
            {
                for (var i = 0; i < kids.Count; i++)
                {
                    if (!IsRealParent(cur, kids[i], ctimes)) continue; // orphan of a reused PID
                    if (seen.Add(kids[i])) queue.Enqueue(kids[i]);
                }
            }
        }
        return result;
    }

    public static int SuspendProcessTreeDirect(int pid, int excludePid)
    {
        return SuspendProcessTreeDirect(pid, excludePid, 0);
    }

    public static void GuardNote(string text)
    {
        try
        {
            File.AppendAllText(Path.Combine(SharedDir, "guard-actions.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine);
        }
        catch {}
    }

    // Every freeze/kill the guard performs, with the call site that asked for it.
    private static void GuardActionLog(string action, int root, List<int> tree)
    {
        try
        {
            var file = Path.Combine(SharedDir, "guard-actions.log");
            var fi = new FileInfo(file);
            if (fi.Exists && fi.Length > 512 * 1024) { try { File.Delete(file + ".1"); File.Move(file, file + ".1"); } catch {} }
            var names = new StringBuilder();
            foreach (var p in tree)
            {
                var d = DescribePid(p, "log");
                names.Append(p).Append('=').Append(d != null ? d.Name : "?").Append(' ');
            }
            var caller = new StackTrace(2, false).GetFrame(0);
            var who = caller != null && caller.GetMethod() != null ? caller.GetMethod().DeclaringType.Name + "." + caller.GetMethod().Name : "?";
            File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss.fff") + " " + action + " root=" + root + " via " + who + " -> " + names + Environment.NewLine);
        }
        catch {}
    }

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out int sessionId);

    // A Windows service (System32 binary in session 0, e.g. vmcompute / vmwp / svchost) is never frozen or killed:
    // stopping one breaks Windows features (Hyper-V, networking) and a stealer's own processes run in the user's session.
    public static bool IsWindowsServiceProcess(int pid)
    {
        int sid;
        if (pid <= 4 || !ProcessIdToSessionId(pid, out sid) || sid != 0) return false;
        var d = DescribePid(pid, "svc-check");
        return d != null && IsWindowsSystemBinary(d.Path);
    }

    private static List<int> WithoutWindowsServices(List<int> tree, string action)
    {
        var keep = new List<int>(tree.Count);
        foreach (var p in tree)
        {
            if (IsWindowsServiceProcess(p)) { GuardNote(action + "-SKIP windows service pid=" + p); continue; }
            keep.Add(p);
        }
        return keep;
    }

    public static int SuspendProcessTreeDirect(int pid, int excludePid, int knownParentPid)
    {
        var tree = WithoutWindowsServices(CollectUntrustedProcessTree(pid, excludePid, knownParentPid), "SUSPEND");
        GuardActionLog("SUSPEND", pid, tree);
        var count = 0;
        for (var i = 0; i < tree.Count; i++)
        {
            if (SuspendProcessDirect(tree[i])) count++;
        }
        return count;
    }

    public static int KillProcessTreeDirect(int pid, int excludePid)
    {
        return KillProcessTreeDirect(pid, excludePid, 0);
    }

    public static int KillProcessTreeDirect(int pid, int excludePid, int knownParentPid)
    {
        var tree = WithoutWindowsServices(CollectUntrustedProcessTree(pid, excludePid, knownParentPid), "KILL");
        GuardActionLog("KILL", pid, tree);
        var count = 0;
        for (var i = 0; i < tree.Count; i++)
        {
            if (KillProcessDirect(tree[i])) count++;
        }
        return count;
    }

    // Restart Manager fallback (works even in standard user mode for user-owned processes)
    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, IntPtr rgApplications, uint nServices, string[] rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[] rgAffectedApps, ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    public static ProcessHitInfo FindHolderViaRestartManager(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
        uint session;
        var key = Guid.NewGuid().ToString("N");
        if (RmStartSession(out session, 0, key) != 0) return null;
        try
        {
            var files = new[] { filePath };
            if (RmRegisterResources(session, 1, files, 0, IntPtr.Zero, 0, null) != 0) return null;
            uint needed = 0;
            uint count = 0;
            uint reasons = 0;
            var rc = RmGetList(session, out needed, ref count, null, ref reasons);
            if (rc == 234 && needed > 0) // ERROR_MORE_DATA
            {
                var infos = new RM_PROCESS_INFO[needed];
                count = needed;
                if (RmGetList(session, out needed, ref count, infos, ref reasons) == 0)
                {
                    var selfPid = Process.GetCurrentProcess().Id;
                    ProcessHitInfo fallbackAllow = null;
                    for (var i = 0; i < count; i++)
                    {
                        var pid = infos[i].Process.dwProcessId;
                        if (pid == selfPid || pid <= 4) continue;
                        var hit = DescribePid(pid, "rm");
                        if (hit == null) continue;
                        if (!hit.IsAllowlisted) return hit;
                        if (fallbackAllow == null) fallbackAllow = hit;
                    }
                    return fallbackAllow;
                }
            }
        }
        catch {}
        finally { try { RmEndSession(session); } catch {} }
        return null;
    }

    // -------------------------------------------------------------------------
    // Network Kill-Switch & Fail-Safe Recovery (Locale-independent!)
    // -------------------------------------------------------------------------

    private static int RunTool(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) return -1;
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch {}
                    return -2;
                }
                return p.ExitCode;
            }
        }
        catch { return -1; }
    }

    private static int RunToolCapture(string fileName, string arguments, int timeoutMs, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) return -1;
                var sb = new StringBuilder();
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (sb) sb.AppendLine(e.Data);
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (sb) sb.AppendLine(e.Data);
                };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch {}
                    output = sb.ToString().Trim();
                    return -2;
                }
                p.WaitForExit();
                output = sb.ToString().Trim();
                return p.ExitCode;
            }
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return -1;
        }
    }

    private static List<string> EnumerateActiveAdapters()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                if (nic.OperationalStatus != OperationalStatus.Up &&
                    nic.OperationalStatus != OperationalStatus.Dormant) continue;
                var name = nic.Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (!list.Contains(name)) list.Add(name);
            }
        }
        catch {}
        return list;
    }

    private static void SaveKillState(List<string> adapters)
    {
        try
        {
            Directory.CreateDirectory(SharedDir);
            var sb = new StringBuilder();
            sb.AppendLine("KILLED_AT=" + DateTime.UtcNow.ToString("o"));
            for (var i = 0; i < adapters.Count; i++)
                sb.AppendLine("ADAPTER=" + adapters[i]);
            File.WriteAllText(KillStatePath, sb.ToString(), Encoding.UTF8);
        }
        catch {}
    }

    private static List<string> ReadSavedAdapters()
    {
        var list = new List<string>();
        try
        {
            if (!File.Exists(KillStatePath)) return list;
            foreach (var line in File.ReadAllLines(KillStatePath, Encoding.UTF8))
            {
                if (line.StartsWith("ADAPTER=", StringComparison.Ordinal))
                {
                    var v = line.Substring(8).Trim();
                    if (v.Length > 0 && !list.Contains(v)) list.Add(v);
                }
            }
        }
        catch {}
        return list;
    }

    public static bool KillNetworkDirect()
    {
        if (!IsElevated()) return false;
        var adapters = EnumerateActiveAdapters();
        SaveKillState(adapters);

        // Stage 1: Instant WFP outbound block (< 100ms, preserves 127.0.0.1 loopback)
        RunTool("netsh.exe", "advfirewall set allprofiles firewallpolicy blockinbound,blockoutbound", 5000);

        // Stage 2: Physically disable active adapters (severs established TLS sockets & works even if Firewall is off)
        for (var i = 0; i < adapters.Count; i++)
        {
            var safe = adapters[i].Replace("\"", "");
            RunTool("netsh.exe", "interface set interface name=\"" + safe + "\" admin=disabled", 6000);
        }
        return true;
    }

    public static bool RestoreNetworkDirect()
    {
        if (!IsElevated()) return false;

        // 1. Restore Windows Firewall outbound policy
        RunTool("netsh.exe", "advfirewall set allprofiles firewallpolicy blockinbound,allowoutbound", 6000);

        // 2. Re-enable saved adapters
        var saved = ReadSavedAdapters();
        for (var i = 0; i < saved.Count; i++)
        {
            var safe = saved[i].Replace("\"", "");
            RunTool("netsh.exe", "interface set interface name=\"" + safe + "\" admin=enabled", 8000);
        }

        // 3. Fallback: if no adapters were saved (or manual recovery), enable any disabled hardware adapters
        if (saved.Count == 0)
        {
            RunTool(
                "powershell.exe",
                "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Disabled' } | Enable-NetAdapter -Confirm:$false -ErrorAction SilentlyContinue\"",
                12000);
        }

        try
        {
            if (File.Exists(KillStatePath)) File.Delete(KillStatePath);
        }
        catch {}
        return true;
    }

    // -------------------------------------------------------------------------
    // One-time Admin Guard Setup / Uninstall / User Restore
    // -------------------------------------------------------------------------

    public static bool TriggerElevatedSelf(string arg)
    {
        try
        {
            var exe = Assembly.GetExecutingAssembly().Location;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arg,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) return false;
                p.WaitForExit(20000);
                return p.ExitCode == 0;
            }
        }
        catch { return false; }
    }

    private static string XmlEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                .Replace("\"", "&quot;").Replace("'", "&apos;");
    }

    private static string BuildTaskXml(string exePath, string userId, bool interactiveToken)
    {
        var logonXml = interactiveToken ? "\r\n      <LogonType>InteractiveToken</LogonType>" : "";
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <Triggers>\r\n" +
            "    <BootTrigger>\r\n" +
            "      <Enabled>true</Enabled>\r\n" +
            "    </BootTrigger>\r\n" +
            "  </Triggers>\r\n" +
            "  <Principals>\r\n" +
            "    <Principal id=\"Author\">\r\n" +
            "      <UserId>" + XmlEscape(userId) + "</UserId>" + logonXml + "\r\n" +
            "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
            "    </Principal>\r\n" +
            "  </Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
            "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
            "    <RestartOnFailure>\r\n" +
            "      <Interval>PT1M</Interval>\r\n" +
            "      <Count>999</Count>\r\n" +
            "    </RestartOnFailure>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\">\r\n" +
            "    <Exec>\r\n" +
            "      <Command>" + XmlEscape(exePath) + "</Command>\r\n" +
            "      <Arguments>--guard</Arguments>\r\n" +
            "    </Exec>\r\n" +
            "  </Actions>\r\n" +
            "</Task>\r\n";
    }

    private static bool WaitForGuardReady(int maxMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(maxMs);
        while (DateTime.UtcNow < deadline)
        {
            if (NetGuardClient.IsGuardRunning()) return true;
            Thread.Sleep(200);
        }
        return NetGuardClient.IsGuardRunning();
    }

    public static int InstallGuardTaskElevated()
    {
        if (!IsElevated()) return 1;
        var exe = Assembly.GetExecutingAssembly().Location;
        try { Directory.CreateDirectory(SharedDir); } catch {}

        // Stop an existing guard so its exe can be replaced, then install the admin-only copy.
        try { NetGuardClient.SendCommand("SHUTDOWN", 600); } catch {}
        RunTool("schtasks.exe", "/End /TN \"" + TaskName + "\"", 5000);
        // If an older or direct-spawned guard (e.g. Attempt-3 or version mismatch where SHUTDOWN
        // was rejected) is still running from GuardInstallDir, stop it cleanly since we are elevated.
        try
        {
            var selfPid = Process.GetCurrentProcess().Id;
            var guardPrefix = GuardInstallDir.TrimEnd('\\') + "\\";
            foreach (var gp in Process.GetProcessesByName("IntelByte"))
            {
                try
                {
                    if (gp.Id == selfPid) continue;
                    var info = DescribePid(gp.Id, "guard-upgrade");
                    if (info != null && !string.IsNullOrEmpty(info.Path) &&
                        info.Path.Replace('/', '\\').StartsWith(guardPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        gp.Kill();
                        gp.WaitForExit(3000);
                    }
                }
                catch {}
                finally { gp.Dispose(); }
            }
        }
        catch {}
        try
        {
            Directory.CreateDirectory(GuardInstallDir);
            var dest = Path.Combine(GuardInstallDir, "IntelByte.exe");
            if (!string.Equals(Path.GetFullPath(exe), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 0; i < 20; i++)
                {
                    try { File.Copy(exe, dest, true); break; }
                    catch { Thread.Sleep(250); }
                }
            }
            if (File.Exists(dest))
            {
                try { ShieldTrust.InstallCopy(Path.GetDirectoryName(exe)); } catch {}
                exe = dest;
            }
        }
        catch {}

        var logs = new StringBuilder();
        logs.AppendLine("INSTALL_AT=" + DateTime.UtcNow.ToString("o") + " user=" + Environment.UserName + " exe=" + exe);
        var xmlPath = Path.Combine(SharedDir, "guard-task.xml");

        try
        {
            // Attempt 1: Primary SYSTEM (S-1-5-18) scheduled task via locale-independent UTF-16 XML
            var sysXml = BuildTaskXml(exe, "S-1-5-18", false);
            File.WriteAllText(xmlPath, sysXml, new UnicodeEncoding(false, true));
            string out1;
            var rc1 = RunToolCapture("schtasks.exe", "/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F", 10000, out out1);
            logs.AppendLine("ATTEMPT1_CREATE_SYSTEM rc=" + rc1 + " out=" + SanitizePipe(out1));

            var ranTask = false;
            if (rc1 == 0)
            {
                string outRun1;
                var rcRun1 = RunToolCapture("schtasks.exe", "/Run /TN \"" + TaskName + "\"", 8000, out outRun1);
                logs.AppendLine("ATTEMPT1_RUN_SYSTEM rc=" + rcRun1 + " out=" + SanitizePipe(outRun1));
                ranTask = rcRun1 == 0;
            }
            else
            {
                // Attempt 2: Fallback to current elevated user SID with InteractiveToken
                string userSid = "";
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                    {
                        if (id != null && id.User != null) userSid = id.User.Value;
                    }
                }
                catch {}

                if (!string.IsNullOrEmpty(userSid))
                {
                    var usrXml = BuildTaskXml(exe, userSid, true);
                    File.WriteAllText(xmlPath, usrXml, new UnicodeEncoding(false, true));
                    string out2;
                    var rc2 = RunToolCapture("schtasks.exe", "/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F", 10000, out out2);
                    logs.AppendLine("ATTEMPT2_CREATE_USER(" + userSid + ") rc=" + rc2 + " out=" + SanitizePipe(out2));
                    if (rc2 == 0)
                    {
                        string outRun2;
                        var rcRun2 = RunToolCapture("schtasks.exe", "/Run /TN \"" + TaskName + "\"", 8000, out outRun2);
                        logs.AppendLine("ATTEMPT2_RUN_USER rc=" + rcRun2 + " out=" + SanitizePipe(outRun2));
                        ranTask = rcRun2 == 0;
                    }
                }
            }

            try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch {}

            var ready = ranTask && WaitForGuardReady(3000);
            logs.AppendLine("AFTER_SCHTASKS ready=" + ready);

            // Attempt 3: Container / disabled Task Scheduler fallback — direct detached elevated --guard
            if (!ready)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = "--guard",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                    };
                    using (var p = Process.Start(psi))
                    {
                        logs.AppendLine("ATTEMPT3_DIRECT_SPAWN pid=" + (p != null ? p.Id.ToString() : "null"));
                    }
                }
                catch (Exception ex)
                {
                    logs.AppendLine("ATTEMPT3_DIRECT_ERR=" + SanitizePipe(ex.Message));
                }
                ready = WaitForGuardReady(3000);
                logs.AppendLine("AFTER_DIRECT_SPAWN ready=" + ready);
            }

            try { File.WriteAllText(GuardInstallLogPath, logs.ToString(), Encoding.UTF8); } catch {}
            return ready ? 0 : 1;
        }
        catch (Exception ex)
        {
            logs.AppendLine("INSTALL_FATAL=" + SanitizePipe(ex.ToString()));
            try { File.WriteAllText(GuardInstallLogPath, logs.ToString(), Encoding.UTF8); } catch {}
            try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch {}
            return 1;
        }
    }

    public static int UninstallGuardTaskElevated()
    {
        if (!IsElevated()) return 1;
        // Ensure network is restored before removing Guard
        if (IsNetworkKilledFlag()) RestoreNetworkDirect();
        // Leave no IntelByte debug flags behind on all-users browser shortcuts
        try { ShortcutWiring.UnwireAll(ShortcutWiring.AllUsersRoot); } catch {}

        NetGuardClient.SendCommand("SHUTDOWN", 600);
        RunTool("schtasks.exe", "/End /TN \"" + TaskName + "\"", 5000);
        RunTool("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F", 8000);
        try { Thread.Sleep(800); if (Directory.Exists(GuardInstallDir)) Directory.Delete(GuardInstallDir, true); } catch {}
        return 0;
    }

    public static bool RestoreNetworkUser()
    {
        var resp = NetGuardClient.SendCommand("RESTORENET", 12000);
        if (resp != null && resp.StartsWith("OK", StringComparison.Ordinal)) return true;
        return TriggerElevatedSelf("--restore-net-elevated");
    }

    // -------------------------------------------------------------------------
    // Elevated Guard Service (`IntelByte.exe --guard`) + Kernel-File ETW Tracer
    // -------------------------------------------------------------------------

    private static volatile bool _guardRunning;
    private static readonly object _netOpLock = new object();

    public static int RunGuardService()
    {
        bool createdNew;
        var mutex = new Mutex(true, "Global\\IntelByte_Guard_v1", out createdNew);
        if (!createdNew) return 0;

        _guardRunning = true;
        EtwFileTracer tracer = null;
        try
        {
            tracer = new EtwFileTracer();
            tracer.Start();
        }
        catch { tracer = null; }
        try { AppWatchdog.Start(tracer); } catch {}
        try { BrowserMemoryWatch.Start(tracer); } catch {}
        try { ProcessAccessWatch.Start(); } catch {}
        try { PolicyWatch.Start(tracer); } catch {}

        try
        {
            while (_guardRunning)
            {
                NamedPipeServerStream server = null;
                var dispatched = false;
                try
                {
                    var ps = new PipeSecurity();
                    ps.AddAccessRule(new PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                        PipeAccessRights.FullControl, AccessControlType.Allow));
                    ps.AddAccessRule(new PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                        PipeAccessRights.FullControl, AccessControlType.Allow));
                    ps.AddAccessRule(new PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                        PipeAccessRights.ReadWrite, AccessControlType.Allow));

                    server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.InOut,
                        8,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        4096,
                        4096,
                        ps);

                    server.WaitForConnection();
                    var clientPipe = server;
                    dispatched = true;
                    ThreadPool.QueueUserWorkItem(delegate(object _)
                    {
                        try { HandleClient(clientPipe, tracer); }
                        catch {}
                        finally
                        {
                            try { clientPipe.Dispose(); } catch {}
                        }
                    });
                }
                catch
                {
                    Thread.Sleep(200);
                }
                finally
                {
                    if (!dispatched && server != null)
                    {
                        try { server.Dispose(); } catch {}
                    }
                }
            }
        }
        finally
        {
            if (tracer != null)
            {
                try { tracer.Stop(); } catch {}
            }
            GC.KeepAlive(mutex);
        }
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle Pipe, out uint ClientProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr TokenHandle, int TokenInformationClass, out uint TokenInformation,
        uint TokenInformationLength, out uint ReturnLength);

    internal static bool IsPidElevated(int pid)
    {
        if (pid <= 4) return false;
        var hProc = OpenProcess(ProcessQueryLimitedInfo, false, pid);
        if (hProc == IntPtr.Zero) return false;
        var hTok = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(hProc, 0x0008 /* TOKEN_QUERY */, out hTok) || hTok == IntPtr.Zero)
                return false;
            uint elev = 0;
            uint retLen = 0;
            if (!GetTokenInformation(hTok, 20 /* TokenElevation */, out elev, 4, out retLen))
                return false;
            return elev != 0;
        }
        catch { return false; }
        finally
        {
            if (hTok != IntPtr.Zero) try { CloseHandle(hTok); } catch {}
            try { CloseHandle(hProc); } catch {}
        }
    }

    private static bool AuthorizePipeCaller(SafePipeHandle pipeHandle, bool strictSelfOnly, out int callerPid)
    {
        callerPid = 0;
        try
        {
            uint rawPid;
            if (!GetNamedPipeClientProcessId(pipeHandle, out rawPid) || rawPid <= 4)
                return false;
            callerPid = (int)rawPid;
            var callerInfo = DescribePid(callerPid, "pipe");
            var selfExe = Assembly.GetExecutingAssembly().Location ?? "";
            if (callerInfo != null && !string.IsNullOrEmpty(callerInfo.Path) && !string.IsNullOrEmpty(selfExe))
            {
                if (IsSameBinaryAsSelf(callerInfo.Path) && !HasSideloadedModules(callerPid, callerInfo.Path))
                    return true;
            }
            if (strictSelfOnly)
                return false;

            if (!IsPidElevated(callerPid))
                return false;

            if (callerInfo != null && !string.IsNullOrEmpty(callerInfo.Path))
            {
                var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
                if (callerInfo.Path.Replace('/', '\\').StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static void HandleClient(NamedPipeServerStream pipe, EtwFileTracer tracer)
    {
        try
        {
            using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true))
            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
            {
                var line = reader.ReadLine();
                if (string.IsNullOrEmpty(line)) return;
                var parts = line.Split(new[] { '|' }, 2);
                var cmd = parts[0].Trim().ToUpperInvariant();
                var arg = parts.Length > 1 ? parts[1] : "";

                if (cmd == "PING")
                {
                    writer.WriteLine("PONG");
                    return;
                }
                if (cmd == "STATUS")
                {
                    if (tracer != null && tracer.IsActive)
                    {
                        tracer.Flush();
                        Thread.Sleep(25);
                    }
                    var killed = IsNetworkKilledFlag() ? "1" : "0";
                    var etw = (tracer != null && tracer.IsActive) ? "1" : "0";
                    var evCount = tracer != null ? tracer.EventsSeen : 0;
                    var errCode = tracer != null ? tracer.LastError : 0;
                    var vault = (tracer != null && tracer.VaultGuardEnabled) ? "1" : "0";
                    writer.WriteLine("OK|killed=" + killed + "|etw=" + etw + "|etwEvents=" + evCount + "|etwErr=" + errCode + "|user=" + SanitizePipe(Environment.UserName) + "|vault=" + vault + "|audit=" + ProcessAccessWatch.EventsSeen);
                    return;
                }

                int callerPid;
                var strictSelf = (cmd == "SHUTDOWN");
                if (!AuthorizePipeCaller(pipe.SafePipeHandle, strictSelf, out callerPid))
                {
                    writer.WriteLine("ERR|DENIED");
                    return;
                }

                if (cmd == "AUTHCHECK")
                {
                    writer.WriteLine("OK|AUTH");
                    return;
                }

                if (cmd == "WHO")
                {
                    var wparts = arg.Split('|');
                    var targetPath = wparts[0];
                    var excludePid = 0;
                    if (wparts.Length > 1) int.TryParse(wparts[1], out excludePid);
                    var writersOnly = wparts.Length > 2 && wparts[2] == "w";

                    ProcessHitInfo hit = null;
                    if (tracer != null)
                    {
                        if (tracer.IsActive)
                        {
                            tracer.Flush();
                            Thread.Sleep(15);
                        }
                        for (var attempt = 0; attempt < 16; attempt++)
                        {
                            hit = tracer.FindRecentOpener(targetPath, 5000, excludePid, writersOnly);
                            if (hit != null) break;
                            Thread.Sleep(10);
                        }
                        if (hit == null && tracer.IsActive)
                        {
                            tracer.Flush();
                            Thread.Sleep(25);
                            hit = tracer.FindRecentOpener(targetPath, 5000, excludePid, writersOnly);
                        }
                    }
                    if (hit != null)
                    {
                        writer.WriteLine("PID|" + hit.Pid + "|" + (hit.IsAllowlisted ? "1" : "0") + "|" +
                            SanitizePipe(hit.Name) + "|" + SanitizePipe(hit.Path));
                    }
                    else
                    {
                        writer.WriteLine("NONE");
                    }
                }
                else if (cmd == "ARMVAULT")
                {
                    var vp = arg.Split(new[] { '|' }, 4);
                    var en = vp.Length > 0 && vp[0] == "1";
                    var ks = vp.Length > 1 && vp[1] == "1";
                    var susp = vp.Length <= 2 || vp[2] != "0";
                    var excl = vp.Length > 3 ? vp[3] : "";
                    if (tracer != null) tracer.ConfigureVaultGuard(en, ks, susp, excl, callerPid);
                    writer.WriteLine("OK|VAULT=" + (en ? "1" : "0"));
                }
                else if (cmd == "POLLVAULT")
                {
                    var ev = tracer != null ? tracer.DequeueVaultAlert() : null;
                    if (ev == null)
                    {
                        writer.WriteLine("NONE");
                    }
                    else
                    {
                        writer.WriteLine("ALERT|" + SanitizePipe(ev.Label) + "|" + SanitizePipe(ev.Path) + "|" +
                            ev.Pid + "|" + SanitizePipe(ev.Name) + "|" + SanitizePipe(ev.ExePath) + "|" +
                            (ev.NetworkCut ? "1" : "0") + "|" + (ev.Suspended ? "1" : "0") + "|" + (ev.Quiet ? "1" : "0"));
                    }
                }
                else if (cmd == "KILLNET")
                {
                    bool ok;
                    lock (_netOpLock) { ok = KillNetworkDirect(); }
                    writer.WriteLine(ok ? "OK|KILLED" : "ERR|NOT_ELEVATED");
                }
                else if (cmd == "RESTORENET")
                {
                    bool ok;
                    lock (_netOpLock) { ok = RestoreNetworkDirect(); }
                    writer.WriteLine(ok ? "OK|RESTORED" : "ERR|NOT_ELEVATED");
                }
                else if (cmd == "SUSPEND")
                {
                    int pid;
                    var exPid = tracer != null ? tracer.TrustedControllerPid : 0;
                    int cnt;
                    if (int.TryParse(arg, out pid) && (cnt = SuspendProcessTreeDirect(pid, exPid)) > 0)
                        writer.WriteLine("OK|SUSPENDED|" + cnt);
                    else
                        writer.WriteLine("ERR|SUSPEND_FAILED");
                }
                else if (cmd == "KILLPROC")
                {
                    int pid;
                    var exPid = tracer != null ? tracer.TrustedControllerPid : 0;
                    int cnt;
                    if (int.TryParse(arg, out pid) && (cnt = KillProcessTreeDirect(pid, exPid)) > 0)
                        writer.WriteLine("OK|KILLED|" + cnt);
                    else
                        writer.WriteLine("ERR|KILL_FAILED");
                }
                else if (cmd == "BYE")
                {
                    // The tray app is quitting on purpose: don't treat its exit as tamper.
                    AppWatchdog.ByeReceived = true;
                    writer.WriteLine("OK|BYE");
                }
                else if (cmd == "UPGRADE")
                {
                    // Verified IntelByte Setup / auto-updater is replacing the app: enter upgrade grace
                    // so AppWatchdog neither fires Tamper Protection nor relaunches during file swap.
                    int secs;
                    if (!int.TryParse((arg ?? "").Trim(), out secs)) secs = 120;
                    AppWatchdog.NoteUpgrade(secs);
                    writer.WriteLine("OK|UPGRADE");
                }
                else if (cmd == "WIRELNK")
                {
                    // arg = "<all-users .lnk path>|<new arguments>" — validated in ShortcutWiring.Wire
                    var wp = (arg ?? "").Split(new[] { '|' }, 2);
                    var newArgs = wp.Length > 1 ? wp[1] : "";
                    if (newArgs.IndexOf('\r') >= 0 || newArgs.IndexOf('\n') >= 0)
                        writer.WriteLine("ERR|bad args");
                    else
                        writer.WriteLine(ShortcutWiring.Wire(wp[0], newArgs, ShortcutWiring.AllUsersRoot));
                }
                else if (cmd == "DELTASK")
                {
                    var tn = (arg ?? "").Trim();
                    var safe = !string.IsNullOrEmpty(tn) &&
                               tn.IndexOf("..", StringComparison.Ordinal) < 0 &&
                               tn.IndexOf('"') < 0 && tn.IndexOf('\r') < 0 && tn.IndexOf('\n') < 0 &&
                               !string.Equals(tn.TrimStart('\\'), TaskName, StringComparison.OrdinalIgnoreCase) &&
                               // Only user-created persistence: never Windows/Defender tasks or SYSTEM tasks
                               !tn.TrimStart('\\').StartsWith("Microsoft\\", StringComparison.OrdinalIgnoreCase) &&
                               !TaskRunsAsSystem(tn);
                    if (safe && RunTool("schtasks.exe", "/Delete /TN \"" + tn + "\" /F", 8000) == 0)
                        writer.WriteLine("OK|DELETED");
                    else
                        writer.WriteLine("ERR|DELTASK_FAILED");
                }
                else if (cmd == "SHUTDOWN")
                {
                    writer.WriteLine("OK|BYE");
                    _guardRunning = false;
                    try { using (var wake = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut)) { wake.Connect(200); } } catch {}
                }
                else
                {
                    writer.WriteLine("ERR|UNKNOWN");
                }
            }
        }
        catch {}
    }

    private static bool TaskRunsAsSystem(string taskName)
    {
        try
        {
            string xml;
            if (RunToolCapture("schtasks.exe", "/Query /TN \"" + taskName + "\" /XML", 8000, out xml) != 0) return true; // unknown = refuse
            return xml.IndexOf("<UserId>S-1-5-18</UserId>", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   xml.IndexOf("<UserId>SYSTEM</UserId>", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   xml.IndexOf("<UserId>NT AUTHORITY\\SYSTEM</UserId>", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   xml.IndexOf("<GroupId>S-1-5-32-544</GroupId>", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return true; }
    }

    // A genuine IntelByte.exe loads nothing from its own folder (all resources are embedded).
    // A DLL from that folder means sideloading (e.g. a planted mscoree.dll) — code that
    // isn't ours running inside our signed-equivalent binary.
    private static bool HasSideloadedModules(int pid, string exePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(dir)) return false;
            using (var p = Process.GetProcessById(pid))
            {
                foreach (ProcessModule m in p.Modules)
                {
                    var f = m.FileName ?? "";
                    if (string.Equals(f, exePath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(Path.GetDirectoryName(f), dir, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }
        catch { return true; } // can't verify = don't trust
    }

    private static string SanitizePipe(string s)
    {
        return (s ?? "").Replace('|', ' ').Replace('\r', ' ').Replace('\n', ' ');
    }
}

internal static class NetGuardClient
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WaitNamedPipe(string lpNamedPipeName, int nTimeOut);

    private static bool IsPipeAvailable(int waitMs)
    {
        try
        {
            if (WaitNamedPipe("\\\\.\\pipe\\" + NetGuard.PipeName, waitMs)) return true;
            // ERROR_FILE_NOT_FOUND (2) means the Guard pipe server is not running
            return Marshal.GetLastWin32Error() != 2;
        }
        catch { return false; }
    }

    public static string SendCommand(string command, int timeoutMs)
    {
        try
        {
            if (!IsPipeAvailable(Math.Max(1, Math.Min(timeoutMs, 500)))) return null;
            using (var client = new NamedPipeClientStream(".", NetGuard.PipeName, PipeDirection.InOut))
            {
                client.Connect(Math.Min(timeoutMs, 1500));
                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                using (var reader = new StreamReader(client, Encoding.UTF8, false, 1024, true))
                {
                    writer.WriteLine(command);
                    return reader.ReadLine();
                }
            }
        }
        catch { return null; }
    }

    public static bool IsGuardRunning()
    {
        return SendCommand("PING", 350) == "PONG";
    }

    // Running AND accepts us (same build). An outdated guard copy rejects a newer app.
    public static bool IsGuardUsable()
    {
        var r = SendCommand("AUTHCHECK", 1500);
        return r != null && r.StartsWith("OK|", StringComparison.Ordinal);
    }

    public static ProcessHitInfo QueryOpener(string filePath)
    {
        return QueryOpener(filePath, false);
    }

    public static ProcessHitInfo QueryOpener(string filePath, bool writersOnly)
    {
        if (string.IsNullOrEmpty(filePath)) return null;
        var resp = SendCommand("WHO|" + filePath + "|" + Process.GetCurrentProcess().Id + (writersOnly ? "|w" : ""), 1000);
        if (string.IsNullOrEmpty(resp) || !resp.StartsWith("PID|", StringComparison.Ordinal)) return null;
        var parts = resp.Split('|');
        if (parts.Length < 5) return null;
        int pid;
        if (!int.TryParse(parts[1], out pid) || pid <= 0) return null;
        return new ProcessHitInfo
        {
            Pid = pid,
            IsAllowlisted = parts[2] == "1",
            Name = parts[3],
            Path = parts[4],
            Source = "etw",
        };
    }

    public static void SayBye()
    {
        try { SendCommand("BYE", 800); } catch {}
    }

    public static bool KillNetwork()
    {
        var resp = SendCommand("KILLNET", 8000);
        if (resp != null && resp.StartsWith("OK|", StringComparison.Ordinal)) return true;
        if (NetGuard.IsElevated()) return NetGuard.KillNetworkDirect();
        return false;
    }

    public static bool RestoreNetwork()
    {
        return NetGuard.RestoreNetworkUser();
    }

    public static bool SuspendProcess(int pid)
    {
        var resp = SendCommand("SUSPEND|" + pid, 1500);
        if (resp != null && resp.StartsWith("OK|", StringComparison.Ordinal)) return true;
        return NetGuard.SuspendProcessDirect(pid);
    }

    public static bool KillProcess(int pid)
    {
        var resp = SendCommand("KILLPROC|" + pid, 1500);
        if (resp != null && resp.StartsWith("OK|", StringComparison.Ordinal)) return true;
        return NetGuard.KillProcessDirect(pid);
    }

    public static bool DeleteScheduledTask(string taskName)
    {
        if (string.IsNullOrEmpty(taskName)) return false;
        var resp = SendCommand("DELTASK|" + taskName, 8000);
        if (resp != null && resp.StartsWith("OK|", StringComparison.Ordinal)) return true;
        return false;
    }

    public static bool ConfigureVaultGuard(bool enabled, bool killSwitch, bool suspend)
    {
        return ConfigureVaultGuard(enabled, killSwitch, suspend, "");
    }

    public static bool ConfigureVaultGuard(bool enabled, bool killSwitch, bool suspend, string excludedPathsJoined)
    {
        var cmd = "ARMVAULT|" + (enabled ? "1" : "0") + "|" + (killSwitch ? "1" : "0") + "|" + (suspend ? "1" : "0") + "|" + (excludedPathsJoined ?? "");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var resp = SendCommand(cmd, 1500);
            if (resp != null && resp.StartsWith("OK|", StringComparison.Ordinal)) return true;
            Thread.Sleep(80);
        }
        return false;
    }

    public static TrapEventArgs PollVaultAlert()
    {
        var resp = SendCommand("POLLVAULT", 350);
        if (string.IsNullOrEmpty(resp) || !resp.StartsWith("ALERT|", StringComparison.Ordinal)) return null;
        var p = resp.Split(new[] { '|' }, 9);
        if (p.Length < 8) return null;
        int pid;
        int.TryParse(p[3], out pid);
        var netCut = p[6] == "1";
        var susp = p[7] == "1";
        return new TrapEventArgs
        {
            TrapLabel = p[1],
            TrapPath = p[2],
            ProcessInfo = new ProcessHitInfo
            {
                Pid = pid,
                Name = p[4],
                Path = p[5],
                IsAllowlisted = false,
                Source = "etw-vault",
            },
            NetworkCut = netCut,
            ProcessSuspended = susp,
            IsTest = false,
            Quiet = p.Length > 8 && p[8] == "1",
            Timestamp = DateTime.Now,
            Reason = GuardAlertReason(p[1]),
        };
    }

    // The guard sends several kinds of alert down the same channel; describe each one
    // for what it is (they all used to say "browser credential vault").
    private static string GuardAlertReason(string label)
    {
        label = label ?? "";
        if (label == "Tamper Protection")
            return "Another program tried to shut IntelByte down. Protection was restarted.";
        if (label == "Code Injection Blocked")
            return "An untrusted program tried to inject code into another program. It was frozen.";
        if (label == "Browser Memory Read Blocked")
            return "An untrusted program tried to read a browser's memory, where passwords and cookies sit decrypted.";
        if (label == "Browser Remote-Control Blocked")
            return "A browser was started with remote-control switches that let another program take its cookies and logins.";
        if (label == "Browser Hijack Blocked")
            return "A program started a browser in a way used to inject code into it. The browser was closed and the program frozen.";
        if (label == "Data Exfiltration Blocked")
            return "An untrusted program tried to contact a service stealers use to send stolen data. It was frozen before sending anything.";
        if (label == "ClickFix Command Blocked")
            return "A command pasted into Windows Run (the fake \"verify you are human\" trick) was stopped before it could download anything.";
        if (label == "Planted File Blocked")
            return "A program dropped a file into another app's folder so it would run inside that app. The file was moved to quarantine.";
        if (label == "Browser Policy Tampering")
            return "A browser policy that switches off cookie protection or force-installs an extension was set. It was removed.";
        if (label.StartsWith("Persistence Shield", StringComparison.Ordinal))
            return "Removed an untrusted program registered to start at logon through a hidden autostart point.";
        if (label == "Profile Sweep Blocked")
            return "A program walked through many browser and wallet folders in seconds, the way stealers look for loot. It was frozen.";
        if (label == "Raw Disk Access Blocked")
            return "An untrusted program with admin rights opened the disk directly, bypassing file protection. It was frozen.";
        if (label == "Foreign DLL Blocked")
            return "A protected app loaded an unsigned module from a temporary folder (code injection). The app was closed and the module quarantined.";
        if (label == "DevTools Session Hijack")
            return "An untrusted program connected to a browser's debugging port to pull cookies and logins.";
        if (label.IndexOf("Wallet", StringComparison.OrdinalIgnoreCase) >= 0)
            return "An untrusted program tried to open a crypto wallet's files.";
        if (label.IndexOf("Telegram", StringComparison.OrdinalIgnoreCase) >= 0 ||
            label.IndexOf("Discord", StringComparison.OrdinalIgnoreCase) >= 0 ||
            label.IndexOf("Steam", StringComparison.OrdinalIgnoreCase) >= 0)
            return "An untrusted program tried to copy your login session.";
        return "An untrusted program tried to open your saved passwords, cookies or keys.";
    }
}

// -----------------------------------------------------------------------------
// Lightweight Real-Time ETW Microsoft-Windows-Kernel-File Create Tracer
// + Passive Real Browser Vault Guard (protects Chrome/Edge/Brave/Opera/Vivaldi/Firefox)
// -----------------------------------------------------------------------------
internal sealed class VaultAlertItem
{
    public string Label;
    public string Path;
    public int Pid;
    public string Name;
    public string ExePath;
    public bool NetworkCut;
    public bool Suspended;
    // decided by the guard when queued: a verified simulator run was in progress
    public bool Quiet = QuietTest.IsActive();
    public DateTime QueuedUtc = DateTime.UtcNow;
}

internal sealed class EtwFileTracer
{
    private const string SessionName = "IntelByteFileGuard";
    private static readonly Guid KernelFileProvider = new Guid("EDD08927-9CC4-4E65-B970-C2560FB5C289");
    private static readonly Guid KernelProcessProvider = new Guid("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716");
    private const ulong KeywordCreate = 0x80; // KERNEL_FILE_KEYWORD_CREATE
    private const ulong KeywordProcess = 0x10 | 0x20 | 0x40; // WINEVENT_KEYWORD_PROCESS | _THREAD | _IMAGE
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventControlCodeEnableProvider = 1;
    private const uint EventTraceControlFlush = 3;

    private static readonly string[] WatchEndings =
    {
        "\\seed.seco",
        "\\passphrase.json",
        "\\000005.ldb",
        "\\login data",
        "\\login data for account",
        "\\ya passman data",          // Yandex Browser passwords
        "\\ya credit cards",
        "\\wallet.dat",               // Bitcoin Core (and forks)
        "\\ledger live\\app.json",   // Ledger Live account cache
        "\\local state",
        "\\web data",
        "\\cookies",
        "\\cookies.sqlite",
        "\\logins.json",
        "\\key4.db",
        "\\default_wallet",
        "\\default.wallet",
        "\\recentservers.xml",
        "\\~ib_vault_doc_01.docx",
        "\\~ib_vault_sheet_02.xlsx",
        "\\~ib_vault_img_03.jpg",
        "\\~ib_keepass_backup.kdbx",
        "\\key_datas",
        "\\d877f783d5d3ef8c",
        "\\loginusers.vdf",
        "\\signal\\config.json",
        "\\launcher_accounts.json",
        "\\gameusersettings.ini",
        "\\battle.net.config",
        ".ovpn",
    };

    private static readonly string[] Web3ExtensionIds =
    {
        "\\local extension settings\\nkbihfbeogaeaoehlefnkodbefgpgknn\\", // MetaMask
        "\\local extension settings\\bfnaelmomeimhlpmgjnjophhpkkoljpa\\", // Phantom
        "\\local extension settings\\hnfanknocfeofbddgcijnmhnfnkdnaad\\", // Coinbase Wallet
        "\\local extension settings\\ibnejdfjmmkpcnlpebklmnkoeoihofec\\", // TronLink
        "\\local extension settings\\acmacodkjbdgmoleebolmdjonilkdbch\\", // Rabby Wallet
        "\\local extension settings\\dmkamcknogkgcdfhhbddcghachkejeap\\", // Keplr
        "\\local extension settings\\fnjhmkhhmkbjkkabndcnnogagogbneec\\", // Ronin Wallet
        "\\local extension settings\\egjidjbpglichdcondbcbdnbeeppgdph\\", // Trust Wallet
        "\\local extension settings\\fhbohimaelbohpjbbldcngcnapndodjp\\", // Binance Chain Wallet
        "\\local extension settings\\mcohilncbfahbmgdjkbpemcciiolgcge\\", // OKX Wallet
        "\\local extension settings\\ejbalbakoplchlghecdalmeeeajnimhm\\", // MetaMask (Edge store)
        "\\local extension settings\\aholpfdialjgjfhomihkjbmgjidlcdno\\", // Exodus Web3
        "\\local extension settings\\bhhhlbepdkbapadjdnnojkbgioiodbic\\", // Solflare
        "\\local extension settings\\aeachknmefphepccionboohckonoeemg\\", // Coin98
        "\\local extension settings\\jiidiaalihmmhddjgbnbgdfflelocpak\\", // Bitget Wallet
        "\\local extension settings\\aflkmfhebedbjioipglgcbcmnbpgliof\\", // Backpack
        "\\local extension settings\\ffnbelfdoeiohenkjibnmadjiehjhajb\\", // Yoroi
        "\\local extension settings\\lpfcbjknijpeeillifnkikgncikgfhdo\\", // Nami
        "\\local extension settings\\idnnbdplmphpflfnlkomgpfbpcgelopg\\", // Xverse
        "\\local extension settings\\ppbibelpcjmhbdihakflkdcoccbgbkpo\\", // UniSat
        "\\local extension settings\\opcgpfmipidbgpenhmajoajpbobppdil\\", // Sui Wallet
        "\\local extension settings\\ejjladinnckdgjemekebdpeokbikhfci\\", // Petra
        "\\local extension settings\\dlcobpjiigpikoobohmabehhmhfoodbb\\", // Argent X
        "\\local extension settings\\jnlgamecbpmbajjfhmmmlhejkemejdma\\", // Braavos
        "\\local extension settings\\fcfcfllfndlomdhbehjjcoimbgofdncg\\", // Leap
        "\\local extension settings\\ookjlbkiijinhpmnjffcofjonbfbgaoc\\", // Temple
    };

    // Same wallets, IndexedDB copy ("IndexedDB\chrome-extension_<id>_0.indexeddb.leveldb\").
    private static readonly string[] Web3IndexedDbIds = BuildIndexedDbIds();
    private static string[] BuildIndexedDbIds()
    {
        const string pre = "\\local extension settings\\";
        var list = new List<string>();
        foreach (var e in Web3ExtensionIds)
            list.Add("\\indexeddb\\chrome-extension_" + e.Substring(pre.Length).TrimEnd('\\') + "_");
        return list.ToArray();
    }

    // Chromium-family user-data roots -> vault kind (one table for passwords DBs and wallet extensions)
    private static readonly string[][] ChromiumRoots =
    {
        new[] { "\\google\\chrome\\user data\\", "chrome", "Chrome" },
        new[] { "\\microsoft\\edge\\user data\\", "edge", "Edge" },
        new[] { "\\bravesoftware\\brave-browser\\user data\\", "brave", "Brave" },
        new[] { "\\opera software\\", "opera", "Opera" },
        new[] { "\\vivaldi\\user data\\", "vivaldi", "Vivaldi" },
        new[] { "\\yandex\\yandexbrowser\\user data\\", "yandex", "Yandex" },
        new[] { "\\chromium\\user data\\", "chromium", "Chromium" },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public uint KernelTime;
        public uint UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint BufferContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TIME_ZONE_RAW
    {
        public uint u0; public uint u1; public uint u2; public uint u3; public uint u4;
        public uint u5; public uint u6; public uint u7; public uint u8; public uint u9;
        public uint u10; public uint u11; public uint u12; public uint u13; public uint u14;
        public uint u15; public uint u16; public uint u17; public uint u18; public uint u19;
        public uint u20; public uint u21; public uint u22; public uint u23; public uint u24;
        public uint u25; public uint u26; public uint u27; public uint u28; public uint u29;
        public uint u30; public uint u31; public uint u32; public uint u33; public uint u34;
        public uint u35; public uint u36; public uint u37; public uint u38; public uint u39;
        public uint u40; public uint u41; public uint u42;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_RAW TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    private delegate void EventRecordCallback(ref EVENT_RECORD record);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILE
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public EventRecordCallback EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle, ref Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILE logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    private sealed class RecentOpen
    {
        public long Tick;
        public int Pid;
        public string PathLow;
        public bool IsWrite; // CreateDisposition was create/overwrite/supersede (not plain FILE_OPEN)
    }

    private readonly object _lock = new object();
    private readonly object _flushLock = new object();
    private readonly object _vaultLock = new object();
    private readonly List<RecentOpen> _ring = new List<RecentOpen>();
    private readonly Queue<VaultAlertItem> _vaultAlerts = new Queue<VaultAlertItem>();
    private readonly Dictionary<int, int> _vaultCooldownTicks = new Dictionary<int, int>();
    private readonly Dictionary<string, int> _alertDedupTicks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _vaultExcludedTails = new List<string>();
    private readonly List<string> _vaultExcludedDirs = new List<string>();
    private ulong _sessionHandle;
    private ulong _traceHandle;
    private IntPtr _flushProps;
    private Thread _thread;
    private Thread _flushThread;
    private EventRecordCallback _cbKeepAlive;
    private readonly byte[] _scratch = new byte[4096];
    public volatile bool IsActive;
    public volatile bool VaultGuardEnabled;
    private volatile bool _vaultKillSwitch;
    private volatile bool _vaultSuspend = true;
    private volatile int _trustedControllerPid;
    public int TrustedControllerPid { get { return _trustedControllerPid; } }
    private long _vaultArmedFileTimeUtc;
    public uint LastError;
    public int EventsSeen;

    private static string NormalizeToTail(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return "";
        var t = fullPath.Trim().Replace('/', '\\').ToLowerInvariant();
        if (t.Length > 2 && t[1] == ':') t = t.Substring(2);
        return t;
    }

    private static bool IsSharedUserFolderTail(string dirTail)
    {
        if (string.IsNullOrEmpty(dirTail)) return true;
        // Never exclude whole shared user folders (Documents/Desktop/Pictures hold ransomware canaries
        // and the KeePass decoy; only the exact decoy file path is excluded there).
        return dirTail.EndsWith("\\documents\\", StringComparison.Ordinal) ||
               dirTail.EndsWith("\\my documents\\", StringComparison.Ordinal) ||
               dirTail.EndsWith("\\desktop\\", StringComparison.Ordinal) ||
               dirTail.EndsWith("\\pictures\\", StringComparison.Ordinal) ||
               dirTail.EndsWith("\\my pictures\\", StringComparison.Ordinal);
    }

    private static void AddExcludedDecoyLocked(List<string> tails, List<string> dirs, string rawPath)
    {
        var tail = NormalizeToTail(rawPath);
        if (tail.Length == 0) return;
        if (!tails.Contains(tail)) tails.Add(tail);
        var lastSlash = tail.LastIndexOf('\\');
        if (lastSlash <= 0) return;
        var dirTail = tail.Substring(0, lastSlash + 1);
        if (IsSharedUserFolderTail(dirTail)) return;
        // Require a nested decoy folder (e.g. \users\<u\>\appdata\... or \users\<u\>\openvpn\config\)
        var slashes = 0;
        for (var i = 0; i < dirTail.Length; i++) if (dirTail[i] == '\\') slashes++;
        if (slashes >= 4 && !dirs.Contains(dirTail))
            dirs.Add(dirTail);
    }

    public void ConfigureVaultGuard(bool enabled, bool killSwitch, bool suspend)
    {
        ConfigureVaultGuard(enabled, killSwitch, suspend, "", 0);
    }

    public void ConfigureVaultGuard(bool enabled, bool killSwitch, bool suspend, string excludedPathsJoined, int controllerPid)
    {
        var controllerChanged = false;
        if (controllerPid > 4)
        {
            controllerChanged = controllerPid != _trustedControllerPid;
            AppWatchdog.OnNewController(controllerPid);
            _trustedControllerPid = controllerPid;
            var ci = NetGuard.DescribePid(controllerPid, "controller");
            if (ci != null && !string.IsNullOrEmpty(ci.Path)) NetGuard.RegisteredAppExe = ci.Path;
        }
        _vaultKillSwitch = killSwitch;
        _vaultSuspend = suspend;

        lock (_vaultLock)
        {
            if (controllerChanged && _vaultAlerts.Count > 0)
            {
                // Drop queued alerts older than 60s when a fresh tray app reconnects (prevents
                // replaying hours-old alerts after closing & reopening IntelByte later).
                var cutoff = DateTime.UtcNow.AddSeconds(-60);
                var keep = new Queue<VaultAlertItem>();
                while (_vaultAlerts.Count > 0)
                {
                    var item = _vaultAlerts.Dequeue();
                    if (item.QueuedUtc >= cutoff) keep.Enqueue(item);
                    else NetGuard.GuardNote("ALERT-DROPPED-STALE-RECONNECT age=" + (int)(DateTime.UtcNow - item.QueuedUtc).TotalSeconds + "s " + item.Label + " pid=" + item.Pid + " " + item.Name);
                }
                while (keep.Count > 0) _vaultAlerts.Enqueue(keep.Dequeue());
            }
            if (!enabled)
            {
                _vaultExcludedTails.Clear();
                _vaultExcludedDirs.Clear();
            }
            else if (!string.IsNullOrEmpty(excludedPathsJoined))
            {
                _vaultExcludedTails.Clear();
                _vaultExcludedDirs.Clear();
                foreach (var raw in excludedPathsJoined.Split(';'))
                    AddExcludedDecoyLocked(_vaultExcludedTails, _vaultExcludedDirs, raw);
            }
        }

        if (enabled && !VaultGuardEnabled)
        {
            var armedAt = DateTime.UtcNow.ToFileTimeUtc();
            VaultGuardEnabled = false;
            if (IsActive)
            {
                Flush();
                Thread.Sleep(100);
            }
            Interlocked.Exchange(ref _vaultArmedFileTimeUtc, armedAt);
            VaultGuardEnabled = true;
        }
        else
        {
            VaultGuardEnabled = enabled;
        }
        SaveVaultConfig();
    }

    private bool IsExcludedDecoyPath(string pathLow)
    {
        lock (_vaultLock)
        {
            for (var i = 0; i < _vaultExcludedTails.Count; i++)
            {
                if (pathLow.EndsWith(_vaultExcludedTails[i], StringComparison.Ordinal))
                    return true;
            }
            for (var i = 0; i < _vaultExcludedDirs.Count; i++)
            {
                if (pathLow.IndexOf(_vaultExcludedDirs[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }
    }

    public void EnqueueAlert(string label, string path, int pid, string name, string exePath, bool netCut, bool suspended)
    {
        var nowTick = Environment.TickCount;
        var dedupKey = (label ?? "") + "|" + pid + (pid <= 0 ? ("|" + (path ?? "")) : "");
        lock (_vaultLock)
        {
            int prevTick;
            if (_alertDedupTicks.TryGetValue(dedupKey, out prevTick) && unchecked(nowTick - prevTick) < 30000)
                return;
            if (_alertDedupTicks.Count > 128) _alertDedupTicks.Clear();
            _alertDedupTicks[dedupKey] = nowTick;

            _vaultAlerts.Enqueue(new VaultAlertItem
            {
                Label = label, Path = path, Pid = pid, Name = name, ExePath = exePath,
                NetworkCut = netCut, Suspended = suspended, QueuedUtc = DateTime.UtcNow,
            });
            if (_vaultAlerts.Count > 16) _vaultAlerts.Dequeue();
        }
    }

    public VaultAlertItem DequeueVaultAlert()
    {
        lock (_vaultLock)
        {
            var nowUtc = DateTime.UtcNow;
            while (_vaultAlerts.Count > 0)
            {
                var item = _vaultAlerts.Dequeue();
                var ageSec = (nowUtc - item.QueuedUtc).TotalSeconds;
                if (ageSec > 180.0)
                {
                    NetGuard.GuardNote("ALERT-DROPPED-STALE age=" + (int)ageSec + "s " + item.Label + " pid=" + item.Pid + " " + item.Name);
                    continue;
                }
                return item;
            }
            return null;
        }
    }

    private void LoadVaultConfig()
    {
        try
        {
            var p = NetGuard.VaultGuardIniPath;
            if (!File.Exists(p)) return;
            lock (_vaultLock) { _vaultExcludedTails.Clear(); _vaultExcludedDirs.Clear(); }
            foreach (var raw in File.ReadAllLines(p, Encoding.UTF8))
            {
                var idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                var k = raw.Substring(0, idx).Trim();
                var v = raw.Substring(idx + 1).Trim();
                if (k == "enabled") VaultGuardEnabled = v == "1";
                else if (k == "killSwitch") _vaultKillSwitch = v == "1";
                else if (k == "suspend") _vaultSuspend = v != "0";
                else if (k == "EXCLUDE")
                {
                    lock (_vaultLock)
                    {
                        AddExcludedDecoyLocked(_vaultExcludedTails, _vaultExcludedDirs, v);
                    }
                }
            }
        }
        catch {}
    }

    private void SaveVaultConfig()
    {
        try
        {
            var dir = Path.GetDirectoryName(NetGuard.VaultGuardIniPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.AppendLine("enabled=" + (VaultGuardEnabled ? "1" : "0"));
            sb.AppendLine("killSwitch=" + (_vaultKillSwitch ? "1" : "0"));
            sb.AppendLine("suspend=" + (_vaultSuspend ? "1" : "0"));
            lock (_vaultLock)
            {
                for (var i = 0; i < _vaultExcludedTails.Count; i++)
                    sb.AppendLine("EXCLUDE=" + _vaultExcludedTails[i]);
            }
            File.WriteAllText(NetGuard.VaultGuardIniPath, sb.ToString(), Encoding.UTF8);
        }
        catch {}
    }

    private static IntPtr AllocProperties(out uint totalSize)
    {
        var propsSize = Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
        var nameBytes = (SessionName.Length + 2) * 2;
        totalSize = (uint)(propsSize + nameBytes + 64);
        var ptr = Marshal.AllocHGlobal((int)totalSize);
        for (var i = 0; i < totalSize; i++) Marshal.WriteByte(ptr, i, 0);

        var props = new EVENT_TRACE_PROPERTIES();
        props.Wnode.BufferSize = totalSize;
        props.Wnode.Flags = WnodeFlagTracedGuid;
        props.Wnode.ClientContext = 2; // SystemTime UTC FILETIME
        props.LogFileMode = EventTraceRealTimeMode;
        props.FlushTimer = 1;
        // KB per buffer / buffer count. Process-start bursts (a browser starting = dozens of
        // processes x ~100 DLL loads) used to overflow a 64 KB session and real-time events were
        // DROPPED, vault opens included. 64 KB x up to 128 buffers absorbs the bursts.
        props.BufferSize = 64;
        props.MinimumBuffers = 16;
        props.MaximumBuffers = 128;
        props.LoggerNameOffset = (uint)propsSize;
        Marshal.StructureToPtr(props, ptr, false);
        return ptr;
    }

    public void Start()
    {
        StopExistingSession();
        LoadVaultConfig();
        Interlocked.Exchange(ref _vaultArmedFileTimeUtc, DateTime.UtcNow.ToFileTimeUtc());
        LastError = 0;
        EventsSeen = 0;
        uint sz;
        var ptr = AllocProperties(out sz);
        try
        {
            var rc = StartTraceW(out _sessionHandle, SessionName, ptr);
            if (rc != 0)
            {
                LastError = rc;
                return;
            }
        }
        finally { Marshal.FreeHGlobal(ptr); }

        var prov = KernelFileProvider;
        var rc2 = EnableTraceEx2(_sessionHandle, ref prov, EventControlCodeEnableProvider, 4, KeywordCreate, 0, 0, IntPtr.Zero);
        if (rc2 != 0)
        {
            LastError = rc2;
            Stop();
            return;
        }

        // Also enable Kernel-Process (ProcessStart EventId 1) so short-lived LOLBin children (e.g. cmd.exe /c copy) have their ParentPID recorded before FileIO Create!
        var procProv = KernelProcessProvider;
        try { EnableTraceEx2(_sessionHandle, ref procProv, EventControlCodeEnableProvider, 4, KeywordProcess, 0, 0, IntPtr.Zero); } catch {}

        // Kernel-Audit-API-Calls: OpenProcess events (instant memory-read / injection detection)
        var auditProv = ProcessAccessWatch.Provider;
        try
        {
            var arc = EnableTraceEx2(_sessionHandle, ref auditProv, EventControlCodeEnableProvider, 5, ulong.MaxValue, 0, 0, IntPtr.Zero);
            NetGuard.GuardNote("AUDIT provider enable rc=" + arc);
        }
        catch {}

        // DNS-Client: per-process DNS lookups (exfiltration to Telegram bots / webhooks / drop sites)
        var dnsProv = ExfilWatch.Provider;
        try
        {
            var drc = EnableTraceEx2(_sessionHandle, ref dnsProv, EventControlCodeEnableProvider, 4, ulong.MaxValue, 0, 0, IntPtr.Zero);
            NetGuard.GuardNote("DNS provider enable rc=" + drc);
        }
        catch {}

        _cbKeepAlive = OnEvent;
        var log = new EVENT_TRACE_LOGFILE
        {
            LoggerName = SessionName,
            ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord,
            EventRecordCallback = _cbKeepAlive,
        };
        _traceHandle = OpenTraceW(ref log);
        if (_traceHandle == ulong.MaxValue || _traceHandle == 0)
        {
            LastError = (uint)Marshal.GetLastWin32Error();
            Stop();
            return;
        }

        uint flushSz;
        lock (_flushLock)
        {
            _flushProps = AllocProperties(out flushSz);
        }

        IsActive = true;
        _thread = new Thread(delegate()
        {
            try { ProcessTrace(new[] { _traceHandle }, 1, IntPtr.Zero, IntPtr.Zero); }
            catch {}
            finally { IsActive = false; }
        })
        { IsBackground = true };
        _thread.Start();

        _flushThread = new Thread(delegate()
        {
            while (IsActive)
            {
                Thread.Sleep(VaultGuardEnabled ? 75 : 500);
                if (!IsActive) break;
                if (VaultGuardEnabled) Flush();
            }
        })
        { IsBackground = true };
        _flushThread.Start();
    }

    public void Flush()
    {
        if (_sessionHandle == 0) return;
        lock (_flushLock)
        {
            if (_flushProps == IntPtr.Zero) return;
            try
            {
                ControlTraceW(_sessionHandle, null, _flushProps, EventTraceControlFlush);
                // ControlTrace returns the live session statistics: report any loss
                var st = (EVENT_TRACE_PROPERTIES)Marshal.PtrToStructure(_flushProps, typeof(EVENT_TRACE_PROPERTIES));
                var lost = (long)st.EventsLost + st.RealTimeBuffersLost;
                if (lost > _lostReported && unchecked(Environment.TickCount - _lostTick) > 10000)
                {
                    NetGuard.GuardNote("ETW-LOST events=" + st.EventsLost + " rtBuffers=" + st.RealTimeBuffersLost + " buffers=" + st.NumberOfBuffers);
                    _lostReported = lost;
                    _lostTick = Environment.TickCount;
                }
            }
            catch {}
        }
    }
    private long _lostReported;
    private int _lostTick;

    private static readonly HashSet<string> MetadataProbeNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "desktop.ini", "thumbs.db", ".ds_store", ".git", ".gitignore", ".gitattributes",
        ".hg", ".svn", ".vscode", ".idea", ".claude", "claude.md", "agents.md", "package.json",
    };

    private static bool IsMetadataProbePath(string rest)
    {
        if (string.IsNullOrEmpty(rest)) return true;
        if (rest.StartsWith(".git\\", StringComparison.Ordinal) ||
            rest.IndexOf("\\.git\\", StringComparison.Ordinal) >= 0)
            return true;
        var sl = rest.LastIndexOf('\\');
        var leaf = sl >= 0 ? rest.Substring(sl + 1) : rest;
        return MetadataProbeNames.Contains(leaf);
    }

    private static bool IsFileInside(string pathLow, string folderWithSlash)
    {
        var i = pathLow.IndexOf(folderWithSlash, StringComparison.Ordinal);
        if (i < 0) return false;
        var rest = pathLow.Substring(i + folderWithSlash.Length);
        if (rest.Length == 0 || rest.EndsWith("\\", StringComparison.Ordinal) ||
            rest.IndexOf('*') >= 0 || rest.IndexOf('?') >= 0)
            return false;
        return !IsMetadataProbePath(rest);
    }

    private static bool IsLevelDbWalletFile(string pathLow, string folderWithSlash)
    {
        if (!IsFileInside(pathLow, folderWithSlash)) return false;
        var sl = pathLow.LastIndexOf('\\');
        var leaf = sl >= 0 ? pathLow.Substring(sl + 1) : pathLow;
        return leaf.EndsWith(".ldb", StringComparison.Ordinal) ||
               leaf.EndsWith(".log", StringComparison.Ordinal) ||
               leaf == "current" || leaf == "lock" ||
               leaf.StartsWith("manifest-", StringComparison.Ordinal);
    }

    private static bool MatchRealBrowserVault(string pathLow, out string vaultKind, out string label)
    {
        vaultKind = null;
        label = null;

        // Steam Real Vault (typically under Program Files (x86)\Steam, outside \Users\)
        if (pathLow.EndsWith("\\steam\\config\\loginusers.vdf", StringComparison.Ordinal) ||
            pathLow.IndexOf("\\steam\\ssfn", StringComparison.Ordinal) >= 0)
        {
            vaultKind = "steam"; label = "Steam Real Vault"; return true;
        }

        if (pathLow.IndexOf("\\users\\", StringComparison.Ordinal) < 0) return false;

        // Skip MSIX / Microsoft Store virtualized package sandboxes (e.g. \AppData\Local\Packages\Claude_...\LocalCache\...)
        // which mirror app paths without containing the user's real browser or wallet vaults.
        if (pathLow.IndexOf("\\appdata\\local\\packages\\", StringComparison.Ordinal) >= 0) return false;

        // Developer / cloud secrets (SSH private keys, cloud CLI credentials, git/docker/gh tokens)
        var ssh = pathLow.IndexOf("\\.ssh\\", StringComparison.Ordinal);
        if (ssh >= 0)
        {
            var leaf = pathLow.Substring(ssh + 6);
            if (leaf.Length > 0 && leaf.IndexOf('\\') < 0 && leaf.IndexOf('*') < 0 && !IsMetadataProbePath(leaf) &&
                !leaf.EndsWith(".pub", StringComparison.Ordinal) &&
                !leaf.StartsWith("known_hosts", StringComparison.Ordinal) && leaf != "config" && leaf != "authorized_keys" && leaf != "environment")
            {
                vaultKind = "devsecret"; label = "SSH Private Key"; return true;
            }
        }
        if (pathLow.EndsWith("\\.aws\\credentials", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\.kube\\config", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\.git-credentials", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\.docker\\config.json", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\github cli\\hosts.yml", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\.azure\\msal_token_cache.json", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\.azure\\accesstokens.json", StringComparison.Ordinal))
        {
            vaultKind = "devsecret"; label = "Developer / Cloud Credentials"; return true;
        }
        // Windows Credential Manager + DPAPI master keys (decrypt everything DPAPI-protected)
        if (IsFileInside(pathLow, "\\microsoft\\credentials\\") || IsFileInside(pathLow, "\\microsoft\\protect\\") ||
            IsFileInside(pathLow, "\\microsoft\\vault\\"))
        {
            vaultKind = "credman"; label = "Windows Credential Store"; return true;
        }
        if (pathLow.EndsWith("\\appdata\\roaming\\bitwarden\\data.json", StringComparison.Ordinal))
        {
            vaultKind = "bitwarden"; label = "Bitwarden Vault"; return true;
        }
        if (pathLow.IndexOf("\\appdata\\local\\nordvpn\\", StringComparison.Ordinal) >= 0 && pathLow.EndsWith("\\user.config", StringComparison.Ordinal))
        {
            vaultKind = "nordvpn"; label = "NordVPN Login"; return true;
        }
        // Skip decoy ghost profiles so Honeypot Oplock handles those explicitly
        if (pathLow.IndexOf("\\profile 99\\", StringComparison.Ordinal) >= 0 ||
            pathLow.IndexOf("\\99decoy.", StringComparison.Ordinal) >= 0)
            return false;

        var isChromDb = pathLow.EndsWith("\\login data", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\login data for account", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\ya passman data", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\ya credit cards", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\web data", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\network\\cookies", StringComparison.Ordinal) ||
            pathLow.EndsWith("\\cookies", StringComparison.Ordinal) ||
            // "Local State" holds the DPAPI-wrapped AES master key that unlocks every
            // password/cookie DB above. Stealers always read it first, so it is the earliest tripwire.
            pathLow.EndsWith("\\local state", StringComparison.Ordinal);

        // Desktop crypto wallets + FTP credentials (common infostealer targets)
        // Only a real FILE inside the wallet folder counts. Listing the folder (file managers,
        // backup/search tools) produces "<folder>\" or "<folder>\*" and must not freeze anyone.
        if (IsFileInside(pathLow, "\\appdata\\roaming\\exodus\\exodus.wallet\\"))
        {
            vaultKind = "exodus"; label = "Exodus Wallet Vault"; return true;
        }
        if (IsFileInside(pathLow, "\\appdata\\roaming\\electrum\\wallets\\"))
        {
            vaultKind = "electrum"; label = "Electrum Wallet Vault"; return true;
        }
        if (IsLevelDbWalletFile(pathLow, "\\appdata\\roaming\\atomic\\local storage\\leveldb\\"))
        {
            vaultKind = "atomic"; label = "Atomic Wallet Vault"; return true;
        }
        if (pathLow.IndexOf("\\appdata\\roaming\\bitcoin\\", StringComparison.Ordinal) >= 0 &&
            (pathLow.EndsWith("\\wallet.dat", StringComparison.Ordinal) || IsFileInside(pathLow, "\\appdata\\roaming\\bitcoin\\wallets\\")))
        {
            vaultKind = "bitcoin"; label = "Bitcoin Core Wallet Vault"; return true;
        }
        if (pathLow.EndsWith("\\appdata\\roaming\\ledger live\\app.json", StringComparison.Ordinal))
        {
            vaultKind = "ledger"; label = "Ledger Live Vault"; return true;
        }
        if (IsFileInside(pathLow, "\\appdata\\local\\coinomi\\coinomi\\wallets\\"))
        {
            vaultKind = "coinomi"; label = "Coinomi Wallet Vault"; return true;
        }
        if (IsLevelDbWalletFile(pathLow, "\\appdata\\roaming\\guarda\\local storage\\leveldb\\"))
        {
            vaultKind = "guarda"; label = "Guarda Wallet Vault"; return true;
        }
        if (IsFileInside(pathLow, "\\appdata\\roaming\\walletwasabi\\client\\wallets\\"))
        {
            vaultKind = "wasabi"; label = "Wasabi Wallet Vault"; return true;
        }
        if (pathLow.IndexOf("\\appdata\\roaming\\filezilla\\", StringComparison.Ordinal) >= 0 &&
            (pathLow.EndsWith("\\recentservers.xml", StringComparison.Ordinal) ||
             pathLow.EndsWith("\\sitemanager.xml", StringComparison.Ordinal)))
        {
            vaultKind = "filezilla"; label = "FileZilla Credential Vault"; return true;
        }

        if (isChromDb)
        {
            for (var r = 0; r < ChromiumRoots.Length; r++)
            {
                if (pathLow.IndexOf(ChromiumRoots[r][0], StringComparison.Ordinal) >= 0)
                {
                    vaultKind = ChromiumRoots[r][1]; label = ChromiumRoots[r][2] + " Real Vault"; return true;
                }
            }
        }
        else if (pathLow.EndsWith("\\logins.json", StringComparison.Ordinal) ||
                 pathLow.EndsWith("\\key4.db", StringComparison.Ordinal) ||
                 pathLow.EndsWith("\\cookies.sqlite", StringComparison.Ordinal))
        {
            if (pathLow.IndexOf("\\mozilla\\firefox\\profiles\\", StringComparison.Ordinal) >= 0)
            {
                vaultKind = "firefox"; label = "Firefox Real Vault"; return true;
            }
            if (pathLow.IndexOf("\\thunderbird\\profiles\\", StringComparison.Ordinal) >= 0)
            {
                vaultKind = "thunderbird"; label = "Thunderbird Real Vault"; return true;
            }
        }
        else if (pathLow.EndsWith(".ldb", StringComparison.Ordinal) || pathLow.EndsWith(".log", StringComparison.Ordinal))
        {
            // Real Discord token LevelDB (excludes decoy discordptb/discordcanary/discorddevelopment)
            if (pathLow.IndexOf("\\discord\\local storage\\leveldb\\", StringComparison.Ordinal) >= 0)
            {
                vaultKind = "discord"; label = "Discord Real Vault"; return true;
            }
            // Web3 Browser Extension Wallets (MetaMask, Phantom, Coinbase, TronLink)
            var isWeb3 = false;
            for (var i = 0; i < Web3ExtensionIds.Length; i++)
            {
                if (pathLow.IndexOf(Web3ExtensionIds[i], StringComparison.Ordinal) >= 0 ||
                    pathLow.IndexOf(Web3IndexedDbIds[i], StringComparison.Ordinal) >= 0)
                {
                    isWeb3 = true;
                    break;
                }
            }
            if (isWeb3)
            {
                for (var r = 0; r < ChromiumRoots.Length; r++)
                {
                    if (pathLow.IndexOf(ChromiumRoots[r][0], StringComparison.Ordinal) >= 0)
                    {
                        vaultKind = ChromiumRoots[r][1]; label = "Web3 Wallet Extension Vault"; return true;
                    }
                }
            }
        }
        else if (pathLow.EndsWith("\\key_datas", StringComparison.Ordinal) ||
                 pathLow.EndsWith("\\d877f783d5d3ef8c", StringComparison.Ordinal))
        {
            if (pathLow.IndexOf("\\telegram desktop\\tdata\\", StringComparison.Ordinal) >= 0)
            {
                vaultKind = "telegram"; label = "Telegram Real Vault"; return true;
            }
        }
        return false;
    }

    private void OnEvent(ref EVENT_RECORD rec)
    {
        try
        {
            // EventId 1 in Microsoft-Windows-Kernel-Process = ProcessStart (captures childPid -> parentPid before any file open!)
            if (rec.EventHeader.ProviderId == ProcessAccessWatch.Provider)
            {
                // Hot path (can be thousands/s): no allocation, no blocking work here.
                var alen = (int)rec.UserDataLength;
                if (alen > 0 && rec.UserData != IntPtr.Zero)
                    ProcessAccessWatch.OnEvent(this, (int)rec.EventHeader.ProcessId, rec.UserData, alen,
                        rec.EventHeader.EventDescriptor.Id, rec.EventHeader.EventDescriptor.Version);
                return;
            }
            if (rec.EventHeader.EventDescriptor.Id == 1 && rec.EventHeader.ProviderId == KernelProcessProvider)
            {
                var plen = (int)rec.UserDataLength;
                if (plen >= 24 && plen <= _scratch.Length && rec.UserData != IntPtr.Zero)
                {
                    Marshal.Copy(rec.UserData, _scratch, 0, Math.Min(plen, 32));
                    var childPid = BitConverter.ToInt32(_scratch, 0);
                    var ppidOff = rec.EventHeader.EventDescriptor.Version >= 3 ? 20 : 12;
                    var parentPid = BitConverter.ToInt32(_scratch, ppidOff);
                    if (parentPid <= 4) parentPid = (int)rec.EventHeader.ProcessId;
                    NetGuard.RecordProcessParent(childPid, parentPid);
                    if (VaultGuardEnabled)
                    {
                        var c = childPid;
                        var pp = parentPid;
                        // small delay so the new process' command line is readable
                        ThreadPool.QueueUserWorkItem(delegate(object _) { NetGuard.RecordProcessImage(c); HijackWatch.OnProcessStart(this, c, pp); });
                        ThreadPool.QueueUserWorkItem(delegate(object _) { Thread.Sleep(15); ClickFixWatch.OnProcessStart(this, c, pp); });
                        ThreadPool.QueueUserWorkItem(delegate(object _) { Thread.Sleep(30); BrowserLaunchInspector.Inspect(this, c, pp); });
                    }
                }
                return;
            }

            if (rec.EventHeader.ProviderId == ExfilWatch.Provider)
            {
                if (rec.UserData != IntPtr.Zero)
                    ExfilWatch.OnEvent(this, (int)rec.EventHeader.ProcessId, rec.EventHeader.EventDescriptor.Id, rec.UserData, (int)rec.UserDataLength);
                return;
            }
            if (rec.EventHeader.ProviderId == KernelProcessProvider)
            {
                // EventId 3 = ThreadStart. Hot path: HijackWatch only allocates for cross-process threads.
                if (rec.EventHeader.EventDescriptor.Id == 3 && rec.UserData != IntPtr.Zero)
                    HijackWatch.OnThreadStart(this, (int)rec.EventHeader.ProcessId, rec.UserData, (int)rec.UserDataLength,
                        (rec.EventHeader.Flags & 0x0040) != 0 ? 8 : 4);
                // EventId 5 = ImageLoad (DLL mapped into a process)
                else if (rec.EventHeader.EventDescriptor.Id == 5 && rec.UserData != IntPtr.Zero)
                    ImageLoadWatch.OnEvent(this, rec.UserData, (int)rec.UserDataLength, (rec.EventHeader.Flags & 0x0040) != 0 ? 8 : 4);
                return;
            }

            // EventId 12 = Create (FileIO Create) in Microsoft-Windows-Kernel-File
            if (rec.EventHeader.EventDescriptor.Id != 12) return;
            EventsSeen++;
            var len = (int)rec.UserDataLength;
            if (len < 32 || len > _scratch.Length || rec.UserData == IntPtr.Zero) return;
            var pid = (int)rec.EventHeader.ProcessId;
            if (pid <= 4) return;

            Marshal.Copy(rec.UserData, _scratch, 0, len);
            // Event 12 layout differs between v0 and v1:
            // v0: Irp(P) + ThreadId(P) + FileObject(P) + CreateOptions(4) + CreateAttributes(4) + ShareAccess(4) -> 3*P + 12
            // v1: Irp(P) + FileObject(P) + IssuingThreadId(4) + CreateOptions(4) + CreateAttributes(4) + ShareAccess(4) -> 2*P + 16
            var ptrSz = (rec.EventHeader.Flags & 0x0040) != 0 ? 8 : 4;
            var off = rec.EventHeader.EventDescriptor.Version == 0
                ? (ptrSz * 3 + 12)
                : (ptrSz * 2 + 16);
            if (off >= len - 4) return;
            var optOff = rec.EventHeader.EventDescriptor.Version == 0 ? (ptrSz * 3) : (ptrSz * 2 + 4);
            var createOptions = BitConverter.ToUInt32(_scratch, optOff);
            var disposition = (createOptions >> 24) & 0xFF; // 0 SUPERSEDE,1 OPEN,2 CREATE,3 OPEN_IF,4 OVERWRITE,5 OVERWRITE_IF
            var isWrite = disposition != 1;
            var strBytes = len - off;
            // Trim trailing UTF-16 null
            while (strBytes >= 2 && _scratch[off + strBytes - 1] == 0 && _scratch[off + strBytes - 2] == 0)
                strBytes -= 2;
            if (strBytes < 16) return;

            var pathStr = Encoding.Unicode.GetString(_scratch, off, strBytes);
            var nul = pathStr.IndexOf('\0');
            if (nul >= 0) pathStr = pathStr.Substring(0, nul);
            var low = pathStr.ToLowerInvariant();
            if (isWrite) FreshBinaries.NoteWrite(low, pid);
            if (isWrite && VaultGuardEnabled && DropWatch.IsCandidate(low)) DropWatch.Check(this, pid, low, pathStr);
            if (VaultGuardEnabled)
            {
                ProfileSweepWatch.Note(this, pid, low);
                if (RawDiskWatch.IsCandidate(low)) RawDiskWatch.Check(this, pid, low);
            }
            var matched = false;
            for (var i = 0; i < WatchEndings.Length; i++)
            {
                if (low.EndsWith(WatchEndings[i], StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                if ((low.EndsWith(".ldb", StringComparison.Ordinal) || low.EndsWith(".log", StringComparison.Ordinal)) &&
                    (low.IndexOf("\\discord\\local storage\\leveldb\\", StringComparison.Ordinal) >= 0 ||
                     low.IndexOf("\\local extension settings\\", StringComparison.Ordinal) >= 0 ||
                     low.IndexOf("\\indexeddb\\chrome-extension_", StringComparison.Ordinal) >= 0 ||
                     low.IndexOf("\\guarda\\local storage\\leveldb\\", StringComparison.Ordinal) >= 0))
                {
                    matched = true;
                }
                else if (low.IndexOf("\\.ssh\\", StringComparison.Ordinal) >= 0 ||
                         low.EndsWith("\\.aws\\credentials", StringComparison.Ordinal) ||
                         low.EndsWith("\\.kube\\config", StringComparison.Ordinal) ||
                         low.EndsWith("\\.git-credentials", StringComparison.Ordinal) ||
                         low.EndsWith("\\.docker\\config.json", StringComparison.Ordinal) ||
                         low.EndsWith("\\github cli\\hosts.yml", StringComparison.Ordinal) ||
                         low.IndexOf("\\.azure\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\microsoft\\credentials\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\microsoft\\protect\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\microsoft\\vault\\", StringComparison.Ordinal) >= 0 ||
                         low.EndsWith("\\bitwarden\\data.json", StringComparison.Ordinal) ||
                         (low.IndexOf("\\nordvpn\\", StringComparison.Ordinal) >= 0 && low.EndsWith("\\user.config", StringComparison.Ordinal)))
                {
                    matched = true;
                }
                else if (low.IndexOf("\\steam\\ssfn", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\start menu\\programs\\startup\\", StringComparison.Ordinal) >= 0)
                {
                    matched = true;
                }
                else if (low.IndexOf("\\exodus\\exodus.wallet\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\electrum\\wallets\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\atomic\\local storage\\leveldb\\", StringComparison.Ordinal) >= 0 ||
                         low.EndsWith("\\filezilla\\sitemanager.xml", StringComparison.Ordinal) ||
                         low.IndexOf("\\bitcoin\\wallets\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\coinomi\\coinomi\\wallets\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\guarda\\local storage\\leveldb\\", StringComparison.Ordinal) >= 0 ||
                         low.IndexOf("\\walletwasabi\\client\\wallets\\", StringComparison.Ordinal) >= 0)
                {
                    matched = true;
                }
            }
            if (!matched) return;

            var now = Environment.TickCount;
            lock (_lock)
            {
                _ring.Add(new RecentOpen { Tick = now, Pid = pid, PathLow = low, IsWrite = isWrite });
                if (_ring.Count > 64) _ring.RemoveRange(0, _ring.Count - 48);
            }

            var armedAt = Interlocked.Read(ref _vaultArmedFileTimeUtc);
            if (VaultGuardEnabled && rec.EventHeader.TimeStamp >= armedAt &&
                pid != _trustedControllerPid && !IsExcludedDecoyPath(low))
            {
                string vKind;
                string vLabel;
                if (MatchRealBrowserVault(low, out vKind, out vLabel) && !DevicePaths.IsDetachedVolume(low))
                {
                    // ETW IRP_MJ_CREATE fires before NTFS returns STATUS_OBJECT_NAME_NOT_FOUND, so tools
                    // walking $HOME (git, Claude Code, VS Code, ripgrep) probing non-existent files must
                    // not freeze or alert. Keep shadow-copy paths (where ToDos returns null) protected.
                    var dosPath = DevicePaths.ToDos(pathStr);
                    if (!string.IsNullOrEmpty(dosPath) && !File.Exists(dosPath))
                        return;

                    var shouldCheck = false;
                    lock (_vaultLock)
                    {
                        int prevTick;
                        if (!_vaultCooldownTicks.TryGetValue(pid, out prevTick) || unchecked(now - prevTick) > 10000)
                        {
                            shouldCheck = true;
                        }
                    }
                    if (shouldCheck)
                    {
                        var info = NetGuard.DescribePid(pid, "etw-vault");
                        var viaChildSuffix = "";
                        var exitedJudged = false;   // opener already exited, verdict made on its recorded image
                        var exitedNoFreeze = false; // ...and its launcher is a Windows host: alert, freeze nothing
                        if (info != null && string.IsNullOrEmpty(info.Path))
                        {
                            var deadChildPid = pid;
                            var pparent = (info.ParentPid > 4 && info.ParentPid != _trustedControllerPid)
                                ? NetGuard.DescribePid(info.ParentPid, "etw-vault-parent") : null;
                            var parentLive = pparent != null && !string.IsNullOrEmpty(pparent.Path);
                            var recImg = NetGuard.GetRecordedImage(pid);
                            if (recImg != null)
                            {
                                var childName = Path.GetFileName(recImg.Path);
                                if (!recImg.ShieldClean && !NetGuard.IsBrowserAllowedForVault(vKind, pid, childName, recImg.Path))
                                {
                                    exitedJudged = true;
                                    if (parentLive && !pparent.IsAllowlisted && !NetGuard.IsExecutableTrusted(pparent.Path))
                                    {
                                        // e.g. "cmd /c type ..." spawned by the stealer: freeze the live launcher
                                        info = pparent;
                                        viaChildSuffix = " (via " + childName + ", PID " + deadChildPid + ")";
                                    }
                                    else
                                    {
                                        info = new ProcessHitInfo
                                        {
                                            Pid = deadChildPid, ParentPid = info.ParentPid, Path = recImg.Path, Source = "etw-vault-exited",
                                            Name = childName + " (exited" + (parentLive ? ", started by " + pparent.Name : "") + ")",
                                        };
                                        exitedNoFreeze = true;
                                    }
                                }
                                else info = null; // the exited opener was legitimate
                            }
                            else if (parentLive)
                            {
                                if (NetGuard.IsLaunchHost(pparent))
                                {
                                    // Process exited before RecordProcessImage captured its path and its
                                    // parent is a generic Windows host (explorer/svchost). Do not fabricate
                                    // an unidentified alert or sever the user's internet on a short-lived
                                    // browser/updater helper we could not identify; record a diagnostic note.
                                    NetGuard.GuardNote("VAULT-EXITED-UNID pid=" + deadChildPid + " parent=" + pparent.Name + " path=" + pathStr);
                                    info = null;
                                }
                                else
                                {
                                    // short-lived child of a normal program (browser utility, cmd /c ...): judge the parent
                                    info = pparent;
                                    viaChildSuffix = " (via child PID " + deadChildPid + ")";
                                }
                            }
                        }

                        // For Local State (shared metadata/master-key JSON), allow cryptographically signed
                        // browser vendor binaries (updaters, crashpad, uninstallers) to avoid false alarms.
                        if (info != null && !string.IsNullOrEmpty(info.Path) &&
                            low.EndsWith("\\local state", StringComparison.Ordinal) &&
                            NetGuard.IsSignedBrowserVendorBinary(info.Path))
                        {
                            info = null;
                        }

                        // Require a live, identifiable executable path (!string.IsNullOrEmpty(info.Path)) so dead background threads never fire "Unidentified process" false alarms!
                        if (info != null && !string.IsNullOrEmpty(info.Path) &&
                            (exitedJudged || !NetGuard.IsBrowserAllowedForVault(vKind, info.Pid, info.Name, info.Path)))
                        {
                            var alreadyHandled = false;
                            lock (_vaultLock)
                            {
                                int prev2;
                                if (_vaultCooldownTicks.TryGetValue(info.Pid, out prev2) && unchecked(now - prev2) <= 10000)
                                    alreadyHandled = true;
                                else
                                {
                                    _vaultCooldownTicks[pid] = now;
                                    _vaultCooldownTicks[info.Pid] = now;
                                    if (_vaultCooldownTicks.Count > 64) _vaultCooldownTicks.Clear();
                                    _vaultCooldownTicks[pid] = now;
                                    _vaultCooldownTicks[info.Pid] = now;
                                }
                            }
                            if (!alreadyHandled)
                            {
                                // Freeze entire untrusted process tree IMMEDIATELY (<1ms) including parent if child was a LOLBin proxy (e.g. cmd.exe /c copy)
                                // If the opener was a short-lived child that already exited (cmd /c type ...),
                                // `info` now describes its PARENT: freeze from that live process, with ITS
                                // parent as the known ancestor. (Passing the dead child as root with the
                                // grandparent as "known parent" rewired the tree past the real culprit.)
                                var freezeRoot = string.IsNullOrEmpty(viaChildSuffix) ? pid : info.Pid;
                                var susp = _vaultSuspend && !exitedNoFreeze && (NetGuard.SuspendProcessTreeDirect(freezeRoot, _trustedControllerPid, info.ParentPid) > 0);
                                var capLabel = vLabel;
                                var capPath = pathStr;
                                var capPid = info.Pid;
                                var capName = info.Name + viaChildSuffix;
                                var capExe = info.Path;

                                if (string.IsNullOrEmpty(viaChildSuffix) && !exitedNoFreeze && info.ParentPid > 4 && info.ParentPid != _trustedControllerPid)
                                {
                                    var pInfo = NetGuard.DescribePid(info.ParentPid, "etw-vault-parent");
                                    // Never put a Windows system binary (vmcompute, svchost) or a signed non-LOLBin
                                    // launcher (VS Code, Windows Terminal, IDE) in the alert as "the suspect": the
                                    // alert's Kill button would kill the user's editor/terminal. Still promote when
                                    // the child is a LOLBin proxy (e.g. cmd /c copy) or the parent is unsigned.
                                    var promoteParent = NetGuard.IsLolbinProxyProcess(info.Name) ||
                                                        (pInfo != null && !string.IsNullOrEmpty(pInfo.Path) && !NetGuard.VerifyAuthenticodePublisher(pInfo.Path, null));
                                    if (promoteParent && pInfo != null && !pInfo.IsAllowlisted && !string.IsNullOrEmpty(pInfo.Path) &&
                                        !NetGuard.IsWindowsSystemBinary(pInfo.Path) &&
                                        !NetGuard.IsBrowserAllowedForVault(vKind, pInfo.Pid, pInfo.Name, pInfo.Path))
                                    {
                                        lock (_vaultLock) { _vaultCooldownTicks[pInfo.Pid] = now; }
                                        capPid = pInfo.Pid;
                                        capName = string.IsNullOrEmpty(info.Name)
                                            ? (pInfo.Name + " (via child PID " + pid + ")")
                                            : (pInfo.Name + " (via " + info.Name + ")");
                                        capExe = pInfo.Path;
                                    }
                                }

                                var doKill = _vaultKillSwitch;
                                ThreadPool.QueueUserWorkItem(delegate(object _)
                                {
                                    var cut = doKill && NetGuard.KillNetworkDirect();
                                    EnqueueAlert(capLabel, capPath, capPid, capName, capExe, cut, susp);
                                });
                            }
                        }
                    }
                }
            }
        }
        catch {}
    }

    public ProcessHitInfo FindRecentOpener(string fullPath, int maxAgeMs)
    {
        return FindRecentOpener(fullPath, maxAgeMs, 0);
    }

    public ProcessHitInfo FindRecentOpener(string fullPath, int maxAgeMs, int excludePid)
    {
        return FindRecentOpener(fullPath, maxAgeMs, excludePid, false);
    }

    // writersOnly: only opens that created/overwrote the file count. Used to name the
    // DROPPER of a startup file — a process that merely checked the file exists must not
    // be blamed (and frozen) instead of the process that wrote it.
    public ProcessHitInfo FindRecentOpener(string fullPath, int maxAgeMs, int excludePid, bool writersOnly)
    {
        if (string.IsNullOrEmpty(fullPath)) return null;
        // Convert "C:\Users\...\seed.seco" -> "\users\...\seed.seco" (matches \Device\HarddiskVolumeX\Users\...)
        var tail = fullPath.Replace('/', '\\').ToLowerInvariant();
        if (tail.Length > 2 && tail[1] == ':') tail = tail.Substring(2);
        var now = Environment.TickCount;

        int chosenPid = 0;
        int fallbackAllowPid = 0;
        lock (_lock)
        {
            for (var i = _ring.Count - 1; i >= 0; i--)
            {
                var item = _ring[i];
                if (excludePid > 0 && item.Pid == excludePid) continue;
                if (writersOnly && !item.IsWrite) continue;
                var age = unchecked(now - (int)item.Tick);
                if (age > maxAgeMs) continue;
                if (!item.PathLow.EndsWith(tail, StringComparison.Ordinal)) continue;
                var info = NetGuard.DescribePid(item.Pid, "etw");
                if (info == null) continue;
                // Ignore stale dead PIDs from earlier file accesses (>600ms old) so they never shadow the current live oplock breaker
                if (string.IsNullOrEmpty(info.Name) && age > 600) continue;
                if (!NetGuard.IsDecoyScannerAllowed(item.Pid, info.Name, info.Path))
                {
                    chosenPid = item.Pid;
                    break;
                }
                if (fallbackAllowPid == 0) fallbackAllowPid = item.Pid;
            }
        }
        if (chosenPid > 0) return NetGuard.DescribePid(chosenPid, "etw");
        if (fallbackAllowPid > 0) return NetGuard.DescribePid(fallbackAllowPid, "etw");
        return null;
    }

    private static void StopExistingSession()
    {
        uint sz;
        var ptr = AllocProperties(out sz);
        try { ControlTraceW(0, SessionName, ptr, 1); } // EVENT_TRACE_CONTROL_STOP = 1
        catch {}
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public void Stop()
    {
        IsActive = false;
        if (_flushThread != null && _flushThread.IsAlive)
        {
            try { _flushThread.Join(300); } catch {}
            _flushThread = null;
        }
        if (_traceHandle != 0 && _traceHandle != ulong.MaxValue)
        {
            try { CloseTrace(_traceHandle); } catch {}
            _traceHandle = 0;
        }
        StopExistingSession();
        _sessionHandle = 0;
        lock (_flushLock)
        {
            if (_flushProps != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(_flushProps); } catch {}
                _flushProps = IntPtr.Zero;
            }
        }
    }
}
