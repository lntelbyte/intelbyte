using System;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

// -----------------------------------------------------------------------------
// Tray-app self-defense: add a DENY entry to our own process DACL so ordinary
// same-user programs can't terminate, suspend, or inject into IntelByte with a
// plain OpenProcess/TerminateProcess (the first move of most commodity stealers).
//
// Limits (by design, Windows rules): the user's own Quit from the tray still works
// (it's us exiting), shutdown/logoff still work, and an elevated tool with
// SeDebugPrivilege bypasses DACLs — the SYSTEM guard's AppWatchdog covers that
// case by restarting the app.
// -----------------------------------------------------------------------------
internal static class SelfDefense
{
    private const int ProcessTerminate = 0x0001;
    private const int ProcessCreateThread = 0x0002;
    private const int ProcessVmOperation = 0x0008;
    private const int ProcessVmWrite = 0x0020;
    private const int ProcessSuspendResume = 0x0800;
    private const int ProcessSetInformation = 0x0200;
    private const int DaclSecurityInformation = 0x4;

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(IntPtr h, int info, byte[] sd, int len, out int needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(IntPtr h, int info, byte[] sd);

    public static bool HardenProcess()
    {
        try
        {
            var self = GetCurrentProcess();
            int needed;
            GetKernelObjectSecurity(self, DaclSecurityInformation, new byte[0], 0, out needed);
            if (needed <= 0) return false;
            var buf = new byte[needed];
            if (!GetKernelObjectSecurity(self, DaclSecurityInformation, buf, buf.Length, out needed)) return false;

            var sd = new RawSecurityDescriptor(buf, 0);
            var dacl = sd.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevision, 1);
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var mask = ProcessTerminate | ProcessCreateThread | ProcessVmOperation | ProcessVmWrite |
                       ProcessSuspendResume | ProcessSetInformation;
            // Deny ACEs must come first to take precedence
            dacl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessDenied, mask, everyone, false, null));
            sd.DiscretionaryAcl = dacl;

            var outBuf = new byte[sd.BinaryLength];
            sd.GetBinaryForm(outBuf, 0);
            return SetKernelObjectSecurity(self, DaclSecurityInformation, outBuf);
        }
        catch { return false; }
    }
}
