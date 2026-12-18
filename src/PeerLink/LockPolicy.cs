namespace PeerLink;

/// <summary>Why the agent locked its PC. <see cref="LockReasons.WireName"/> is sent as <c>pc.last_lock_reason</c>.</summary>
public enum LockReason
{
    /// <summary>MacBook Lock locked the Mac automatically (a new <c>away</c> episode).</summary>
    Away,
    /// <summary>Lock Now in MacBook Lock's menu.</summary>
    LockNow,
}

public static class LockReasons
{
    public static string WireName(this LockReason reason) => reason switch
    {
        LockReason.Away => "away",
        LockReason.LockNow => "lock_now",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };
}

/// <summary>The result of a lock, reported as <c>pc.lock</c> (§10.4).</summary>
public enum LockOutcome
{
    /// <summary>LockWorkStation was called; the lock event has not arrived yet.</summary>
    Pending,
    /// <summary>The session locked, or was locked already.</summary>
    Locked,
    /// <summary>No lock event within 3 s.</summary>
    Failed,
}

public static class LockOutcomes
{
    public static string WireName(this LockOutcome outcome) => outcome switch
    {
        LockOutcome.Pending => "pending",
        LockOutcome.Locked => "locked",
        LockOutcome.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };
}

/// <summary>
/// The result of the agent's most recent lock and the STATE message that triggered it (§10.4).
/// Every ACK carries both until the next lock request replaces them. Pure logic, so it can be
/// tested without Windows: the caller reports the request, the lock event and the 3 s timeout.
/// </summary>
public sealed class LockResult
{
    /// <summary>A lock event this long after a failed request still counts for it.</summary>
    public const long LateLockMs = 60_000;

    private long _requestedAtMs;

    public LockOutcome? Outcome { get; private set; }
    public LockRequest? Request { get; private set; }

    /// <summary>
    /// A lock request from the Mac. Locked at once if the session is locked already (§10.2); otherwise
    /// pending. A request while another is pending replaces it: that one lock answers both, and the
    /// newer seq still matches the older request on the Mac (§11.3).
    /// </summary>
    public void Requested(LockRequest request, bool alreadyLocked, long nowMs)
    {
        Request = request;
        Outcome = alreadyLocked ? LockOutcome.Locked : LockOutcome.Pending;
        _requestedAtMs = nowMs;
    }

    /// <summary>
    /// The session locked. Returns true if that answers the request: it was pending, or it failed
    /// less than <see cref="LateLockMs"/> ago and the lock arrived late.
    /// </summary>
    public bool SessionLocked(long nowMs)
    {
        if (Outcome == LockOutcome.Pending
            || (Outcome == LockOutcome.Failed && (Int128)nowMs - _requestedAtMs < LateLockMs))
        {
            Outcome = LockOutcome.Locked;
            return true;
        }
        return false;
    }

    /// <summary>No lock event within the verification time.</summary>
    public void TimedOut()
    {
        if (Outcome == LockOutcome.Pending)
        {
            Outcome = LockOutcome.Failed;
        }
    }
}

/// <summary>
/// Agent side: decides when to lock, for the one paired Mac (§10). Pure logic: feed it payloads
/// that passed <see cref="PeerReceiver"/>. The caller locks only if the PC is not already locked;
/// the policy consumes the trigger either way.
/// </summary>
/// <remarks>
/// The PC locks only when MacBook Lock locked the Mac: on a new <c>away</c> episode or on
/// <c>lock_now</c>. <c>sleeping</c>, <c>disabled</c>, <c>goodbye</c> and silence never lock (§6, G2).
/// There are no options: locking is always on once paired (G3).
///
/// Baseline: the first accepted message after the agent starts, or after a pairing completes,
/// only records state. An <c>away</c> episode already in progress then does not lock, so
/// restarting the agent (or logging on) never causes a spurious lock (§10.3, §15 scenario 9).
/// Create a new instance when a pairing completes.
///
/// Same behaviour as LockPolicy.swift in MacBook-lock.
/// </remarks>
public sealed class LockPolicy
{
    private bool _hasBaseline;
    private (string Session, uint Episode)? _consumedEpisode;

    /// <summary>Handles an accepted STATE message. Returns a reason when the PC should lock now.</summary>
    public LockReason? Receive(StatePayload payload)
    {
        switch (payload.Reason)
        {
            case PeerReason.LockNow:
                _hasBaseline = true;
                ConsumeEpisodeIfAway(payload);
                return LockReason.LockNow;
            case PeerReason.Test:
            case PeerReason.PairConfirm:
                return null;
        }

        if (!_hasBaseline)
        {
            _hasBaseline = true;
            ConsumeEpisodeIfAway(payload);
            return null;
        }
        // away together with disabled cannot come from a correct Mac (it never sets away while
        // automatic locking is off); refuse it anyway, so the episode still counts once it clears.
        if (!payload.State.Away || payload.State.Disabled || IsConsumed(payload))
        {
            return null;
        }
        _consumedEpisode = (payload.Session, payload.Episode);
        return LockReason.Away;
    }

    private bool IsConsumed(StatePayload payload) =>
        _consumedEpisode is { } consumed && consumed.Session == payload.Session && consumed.Episode == payload.Episode;

    private void ConsumeEpisodeIfAway(StatePayload payload)
    {
        if (payload.State.Away)
        {
            _consumedEpisode = (payload.Session, payload.Episode);
        }
    }
}
