using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeerLink;

/// <summary>The state flags a Mac publishes (§6). Only <see cref="Away"/> can make the agent lock.</summary>
public sealed record PeerFlags
{
    /// <summary>MacBook Lock locked the Mac automatically, and the device has not come back yet.</summary>
    [JsonPropertyName("away")] public required bool Away { get; init; }
    /// <summary>The Mac is about to sleep. Informational: the agent never locks on it.</summary>
    [JsonPropertyName("sleeping")] public required bool Sleeping { get; init; }
    /// <summary>Automatic locking is off on the Mac. Informational: while set, the Mac never sends away.</summary>
    [JsonPropertyName("disabled")] public required bool Disabled { get; init; }

    public static PeerFlags None { get; } = new() { Away = false, Sleeping = false, Disabled = false };
}

/// <summary>Why a STATE message was sent (§8.3).</summary>
public enum PeerReason
{
    Heartbeat,
    StateChange,
    LockNow,
    Sleeping,
    Goodbye,
    Test,
    PairConfirm,
}

public static class PeerReasons
{
    private static readonly Dictionary<string, PeerReason> ByName = new(StringComparer.Ordinal)
    {
        ["heartbeat"] = PeerReason.Heartbeat,
        ["state_change"] = PeerReason.StateChange,
        ["lock_now"] = PeerReason.LockNow,
        ["sleeping"] = PeerReason.Sleeping,
        ["goodbye"] = PeerReason.Goodbye,
        ["test"] = PeerReason.Test,
        ["pair_confirm"] = PeerReason.PairConfirm,
    };

    /// <summary>Exact, case-sensitive match against the wire names.</summary>
    public static bool TryParse(string? name, out PeerReason reason)
    {
        reason = default;
        return name is not null && ByName.TryGetValue(name, out reason);
    }

    public static string WireName(this PeerReason reason) => reason switch
    {
        PeerReason.Heartbeat => "heartbeat",
        PeerReason.StateChange => "state_change",
        PeerReason.LockNow => "lock_now",
        PeerReason.Sleeping => "sleeping",
        PeerReason.Goodbye => "goodbye",
        PeerReason.Test => "test",
        PeerReason.PairConfirm => "pair_confirm",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    /// <summary>Reasons that always get an ACK, even past the 1/s ACK rate limit.</summary>
    public static bool AlwaysAcknowledged(this PeerReason reason) =>
        reason is PeerReason.StateChange or PeerReason.LockNow or PeerReason.Test or PeerReason.PairConfirm;
}

/// <summary>Payload of STATE and PAIR_CONFIRM messages, Mac → agent.</summary>
public sealed record StatePayload
{
    public const int SchemaVersion = 1;

    [JsonPropertyName("v")] public required int Version { get; init; }
    /// <summary>64-bit random session id, 16 lowercase hex digits, new per Mac app launch.</summary>
    [JsonPropertyName("session")] public required string Session { get; init; }
    /// <summary>Strictly increasing within a session, starting at 1.</summary>
    [JsonPropertyName("seq")] public required ulong Seq { get; init; }
    /// <summary>Sender wall clock, milliseconds since the Unix epoch.</summary>
    [JsonPropertyName("ts")] public required long Timestamp { get; init; }
    [JsonPropertyName("state")] public required PeerFlags State { get; init; }
    [JsonPropertyName("reason")] public required string ReasonName { get; init; }
    /// <summary>Increments every time <c>away</c> goes from false to true.</summary>
    [JsonPropertyName("episode")] public required uint Episode { get; init; }
    [JsonPropertyName("interval_ms")] public required int IntervalMs { get; init; }
    /// <summary>The Mac's computer name; only in PAIR_CONFIRM.</summary>
    [JsonPropertyName("peer_name")] public string? PeerName { get; init; }

    /// <summary>The parsed reason. Only meaningful after <see cref="IsValid"/> returned true.</summary>
    [JsonIgnore]
    public PeerReason Reason => PeerReasons.TryParse(ReasonName, out var reason) ? reason : PeerReason.Heartbeat;

