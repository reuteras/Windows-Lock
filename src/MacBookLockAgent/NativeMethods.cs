using System.Runtime.InteropServices;

namespace MacBookLockAgent;

/// <summary>Win32 functions used by the agent. Classic DllImport keeps the build free of unsafe code.</summary>
internal static class NativeMethods
{
    // user32 ---------------------------------------------------------------------------------

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool LockWorkStation();

    internal static readonly IntPtr HwndBroadcast = new(0xFFFF);
    internal const uint WmSysCommand = 0x0112;
    internal const int ScMonitorPower = 0xF170;
    internal const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    // wtsapi32 -------------------------------------------------------------------------------

    internal const int NotifyForThisSession = 0;
    internal const int WmWtsSessionChange = 0x02B1;
    internal const int WtsConsoleConnect = 0x1;
    internal const int WtsConsoleDisconnect = 0x2;
    internal const int WtsRemoteConnect = 0x3;
    internal const int WtsRemoteDisconnect = 0x4;
    internal const int WtsSessionLock = 0x7;
    internal const int WtsSessionUnlock = 0x8;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    // crypt32 (DPAPI) ------------------------------------------------------------------------

    internal const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr LocalFree(IntPtr memory);

    // dnsapi (mDNS service registration, Windows 10 1903+) -----------------------------------

    internal const uint DnsQueryRequestVersion1 = 1;
    internal const uint DnsRequestPending = 9506;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DnsServiceRegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr ServiceInstance;
        public IntPtr RegisterCompletionCallback;
        public IntPtr QueryContext;
        public IntPtr Credentials;
        public int UnicastEnabled;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void DnsServiceRegisterComplete(uint status, IntPtr queryContext, IntPtr instance);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr DnsServiceConstructInstance(
        string serviceName, string hostName, IntPtr ip4, IntPtr ip6,
        ushort port, ushort priority, ushort weight, uint propertyCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);

    [DllImport("dnsapi.dll")]
    internal static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    internal static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    internal static extern void DnsServiceFreeInstance(IntPtr instance);
}
