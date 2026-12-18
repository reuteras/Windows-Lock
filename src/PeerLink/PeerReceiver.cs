namespace PeerLink;

/// <summary>A message that passed every check in <see cref="PeerReceiver"/>.</summary>
public sealed record AcceptedMessage(Guid SenderId, PeerMessageType Type, StatePayload Payload);

/// <summary>
/// Agent side: validates an incoming datagram in the order of §8.6 and stops at the first failure.
/// Nothing that fails here may produce a reply. Not thread-safe: callers serialize access.
/// </summary>
/// <remarks>
/// One receiver opens exactly one message type with one key: <see cref="PeerMessageType.State"/>
/// for the paired Mac with the stored key, or <see cref="PeerMessageType.PairConfirm"/> for a
/// pairing in progress with the pending key. The key is chosen by type, never by trying several
/// (§8.6 step 2), because the Mac's <c>sender_id</c> stays the same across re-pairing.
/// Same behaviour as PeerReceiver.swift in MacBook-lock.
/// </remarks>
public sealed class PeerReceiver : IDisposable
{
    private readonly byte[] _key;
    private readonly Dictionary<PeerRejection, long> _counters = new();
    private ReplayGuard _guard;

    public PeerReceiver(
        PeerMessageType accepts,
        Guid senderId,
        ReadOnlySpan<byte> key,
        long skewWindowMs = PeerTiming.DefaultSkewWindowMs,
        ReplayState? restore = null)
    {
        if (accepts is not (PeerMessageType.State or PeerMessageType.PairConfirm))
        {
            throw new ArgumentOutOfRangeException(nameof(accepts));
        }
        if (key.Length != PeerFrame.KeySize)
        {
            throw new ArgumentException($"Key must be {PeerFrame.KeySize} bytes.", nameof(key));
        }
        Accepts = accepts;
        SenderId = senderId;
        SkewWindowMs = skewWindowMs;
        _key = key.ToArray();
        _guard = new ReplayGuard(skewWindowMs, restore);
    }

    public PeerMessageType Accepts { get; }
    public Guid SenderId { get; }
    public long SkewWindowMs { get; }

    /// <summary>The key, used to seal ACKs to this Mac.</summary>
    public ReadOnlySpan<byte> Key => _key;

    /// <summary>What the replay guard has accepted, for the agent to save (§8.7).</summary>
    public ReplayState? ReplayState => _guard.State;

    /// <summary>Rejections per class, for the status window.</summary>
    public IReadOnlyDictionary<PeerRejection, long> Counters => _counters;

    /// <summary>
    /// The receiver for the newly paired Mac once a pairing completes: same key, and the replay
    /// guard that accepted PAIR_CONFIRM carries over (§8.7).
    /// </summary>
    public PeerReceiver PromotedToState() =>
        new(PeerMessageType.State, SenderId, _key, SkewWindowMs) { _guard = _guard };

    /// <summary>Runs the validation steps; counts the first failure.</summary>
    public bool TryReceive(ReadOnlySpan<byte> datagram, long nowMs, out AcceptedMessage? accepted, out PeerRejection rejection)
    {
        if (Validate(datagram, nowMs, out accepted, out rejection))
        {
            return true;
        }
        _counters[rejection] = _counters.GetValueOrDefault(rejection) + 1;
        return false;
    }

    private bool Validate(ReadOnlySpan<byte> datagram, long nowMs, out AcceptedMessage? accepted, out PeerRejection rejection)
    {
        accepted = null;
        // 1. Size, magic, version, and the one type this receiver accepts.
        if (!PeerFrame.TryParseHeader(datagram, out var header, out rejection))
        {
            return false;
        }
        if (header.Type != Accepts)
        {
            rejection = PeerRejection.UnknownType;
            return false;
        }
        // 2. Known sender.
        if (header.SenderId != SenderId)
        {
            rejection = PeerRejection.UnknownSender;
            return false;
        }
        // 3. Authenticate and decrypt.
        if (!PeerFrame.TryOpen(datagram, _key, out var plaintext, out rejection))
        {
            return false;
        }
        // 4. Schema.
        var payload = PeerJson.Decode<StatePayload>(plaintext);
        if (payload is null || !payload.IsValid(Accepts))
        {
            rejection = PeerRejection.Schema;
            return false;
        }
        // 5 + 6. Clock skew, then replay.
        if (!_guard.TryAccept(payload.Session, payload.Seq, payload.Timestamp, nowMs, out rejection))
        {
            return false;
        }
        accepted = new AcceptedMessage(header.SenderId, Accepts, payload);
        return true;
    }

    /// <summary>Zeroes the key.</summary>
    public void Dispose() => Array.Clear(_key);
}
