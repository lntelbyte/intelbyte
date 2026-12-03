using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal sealed class TrapEventArgs : EventArgs
{
    public string TrapLabel;
    public string TrapPath;
    public ProcessHitInfo ProcessInfo;
    public bool NetworkCut;
    public bool ProcessSuspended;
    public bool IsTest;
    public DateTime Timestamp;
    public string Reason;
    public bool Quiet; // raised during a verified simulator run: enforce + log, no popup
}

internal sealed class HoneypotManager : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareAll = 1 | 2 | 4;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FsctlRequestOplock = 0x00090240;
    private const int ErrorIoPending = 997;

    [StructLayout(LayoutKind.Sequential)]
    private struct OplockIn
    {
        public ushort StructureVersion;
        public ushort StructureLength;
        public uint RequestedOplockLevel;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OplockOut
    {
        public ushort StructureVersion;
        public ushort StructureLength;
        public uint OriginalOplockLevel;
        public uint NewOplockLevel;
        public uint Flags;
        public uint AccessMode;
        public ushort ShareMode;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);

    // The OVERLAPPED and output buffer of an async FSCTL are written by the kernel
    // LATER (when the oplock breaks or the request is cancelled). They must therefore
    // live in unmanaged memory that the GC can never move — passing managed fields by
    // ref corrupts the heap and crashes the CLR (0xc0000005 in clr.dll).
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle h, uint code, ref OplockIn inBuf, int inSize,
        IntPtr outBuf, int outSize, out uint bytes, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(
        SafeFileHandle h, IntPtr ov, out uint bytes, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    private sealed class TrapDef
    {
        public string Label;
        public string RootGuardDir;
        public string FilePath;
        public string Kind; // "sqlite", "ldb", "seco", "json", "fflogins", "xml", "docx", "xlsx", "jpg", "text"
        public bool IsRansomCanary;
        public string Content; // for Kind == "text"
    }

    private sealed class ArmedSlot : IDisposable
    {
        public string Label;
        public string Path;
        public bool IsRansomCanary;
        public SafeFileHandle Handle;
        public ManualResetEvent Event;
        public IntPtr OvPtr;      // unmanaged NativeOverlapped
        public IntPtr OutPtr;     // unmanaged OplockOut
        public bool Pending;      // an async oplock request is outstanding on Handle
        public bool Armed;
        public string LastError;  // why the last arm attempt failed (null = ok)
        public int ArmFailures;
        public DateTime LastBreakUtc;
        public string LastBreaker;
        public DateTime RearmAfterUtc;

        public void EnsureBuffers()
        {
            var ovSz = Marshal.SizeOf(typeof(NativeOverlapped));
            var outSz = Marshal.SizeOf(typeof(OplockOut));
            if (OvPtr == IntPtr.Zero) OvPtr = Marshal.AllocHGlobal(ovSz);
            if (OutPtr == IntPtr.Zero) OutPtr = Marshal.AllocHGlobal(outSz);
            for (var i = 0; i < ovSz; i++) Marshal.WriteByte(OvPtr, i, 0);
            for (var i = 0; i < outSz; i++) Marshal.WriteByte(OutPtr, i, 0);
        }

        public void ReleaseHandle()
        {
            Armed = false;
            if (Handle != null)
            {
                // Never close with I/O in flight: cancel it and wait until the kernel
                // has finished writing to OvPtr/OutPtr.
                if (Pending && OvPtr != IntPtr.Zero)
                {
                    try
                    {
                        uint b;
                        CancelIoEx(Handle, OvPtr);
                        GetOverlappedResult(Handle, OvPtr, out b, true);
                    }
                    catch {}
                }
                Pending = false;
                try { Handle.Close(); Handle.Dispose(); } catch {}
                Handle = null;
            }
            if (Event != null)
            {
                try { Event.Reset(); } catch {}
            }
        }

        public void Dispose()
        {
            ReleaseHandle();
            if (Event != null)
            {
                try { Event.Dispose(); } catch {}
                Event = null;
            }
            if (OvPtr != IntPtr.Zero) { Marshal.FreeHGlobal(OvPtr); OvPtr = IntPtr.Zero; }
            if (OutPtr != IntPtr.Zero) { Marshal.FreeHGlobal(OutPtr); OutPtr = IntPtr.Zero; }
        }
    }

    private sealed class RecentHit
    {
        public DateTime At;
        public string TrapPath;
    }

    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "intelbyte");
    private static readonly string ConfigFile = Path.Combine(DataDir, "honeypot.ini");
    private static readonly string ManifestFile = Path.Combine(DataDir, "traps.manifest");

    public bool Enabled { get; private set; }
    public bool KillSwitchEnabled { get; private set; }
    public bool StrictMode { get; private set; }
    public bool SuspendProcessEnabled { get; private set; }
    public int ArmedCount { get; private set; }
    public int TriggerCount { get; private set; }
    public string LastStatus { get; private set; }

    public event EventHandler<TrapEventArgs> TrapTriggered;
    public event EventHandler StateChanged;

    private readonly object _lock = new object();
    private readonly List<string> _managedFiles = new List<string>();
    private readonly List<string> _managedDirs = new List<string>();
    private readonly List<string> _deployNotes = new List<string>();
    private readonly List<ArmedSlot> _slots = new List<ArmedSlot>();
    private readonly List<RecentHit> _recentUnknownHits = new List<RecentHit>();
    private readonly HashSet<string> _baselineRunValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _baselineRunOnceValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _baselineStartupFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _baselineTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _baselineExtraPersist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // Less-known per-user autostart points (no admin needed) that stealers/loaders use
    // when Run/RunOnce/Startup are watched. key path, value name.
    private static readonly string[][] ExtraPersistPoints =
    {
        new[] { @"Environment", "UserInitMprLogonScript" },
        new[] { @"Software\Microsoft\Windows NT\CurrentVersion\Windows", "Load" },
        new[] { @"Software\Microsoft\Windows NT\CurrentVersion\Windows", "Run" },
        new[] { @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell" },
    };
    // Per-user keys that make auto-elevating Windows tools (fodhelper, ComputerDefaults,
    // eventvwr, sdclt, SilentCleanup) run an attacker's command as admin without a UAC
    // prompt. They don't exist on a normal PC, so ANY value here is removed.
    private static readonly string[][] UacBypassPoints =
    {
        new[] { @"Software\Classes\ms-settings\Shell\Open\command", "" },
        new[] { @"Software\Classes\ms-settings\Shell\Open\command", "DelegateExecute" },
        new[] { @"Software\Classes\mscfile\shell\open\command", "" },
        new[] { @"Software\Classes\exefile\shell\open\command", "" },
        new[] { @"Software\Classes\Folder\shell\open\command", "" },
        new[] { @"Software\Classes\Folder\shell\open\command", "DelegateExecute" },
        new[] { @"Software\Classes\Launcher.SystemSettings\Shell\Open\command", "" },
        new[] { @"Software\Classes\AppX82a6gwre4fdg3bt635tn5ctqjf8msdd2\Shell\open\command", "" },
        new[] { @"Environment", "windir" },
        new[] { @"Environment", "systemroot" },
    };
    private int _lastPersistCheckTick;
    private int _lastWatchdogTick;
    private long _watchdogSuppressUntilUtcTicks;
    private bool _guardWasUp;
    private bool _guardDownAlerted;
    private long _lastGuardEvents;
    private uint _lastClipSeq;
    private string _lastClipCryptoAddr;
    private DateTime _lastClipCryptoUtc;
    private int _lastClipOwnerPid;
    private readonly HashSet<string> _cdpFrozen = new HashSet<string>(StringComparer.Ordinal);
    private ManualResetEvent _stopEvent;
    private Thread _watchThread;
    private Thread _cdpThread;
    private ClipboardListener _clipListener;
    private int _lastDiscordCheckTick;
    private readonly HashSet<string> _discordUnfixable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public HoneypotManager()
    {
        SuspendProcessEnabled = true;
        LastStatus = "Stealer trap off";
        LoadConfig();
        LoadManifest();
    }

    public void StartIfEnabled()
    {
        if (Enabled) SetEnabled(true);
    }

    private string GetActiveSlotPathsJoined()
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            for (var i = 0; i < _slots.Count; i++)
            {
                if (string.IsNullOrEmpty(_slots[i].Path)) continue;
                if (sb.Length > 0) sb.Append(';');
                sb.Append(_slots[i].Path);
            }
        }
        return sb.ToString();
    }

    public void SetEnabled(bool on)
    {
        bool ks, susp;
        lock (_lock)
        {
            Enabled = on;
            ks = KillSwitchEnabled;
            susp = SuspendProcessEnabled;
            SaveConfig();
        }
        // Always disarm Vault Guard before deploying/tearing down decoys
        NetGuardClient.ConfigureVaultGuard(false, ks, susp, "");
        if (on)
        {
            StopWatcher(true);
            var freshlyCreated = DeployTraps();
            StartWatcher(freshlyCreated ? 4000 : 400);
        }
        else
        {
            StopWatcher(true);
            RemoveTraps();
            ArmedCount = 0;
            LastStatus = "Stealer trap off";
            NotifyChanged();
        }
    }

    public void SetKillSwitch(bool on)
    {
        bool en, susp;
        lock (_lock)
        {
            KillSwitchEnabled = on;
            en = Enabled;
            susp = SuspendProcessEnabled;
            SaveConfig();
        }
        if (en) NetGuardClient.ConfigureVaultGuard(en, on, susp, GetActiveSlotPathsJoined());
        NotifyChanged();
    }

    public void SetStrictMode(bool on)
    {
        lock (_lock)
        {
            StrictMode = on;
            SaveConfig();
        }
        NotifyChanged();
    }

    public void SyncGuardConfig()
    {
        bool en, ks, susp;
        lock (_lock)
        {
            en = Enabled;
            ks = KillSwitchEnabled;
            susp = SuspendProcessEnabled;
        }
        if (en) NetGuardClient.ConfigureVaultGuard(true, ks, susp, GetActiveSlotPathsJoined());
    }

    public void SuppressGuardWatchdog(int seconds)
    {
        if (seconds < 5) seconds = 5;
        if (seconds > 300) seconds = 300;
        Interlocked.Exchange(ref _watchdogSuppressUntilUtcTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
    }

    public void SimulateTestAlert()
    {
        var args = new TrapEventArgs
        {
            TrapLabel = "Exodus Wallet (Test Simulation)",
            TrapPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Exodus", "exodus.wallet", "seed.seco"),
            ProcessInfo = new ProcessHitInfo
            {
                Pid = 0,
                Name = "simulated_stealer.exe",
                Path = "C:\\Users\\Temp\\simulated_stealer.exe",
                IsAllowlisted = false,
                Source = "test",
            },
            NetworkCut = false,
            ProcessSuspended = false,
            IsTest = true,
            Timestamp = DateTime.Now,
            Reason = "Safe test alert (internet was NOT disconnected).",
        };
        if (TrapTriggered != null) TrapTriggered(this, args);
    }

    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigFile)) return;
            foreach (var raw in File.ReadAllLines(ConfigFile, Encoding.UTF8))
            {
                var idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                var k = raw.Substring(0, idx).Trim();
                var v = raw.Substring(idx + 1).Trim();
                if (k == "enabled") Enabled = v == "1";
                else if (k == "killSwitch") KillSwitchEnabled = v == "1";
                else if (k == "strictMode") StrictMode = v == "1";
                else if (k == "suspendProcess") SuspendProcessEnabled = v != "0";
            }
        }
        catch {}
    }

    private void SaveConfig()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var sb = new StringBuilder();
            sb.AppendLine("enabled=" + (Enabled ? "1" : "0"));
            sb.AppendLine("killSwitch=" + (KillSwitchEnabled ? "1" : "0"));
            sb.AppendLine("strictMode=" + (StrictMode ? "1" : "0"));
            sb.AppendLine("suspendProcess=" + (SuspendProcessEnabled ? "1" : "0"));
            File.WriteAllText(ConfigFile, sb.ToString(), Encoding.UTF8);
        }
        catch {}
    }

    private void LoadManifest()
    {
        _managedFiles.Clear();
        _managedDirs.Clear();
        try
        {
            if (!File.Exists(ManifestFile)) return;
            foreach (var line in File.ReadAllLines(ManifestFile, Encoding.UTF8))
            {
                if (line.StartsWith("FILE=", StringComparison.Ordinal))
                    _managedFiles.Add(line.Substring(5));
                else if (line.StartsWith("DIR=", StringComparison.Ordinal))
                    _managedDirs.Add(line.Substring(4));
            }
        }
        catch {}
    }

    private void SaveManifest()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var sb = new StringBuilder();
            for (var i = 0; i < _managedFiles.Count; i++) sb.AppendLine("FILE=" + _managedFiles[i]);
            for (var i = 0; i < _managedDirs.Count; i++) sb.AppendLine("DIR=" + _managedDirs[i]);
            File.WriteAllText(ManifestFile, sb.ToString(), Encoding.UTF8);
        }
        catch {}
    }

    private static List<TrapDef> CandidateTraps()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new List<TrapDef>
        {
            // Browser Ghost Profiles (placed strictly in unused profile dirs, never touching Local State / Default)
            new TrapDef
            {
                Label = "Chrome Ghost Profile",
                RootGuardDir = Path.Combine(local, "Google", "Chrome", "User Data", "Profile 99"),
                FilePath = Path.Combine(local, "Google", "Chrome", "User Data", "Profile 99", "Login Data"),
                Kind = "sqlite",
            },
            new TrapDef
            {
                Label = "Edge Ghost Profile",
                RootGuardDir = Path.Combine(local, "Microsoft", "Edge", "User Data", "Profile 99"),
                FilePath = Path.Combine(local, "Microsoft", "Edge", "User Data", "Profile 99", "Login Data"),
                Kind = "sqlite",
            },
            new TrapDef
            {
                Label = "Brave Ghost Profile",
                RootGuardDir = Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data", "Profile 99"),
                FilePath = Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data", "Profile 99", "Login Data"),
                Kind = "sqlite",
            },
            new TrapDef
            {
                Label = "Vivaldi Ghost Profile",
                RootGuardDir = Path.Combine(local, "Vivaldi", "User Data", "Profile 99"),
                FilePath = Path.Combine(local, "Vivaldi", "User Data", "Profile 99", "Login Data"),
                Kind = "sqlite",
            },
            new TrapDef
            {
                Label = "Firefox Ghost Profile",
                RootGuardDir = Path.Combine(roaming, "Mozilla", "Firefox", "Profiles", "99decoy.default-release"),
                FilePath = Path.Combine(roaming, "Mozilla", "Firefox", "Profiles", "99decoy.default-release", "logins.json"),
                Kind = "fflogins",
            },
            new TrapDef
            {
                Label = "Opera Stable",
                RootGuardDir = Path.Combine(roaming, "Opera Software", "Opera Stable"),
                FilePath = Path.Combine(roaming, "Opera Software", "Opera Stable", "Login Data"),
                Kind = "sqlite",
            },
            new TrapDef
            {
                Label = "Opera GX",
                RootGuardDir = Path.Combine(roaming, "Opera Software", "Opera GX Stable"),
                FilePath = Path.Combine(roaming, "Opera Software", "Opera GX Stable", "Login Data"),
                Kind = "sqlite",
            },
            // Unused Crypto Wallets
            new TrapDef
            {
                Label = "Exodus Wallet",
                RootGuardDir = Path.Combine(roaming, "Exodus"),
                FilePath = Path.Combine(roaming, "Exodus", "exodus.wallet", "seed.seco"),
                Kind = "seco",
            },
            new TrapDef
            {
                Label = "Atomic Wallet",
                RootGuardDir = Path.Combine(roaming, "atomic"),
                FilePath = Path.Combine(roaming, "atomic", "Local Storage", "leveldb", "000005.ldb"),
                Kind = "ldb",
            },
            new TrapDef
            {
                Label = "Electrum Wallet",
                RootGuardDir = Path.Combine(roaming, "Electrum"),
                FilePath = Path.Combine(roaming, "Electrum", "wallets", "default_wallet"),
                Kind = "json",
            },
            new TrapDef
            {
                Label = "Coinomi Wallet",
                RootGuardDir = Path.Combine(local, "Coinomi"),
                FilePath = Path.Combine(local, "Coinomi", "Coinomi", "wallets", "default.wallet"),
                Kind = "seco",
            },
            new TrapDef
            {
                Label = "Guarda Wallet",
                RootGuardDir = Path.Combine(roaming, "Guarda"),
                FilePath = Path.Combine(roaming, "Guarda", "Local Storage", "leveldb", "000005.ldb"),
                Kind = "ldb",
            },
            // Unused Messaging & FTP Clients
            new TrapDef
            {
                Label = "Discord PTB",
                RootGuardDir = Path.Combine(roaming, "discordptb"),
                FilePath = Path.Combine(roaming, "discordptb", "Local Storage", "leveldb", "000005.ldb"),
                Kind = "ldb",
            },
            new TrapDef
            {
                Label = "Discord Canary",
                RootGuardDir = Path.Combine(roaming, "discordcanary"),
                FilePath = Path.Combine(roaming, "discordcanary", "Local Storage", "leveldb", "000005.ldb"),
                Kind = "ldb",
            },
            new TrapDef
            {
                Label = "Discord Dev",
                RootGuardDir = Path.Combine(roaming, "discorddevelopment"),
                FilePath = Path.Combine(roaming, "discorddevelopment", "Local Storage", "leveldb", "000005.ldb"),
                Kind = "ldb",
            },
            new TrapDef
            {
                Label = "FileZilla",
                RootGuardDir = Path.Combine(roaming, "FileZilla"),
                FilePath = Path.Combine(roaming, "FileZilla", "recentservers.xml"),
                Kind = "xml",
            },
            // Session / account stores that stealers sweep (only planted when the app is absent)
            new TrapDef
            {
                Label = "Telegram Session",
                RootGuardDir = Path.Combine(roaming, "Telegram Desktop"),
                FilePath = Path.Combine(roaming, "Telegram Desktop", "tdata", "key_datas"),
                Kind = "seco",
            },
            new TrapDef
            {
                Label = "Signal Desktop",
                RootGuardDir = Path.Combine(roaming, "Signal"),
                FilePath = Path.Combine(roaming, "Signal", "config.json"),
                Kind = "text",
                Content = "{\r\n  \"key\": \"" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") + "\"\r\n}",
            },
            new TrapDef
            {
                Label = "Minecraft Accounts",
                RootGuardDir = Path.Combine(roaming, ".minecraft"),
                FilePath = Path.Combine(roaming, ".minecraft", "launcher_accounts.json"),
                Kind = "text",
                Content = "{\"accounts\":{\"" + Guid.NewGuid().ToString("N") + "\":{\"accessToken\":\"eyJhbGciOiJIUzI1NiJ9." +
                          Convert.ToBase64String(Guid.NewGuid().ToByteArray()) + "\",\"type\":\"Xbox\",\"username\":\"player@outlook.com\"}}}",
            },
            new TrapDef
            {
                Label = "Epic Games Login",
                RootGuardDir = Path.Combine(local, "EpicGamesLauncher"),
                FilePath = Path.Combine(local, "EpicGamesLauncher", "Saved", "Config", "Windows", "GameUserSettings.ini"),
                Kind = "text",
                Content = "[RememberMe]\r\nEnable=True\r\nData=" + Convert.ToBase64String(Guid.NewGuid().ToByteArray()) +
                          Convert.ToBase64String(Guid.NewGuid().ToByteArray()) + "\r\n",
            },
            new TrapDef
            {
                Label = "Battle.net",
                RootGuardDir = Path.Combine(roaming, "Battle.net"),
                FilePath = Path.Combine(roaming, "Battle.net", "Battle.net.config"),
                Kind = "text",
                Content = "{\"Client\":{\"SavedAccountNames\":\"player@outlook.com\",\"AutoLogin\":\"true\"}}",
            },
            new TrapDef
            {
                Label = "OpenVPN Profile",
                RootGuardDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OpenVPN"),
                FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OpenVPN", "config", "client.ovpn"),
                Kind = "text",
                Content = "client\r\ndev tun\r\nproto udp\r\nremote vpn.decoy-gateway.net 1194\r\nauth-user-pass\r\n<ca>\r\n-----BEGIN CERTIFICATE-----\r\nMIIB" +
                          Convert.ToBase64String(Guid.NewGuid().ToByteArray()) + "\r\n-----END CERTIFICATE-----\r\n</ca>\r\n",
            },
            // Hidden Ransomware Canary Documents (write/delete-only oplock trigger; zero false alarms on reads)
            new TrapDef
            {
                Label = "Ransomware Canary (Documents)",
                RootGuardDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "~ib_vault_doc_01.docx"),
                FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "~ib_vault_doc_01.docx"),
                Kind = "docx",
                IsRansomCanary = true,
            },
            new TrapDef
            {
                Label = "Ransomware Canary (Desktop)",
                RootGuardDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "~ib_vault_sheet_02.xlsx"),
                FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "~ib_vault_sheet_02.xlsx"),
                Kind = "xlsx",
                IsRansomCanary = true,
            },
            new TrapDef
            {
                Label = "Ransomware Canary (Pictures)",
                RootGuardDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "~ib_vault_img_03.jpg"),
                FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "~ib_vault_img_03.jpg"),
                Kind = "jpg",
                IsRansomCanary = true,
            },
            // Hidden File-Grabber KeePass Vault Decoy (R|H|W oplock: triggers on first READ)
            new TrapDef
            {
                Label = "KeePass Vault Decoy (File Grabber)",
                RootGuardDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "~ib_keepass_backup.kdbx"),
                FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "~ib_keepass_backup.kdbx"),
                Kind = "kdbx",
                IsRansomCanary = false,
            },
        };
    }

    private static bool IsExclusiveIntelByteDecoy(TrapDef def)
    {
        if (def == null || string.IsNullOrEmpty(def.FilePath)) return false;
        var low = def.FilePath.Replace('/', '\\').ToLowerInvariant();
        if (low.IndexOf("\\profile 99\\", StringComparison.Ordinal) >= 0) return true;
        if (low.IndexOf("\\99decoy.default-release\\", StringComparison.Ordinal) >= 0) return true;
        var fn = Path.GetFileName(low);
        if (fn.StartsWith("~ib_", StringComparison.Ordinal)) return true;
        return false;
    }

    // Detects orphaned IntelByte bait files left behind if traps.manifest was reset or
    // lost across updates, without ever touching a real user wallet/app folder.
    private static bool IsIntelByteBaitFile(string filePath)
    {
        try
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
            var fi = new FileInfo(filePath);
            if (fi.Length == 0 || fi.Length > 8192) return false;
            var raw = File.ReadAllBytes(filePath);
            var text = Encoding.ASCII.GetString(raw);
            if (text.IndexOf("vault.decoy.91@gmail.com", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("decoy.session@example.com", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("exodus-wallet-v2", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("decoy-vault.internal", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("vpn.decoy-gateway.net", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("\"encrypted_key\":\"RFBBUEk=\"", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("d9a21f4e-7b23-4e8a-9c12-1a2b3c4d5e6f", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("player@outlook.com", StringComparison.Ordinal) >= 0 &&
                (fi.Attributes & FileAttributes.Hidden) != 0) return true;
            if ((fi.Attributes & FileAttributes.Hidden) != 0 &&
                (text.IndexOf("[RememberMe]\r\nEnable=True\r\nData=", StringComparison.Ordinal) >= 0 ||
                 (text.IndexOf("\"key\": \"", StringComparison.Ordinal) >= 0 && fi.Length < 120)))
                return true;
            return false;
        }
        catch { return false; }
    }

    private bool DeployTraps()
    {
        var createdAny = false;
        var defs = CandidateTraps();
        var activeTraps = new List<TrapDef>();
        _deployNotes.Clear();

        foreach (var def in defs)
        {
            var alreadyManaged = ContainsIgnoreCase(_managedFiles, def.FilePath);
            if (!alreadyManaged && !IsExclusiveIntelByteDecoy(def) && !IsIntelByteBaitFile(def.FilePath))
            {
                // Safety rule: NEVER touch an existing real user app folder!
                if (Directory.Exists(def.RootGuardDir) || File.Exists(def.FilePath))
                {
                    _deployNotes.Add("SKIP  " + def.Label + " | real app/folder exists: " + def.RootGuardDir);
                    continue;
                }
            }

            try
            {
                if (!File.Exists(def.FilePath))
                {
                    CreateTrackedDirs(def.FilePath);
                    if (def.Kind == "text") File.WriteAllText(def.FilePath, def.Content ?? "", Encoding.UTF8);
                    else WriteBaitFile(def.FilePath, def.Kind);
                    HideAndExcludeIndex(def.FilePath);
                    if (ContainsIgnoreCase(_managedDirs, def.RootGuardDir))
                        HideAndExcludeIndex(def.RootGuardDir);
                    if (!ContainsIgnoreCase(_managedFiles, def.FilePath))
                        _managedFiles.Add(def.FilePath);
                    createdAny = true;
                }
                else
                {
                    // Re-adopt orphaned IntelByte decoy so cleanup & tracking stay consistent
                    if (!ContainsIgnoreCase(_managedFiles, def.FilePath))
                        _managedFiles.Add(def.FilePath);
                    if (!def.IsRansomCanary && !string.IsNullOrEmpty(def.RootGuardDir) && Directory.Exists(def.RootGuardDir))
                    {
                        var cur = Path.GetDirectoryName(def.FilePath);
                        while (!string.IsNullOrEmpty(cur))
                        {
                            if (!ContainsIgnoreCase(_managedDirs, cur)) _managedDirs.Add(cur);
                            if (string.Equals(cur.TrimEnd('\\'), def.RootGuardDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
                            cur = Path.GetDirectoryName(cur);
                        }
                    }
                }
                activeTraps.Add(def);
            }
            catch (Exception ex)
            {
                _deployNotes.Add("FAIL  " + def.Label + " | " + def.FilePath + " | " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        SaveManifest();
        lock (_lock)
        {
            DisposeSlotsLocked();
            foreach (var d in activeTraps)
            {
                _slots.Add(new ArmedSlot
                {
                    Label = d.Label,
                    Path = d.FilePath,
                    IsRansomCanary = d.IsRansomCanary,
                    Event = new ManualResetEvent(false),
                });
            }
        }
        return createdAny;
    }

    private void CreateTrackedDirs(string filePath)
    {
        var chain = new List<string>();
        var cur = Path.GetDirectoryName(filePath);
        while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
        {
            chain.Add(cur);
            cur = Path.GetDirectoryName(cur);
        }
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            Directory.CreateDirectory(chain[i]);
            HideAndExcludeIndex(chain[i]);
            if (!ContainsIgnoreCase(_managedDirs, chain[i]))
                _managedDirs.Add(chain[i]);
        }
    }

    private static void HideAndExcludeIndex(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            File.SetAttributes(path, attrs | FileAttributes.Hidden | FileAttributes.NotContentIndexed);
        }
        catch {}
    }

    private static void WriteBaitFile(string path, string kind)
    {
        var rng = new Random(path.GetHashCode() ^ Environment.TickCount);
        if (kind == "sqlite")
        {
            // Valid SQLite 3 header (100 bytes) + realistic logins table structure strings
            var buf = new byte[4096];
            var hdr = Encoding.ASCII.GetBytes("SQLite format 3\0");
            Array.Copy(hdr, 0, buf, 0, hdr.Length);
            buf[16] = 0x10; buf[17] = 0x00; // page size 4096
            buf[18] = 1; buf[19] = 1; buf[21] = 64; buf[22] = 32; buf[23] = 32;
            buf[27] = 1; buf[31] = 1;
            var bait = Encoding.UTF8.GetBytes(
                "CREATE TABLE logins (origin_url VARCHAR, username_value VARCHAR, password_value BLOB);" +
                "https://accounts.google.com|vault.decoy.91@gmail.com|v10" + RandomHex(rng, 48));
            Array.Copy(bait, 0, buf, 128, Math.Min(bait.Length, buf.Length - 128));
            File.WriteAllBytes(path, buf);
        }
        else if (kind == "ldb")
        {
            var fakeToken = Convert.ToBase64String(RandomBytes(rng, 64));
            var content = "token\0\"dQw4w9WgXcQ:" + fakeToken + "\"\0email\0\"decoy.session@example.com\"\0";
            File.WriteAllText(path, content, Encoding.UTF8);
        }
        else if (kind == "seco")
        {
            var buf = new byte[2048];
            var hdr = Encoding.ASCII.GetBytes("SECO\0\0\0\0exodus-wallet-v2");
            Array.Copy(hdr, 0, buf, 0, hdr.Length);
            var body = RandomBytes(rng, 512);
            Array.Copy(body, 0, buf, 64, body.Length);
            File.WriteAllBytes(path, buf);
        }
        else if (kind == "fflogins")
        {
            var json = "{\"nextId\":2,\"logins\":[{\"id\":1,\"hostname\":\"https://accounts.google.com\"," +
                "\"httpRealm\":null,\"formSubmitURL\":\"https://accounts.google.com\"," +
                "\"usernameField\":\"identifier\",\"passwordField\":\"Passwd\"," +
                "\"encryptedUsername\":\"MDIEEPgAAAAAAAAAAAAAAAAAAAEwFAYIKoZIhvcNAwcECJ" + RandomHex(rng, 24) + "\"," +
                "\"encryptedPassword\":\"MDoEEPgAAAAAAAAAAAAAAAAAAAEwFAYIKoZIhvcNAwcECK" + RandomHex(rng, 32) + "\"," +
                "\"guid\":\"{d9a21f4e-7b23-4e8a-9c12-1a2b3c4d5e6f}\",\"encType\":1," +
                "\"timeCreated\":1710000000000,\"timeLastUsed\":1710000000000,\"timePasswordChanged\":1710000000000,\"timesUsed\":3}]," +
                "\"potentiallyVulnerablePasswords\":[],\"dismissedBreachAlertsByLoginGUID\":{},\"version\":3}";
            File.WriteAllText(path, json, Encoding.UTF8);
        }
        else if (kind == "xml")
        {
            var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
                "<FileZilla3 version=\"3.66.5\" platform=\"windows\">\r\n" +
                "\t<RecentServers>\r\n" +
                "\t\t<Server>\r\n" +
                "\t\t\t<Host>decoy-vault.internal</Host>\r\n" +
                "\t\t\t<Port>22</Port>\r\n" +
                "\t\t\t<Protocol>1</Protocol>\r\n" +
                "\t\t\t<User>backup_ops</User>\r\n" +
                "\t\t\t<Pass encoding=\"base64\">ZGVjb3lfZmFrZV9wYXNz</Pass>\r\n" +
                "\t\t</Server>\r\n" +
                "\t</RecentServers>\r\n" +
                "</FileZilla3>\r\n";
            File.WriteAllText(path, xml, Encoding.UTF8);
        }
        else if (kind == "docx" || kind == "xlsx")
        {
            var buf = new byte[2048];
            // Valid ZIP/OOXML local file header (PK\x03\x04)
            buf[0] = 0x50; buf[1] = 0x4B; buf[2] = 0x03; buf[3] = 0x04;
            var meta = Encoding.ASCII.GetBytes("[Content_Types].xml");
            Array.Copy(meta, 0, buf, 30, meta.Length);
            var body = RandomBytes(rng, 512);
            Array.Copy(body, 0, buf, 128, body.Length);
            File.WriteAllBytes(path, buf);
        }
        else if (kind == "jpg")
        {
            var buf = new byte[2048];
            // Valid JPEG JFIF header + EOI marker
            buf[0] = 0xFF; buf[1] = 0xD8; buf[2] = 0xFF; buf[3] = 0xE0;
            buf[4] = 0x00; buf[5] = 0x10;
            var jfif = Encoding.ASCII.GetBytes("JFIF\0");
            Array.Copy(jfif, 0, buf, 6, jfif.Length);
            var body = RandomBytes(rng, 512);
            Array.Copy(body, 0, buf, 32, body.Length);
            buf[buf.Length - 2] = 0xFF; buf[buf.Length - 1] = 0xD9;
            File.WriteAllBytes(path, buf);
        }
        else if (kind == "kdbx")
        {
            var buf = new byte[1024];
            // Valid KeePass 2.x KDBX magic header (03 D9 A2 9A 67 FB 4B B5) + version 3.1
            buf[0] = 0x03; buf[1] = 0xD9; buf[2] = 0xA2; buf[3] = 0x9A;
            buf[4] = 0x67; buf[5] = 0xFB; buf[6] = 0x4B; buf[7] = 0xB5;
            buf[8] = 0x01; buf[9] = 0x00; buf[10] = 0x03; buf[11] = 0x00;
            var body = RandomBytes(rng, 512);
            Array.Copy(body, 0, buf, 32, body.Length);
            File.WriteAllBytes(path, buf);
        }
        else
        {
            File.WriteAllText(path, "{\"os_crypt\":{\"encrypted_key\":\"RFBBUEk=\"}}", Encoding.UTF8);
        }
    }

    private static byte[] RandomBytes(Random rng, int len)
    {
        var b = new byte[len];
        rng.NextBytes(b);
        return b;
    }

    private static string RandomHex(Random rng, int chars)
    {
        const string hex = "0123456789abcdef";
        var sb = new StringBuilder(chars);
        for (var i = 0; i < chars; i++) sb.Append(hex[rng.Next(16)]);
        return sb.ToString();
    }

    private void RemoveTraps()
    {
        foreach (var f in _managedFiles.ToArray())
        {
            try
            {
                if (File.Exists(f))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                    File.Delete(f);
                }
            }
            catch {}
        }
        _managedFiles.Clear();

        // Remove empty managed dirs deepest-first
        _managedDirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
        foreach (var d in _managedDirs.ToArray())
        {
            try
            {
                if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0)
                    Directory.Delete(d, false);
            }
            catch {}
        }
        _managedDirs.Clear();
        try { if (File.Exists(ManifestFile)) File.Delete(ManifestFile); } catch {}
    }

    private static bool ContainsIgnoreCase(List<string> list, string val)
    {
        for (var i = 0; i < list.Count; i++)
            if (string.Equals(list[i], val, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // -------------------------------------------------------------------------
    // NTFS R|W|H Oplock Watcher Thread (0% CPU, <1ms read detection)
    // -------------------------------------------------------------------------

    private void StartWatcher(int warmupMs)
    {
        StopWatcher(false);
        _stopEvent = new ManualResetEvent(false);
        LastStatus = warmupMs > 1000 ? "Arming traps (Defender warmup)…" : "Arming traps…";
        NotifyChanged();

        _watchThread = new Thread(delegate() { WatchLoop(warmupMs); })
        {
            IsBackground = true,
            Name = "IntelByte-Honeypot",
        };
        _watchThread.Start();

        // DevTools-port guard polls fast on its own thread: a cookie dump over CDP
        // finishes in well under a second, so the 350ms honeypot loop is too slow.
        var stop = _stopEvent;
        _cdpThread = new Thread(delegate() { CdpLoop(stop, warmupMs); })
        {
            IsBackground = true,
            Name = "IntelByte-CdpGuard",
            Priority = ThreadPriority.AboveNormal,
        };
        _cdpThread.Start();

        // Clipboard clipper: event-driven (WM_CLIPBOARDUPDATE), so a swap that happens
        // within milliseconds of the copy is still seen as two separate changes.
        try { _clipListener = ClipboardListener.Start(delegate { if (Enabled) CheckClipboardClipper(); }); }
        catch { _clipListener = null; }
    }

    private void StopWatcher(bool clearSlots)
    {
        var ev = _stopEvent;
        if (ev != null) { try { ev.Set(); } catch {} }
        var t = _watchThread;
        if (t != null && t.IsAlive) { try { t.Join(1500); } catch {} }
        _watchThread = null;
        var ct = _cdpThread;
        if (ct != null && ct.IsAlive) { try { ct.Join(1500); } catch {} }
        _cdpThread = null;
        var cl = _clipListener;
        _clipListener = null;
        if (cl != null) { try { cl.Stop(); } catch {} }
        if (clearSlots)
        {
            lock (_lock) { DisposeSlotsLocked(); }
        }
        if (ev != null) { try { ev.Dispose(); } catch {} }
        _stopEvent = null;
    }

    private void DisposeSlotsLocked()
    {
        for (var i = 0; i < _slots.Count; i++)
            _slots[i].Dispose();
        _slots.Clear();
    }

    private bool ArmSlot(ArmedSlot slot)
    {
        slot.ReleaseHandle();
        if (!File.Exists(slot.Path)) { slot.LastError = "file missing"; slot.ArmFailures++; return false; }
        var h = CreateFile(slot.Path, GenericRead, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (h == null || h.IsInvalid)
        {
            slot.LastError = "open failed (win32 " + Marshal.GetLastWin32Error() + ")";
            slot.ArmFailures++;
            return false;
        }

        slot.Event.Reset();
        slot.EnsureBuffers();
        Marshal.StructureToPtr(new NativeOverlapped
        {
            EventHandle = slot.Event.SafeWaitHandle.DangerousGetHandle(),
        }, slot.OvPtr, false);
        var inp = new OplockIn
        {
            StructureVersion = 1,
            StructureLength = (ushort)Marshal.SizeOf(typeof(OplockIn)),
            // Ransomware Canaries use R|H (1|2): NEVER breaks on read-only scans, breaks instantly on WRITE/DELETE/RENAME!
            // Stealer Decoys use R|H|W (1|2|4): breaks on ANY read!
            RequestedOplockLevel = slot.IsRansomCanary ? (uint)(1 | 2) : (uint)(1 | 2 | 4),
            Flags = 1, // REQUEST_OPLOCK_INPUT_FLAG_REQUEST
        };
        uint br;
        var ok = DeviceIoControl(
            h, FsctlRequestOplock, ref inp, inp.StructureLength,
            slot.OutPtr, Marshal.SizeOf(typeof(OplockOut)), out br, slot.OvPtr);
        var err = Marshal.GetLastWin32Error();
        // On Windows 11 cloud/filter-backed folders (e.g. OneDrive cldflt.sys), R|H|W (1|2|4) can return
        // ERROR_OPLOCK_NOT_GRANTED (300) or ERROR_INVALID_PARAMETER (87); retry once with R|H (1|2).
        if (!ok && err != ErrorIoPending && !slot.IsRansomCanary && (err == 300 || err == 87 || err == 50))
        {
            slot.Event.Reset();
            slot.EnsureBuffers();
            Marshal.StructureToPtr(new NativeOverlapped
            {
                EventHandle = slot.Event.SafeWaitHandle.DangerousGetHandle(),
            }, slot.OvPtr, false);
            inp.RequestedOplockLevel = 1 | 2;
            ok = DeviceIoControl(
                h, FsctlRequestOplock, ref inp, inp.StructureLength,
                slot.OutPtr, Marshal.SizeOf(typeof(OplockOut)), out br, slot.OvPtr);
            err = Marshal.GetLastWin32Error();
        }
        if (!ok && err != ErrorIoPending)
        {
            slot.LastError = "oplock not granted (win32 " + err + ")";
            slot.ArmFailures++;
            h.Close();
            h.Dispose();
            return false;
        }
        slot.LastError = null;
        slot.Handle = h;
        slot.Pending = !ok; // ERROR_IO_PENDING: kernel still owns OvPtr/OutPtr
        slot.Armed = true;
        return true;
    }

    // A decoy whose oplock can't be (re)granted — usually because the process that
    // broke it (an AV scan) still has the file open — must be retried, otherwise the
    // trap silently stays dead for the rest of the session.
    private const int RearmRetryMs = 2000;

    private static readonly string StatusFile = Path.Combine(DataDir, "traps.status");
    private static readonly string LoopFile = Path.Combine(DataDir, "traps.loop");
    private volatile string _stage = "init";
    private int _stageTick = Environment.TickCount;
    private System.Threading.Timer _loopWatch;

    private void Stage(string name) { _stage = name; _stageTick = Environment.TickCount; }

    // Out-of-band watchdog: shows which step the trap loop is in and for how long,
    // so a stalled loop is visible (and diagnosable) instead of silently dead.
    private void StartLoopWatch()
    {
        if (_loopWatch != null) return;
        _loopWatch = new System.Threading.Timer(delegate
        {
            try
            {
                var age = unchecked(Environment.TickCount - _stageTick);
                File.WriteAllText(LoopFile, DateTime.Now.ToString("HH:mm:ss") + " stage=" + _stage + " for " + age + "ms" +
                    (age > 5000 ? "  STALLED" : ""));
            }
            catch {}
        }, null, 1000, 2000);
    }
    private int _lastHealthTick;

    // Human-readable trap health: which decoys are armed, which are dead and why.
    private void WriteTrapHealth(ArmedSlot[] slots, bool force)
    {
        var now = Environment.TickCount;
        if (!force && _lastHealthTick != 0 && unchecked(now - _lastHealthTick) < 3000) return;
        _lastHealthTick = now;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("updated=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " armed=" + CountArmed(slots) + "/" + slots.Length + " os=" + Environment.OSVersion.VersionString);
            for (var i = 0; i < slots.Length; i++)
            {
                var sl = slots[i];
                sb.Append(sl.Armed ? "ARMED " : "DEAD  ").Append(sl.Label).Append(" | ").Append(sl.Path);
                if (sl.Armed && sl.OvPtr != IntPtr.Zero)
                {
                    // OVERLAPPED.Internal holds the NTSTATUS: 0x103 = STATUS_PENDING (oplock really held)
                    var st = Marshal.ReadIntPtr(sl.OvPtr).ToInt64();
                    var ev = false;
                    try { ev = sl.Event != null && sl.Event.WaitOne(0); } catch {}
                    sb.Append(" | io=0x").Append(st.ToString("X")).Append(ev ? " event=SET" : "");
                }
                if (!sl.Armed && sl.LastError != null) sb.Append(" | ").Append(sl.LastError).Append(" x").Append(sl.ArmFailures);
                if (sl.LastBreakUtc != DateTime.MinValue)
                    sb.Append(" | last hit ").Append(sl.LastBreakUtc.ToLocalTime().ToString("HH:mm:ss")).Append(" by ").Append(sl.LastBreaker ?? "?");
                sb.AppendLine();
            }
            for (var i = 0; i < _deployNotes.Count; i++)
                sb.AppendLine(_deployNotes[i]);
            File.WriteAllText(StatusFile, sb.ToString(), Encoding.UTF8);
        }
        catch {}
    }

    private static int CountArmed(ArmedSlot[] slots)
    {
        var n = 0;
        for (var i = 0; i < slots.Length; i++) if (slots[i].Armed) n++;
        return n;
    }

    private void WatchLoop(int warmupMs)
    {
        try
        {
            WatchLoopCore(warmupMs);
        }
        catch (Exception ex)
        {
            try
            {
                LastStatus = "Trap watcher error: " + ex.Message;
                File.WriteAllText(StatusFile, "WATCHLOOP_FATAL " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + ex.ToString(), Encoding.UTF8);
            }
            catch {}
            NotifyChanged();
        }
    }

    private void WatchLoopCore(int warmupMs)
    {
        StartLoopWatch();
        if (warmupMs > 0 && _stopEvent.WaitOne(warmupMs)) return;

        ArmedSlot[] slots;
        lock (_lock) { slots = _slots.ToArray(); }
        if (slots.Length == 0)
        {
            ArmedCount = 0;
            WriteTrapHealth(slots, true);
            NetGuardClient.ConfigureVaultGuard(Enabled, KillSwitchEnabled, SuspendProcessEnabled, "");
            LastStatus = "Vault Guard armed · no unused decoy paths";
            NotifyChanged();
            while (!_disposed && _stopEvent != null && !_stopEvent.WaitOne(350))
            {
                PollAndEmitVaultAlerts();
                CheckDiscordCoreIntegrity();
            }
            return;
        }

        var armed = 0;
        for (var i = 0; i < slots.Length; i++)
            if (ArmSlot(slots[i])) armed++;
            else slots[i].RearmAfterUtc = DateTime.UtcNow.AddMilliseconds(RearmRetryMs);

        ArmedCount = armed;
        LastStatus = armed + " traps + Vault/Ransom/Persist/Clipper Guard armed";
        NotifyChanged();
        WriteTrapHealth(slots, true);
        CapturePersistenceBaseline();
        _guardWasUp = false;
        _guardDownAlerted = false;
        _lastWatchdogTick = Environment.TickCount;
        _lastClipSeq = GetClipboardSequenceNumber();
        _lastClipCryptoAddr = null;
        NetGuardClient.ConfigureVaultGuard(Enabled, KillSwitchEnabled, SuspendProcessEnabled, GetActiveSlotPathsJoined());
        NotifyChanged();

        while (!_disposed && _stopEvent != null && !_stopEvent.WaitOne(0))
        {
            Stage("poll-vault"); PollAndEmitVaultAlerts();
            Stage("persistence"); CheckPersistenceChanges();
            Stage("guard-watchdog"); CheckGuardWatchdog();
            Stage("clipboard"); CheckClipboardClipper();
            Stage("discord"); CheckDiscordCoreIntegrity();
            Stage("health"); WriteTrapHealth(slots, false);
            Stage("rearm");
            var nowLoop = DateTime.UtcNow;
            var nextRearmWaitMs = 350;
            var handles = new List<WaitHandle>();
            var map = new List<ArmedSlot>();
            var prevArmedCount = ArmedCount;
            handles.Add(_stopEvent);
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Armed && slots[i].RearmAfterUtc != DateTime.MinValue)
                {
                    var rem = (slots[i].RearmAfterUtc - nowLoop).TotalMilliseconds;
                    if (rem <= 0)
                    {
                        slots[i].RearmAfterUtc = DateTime.MinValue;
                        if (!ArmSlot(slots[i]))
                            slots[i].RearmAfterUtc = nowLoop.AddMilliseconds(RearmRetryMs);
                        ArmedCount = CountArmed(slots);
                    }
                    else
                    {
                        var m = Math.Max(50, (int)Math.Ceiling(rem));
                        if (m < nextRearmWaitMs) nextRearmWaitMs = m;
                    }
                }
                if (slots[i].Armed && slots[i].Event != null)
                {
                    handles.Add(slots[i].Event);
                    map.Add(slots[i]);
                }
            }
            if (ArmedCount != prevArmedCount)
            {
                LastStatus = ArmedCount + " traps + Vault/Ransom/Persist/Clipper Guard armed";
                WriteTrapHealth(slots, true);
                NotifyChanged();
            }
            if (map.Count == 0 && handles.Count == 1)
            {
                if (_stopEvent.WaitOne(350)) break;
                for (var i = 0; i < slots.Length; i++)
                {
                    if (slots[i].RearmAfterUtc == DateTime.MinValue && !ArmSlot(slots[i]))
                        slots[i].RearmAfterUtc = DateTime.UtcNow.AddMilliseconds(RearmRetryMs);
                }
                var nowArmed = CountArmed(slots);
                if (nowArmed != ArmedCount)
                {
                    ArmedCount = nowArmed;
                    LastStatus = ArmedCount + " traps + Vault/Ransom/Persist/Clipper Guard armed";
                    WriteTrapHealth(slots, true);
                    NotifyChanged();
                }
                continue;
            }

            Stage("wait");
            var idx = WaitHandle.WaitAny(handles.ToArray(), nextRearmWaitMs);
            Stage("oplock-break");
            if (idx == 0) break;
            if (idx == WaitHandle.WaitTimeout) continue;
            var hitSlot = map[idx - 1];
            HandleOplockBreak(hitSlot);
            hitSlot.RearmAfterUtc = DateTime.UtcNow.AddMilliseconds(1800);
        }
    }

    // -------------------------------------------------------------------------
    // DevTools (CDP) port guard loop — see CdpGuard.cs
    // -------------------------------------------------------------------------
    private void CdpLoop(ManualResetEvent stop, int warmupMs)
    {
        try
        {
            if (warmupMs > 0 && stop.WaitOne(warmupMs)) return;
            while (!_disposed && !stop.WaitOne(120))
            {
                List<CdpHit> hits;
                try { hits = CdpPortGuard.Scan(); }
                catch { continue; }
                for (var i = 0; i < hits.Count; i++) EmitCdpHit(hits[i]);
            }
        }
        catch (ObjectDisposedException) {}
    }

    private void EmitCdpHit(CdpHit h)
    {
        var info = h.Process;
        var susp = false;
        var freezeKey = (info != null && info.Pid > 4)
            ? (info.Pid + ":" + NetGuard.ProcessCreateTime(info.Pid))
            : null;
        if (h.Silent)
        {
            // already alerted for this client: freeze at most once per (pid, createTime) so we
            // never stack suspend counts or flood guard-actions.log every 15s.
            if (SuspendProcessEnabled && info != null && info.Pid > 4 && !info.IsAllowlisted && freezeKey != null)
            {
                var needFreeze = false;
                lock (_cdpFrozen)
                {
                    if (_cdpFrozen.Count > 128) _cdpFrozen.Clear();
                    needFreeze = _cdpFrozen.Add(freezeKey);
                }
                if (needFreeze) NetGuardClient.SuspendProcess(info.Pid);
            }
            return;
        }
        if (SuspendProcessEnabled)
        {
            if (h.KillPid > 4) NetGuardClient.KillProcess(h.KillPid);
            if (info != null && info.Pid > 4 && info.Pid != h.KillPid && !info.IsAllowlisted)
            {
                susp = NetGuardClient.SuspendProcess(info.Pid);
                if (susp && freezeKey != null)
                {
                    lock (_cdpFrozen)
                    {
                        if (_cdpFrozen.Count > 128) _cdpFrozen.Clear();
                        _cdpFrozen.Add(freezeKey);
                    }
                }
            }
            else if (h.KillPid > 4)
                susp = true;
        }
        var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();
        TriggerCount++;
        LastStatus = netCut
            ? "ALERT: " + h.Label + " blocked — internet severed!"
            : "ALERT: " + h.Label + " blocked!";
        NotifyChanged();
        if (TrapTriggered != null)
        {
            TrapTriggered(this, new TrapEventArgs
            {
                TrapLabel = h.Label,
                TrapPath = h.Target,
                ProcessInfo = info,
                NetworkCut = netCut,
                ProcessSuspended = susp,
                IsTest = false,
                Timestamp = DateTime.Now,
                Reason = h.Reason,
            });
        }
    }

    // -------------------------------------------------------------------------
    // Discord client integrity (token-grabber injection)
    // Stock discord_desktop_core\index.js is a one-liner that loads core.asar.
    // Token grabbers append JS there so they re-steal the token on every launch,
    // even after the original malware is gone and the password was changed.
    // -------------------------------------------------------------------------
    private const string DiscordCoreStock = "module.exports = require('./core.asar');";

    private static bool IsDiscordCoreClean(string content)
    {
        var lines = content.Replace("\r", "").Split('\n');
        var sawCore = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var l = lines[i].Trim();
            if (l.Length == 0) continue;
            var compact = l.Replace(" ", "").Replace("\"", "'").TrimEnd(';');
            if (compact == "module.exports=require('./core.asar')") { sawCore = true; continue; }
            // Known client mods & comments the user may have installed on purpose
            var low = l.ToLowerInvariant();
            if (low.StartsWith("//", StringComparison.Ordinal)) continue;
            if (low.StartsWith("require(", StringComparison.Ordinal) &&
                (low.IndexOf("betterdiscord.asar", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf("\\vencord", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf("/vencord", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf("equicord", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf("replugged", StringComparison.Ordinal) >= 0 ||
                 low.IndexOf("openasar", StringComparison.Ordinal) >= 0))
                continue;
            return false;
        }
        return sawCore;
    }

    private static IEnumerable<string> FindDiscordCoreFiles()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var flavours = new[] { "Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment" };
        foreach (var f in flavours)
        {
            var root = Path.Combine(local, f);
            if (!Directory.Exists(root)) continue;
            string[] apps;
            try { apps = Directory.GetDirectories(root, "app-*"); } catch { continue; }
            foreach (var app in apps)
            {
                var modules = Path.Combine(app, "modules");
                if (!Directory.Exists(modules)) continue;
                string[] cores;
                try { cores = Directory.GetDirectories(modules, "discord_desktop_core*"); } catch { continue; }
                foreach (var core in cores)
                {
                    var idx = Path.Combine(core, "discord_desktop_core\\index.js");
                    if (File.Exists(idx)) yield return idx;
                }
            }
        }
    }

    private void CheckDiscordCoreIntegrity()
    {
        var now = Environment.TickCount;
        if (_lastDiscordCheckTick != 0 && unchecked(now - _lastDiscordCheckTick) < 5000) return;
        _lastDiscordCheckTick = now;

        foreach (var idx in FindDiscordCoreFiles())
        {
            string content;
            try
            {
                var fi = new FileInfo(idx);
                if (fi.Length > 4 * 1024 * 1024) content = null;
                else content = File.ReadAllText(idx);
            }
            catch { continue; }
            if (content != null && IsDiscordCoreClean(content)) continue;
            if (_discordUnfixable.Contains(idx)) continue;

            // Quarantine the injected file (kept for the user / analysis), then restore stock.
            var restored = false;
            var backup = "";
            try
            {
                var qDir = Path.Combine(DataDir, "quarantine");
                Directory.CreateDirectory(qDir);
                backup = Path.Combine(qDir, "discord-index-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".js.txt");
                File.Copy(idx, backup, true);
                File.WriteAllText(idx, DiscordCoreStock, new UTF8Encoding(false));
                restored = true;
            }
            catch {}
            if (!restored) _discordUnfixable.Add(idx);

            var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();
            TriggerCount++;
            LastStatus = restored
                ? "ALERT: Discord token-grabber injection removed!"
                : "ALERT: Discord client is injected (could not auto-repair)!";
            NotifyChanged();
            if (TrapTriggered != null)
            {
                TrapTriggered(this, new TrapEventArgs
                {
                    TrapLabel = "Discord Injection Shield",
                    TrapPath = idx,
                    ProcessInfo = new ProcessHitInfo { Pid = 0, Name = "injected code", Path = backup, IsAllowlisted = false, Source = "discord-core" },
                    NetworkCut = netCut,
                    ProcessSuspended = false,
                    IsTest = false,
                    Timestamp = DateTime.Now,
                    Reason = restored
                        ? "Discord's core file had extra code added — the classic token-grabber persistence. It was restored to stock (copy kept in quarantine). Fully restart Discord, change your password and log out all other sessions."
                        : "Discord's core file has extra code added (token-grabber persistence). Close Discord and reinstall it, then change your password.",
                });
            }
        }
    }

    private void PollAndEmitVaultAlerts()
    {
        for (var i = 0; i < 8; i++)
        {
            var ev = NetGuardClient.PollVaultAlert();
            if (ev == null) break;
            TriggerCount++;
            LastStatus = ev.NetworkCut
                ? "ALERT: " + ev.TrapLabel + " accessed — internet severed!"
                : "ALERT: " + ev.TrapLabel + " accessed!";
            NotifyChanged();
            if (TrapTriggered != null) TrapTriggered(this, ev);
        }
    }

    private void CapturePersistenceBaseline()
    {
        _baselineExtraPersist.Clear();
        foreach (var pt in ExtraPersistPoints)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(pt[0], false))
                {
                    var v = k == null ? null : Convert.ToString(k.GetValue(pt[1]));
                    if (!string.IsNullOrEmpty(v)) _baselineExtraPersist.Add(pt[0] + "!" + pt[1] + "=" + v);
                }
            }
            catch {}
        }
        _baselineRunValues.Clear();
        _baselineRunOnceValues.Clear();
        _baselineStartupFiles.Clear();
        _baselineTasks.Clear();
        _lastPersistCheckTick = Environment.TickCount;
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
            {
                if (key != null)
                {
                    foreach (var name in key.GetValueNames())
                    {
                        var val = Convert.ToString(key.GetValue(name)) ?? "";
                        _baselineRunValues.Add((name + "=" + val).ToLowerInvariant());
                    }
                }
            }
        }
        catch {}
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce", false))
            {
                if (key != null)
                {
                    foreach (var name in key.GetValueNames())
                    {
                        var val = Convert.ToString(key.GetValue(name)) ?? "";
                        _baselineRunOnceValues.Add((name + "=" + val).ToLowerInvariant());
                    }
                }
            }
        }
        catch {}
        try
        {
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (!string.IsNullOrEmpty(startup) && Directory.Exists(startup))
            {
                foreach (var f in Directory.GetFiles(startup))
                    _baselineStartupFiles.Add(Path.GetFileName(f).ToLowerInvariant());
            }
        }
        catch {}
        try
        {
            var tasksDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks");
            if (Directory.Exists(tasksDir))
            {
                foreach (var f in Directory.GetFiles(tasksDir))
                    _baselineTasks.Add(Path.GetFileName(f).ToLowerInvariant());
            }
        }
        catch {}
    }

    private static readonly string[] KnownExeExts = { ".exe", ".com", ".bat", ".cmd", ".vbs", ".ps1", ".scr", ".msc" };

    private static string ExtractExePath(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return "";
        var s = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (s.StartsWith("\"", StringComparison.Ordinal))
        {
            var end = s.IndexOf('"', 1);
            if (end > 1) return s.Substring(1, end - 1).Trim();
        }
        if (File.Exists(s)) return s;

        // Handle unquoted paths with spaces like: C:\Program Files\Vendor App\app.exe --minimized
        var low = s.ToLowerInvariant();
        string firstExtMatch = null;
        for (var e = 0; e < KnownExeExts.Length; e++)
        {
            var ext = KnownExeExts[e];
            var pos = 0;
            while (pos < low.Length)
            {
                var idx = low.IndexOf(ext, pos, StringComparison.Ordinal);
                if (idx < 0) break;
                var end = idx + ext.Length;
                if (end == s.Length || char.IsWhiteSpace(s[end]))
                {
                    var cand = s.Substring(0, end).Trim();
                    if (File.Exists(cand)) return cand;
                    if (firstExtMatch == null) firstExtMatch = cand;
                }
                pos = end;
            }
        }
        if (firstExtMatch != null) return firstExtMatch;

        // Progressive space-prefix File.Exists check as fallback
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == ' ')
            {
                var prefix = s.Substring(0, i).Trim();
                if (prefix.Length > 2 && File.Exists(prefix)) return prefix;
            }
        }

        var sp = s.IndexOf(' ');
        if (sp > 0) return s.Substring(0, sp).Trim();
        return s;
    }

    private static bool IsInAdminProgramFiles(string path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        var norm = path.Replace('/', '\\');
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + "\\";
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\') + "\\";
        return norm.StartsWith(pf, StringComparison.OrdinalIgnoreCase) ||
               (pf86.Length > 1 && norm.StartsWith(pf86, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTrustedStartupTarget(string targetExe, string fullCmd)
    {
        if (string.IsNullOrEmpty(targetExe)) return false;
        var stem = Path.GetFileNameWithoutExtension(targetExe);
        var shady = NetGuard.ScriptRuntimes.Contains(stem) ||
                    string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase) ||
                    BrowserMemoryWatch.DumpLolbins.Contains(stem) ||
                    ClickFixWatch.LooksLikeClickFix(fullCmd ?? "");
        if (shady) return false;
        if (NetGuard.IsSameBinaryAsSelf(targetExe)) return true;
        if (NetGuard.IsExecutableTrusted(targetExe)) return true;
        // Legitimate unsigned apps installed in admin-only Program Files (FanControl, 7-Zip, ShareX, KeePassXC)
        if (!NetGuard.IsInTransientUserDir(targetExe) && IsInAdminProgramFiles(targetExe) && File.Exists(targetExe))
            return true;
        return false;
    }

    private static ProcessHitInfo FindRunningProcessByExePath(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        var norm = exePath.Replace('/', '\\');
        var selfPid = 0;
        try { selfPid = Process.GetCurrentProcess().Id; } catch {}
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var pid = p.Id;
                    if (pid <= 4 || pid == selfPid) continue;
                    var info = NetGuard.DescribePid(pid, "persist");
                    if (info != null && !info.IsAllowlisted && !string.IsNullOrEmpty(info.Path) &&
                        string.Equals(info.Path.Replace('/', '\\'), norm, StringComparison.OrdinalIgnoreCase))
                    {
                        return info;
                    }
                }
                catch {}
                finally { try { p.Dispose(); } catch {} }
            }
        }
        catch {}
        return null;
    }

    private void CheckExtraPersistence()
    {
        foreach (var pt in ExtraPersistPoints)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(pt[0], true))
                {
                    if (k == null) continue;
                    var v = Convert.ToString(k.GetValue(pt[1]));
                    if (string.IsNullOrEmpty(v)) continue;
                    var sig = pt[0] + "!" + pt[1] + "=" + v;
                    if (_baselineExtraPersist.Contains(sig)) continue;
                    var exe = ExtractExePath(v);
                    if (IsTrustedStartupTarget(exe, v)) { _baselineExtraPersist.Add(sig); continue; }

                    try { k.DeleteValue(pt[1], false); } catch {}
                    var hit = FindRunningProcessByExePath(exe);
                    var susp = SuspendProcessEnabled && hit != null && hit.Pid > 4 && NetGuardClient.SuspendProcess(hit.Pid);
                    var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();
                    TriggerCount++;
                    LastStatus = "ALERT: Blocked hidden autostart (" + pt[1] + ")" + (netCut ? " — internet severed!" : "!");
                    NotifyChanged();
                    if (TrapTriggered != null)
                    {
                        TrapTriggered(this, new TrapEventArgs
                        {
                            TrapLabel = "Persistence Shield (" + pt[1] + ")",
                            TrapPath = @"HKCU\" + pt[0] + @"\" + pt[1],
                            ProcessInfo = hit ?? new ProcessHitInfo { Pid = 0, Name = Path.GetFileName(exe), Path = exe, IsAllowlisted = false, Source = "persist" },
                            NetworkCut = netCut,
                            ProcessSuspended = susp,
                            IsTest = false,
                            Timestamp = DateTime.Now,
                            Reason = "Removed an untrusted program registered to start at logon through a hidden autostart point.",
                        });
                    }
                }
            }
            catch {}
        }
    }

    private static bool IsTrustedFolderHandler(RegistryKey folderCmdKey)
    {
        try
        {
            if (folderCmdKey == null) return false;
            var raw = folderCmdKey.GetValue("");
            var v = raw == null ? "" : Convert.ToString(raw);
            if (string.IsNullOrEmpty(v)) return false;
            var exe = ExtractExePath(v);
            if (string.IsNullOrEmpty(exe) || NetGuard.IsInTransientUserDir(exe)) return false;
            var stem = Path.GetFileNameWithoutExtension(exe);
            if (NetGuard.ScriptRuntimes.Contains(stem) ||
                string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase) ||
                BrowserMemoryWatch.DumpLolbins.Contains(stem) ||
                ClickFixWatch.LooksLikeClickFix(v))
                return false;
            if (!NetGuard.IsExecutableTrusted(exe)) return false;
            var low = exe.Replace('/', '\\').ToLowerInvariant();
            return IsInAdminProgramFiles(exe) ||
                   low.IndexOf("\\windowsapps\\", StringComparison.Ordinal) >= 0 ||
                   low.IndexOf("\\appdata\\local\\programs\\", StringComparison.Ordinal) >= 0;
        }
        catch { return false; }
    }

    private void CheckUacBypass()
    {
        foreach (var pt in UacBypassPoints)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(pt[0], true))
                {
                    if (k == null) continue;
                    var raw = k.GetValue(pt[1]);
                    if (raw == null) continue;
                    // Alternate file managers (Files App, Directory Opus, Total Commander, OneCommander,
                    // XYplorer) register signed handlers under HKCU\Software\Classes\Folder\shell\open\command.
                    if (string.Equals(pt[0], @"Software\Classes\Folder\shell\open\command", StringComparison.OrdinalIgnoreCase) &&
                        IsTrustedFolderHandler(k))
                        continue;
                    var v = Convert.ToString(raw);
                    try { k.DeleteValue(pt[1], false); } catch {}
                    var exe = ExtractExePath(v);
                    var hit = string.IsNullOrEmpty(exe) ? null : FindRunningProcessByExePath(exe);
                    var susp = SuspendProcessEnabled && hit != null && hit.Pid > 4 && NetGuardClient.SuspendProcess(hit.Pid);
                    TriggerCount++;
                    LastStatus = "ALERT: Blocked a UAC bypass setup (" + pt[0] + ")";
                    NotifyChanged();
                    if (TrapTriggered != null)
                    {
                        TrapTriggered(this, new TrapEventArgs
                        {
                            TrapLabel = "UAC Bypass Blocked",
                            TrapPath = @"HKCU\" + pt[0] + (pt[1].Length > 0 ? @"\" + pt[1] : "") + " = " + (v.Length > 120 ? v.Substring(0, 120) + "..." : v),
                            ProcessInfo = hit ?? new ProcessHitInfo { Pid = 0, Name = string.IsNullOrEmpty(exe) ? "unknown" : Path.GetFileName(exe), Path = exe ?? "", IsAllowlisted = false, Source = "uac" },
                            NetworkCut = false,
                            ProcessSuspended = susp,
                            IsTest = false,
                            Timestamp = DateTime.Now,
                            Reason = "A program prepared a trick to get administrator rights without asking you (UAC bypass). The entry was removed.",
                        });
                    }
                }
            }
            catch {}
        }
    }

    private void CheckPersistenceChanges()
    {
        var now = Environment.TickCount;
        if (unchecked(now - _lastPersistCheckTick) < 700) return;
        _lastPersistCheckTick = now;
        CheckExtraPersistence();
        CheckUacBypass();

        // 1. Check HKCU\...\Run for newly added untrusted startup entries
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (key != null)
                {
                    foreach (var name in key.GetValueNames())
                    {
                        var val = Convert.ToString(key.GetValue(name)) ?? "";
                        var sig = (name + "=" + val).ToLowerInvariant();
                        if (_baselineRunValues.Contains(sig)) continue;

                        if (string.Equals(name, "IntelByte", StringComparison.OrdinalIgnoreCase))
                        {
                            _baselineRunValues.Add(sig);
                            continue;
                        }

                        var targetExe = ExtractExePath(val);
                        if (IsTrustedStartupTarget(targetExe, val))
                        {
                            _baselineRunValues.Add(sig);
                            continue;
                        }

                        // Untrusted persistence entry detected -> remove immediately!
                        try { key.DeleteValue(name, false); } catch {}
                        var hit = FindRunningProcessByExePath(targetExe);
                        var susp = false;
                        if (SuspendProcessEnabled && hit != null && hit.Pid > 4)
                            susp = NetGuardClient.SuspendProcess(hit.Pid);
                        var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();

                        TriggerCount++;
                        LastStatus = netCut
                            ? "ALERT: Blocked startup persistence (" + name + ") — internet severed!"
                            : "ALERT: Blocked startup persistence (" + name + ")!";
                        NotifyChanged();

                        if (TrapTriggered != null)
                        {
                            TrapTriggered(this, new TrapEventArgs
                            {
                                TrapLabel = "Persistence Shield (Registry Run)",
                                TrapPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\" + name,
                                ProcessInfo = hit ?? new ProcessHitInfo
                                {
                                    Pid = 0,
                                    Name = Path.GetFileName(targetExe),
                                    Path = targetExe,
                                    IsAllowlisted = false,
                                    Source = "persist",
                                },
                                NetworkCut = netCut,
                                ProcessSuspended = susp,
                                IsTest = false,
                                Timestamp = DateTime.Now,
                                Reason = "Blocked and removed unauthorized startup persistence entry.",
                            });
                        }
                    }
                }
            }
        }
        catch {}

        // 1b. Check HKCU\...\RunOnce for newly added untrusted entries
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce", true))
            {
                if (key != null)
                {
                    foreach (var name in key.GetValueNames())
                    {
                        var val = Convert.ToString(key.GetValue(name)) ?? "";
                        var sig = (name + "=" + val).ToLowerInvariant();
                        if (_baselineRunOnceValues.Contains(sig)) continue;

                        var targetExe = ExtractExePath(val);
                        if (IsTrustedStartupTarget(targetExe, val))
                        {
                            _baselineRunOnceValues.Add(sig);
                            continue;
                        }

                        try { key.DeleteValue(name, false); } catch {}
                        var hit = FindRunningProcessByExePath(targetExe);
                        var susp = SuspendProcessEnabled && hit != null && hit.Pid > 4 && NetGuardClient.SuspendProcess(hit.Pid);
                        var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();

                        TriggerCount++;
                        LastStatus = netCut
                            ? "ALERT: Blocked RunOnce persistence (" + name + ") — internet severed!"
                            : "ALERT: Blocked RunOnce persistence (" + name + ")!";
                        NotifyChanged();

                        if (TrapTriggered != null)
                        {
                            TrapTriggered(this, new TrapEventArgs
                            {
                                TrapLabel = "Persistence Shield (Registry RunOnce)",
                                TrapPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce\" + name,
                                ProcessInfo = hit ?? new ProcessHitInfo
                                {
                                    Pid = 0,
                                    Name = Path.GetFileName(targetExe),
                                    Path = targetExe,
                                    IsAllowlisted = false,
                                    Source = "persist",
                                },
                                NetworkCut = netCut,
                                ProcessSuspended = susp,
                                IsTest = false,
                                Timestamp = DateTime.Now,
                                Reason = "Blocked and removed unauthorized RunOnce persistence entry.",
                            });
                        }
                    }
                }
            }
        }
        catch {}

        // 2. Check user Startup folder for newly dropped untrusted scripts/executables
        try
        {
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (!string.IsNullOrEmpty(startup) && Directory.Exists(startup))
            {
                foreach (var full in Directory.GetFiles(startup))
                {
                    var fn = Path.GetFileName(full);
                    var low = fn.ToLowerInvariant();
                    if (_baselineStartupFiles.Contains(low)) continue;
                    var ext = Path.GetExtension(low);
                    if (ext != ".exe" && ext != ".bat" && ext != ".cmd" && ext != ".vbs" && ext != ".ps1" && ext != ".scr" && ext != ".lnk")
                    {
                        _baselineStartupFiles.Add(low);
                        continue;
                    }
                    if (ext == ".lnk")
                    {
                        // Shortcuts (.lnk) are never Authenticode-signed: judge the TARGET executable & args!
                        // Otherwise toggling "Start with Windows" (IntelByte.lnk) or installing Discord/Spotify/FanControl false-triggers.
                        string lnkTarget, lnkArgs;
                        if (ShortcutWiring.Read(full, out lnkTarget, out lnkArgs) && !string.IsNullOrEmpty(lnkTarget))
                        {
                            if (IsTrustedStartupTarget(lnkTarget, lnkArgs))
                            {
                                _baselineStartupFiles.Add(low);
                                continue;
                            }
                        }
                    }
                    else if (NetGuard.IsExecutableTrusted(full))
                    {
                        _baselineStartupFiles.Add(low);
                        continue;
                    }
                    // Identify the dropper process (e.g. python.exe running Simple SPY Tool.py) via Kernel ETW BEFORE deleting the dropped startup file!
                    // Blame the process that WROTE the file, not whoever last looked at it
                    var hit = NetGuardClient.QueryOpener(full, true);
                    if (hit == null) hit = FindRunningProcessByExePath(full);
                    var susp = SuspendProcessEnabled && hit != null && hit.Pid > 4 && !hit.IsAllowlisted && NetGuardClient.SuspendProcess(hit.Pid);
                    try { File.Delete(full); } catch {}
                    var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();

                    TriggerCount++;
                    LastStatus = "ALERT: Blocked startup folder payload (" + fn + ")!";
                    NotifyChanged();
                    if (TrapTriggered != null)
                    {
                        TrapTriggered(this, new TrapEventArgs
                        {
                            TrapLabel = "Persistence Shield (Startup Folder)",
                            TrapPath = full,
                            ProcessInfo = hit ?? new ProcessHitInfo { Pid = 0, Name = fn, Path = full, IsAllowlisted = false, Source = "persist" },
                            NetworkCut = netCut,
                            ProcessSuspended = susp,
                            IsTest = false,
                            Timestamp = DateTime.Now,
                            Reason = "Blocked and removed unauthorized Startup folder executable.",
                        });
                    }
                }
            }
        }
        catch {}

        // 3. Check C:\Windows\System32\Tasks for newly created untrusted scheduled tasks
        try
        {
            var tasksDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks");
            if (Directory.Exists(tasksDir))
            {
                foreach (var full in Directory.GetFiles(tasksDir))
                {
                    var taskName = Path.GetFileName(full);
                    var low = taskName.ToLowerInvariant();
                    if (_baselineTasks.Contains(low)) continue;
                    if (string.Equals(taskName, NetGuard.TaskName, StringComparison.OrdinalIgnoreCase))
                    {
                        _baselineTasks.Add(low);
                        continue;
                    }

                    string xml = null;
                    try { xml = File.ReadAllText(full); } catch {}
                    if (string.IsNullOrEmpty(xml))
                    {
                        _baselineTasks.Add(low);
                        continue;
                    }

                    var cmdExe = ExtractXmlCommand(xml);
                    if (string.IsNullOrEmpty(cmdExe) || IsTrustedStartupTarget(cmdExe, xml))
                    {
                        _baselineTasks.Add(low);
                        continue;
                    }

                    var deleted = NetGuardClient.DeleteScheduledTask(taskName);
                    if (!deleted)
                    {
                        try
                        {
                            using (var p = Process.Start(new ProcessStartInfo
                            {
                                FileName = "schtasks.exe",
                                Arguments = "/Delete /TN \"" + taskName + "\" /F",
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                WindowStyle = ProcessWindowStyle.Hidden,
                            }))
                            {
                                if (p != null) p.WaitForExit(5000);
                            }
                        }
                        catch {}
                    }
                    var hit = FindRunningProcessByExePath(cmdExe);
                    var susp = SuspendProcessEnabled && hit != null && hit.Pid > 4 && NetGuardClient.SuspendProcess(hit.Pid);
                    var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();

                    TriggerCount++;
                    LastStatus = netCut
                        ? "ALERT: Blocked scheduled task (" + taskName + ") — internet severed!"
                        : "ALERT: Blocked scheduled task (" + taskName + ")!";
                    NotifyChanged();

                    if (TrapTriggered != null)
                    {
                        TrapTriggered(this, new TrapEventArgs
                        {
                            TrapLabel = "Persistence Shield (Scheduled Task)",
                            TrapPath = full,
                            ProcessInfo = hit ?? new ProcessHitInfo
                            {
                                Pid = 0,
                                Name = Path.GetFileName(cmdExe),
                                Path = cmdExe,
                                IsAllowlisted = false,
                                Source = "persist",
                            },
                            NetworkCut = netCut,
                            ProcessSuspended = susp,
                            IsTest = false,
                            Timestamp = DateTime.Now,
                            Reason = "Blocked and deleted unauthorized Scheduled Task pointing to untrusted executable.",
                        });
                    }
                }
            }
        }
        catch {}
    }

    private static string ExtractXmlCommand(string xml)
    {
        if (string.IsNullOrEmpty(xml)) return "";
        var s = xml.IndexOf("<Command>", StringComparison.OrdinalIgnoreCase);
        if (s < 0) return "";
        s += 9;
        var e = xml.IndexOf("</Command>", s, StringComparison.OrdinalIgnoreCase);
        if (e <= s) return "";
        return ExtractExePath(xml.Substring(s, e - s).Trim());
    }

    private static bool IsGuardInstallerRunning()
    {
        try
        {
            var selfPid = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("IntelByte"))
            {
                try
                {
                    if (p.Id == selfPid) continue;
                    var cmd = NetGuard.GetProcessCommandLine(p.Id) ?? "";
                    if (cmd.IndexOf("--install-guard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cmd.IndexOf("--uninstall-guard", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
                catch {}
                finally { p.Dispose(); }
            }
        }
        catch {}
        return false;
    }

    private void CheckGuardWatchdog()
    {
        var now = Environment.TickCount;
        if (unchecked(now - _lastWatchdogTick) < 4000) return;
        _lastWatchdogTick = now;

        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _watchdogSuppressUntilUtcTicks) || IsGuardInstallerRunning())
            return;

        var st = NetGuardClient.SendCommand("STATUS", 2500);
        var isUp = !string.IsNullOrEmpty(st) &&
                   st.StartsWith("OK|", StringComparison.Ordinal) &&
                   st.IndexOf("|etw=1", StringComparison.Ordinal) >= 0;

        if (isUp)
        {
            // A restarted or freshly installed guard (update, crash, manual setup) has forgotten
            // our settings and our PID: re-register when its ETW event counter goes backwards OR
            // when it reports vault=0 while traps are enabled.
            long ev = 0;
            var m = System.Text.RegularExpressions.Regex.Match(st, @"etwEvents=(\d+)");
            if (m.Success) long.TryParse(m.Groups[1].Value, out ev);
            var vaultOff = st.IndexOf("|vault=0", StringComparison.Ordinal) >= 0;
            if ((_lastGuardEvents > 0 && ev < _lastGuardEvents) || (Enabled && vaultOff))
                NetGuardClient.ConfigureVaultGuard(Enabled, KillSwitchEnabled, SuspendProcessEnabled, GetActiveSlotPathsJoined());
            _lastGuardEvents = ev;
            _guardWasUp = true;
            _guardDownAlerted = false;
            return;
        }

        if (_guardWasUp && !_guardDownAlerted)
        {
            // Retry several times (5 x 1.5s = 7.5s) before alerting so waking from Sleep/Hibernate
            // or brief guard restarts never false-trigger.
            var recovered = false;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _watchdogSuppressUntilUtcTicks) || IsGuardInstallerRunning())
                    return;
                Thread.Sleep(1500);
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _watchdogSuppressUntilUtcTicks) || IsGuardInstallerRunning())
                    return;
                var st2 = NetGuardClient.SendCommand("STATUS", 2500);
                if (!string.IsNullOrEmpty(st2) &&
                    st2.StartsWith("OK|", StringComparison.Ordinal) &&
                    st2.IndexOf("|etw=1", StringComparison.Ordinal) >= 0)
                {
                    recovered = true;
                    break;
                }
            }
            if (recovered) return;

            _guardDownAlerted = true;
            var netCut = KillSwitchEnabled && NetGuardClient.KillNetwork();
            TriggerCount++;
            LastStatus = netCut
                ? "ALERT: Guard/ETW stopped unexpectedly — internet severed!"
                : "ALERT: Guard/ETW stopped unexpectedly!";
            NotifyChanged();
            if (TrapTriggered != null)
            {
                TrapTriggered(this, new TrapEventArgs
                {
                    TrapLabel = "Guard Watchdog (Tamper Detected)",
                    TrapPath = "IntelByte_Guard / ETW",
                    ProcessInfo = new ProcessHitInfo { Pid = 0, Name = "unknown", Path = "", IsAllowlisted = false, Source = "watchdog" },
                    NetworkCut = netCut,
                    ProcessSuspended = false,
                    IsTest = false,
                    Timestamp = DateTime.Now,
                    Reason = "IntelByte elevated Guard or Kernel-File ETW session stopped unexpectedly while protection was armed.",
                });
            }
        }
    }

    // null = clipboard could not be opened (try again later); "" = no text on it
    private static string ReadClipboardTextFast()
    {
        var opened = false;
        for (var i = 0; i < 12 && !opened; i++)
        {
            opened = OpenClipboard(IntPtr.Zero);
            if (!opened) Thread.Sleep(15);
        }
        if (!opened) return null;
        try
        {
            var hData = GetClipboardData(13); // CF_UNICODETEXT
            if (hData == IntPtr.Zero) return "";
            var ptr = GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally { GlobalUnlock(hData); }
        }
        catch { return null; }
        finally { CloseClipboard(); }
    }

    // Put text on the clipboard ourselves; remember the resulting sequence number so our
    // own write is not seen as another swap.
    private bool RestoreClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var opened = false;
        for (var i = 0; i < 12 && !opened; i++)
        {
            opened = OpenClipboard(IntPtr.Zero);
            if (!opened) Thread.Sleep(15);
        }
        if (!opened) return false;
        try
        {
            EmptyClipboard();
            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            var h = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)bytes.Length);
            if (h == IntPtr.Zero) return false;
            var ptr = GlobalLock(h);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            GlobalUnlock(h);
            return SetClipboardData(13 /* CF_UNICODETEXT */, h) != IntPtr.Zero; // system owns h now
        }
        catch { return false; }
        finally
        {
            CloseClipboard();
            _lastClipSeq = GetClipboardSequenceNumber();
        }
    }

    private static bool IsCryptoAddress(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        var len = s.Length;
        if (len < 26 || len > 64) return false;
        // ETH: 0x + 40 hex chars
        if (len == 42 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X'))
        {
            for (var i = 2; i < 42; i++)
            {
                var c = s[i];
                var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }
        // BTC Bech32: bc1 + 23..59 lowercase alnum
        if (s.StartsWith("bc1", StringComparison.OrdinalIgnoreCase) && len >= 26 && len <= 62)
        {
            for (var i = 3; i < len; i++)
            {
                var c = s[i];
                var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                if (!ok) return false;
            }
            return true;
        }
        // TRX: T + 33 Base58 chars
        if (len == 34 && s[0] == 'T')
        {
            for (var i = 1; i < 34; i++)
            {
                var c = s[i];
                if (!IsBase58Char(c)) return false;
            }
            return true;
        }
        // BTC Legacy / P2SH: 1 or 3 + 25..34 Base58 chars
        if ((s[0] == '1' || s[0] == '3') && len >= 26 && len <= 35)
        {
            for (var i = 1; i < len; i++)
            {
                if (!IsBase58Char(s[i])) return false;
            }
            return true;
        }
        return false;
    }

    private static bool IsBase58Char(char c)
    {
        if (c >= '1' && c <= '9') return true;
        if (c >= 'A' && c <= 'H') return true;
        if (c >= 'J' && c <= 'N') return true;
        if (c >= 'P' && c <= 'Z') return true;
        if (c >= 'a' && c <= 'k') return true;
        if (c >= 'm' && c <= 'z') return true;
        return false;
    }

    private readonly object _clipLock = new object();

    private void CheckClipboardClipper()
    {
        lock (_clipLock) CheckClipboardClipperLocked();
    }

    private void CheckClipboardClipperLocked()
    {
        var seq = GetClipboardSequenceNumber();
        if (seq == _lastClipSeq) return;

        var raw = ReadClipboardTextFast();
        if (raw == null) return; // busy: keep state, the next update/poll retries
        _lastClipSeq = seq;
        if (string.IsNullOrEmpty(raw))
        {
            _lastClipCryptoAddr = null;
            return;
        }
        var trimmed = raw.Trim();
        if (!IsCryptoAddress(trimmed))
        {
            CheckPasteTrap(trimmed);
            _lastClipCryptoAddr = null;
            return;
        }

        var now = DateTime.UtcNow;
        var hwndCur = GetClipboardOwner();
        uint pidCurU = 0;
        if (hwndCur != IntPtr.Zero) GetWindowThreadProcessId(hwndCur, out pidCurU);
        var curOwnerPid = (int)pidCurU;

        var elapsedSec = (now - _lastClipCryptoUtc).TotalSeconds;
        if (!string.IsNullOrEmpty(_lastClipCryptoAddr) &&
            !string.Equals(trimmed, _lastClipCryptoAddr, StringComparison.Ordinal) &&
            elapsedSec <= 2.5)
        {
            var hwnd = hwndCur;
            var pid = curOwnerPid;
            var selfPid = 0;
            try { selfPid = Process.GetCurrentProcess().Id; } catch {}

            // Rapidly copying two addresses inside the SAME app (e.g. WezTerm/Alacritty/Notepad++)
            // is manual user recopying, not a background clipper hijacking another app's copy.
            // Still catches cross-process clippers (pid != _lastClipOwnerPid) and OpenClipboard(NULL)
            // clippers (pid == 0).
            if (pid > 4 && pid == _lastClipOwnerPid)
            {
                _lastClipCryptoAddr = trimmed;
                _lastClipCryptoUtc = now;
                _lastClipOwnerPid = curOwnerPid;
                return;
            }

            ProcessHitInfo info = null;
            var untrustedOwner = false;
            if (pid > 4 && pid != selfPid)
            {
                info = NetGuard.DescribePid(pid, "clipper");
                untrustedOwner = info != null && !info.IsAllowlisted && !NetGuard.IsTrustedProcessToucher(info.Path);
            }
            // OpenClipboard(NULL)+EmptyClipboard leaves NO owner window, so the swapper can't be
            // named — real clippers react within milliseconds (<1.2s), whereas human Win+V /
            // manual re-copies are slower. Restore the user's address either way; only sever
            // internet automatically when an actual untrusted process owner was identified.
            var anonymousFast = hwnd == IntPtr.Zero && elapsedSec <= 1.2;
            if (untrustedOwner || anonymousFast)
            {
                var original = _lastClipCryptoAddr;
                var restored = RestoreClipboardText(original);
                var susp = untrustedOwner && SuspendProcessEnabled && NetGuardClient.SuspendProcess(pid);
                var netCut = untrustedOwner && KillSwitchEnabled && NetGuardClient.KillNetwork();
                var who = info != null ? info.Name : "unknown process (no clipboard owner)";
                TriggerCount++;
                LastStatus = (netCut ? "ALERT: Crypto clipper blocked (" + who + ") — internet severed!"
                                     : "ALERT: Crypto clipper blocked (" + who + ")!") +
                             (restored ? " Your address was restored." : "");
                NotifyChanged();
                if (TrapTriggered != null)
                {
                    TrapTriggered(this, new TrapEventArgs
                    {
                        TrapLabel = "Clipboard Clipper Shield",
                        TrapPath = "Clipboard (" + original.Substring(0, Math.Min(10, original.Length)) + "… -> " + trimmed.Substring(0, Math.Min(10, trimmed.Length)) + "…)",
                        ProcessInfo = info ?? new ProcessHitInfo { Pid = 0, Name = "unknown", Path = "", IsAllowlisted = false, Source = "clipper" },
                        NetworkCut = netCut,
                        ProcessSuspended = susp,
                        IsTest = false,
                        Timestamp = DateTime.Now,
                        Reason = "A copied cryptocurrency address was swapped for another one within seconds." +
                                 (restored ? " IntelByte put your original address back on the clipboard — check before pasting." : ""),
                    });
                }
                _lastClipCryptoAddr = original;
                _lastClipCryptoUtc = DateTime.UtcNow;
                return;
            }
        }

        _lastClipCryptoAddr = trimmed;
        _lastClipCryptoUtc = now;
        _lastClipOwnerPid = curOwnerPid;
    }

    private static readonly System.Text.RegularExpressions.Regex PasteLauncherStartRx = new System.Text.RegularExpressions.Regex(
        @"^\s*""?(powershell|pwsh|mshta|cmd|msiexec|rundll32|conhost|wscript|cscript)(\.exe)?""?(\s|$)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex PasteDirectUrlLaunchersRx = new System.Text.RegularExpressions.Regex(
        @"^\s*""?(mshta|conhost|rundll32|msiexec)(\.exe)?""?\s+.*?(https?://|\\\\[a-z0-9.\-]+(@ssl)?\\|javascript:|vbscript:)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex PasteStrongExecRx = new System.Text.RegularExpressions.Regex(
        @"(-e(nc(odedcommand)?)?\s+[A-Za-z0-9+/=]{16,})" +
        @"|(-w(in(dow(style)?)?)?\s+h(id(den)?)?\b)" +
        @"|(frombase64string)" +
        @"|(\\\\[a-z0-9.\-]+@ssl)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex PastePipeExecRx = new System.Text.RegularExpressions.Regex(
        @"(\biex\b|invoke-expression|\|\s*(iex|powershell|pwsh|cmd)\b)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly string[] OfficialDevInstallerDomains =
    {
        "astral.sh", "bun.sh", "get.scoop.sh", "ohmyposh.dev", "rustup.rs", "deno.land",
        "community.chocolatey.org", "get.pnpm.io", "learn.microsoft.com", "aka.ms", "claude.ai",
        "brew.sh", "starship.rs", "zed.dev", "install.python-poetry.org",
    };
    private string _lastPasteTrapWarned;

    // A web page / chat app put a shell command on the clipboard: the first half of the
    // ClickFix scam ("press Win+R, paste, Enter to verify"). Warn before it is pasted; the
    // guard separately freezes such a command if it is run from the Run dialog.
    internal static bool IsPasteTrapText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var s = text.Trim();
        // Real ClickFix payloads are single-line runnable Win+R commands, not multi-line chat/docs.
        if (s.Length < 8 || s.Length > 600) return false;
        if (s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0) return false;
        if (!PasteLauncherStartRx.IsMatch(s)) return false;
        if (PasteDirectUrlLaunchersRx.IsMatch(s) || PasteStrongExecRx.IsMatch(s)) return true;
        if (PastePipeExecRx.IsMatch(s))
        {
            var low = s.ToLowerInvariant();
            for (var i = 0; i < OfficialDevInstallerDomains.Length; i++)
            {
                if (low.IndexOf(OfficialDevInstallerDomains[i], StringComparison.Ordinal) >= 0)
                    return false;
            }
            return true;
        }
        return false;
    }

    private void CheckPasteTrap(string text)
    {
        try
        {
            if (!IsPasteTrapText(text) || text == _lastPasteTrapWarned) return;
            var hwnd = GetClipboardOwner();
            uint pidU = 0;
            if (hwnd != IntPtr.Zero) GetWindowThreadProcessId(hwnd, out pidU);
            var info = pidU > 4 ? NetGuard.DescribePid((int)pidU, "paste-trap") : null;
            if (info == null || string.IsNullOrEmpty(info.Path)) return;
            if (!BrowserMemoryWatch.Protected.Contains(Path.GetFileNameWithoutExtension(info.Path))) return; // browsers & chat apps
            _lastPasteTrapWarned = text;
            var shown = text.Replace("\r", " ").Replace("\n", " ");
            if (shown.Length > 140) shown = shown.Substring(0, 140) + "...";
            if (TrapTriggered != null)
            {
                TrapTriggered(this, new TrapEventArgs
                {
                    TrapLabel = "Paste Trap Warning",
                    TrapPath = shown,
                    ProcessInfo = info,
                    NetworkCut = false,
                    ProcessSuspended = false,
                    IsTest = false,
                    Timestamp = DateTime.Now,
                    Reason = "A website or chat put a command on your clipboard. If it told you to press Win+R or open PowerShell and paste it to \"verify\", don't: that is the ClickFix scam that installs password stealers.",
                });
            }
        }
        catch {}
    }

    private void HandleOplockBreak(ArmedSlot slot)
    {
        uint bytes;
        try
        {
            // Event is signalled, so the request has completed; consume it.
            if (GetOverlappedResult(slot.Handle, slot.OvPtr, out bytes, false)) slot.Pending = false;
            else if (Marshal.GetLastWin32Error() != 996) slot.Pending = false; // 996 = ERROR_IO_INCOMPLETE
        }
        catch {}

        // NOTE: For IsRansomCanary slots, NTFS R|H oplock (1|2) only breaks on WRITE/DELETE/RENAME (never read-only).
        // NOTE: While slot.Handle is STILL OPEN here, NTFS keeps the breaker PAUSED in kernel!
        // Step 1: Query elevated ETW Guard first (already captured IRP_MJ_CREATE PID with zero race!)
        ProcessHitInfo who = NetGuardClient.QueryOpener(slot.Path);
        if (who == null)
        {
            // Give ETW real-time buffer up to 60ms to flush if Guard is running
            if (NetGuardClient.IsGuardRunning())
            {
                Thread.Sleep(60);
                who = NetGuardClient.QueryOpener(slot.Path);
            }
        }

        // Strict Decoy Allowlist: ONLY verified AV/indexer scanners (NEVER svchost/explorer/chrome — catches Process Hollowing!)
        slot.LastBreakUtc = DateTime.UtcNow;
        slot.LastBreaker = who != null ? (who.Name + " (" + who.Pid + ")") : "unknown";
        var decoyAllowed = who != null && NetGuard.IsDecoyScannerAllowed(who.Pid, who.Name, who.Path);
        if (decoyAllowed)
        {
            slot.ReleaseHandle();
            LastStatus = "Ignored trusted system scan (" + who.Name + ")";
            NotifyChanged();
            return;
        }

        var nowPre = DateTime.UtcNow;
        var hasPriorOtherTrap = false;
        lock (_lock)
        {
            _recentUnknownHits.RemoveAll(delegate(RecentHit h) { return (nowPre - h.At).TotalSeconds > 10.0; });
            for (var i = 0; i < _recentUnknownHits.Count; i++)
            {
                if (!string.Equals(_recentUnknownHits[i].TrapPath, slot.Path, StringComparison.OrdinalIgnoreCase))
                {
                    hasPriorOtherTrap = true;
                    break;
                }
            }
        }

        // Decide whether to trigger BEFORE releasing the kernel oplock!
        var confirmedMalicious = who != null && !decoyAllowed;
        var shouldTriggerNow = StrictMode || confirmedMalicious || hasPriorOtherTrap || slot.IsRansomCanary;

        if (!shouldTriggerNow)
        {
            // Release oplock and check Restart Manager right as opener receives handle
            slot.ReleaseHandle();
            Thread.Sleep(15);
            who = NetGuard.FindHolderViaRestartManager(slot.Path);
            decoyAllowed = who != null && NetGuard.IsDecoyScannerAllowed(who.Pid, who.Name, who.Path);
            if (decoyAllowed)
            {
                LastStatus = "Ignored trusted process (" + who.Name + ")";
                NotifyChanged();
                return;
            }
            confirmedMalicious = who != null && !decoyAllowed;

            // Smart Mode 2-of-N correlation within 10 seconds when process identity was unavailable
            var now = DateTime.UtcNow;
            var distinctCount = 0;
            lock (_lock)
            {
                _recentUnknownHits.RemoveAll(delegate(RecentHit h) { return (now - h.At).TotalSeconds > 10.0; });
                _recentUnknownHits.Add(new RecentHit { At = now, TrapPath = slot.Path });
                var uniq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < _recentUnknownHits.Count; i++) uniq.Add(_recentUnknownHits[i].TrapPath);
                distinctCount = uniq.Count;
            }
            if (!confirmedMalicious && distinctCount < 2)
            {
                LastStatus = "1 trap touched (" + slot.Label + ") — watching for 2nd hit";
                NotifyChanged();
                return;
            }
        }

        // TRIGGER! Freeze process IMMEDIATELY (<1ms), cut internet, THEN release oplock!
        lock (_lock) { _recentUnknownHits.Clear(); }
        var suspended = false;
        if (SuspendProcessEnabled && who != null && who.Pid > 4 && !who.IsAllowlisted &&
            who.Pid != System.Diagnostics.Process.GetCurrentProcess().Id)
        {
            suspended = NetGuardClient.SuspendProcess(who.Pid);
        }

        var netCut = false;
        if (KillSwitchEnabled)
        {
            netCut = NetGuardClient.KillNetwork();
        }

        // Release kernel oplock now that process is suspended and internet severed
        slot.ReleaseHandle();

        TriggerCount++;
        LastStatus = netCut
            ? "ALERT: " + slot.Label + " read — internet severed!"
            : "ALERT: " + slot.Label + " read!";
        NotifyChanged();

        var reason = slot.IsRansomCanary
            ? "Untrusted process attempted to modify/encrypt ransomware canary document."
            : (confirmedMalicious
                ? "Untrusted process attempted to read decoy trap file."
                : (StrictMode
                    ? "Decoy trap file read detected (Single-Trap mode)."
                    : "Multiple decoy trap files read in rapid succession (Infostealer behavior)."));

        var args = new TrapEventArgs
        {
            TrapLabel = slot.Label,
            TrapPath = slot.Path,
            ProcessInfo = who,
            NetworkCut = netCut,
            ProcessSuspended = suspended,
            IsTest = false,
            Timestamp = DateTime.Now,
            Reason = reason,
        };
        if (TrapTriggered != null) TrapTriggered(this, args);
    }

    private void NotifyChanged()
    {
        if (StateChanged != null)
        {
            try { StateChanged(this, EventArgs.Empty); } catch {}
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatcher(true);
    }
}


// Receives WM_CLIPBOARDUPDATE on its own STA thread via a message-only window.
internal sealed class ClipboardListener : System.Windows.Forms.NativeWindow
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int WmClipboardUpdate = 0x031D;
    private const int WmStop = 0x8000 + 0x1B1; // WM_APP + n
    private static readonly IntPtr HwndMessage = new IntPtr(-3);

    private readonly Action _onUpdate;
    private Thread _thread;

    private ClipboardListener(Action onUpdate) { _onUpdate = onUpdate; }

    public static ClipboardListener Start(Action onUpdate)
    {
        var l = new ClipboardListener(onUpdate);
        var ready = new ManualResetEvent(false);
        l._thread = new Thread(delegate()
        {
            try
            {
                l.CreateHandle(new System.Windows.Forms.CreateParams { Parent = HwndMessage });
                AddClipboardFormatListener(l.Handle);
            }
            catch {}
            finally { ready.Set(); }
            try { System.Windows.Forms.Application.Run(); } catch {}
        })
        {
            IsBackground = true,
            Name = "IntelByte-ClipboardListener",
        };
        l._thread.SetApartmentState(ApartmentState.STA);
        l._thread.Start();
        ready.WaitOne(3000);
        return l;
    }

    public void Stop()
    {
        if (Handle != IntPtr.Zero) PostMessage(Handle, WmStop, IntPtr.Zero, IntPtr.Zero);
        if (_thread != null && _thread.IsAlive) _thread.Join(1500);
    }

    protected override void WndProc(ref System.Windows.Forms.Message m)
    {
        if (m.Msg == WmClipboardUpdate)
        {
            try { _onUpdate(); } catch {}
            m.Result = IntPtr.Zero;
            return;
        }
        if (m.Msg == WmStop)
        {
            try { RemoveClipboardFormatListener(Handle); } catch {}
            try { DestroyHandle(); } catch {}
            System.Windows.Forms.Application.ExitThread();
            return;
        }
        base.WndProc(ref m);
    }
}
