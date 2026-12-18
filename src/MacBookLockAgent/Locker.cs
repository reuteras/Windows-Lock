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
    private readonly Action<string, string, ToolTipIcon> _notify;
    private readonly System.Windows.Forms.Timer _verifyTimer = new() { Interval = VerifyAfterMs };
    /// <summary>The agent's last lock request, reported once the user unlocks.</summary>
    private (DateTimeOffset At, LockReason Reason, string PeerName)? _lastRequest;
    private bool _reportOnUnlock;

    public Locker(AgentLog log, Action<string, string, ToolTipIcon> notify)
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

    /// <summary>The result of the last lock request and the message that caused it, for ACKs (§10.4).</summary>
    public LockResult Result { get; } = new();

    public void SetLocked(bool locked)
    {
        var wasLocked = IsLocked;
        IsLocked = locked;
        if (locked)
        {
            // Only a lock that follows the agent's own request is reported; Win+L and idle locks are not.
            // A lock that arrives late (after the 3 s check failed) still counts, for up to a minute.
            _reportOnUnlock = Result.SessionLocked(NowMs());
            _verifyTimer.Stop();
            LastLockFailed = false;
        }
        else if (wasLocked && _reportOnUnlock && _lastRequest is { } request)
        {
            // Shown after unlock, not when locking: then the user is away and the screen is locked.
            _reportOnUnlock = false;
            _notify("Locked by MacBook Lock", $"This PC was locked at {FormatTime(request.At)} because {Describe(request)}.", ToolTipIcon.Info);
        }
    }

    /// <summary>
    /// Locks unless already locked or a lock is pending. Either way the result is now reported for
    /// <paramref name="request"/>: locked at once if the PC is locked already (§10.2).
    /// </summary>
    public void Lock(LockReason reason, string peerName, LockRequest request)
    {
        Result.Requested(request, IsLocked, NowMs());
        if (IsLocked || IsPending)
        {
            return;
        }
        LastLockReason = reason.WireName();
        _lastRequest = (DateTimeOffset.Now, reason, peerName);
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
        Result.TimedOut();
        _log.Error("the session did not lock within 3 s; turning the display off instead");
        // A broadcast with a timeout: a hung window must not block the agent.
        NativeMethods.SendMessageTimeoutW(
            NativeMethods.HwndBroadcast, NativeMethods.WmSysCommand, NativeMethods.ScMonitorPower, 2,
            NativeMethods.SmtoAbortIfHung, 1_000, out _);
        var detail = _lastRequest is { } request
            ? $"At {FormatTime(request.At)} this PC should have locked because {Describe(request)}"
            : "The Mac asked this PC to lock";
        _notify("Lock failed", $"{detail}, but Windows did not lock. The display was turned off.", ToolTipIcon.Warning);
    }

    private static string Describe((DateTimeOffset At, LockReason Reason, string PeerName) request) => request.Reason switch
    {
        LockReason.Away => $"you walked away from {request.PeerName}",
        LockReason.LockNow => $"Lock Now was used on {request.PeerName}",
        _ => $"{request.PeerName} asked it to",
    };

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Local time; the date too when it was not today.</summary>
    private static string FormatTime(DateTimeOffset at) =>
        at.ToString(at.Date == DateTimeOffset.Now.Date ? "HH:mm" : "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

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
