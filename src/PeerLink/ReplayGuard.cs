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
/// Replay protection for messages from one paired Mac (§8.7). State is in memory only:
/// after a restart, the first fresh message establishes the session.
/// </summary>
public sealed class ReplayGuard(long skewWindowMs = PeerTiming.DefaultSkewWindowMs)
{
    public long SkewWindowMs { get; } = skewWindowMs;
    public string? CurrentSession { get; private set; }
    public ulong LastSeq { get; private set; }
    public long SessionFirstTimestamp { get; private set; }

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
        return true;
    }
}