    /// <summary>
    /// Checks beyond what deserialization enforces. PAIR_CONFIRM frames must carry
    /// <c>reason: pair_confirm</c> and a <c>peer_name</c>; STATE frames must not.
    /// </summary>
    public bool IsValid(PeerMessageType type)
    {
        if (Version != SchemaVersion || !PeerSession.IsValid(Session) || Seq < 1 || Timestamp < 0
            || IntervalMs < PeerTiming.MinHeartbeatIntervalMs || IntervalMs > PeerTiming.MaxHeartbeatIntervalMs
            || !PeerReasons.TryParse(ReasonName, out var reason))
        {
            return false;
        }
        return type switch
        {
            PeerMessageType.State => reason != PeerReason.PairConfirm && PeerName is null,
            PeerMessageType.PairConfirm => reason == PeerReason.PairConfirm
                && !string.IsNullOrEmpty(PeerName)
                && System.Text.Encoding.UTF8.GetByteCount(PeerName) <= 64,
            _ => false,
        };
    }
}

/// <summary>The STATE message that triggered a lock, reported as <c>pc.lock_req</c> (§8.3).</summary>
public sealed record LockRequest
{
    [JsonPropertyName("session")] public required string Session { get; init; }
    [JsonPropertyName("seq")] public required ulong Seq { get; init; }

    [JsonIgnore] public bool IsValid => PeerSession.IsValid(Session) && Seq >= 1;
}

/// <summary>The agent's view of its own PC, reported in every ACK.</summary>
public sealed record PcStatus
{
    /// <summary>§13.3: the longest <c>agent_version</c>, so the largest ACK stays within the budget.</summary>
    public const int MaxAgentVersionLength = 16;

    /// <summary>The session is locked now. A lock that is still pending is not locked (§8.3).</summary>
    [JsonPropertyName("locked")] public required bool Locked { get; init; }
    /// <summary>Result of the agent's most recent lock (§10.4); left out before the first.</summary>
    [JsonPropertyName("lock")] public string? Lock { get; init; }
    /// <summary>The request <see cref="Lock"/> is for; present exactly when it is.</summary>
    [JsonPropertyName("lock_req")] public LockRequest? LockReq { get; init; }
    [JsonPropertyName("last_lock_reason")] public string? LastLockReason { get; init; }
    /// <summary>
    /// While the user has paused locking on the PC: the end of the pause, ms since the Unix epoch.
    /// Left out when not paused. The Mac then does not count "not locked" after away as a failure.
    /// </summary>
    [JsonPropertyName("paused_until")] public long? PausedUntil { get; init; }
    [JsonPropertyName("agent_version")] public required string AgentVersion { get; init; }
}

/// <summary>Payload of ACK messages, agent → Mac.</summary>
public sealed record AckPayload
{
    [JsonPropertyName("v")] public int Version { get; init; } = StatePayload.SchemaVersion;
    [JsonPropertyName("ack_session")] public required string AckSession { get; init; }
    [JsonPropertyName("ack_seq")] public required ulong AckSeq { get; init; }
    [JsonPropertyName("ts")] public required long Timestamp { get; init; }
    [JsonPropertyName("pc")] public required PcStatus Pc { get; init; }

    /// <remarks>
    /// An unknown <c>lock</c> value is valid: the Mac ignores it (§8.3). Not serialized: agents up to
    /// 0.3.1 sent it as <c>"IsValid":true</c> in every ACK.
    /// </remarks>
    [JsonIgnore]
    public bool IsValid => Version == StatePayload.SchemaVersion && PeerSession.IsValid(AckSession) && AckSeq >= 1 && Timestamp >= 0
        && Pc.PausedUntil is null or > 0
        && (Pc.Lock is null) == (Pc.LockReq is null)
        && Pc.LockReq is null or { IsValid: true }
        && Pc.AgentVersion.Length <= PcStatus.MaxAgentVersionLength;
}

/// <summary>Session id helpers.</summary>
public static class PeerSession
{
    public static bool IsValid(string? session) =>
        session is { Length: 16 } && session.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}

/// <summary>JSON coding shared by both directions.</summary>
public static class PeerJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 8,
        // null for a non-nullable member ("reason": null) is a schema error, not a null reference later.
        RespectNullableAnnotations = true,
    };

    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Returns null for anything that is not valid JSON of the right shape.</summary>
    public static T? Decode<T>(ReadOnlySpan<byte> data) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
