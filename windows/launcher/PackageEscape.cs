using System;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

// -----------------------------------------------------------------------------
// If IntelByte is started BY a packaged (MSIX / Store) app, Windows gives it that
// app's package identity and silently redirects new files/folders it creates under
// %AppData% / %LocalAppData% into the package's private store
// (…\AppData\Local\Packages\<pkg>\LocalCache\…).
//
// For the Stealer Trap that is fatal: decoys for apps that aren't installed would be
// planted in a virtual folder no stealer ever reads, while the trap reports "armed".
// So the GUI relaunches itself outside the package (via WMI, whose children are
// created by WmiPrvSE with no package identity) and the packaged copy exits.
// -----------------------------------------------------------------------------
internal static class PackageEscape
{
    public const string Marker = "--pkg-escaped";
    private const int AppModelErrorNoPackage = 15700;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder packageFullName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle h, StringBuilder path, uint len, uint flags);

    public static bool InPackage()
    {
        return HasPackageIdentity() || AppDataIsRedirected();
    }

    private static bool HasPackageIdentity()
    {
        try
        {
            var len = 0;
            return GetCurrentPackageFullName(ref len, null) != AppModelErrorNoPackage;
        }
        catch (EntryPointNotFoundException) { return false; } // pre-Windows 8
        catch { return false; }
    }

    // Children of some packaged apps have NO package identity but still run inside the
    // package's file-system redirection. Detect that directly: create a scratch folder in
    // %AppData% and ask Windows where it really lives.
    private static bool AppDataIsRedirected()
    {
        var probe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ib-vcheck-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            Directory.CreateDirectory(probe);
            using (var h = CreateFile(probe, 0x80 /* FILE_READ_ATTRIBUTES */, 7, IntPtr.Zero, 3 /* OPEN_EXISTING */,
                       0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                var sb = new StringBuilder(1024);
                if (GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0) == 0) return false;
                return sb.ToString().IndexOf(@"\AppData\Local\Packages\", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
        catch { return false; }
        finally
        {
            try { if (Directory.Exists(probe)) Directory.Delete(probe); } catch {}
        }
    }

    // Returns true when a clean (unpackaged) copy was started and this one should exit.
    public static bool TryRelaunchOutsidePackage(string[] args)
    {
        if (Array.IndexOf(args ?? new string[0], Marker) >= 0) return false; // already tried once
        if (!InPackage()) return false;
        try
        {
            var exe = Assembly.GetExecutingAssembly().Location;
            var sb = new StringBuilder("\"" + exe + "\"");
            foreach (var a in args ?? new string[0]) sb.Append(' ').Append(a);
            sb.Append(' ').Append(Marker);
            using (var cls = new ManagementClass("Win32_Process"))
            {
                var inParams = cls.GetMethodParameters("Create");
                inParams["CommandLine"] = sb.ToString();
                inParams["CurrentDirectory"] = Path.GetDirectoryName(exe);
                var outParams = cls.InvokeMethod("Create", inParams, null);
                return outParams != null && Convert.ToUInt32(outParams["ReturnValue"]) == 0;
            }
        }
        catch { return false; }
    }
}
