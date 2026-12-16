using Microsoft.Win32;
using PeerLink;

namespace MacBookLockAgent;

/// <summary>
/// Locks this session and verifies that it locked (§10.4). Runs on the UI thread; the lock state
/// comes from <see cref="SessionWatcher"/>.
/// </summary>
internal sealed class Locker : IDisposable
{
    private const int VerifyAfterMs = 3_000;

    private readonly AgentLog _log;
    private readonly Action<string, string> _notify;
    private readonly System.Windows.Forms.Timer _verifyTimer = new() { Interval = VerifyAfterMs };

    public Locker(AgentLog log, Action<string, string> notify)
    {
        _log = log;
        _notify = notify;
        _verifyTimer.Tick += (_, _) => Verify();
    }

    /// <summary>True between WTS_SESSION_LOCK and WTS_SESSION_UNLOCK.</summary>
    public bool IsLocked { get; private set; }

    /// <summary>A lock was requested and the lock event has not arrived yet.</summary>
    public bool IsPending => _verifyTimer.Enabled;

    /// <summary>The last lock request did not lock the session.</summary>
    public bool LastLockFailed { get; private set; }

    public string? LastLockReason { get; private set; }

    /// <summary>What ACKs report as <c>pc.locked</c>.</summary>
    public bool ReportedLocked => IsLocked || IsPending;

    public void SetLocked(bool locked)
    {
        IsLocked = locked;
        if (locked)
        {
            _verifyTimer.Stop();
            LastLockFailed = false;
        }
    }

    /// <summary>Locks unless already locked or a lock is pending.</summary>
    public void Lock(LockReason reason, string peerName)
    {
        if (IsLocked || IsPending)
        {
            return;
        }
        LastLockReason = reason.WireName();
        _log.Info($"locking: {LastLockReason} from {peerName}");
        if (!NativeMethods.LockWorkStation())
        {
            _log.Error($"LockWorkStation failed: error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
        }
        _verifyTimer.Start();
    }

    private void Verify()
    {
        _verifyTimer.Stop();
        if (IsLocked)
        {
            return;
        }
        LastLockFailed = true;
        _log.Error("the session did not lock within 3 s; turning the display off instead");
        // A broadcast with a timeout: a hung window must not block the agent.
        NativeMethods.SendMessageTimeoutW(
            NativeMethods.HwndBroadcast, NativeMethods.WmSysCommand, NativeMethods.ScMonitorPower, 2,
            NativeMethods.SmtoAbortIfHung, 1_000, out _);
        _notify("Lock failed", "The Mac asked this PC to lock, but Windows did not lock. The display was turned off.");
    }

    /// <summary>
    /// True if Group Policy disables Win+L / LockWorkStation (DisableLockWorkstation = 1) for this user.
    /// </summary>
    public static bool IsLockDisabledByPolicy()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(path);
            if (key?.GetValue("DisableLockWorkstation") is int value && value != 0)
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose() => _verifyTimer.Dispose();
}

/// <summary>
/// A hidden window that receives WM_WTSSESSION_CHANGE for this session: lock state, and fast user
/// switching (the agent stops listening while its session is not the active one).
/// </summary>
internal sealed class SessionWatcher : NativeWindow, IDisposable
{
    public event Action<bool>? LockChanged;
    public event Action<bool>? ActiveChanged;

    public SessionWatcher()
    {
        CreateHandle(new CreateParams { Caption = "MacBookLockAgent.SessionWatcher" });
        if (!NativeMethods.WTSRegisterSessionNotification(Handle, NativeMethods.NotifyForThisSession))
        {
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WmWtsSessionChange)
        {
            switch (m.WParam.ToInt32())
            {
                case NativeMethods.WtsSessionLock:
                    LockChanged?.Invoke(true);
                    break;
                case NativeMethods.WtsSessionUnlock:
                    LockChanged?.Invoke(false);
                    break;
                case NativeMethods.WtsConsoleConnect:
                case NativeMethods.WtsRemoteConnect:
                    ActiveChanged?.Invoke(true);
                    break;
                case NativeMethods.WtsConsoleDisconnect:
                case NativeMethods.WtsRemoteDisconnect:
                    ActiveChanged?.Invoke(false);
                    break;
            }
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            NativeMethods.WTSUnRegisterSessionNotification(Handle);
            DestroyHandle();
        }
    }
}
