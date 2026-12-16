using System.Runtime.InteropServices;

namespace MacBookLockAgent;

/// <summary>
/// Advertises <c>&lt;computer name&gt;._mbllock._udp.local</c> with TXT <c>v=1</c> and
/// <c>id=&lt;agent id&gt;</c> through DnsServiceRegister (§5, §12), so the Mac finds the PC
/// with Bonjour. Best effort: if it fails, the Mac can still use a manual host:port.
/// </summary>
internal sealed class MdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_mbllock._udp.local";

    private readonly AgentLog _log;
    // Kept in a field so the garbage collector does not free the callback while Windows holds it.
    private readonly NativeMethods.DnsServiceRegisterComplete _callback;
    private readonly ManualResetEventSlim _deregistered = new(false);
    private IntPtr _instance;
    private IntPtr _request;
    private bool _deregistering;

    public MdnsAdvertiser(AgentLog log)
    {
        _log = log;
        _callback = OnComplete;
    }

    public bool IsRegistered => _request != IntPtr.Zero;

    public void Register(string instanceName, int port, Guid agentId)
    {
        Unregister();
        try
        {
            var serviceName = $"{instanceName}.{ServiceType}";
            var hostName = $"{Environment.MachineName}.local";
            string[] keys = ["v", "id"];
            string[] values = ["1", agentId.ToString("D")];
            _instance = NativeMethods.DnsServiceConstructInstance(
                serviceName, hostName, IntPtr.Zero, IntPtr.Zero, (ushort)port, 0, 0, (uint)keys.Length, keys, values);
            if (_instance == IntPtr.Zero)
            {
                _log.Warn("mDNS: DnsServiceConstructInstance failed");
                return;
            }
            var request = new NativeMethods.DnsServiceRegisterRequest
            {
                Version = NativeMethods.DnsQueryRequestVersion1,
                InterfaceIndex = 0,
                ServiceInstance = _instance,
                RegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(_callback),
                QueryContext = IntPtr.Zero,
                Credentials = IntPtr.Zero,
                UnicastEnabled = 0,
            };
            // Unmanaged memory: Windows reads the request until it is deregistered.
            _request = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.DnsServiceRegisterRequest>());
            Marshal.StructureToPtr(request, _request, fDeleteOld: false);
            var status = NativeMethods.DnsServiceRegister(_request, IntPtr.Zero);
            if (status != NativeMethods.DnsRequestPending)
            {
                _log.Warn($"mDNS: DnsServiceRegister returned {status}");
                Free();
                return;
            }
            _log.Info($"mDNS: advertising {serviceName} on port {port}");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            _log.Warn($"mDNS not available on this Windows version: {exception.Message}");
            Free();
        }
    }

    public void Unregister()
    {
        if (_request == IntPtr.Zero)
        {
            return;
        }
        _deregistering = true;
        _deregistered.Reset();
        if (NativeMethods.DnsServiceDeRegister(_request, IntPtr.Zero) == NativeMethods.DnsRequestPending)
        {
            // The callback fires when deregistration is done; only then is the memory unused.
            _deregistered.Wait(TimeSpan.FromSeconds(2));
        }
        _deregistering = false;
        Free();
    }

    private void OnComplete(uint status, IntPtr queryContext, IntPtr instance)
    {
        // Runs on a Windows thread pool thread. The instance passed here is a copy we must free.
        if (instance != IntPtr.Zero)
        {
            NativeMethods.DnsServiceFreeInstance(instance);
        }
        if (_deregistering)
        {
            _deregistered.Set();
        }
        else if (status != 0)
        {
            _log.Warn($"mDNS: registration completed with status {status}");
        }
    }

    private void Free()
    {
        if (_request != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_request);
            _request = IntPtr.Zero;
        }
        if (_instance != IntPtr.Zero)
        {
            NativeMethods.DnsServiceFreeInstance(_instance);
            _instance = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        Unregister();
        _deregistered.Dispose();
    }
}
