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
