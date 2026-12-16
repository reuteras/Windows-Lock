namespace PeerLink;

/// <summary>Why the agent locked its PC. <see cref="LockReasons.WireName"/> is sent as <c>pc.last_lock_reason</c>.</summary>
public enum LockReason
{
    Away,
    MacLocked,
    Sleeping,
    Timeout,
    LockNow,
}

public static class LockReasons
{
    public static string WireName(this LockReason reason) => reason switch
    {
        LockReason.Away => "away",
        LockReason.MacLocked => "mac_locked",
        LockReason.Sleeping => "sleeping",
        LockReason.Timeout => "timeout",
        LockReason.LockNow => "lock_now",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };
}

/// <summary>Agent settings (§10.1). Only <see cref="LockOnAway"/> is on by default.</summary>
public sealed record LockPolicyOptions
{
    public bool LockOnAway { get; init; } = true;
    public bool LockOnMacLocked { get; init; }
    public bool LockOnSleeping { get; init; }
    /// <summary>
    /// Fail-closed heartbeat timeout in milliseconds, or null when off. The effective value is
    /// raised to max(3 × the sender's interval, 10 s).
    /// </summary>
    public long? TimeoutMs { get; init; }
    public bool RespectDisabled { get; init; } = true;
}

/// <summary>
/// Agent side: decides when to lock, for one paired Mac (§10.2, §10.3). Pure logic: feed it
/// messages that passed <see cref="PeerReceiver"/> and a 1 s tick. The caller locks only if the PC
/// is not already locked; the policy consumes the trigger either way.
/// </summary>
/// <remarks>
/// Baseline: the first accepted message after the agent starts only records state, so restarting
/// the agent (or logging on) mid-episode never causes a spurious lock (§15, scenario 13).
/// Timeout: armed by the first accepted message, so the agent does not lock at logon while the Mac
/// is off; a <c>goodbye</c> disarms it, because a clean shutdown is not a silence.
/// Same behaviour as LockPolicy.swift in MacBook-lock.
/// </remarks>
public sealed class LockPolicy(LockPolicyOptions? options = null)
{
    private PeerFlags? _previous;
    private (string Session, uint Episode)? _consumedEpisode;
    private bool _timeoutArmed;
    private int _senderIntervalMs = PeerTiming.DefaultHeartbeatIntervalMs;

    public LockPolicyOptions Options { get; set; } = options ?? new LockPolicyOptions();

    public long? LastValidMs { get; private set; }

    /// <summary>Handles an accepted STATE message. Returns a reason when the PC should lock now.</summary>
    public LockReason? Receive(StatePayload payload, long nowMs)
    {
        LastValidMs = nowMs;
        _senderIntervalMs = payload.IntervalMs;
        var reasonKind = payload.Reason;
        _timeoutArmed = reasonKind != PeerReason.Goodbye;

        switch (reasonKind)
        {
            case PeerReason.LockNow:
                ConsumeEpisodeIfAway(payload);
                _previous = payload.State;
                return LockReason.LockNow;
            case PeerReason.Test:
            case PeerReason.PairConfirm:
                // Never lock, and leave edge tracking alone so a real change is not missed.
                return null;
        }

        var state = payload.State;
        if (_previous is not { } before)
        {
            _previous = state;
            ConsumeEpisodeIfAway(payload);
            return null;
        }
        _previous = state;

        var awayCounts = state.Away && !(Options.RespectDisabled && state.Disabled);
        if (Options.LockOnAway && awayCounts && !IsConsumed(payload))
        {
            _consumedEpisode = (payload.Session, payload.Episode);
            return LockReason.Away;
        }
        if (Options.LockOnMacLocked && state.MacLocked && !before.MacLocked)
        {
            return LockReason.MacLocked;
        }
        if (Options.LockOnSleeping && state.Sleeping && !before.Sleeping)
        {
            return LockReason.Sleeping;
        }
        return null;
    }

    /// <summary>The 1 s internal tick. Returns <see cref="LockReason.Timeout"/> once per silence period.</summary>
    public LockReason? Tick(long nowMs)
    {
        if (Options.TimeoutMs is not { } configured || !_timeoutArmed || LastValidMs is not { } last)
        {
            return null;
        }
        var timeout = PeerTiming.EffectiveTimeoutMs(configured, _senderIntervalMs);
        if (nowMs - last <= timeout)
        {
            return null;
        }
        _timeoutArmed = false;
        return LockReason.Timeout;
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
