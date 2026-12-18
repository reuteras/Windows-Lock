namespace PeerLink;

/// <summary>Timing defaults and ranges (§8.5). All values in milliseconds.</summary>
public static class PeerTiming
{
    public const int DefaultHeartbeatIntervalMs = 5_000;
    public const int MinHeartbeatIntervalMs = 2_000;
    public const int MaxHeartbeatIntervalMs = 30_000;
    public const long DefaultSkewWindowMs = 30_000;
    public const long MinSkewWindowMs = 5_000;
    public const long MaxSkewWindowMs = 300_000;
    /// <summary>The agent's pairing window: one budget for the whole exchange, code comparison included.</summary>
    public const long PairingWindowMs = 120_000;

    /// <summary>
    /// Silence after which the agent shows the Mac as not responding: max(3 × interval, 10 s).
    /// Display only: silence never locks (§8.5).
    /// </summary>
    public static long NotRespondingMs(int intervalMs) => Math.Max(3L * intervalMs, 10_000);
}

/// <summary>
/// What a <see cref="ReplayGuard"/> has accepted, so the agent can keep it across a restart.
/// <see cref="AcceptedAtMs"/> is the receiver's own clock when the last message was accepted.
/// </summary>
public sealed record ReplayState(string Session, ulong LastSeq, long SessionFirstTimestamp, long AcceptedAtMs)
{
    /// <summary>
    /// True while a message this guard accepted could still pass the skew check. A message
    /// accepted at <c>t</c> had <c>ts ≤ t + window</c>, so it is stale once <c>now &gt; t + 2 × window</c>.
    /// After that the state protects nothing and is dropped, which also forgets a session whose
    /// start a later clock correction on the Mac could put in the future.
    /// </summary>
    public bool CanStillMatter(long nowMs, long skewWindowMs) =>
        (Int128)nowMs - AcceptedAtMs <= 2 * (Int128)skewWindowMs;

    /// <summary>Same checks as the wire: a stored file is input too.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => PeerSession.IsValid(Session) && LastSeq >= 1;
}

/// <summary>
/// Replay protection for messages from one paired Mac (§8.7). The agent saves <see cref="State"/>
/// and restores it after a restart or reload; with nothing restored, the first fresh message
/// establishes the session.
/// </summary>
public sealed class ReplayGuard
{
    public ReplayGuard(long skewWindowMs = PeerTiming.DefaultSkewWindowMs, ReplayState? restore = null)
    {
        SkewWindowMs = skewWindowMs;
        if (restore is { IsValid: true })
        {
            CurrentSession = restore.Session;
            LastSeq = restore.LastSeq;
            SessionFirstTimestamp = restore.SessionFirstTimestamp;
            _acceptedAtMs = restore.AcceptedAtMs;
        }
    }

    private long _acceptedAtMs;

    public long SkewWindowMs { get; }
    public string? CurrentSession { get; private set; }
    public ulong LastSeq { get; private set; }
    public long SessionFirstTimestamp { get; private set; }

    /// <summary>What has been accepted so far, or null before the first message.</summary>
    public ReplayState? State => CurrentSession is { } session
        ? new ReplayState(session, LastSeq, SessionFirstTimestamp, _acceptedAtMs)
        : null;

    /// <summary>Steps 5 and 6 of §8.6. On success records (session, seq); on failure changes nothing.</summary>
    public bool TryAccept(string session, ulong seq, long timestamp, long nowMs, out PeerRejection rejection)
    {
        // Int128 avoids overflow: the timestamp comes from the network.
        if (Int128.Abs((Int128)timestamp - nowMs) > SkewWindowMs)
        {
            rejection = PeerRejection.ClockSkew;
            return false;
        }
        rejection = PeerRejection.Replay;
        if (session == CurrentSession)
        {
            if (seq <= LastSeq)
            {
                return false;
            }
            LastSeq = seq;
            _acceptedAtMs = nowMs;
            return true;
        }
        // A new session id. Reject it if it started before the current one, so a captured
        // message from an older session cannot roll state back.
        if (CurrentSession is not null && timestamp < SessionFirstTimestamp)
        {
            return false;
        }
        CurrentSession = session;
        LastSeq = seq;
        SessionFirstTimestamp = timestamp;
        _acceptedAtMs = nowMs;
        return true;
    }
}
