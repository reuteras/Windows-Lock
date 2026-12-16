namespace PeerLink;

/// <summary>A message that passed every check in <see cref="PeerReceiver"/>.</summary>
public sealed record AcceptedMessage(Guid SenderId, PeerMessageType Type, StatePayload Payload);

/// <summary>
/// Agent side: validates an incoming datagram in the order of §8.6 and stops at the first failure.
/// Nothing that fails here may produce a reply. Not thread-safe: callers serialize access.
/// </summary>
public sealed class PeerReceiver(long skewWindowMs = PeerTiming.DefaultSkewWindowMs)
{
    private sealed record Peer(byte[] Key, ReplayGuard Guard);

    private readonly Dictionary<Guid, Peer> _peers = new();
    private readonly Dictionary<PeerRejection, long> _counters = new();

    public long SkewWindowMs { get; } = skewWindowMs;

    public bool IsEmpty => _peers.Count == 0;

    public IReadOnlyCollection<Guid> PeerIds => _peers.Keys;

    /// <summary>Rejections per class, for the status window.</summary>
    public IReadOnlyDictionary<PeerRejection, long> Counters => _counters;

    /// <summary>Adds or replaces a paired Mac. Replacing resets its replay state.</summary>
    public void Pair(Guid senderId, byte[] key)
    {
        if (key.Length != PeerFrame.KeySize)
        {
            throw new ArgumentException($"Key must be {PeerFrame.KeySize} bytes.", nameof(key));
        }
        _peers[senderId] = new Peer((byte[])key.Clone(), new ReplayGuard(SkewWindowMs));
    }

    public void Unpair(Guid senderId)
    {
        if (_peers.Remove(senderId, out var peer))
        {
            Array.Clear(peer.Key);
        }
    }

    /// <summary>The key for a paired Mac, used to seal ACKs.</summary>
    public bool TryGetKey(Guid senderId, out byte[] key)
    {
        if (_peers.TryGetValue(senderId, out var peer))
        {
            key = peer.Key;
            return true;
        }
        key = [];
        return false;
    }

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
        // 1. Size, magic, version. An agent accepts only Mac → agent types.
        if (!PeerFrame.TryParseHeader(datagram, out var header, out rejection))
        {
            return false;
        }
        if (header.Type is not { } type || type is not (PeerMessageType.State or PeerMessageType.PairConfirm))
        {
            rejection = PeerRejection.UnknownType;
            return false;
        }
        // 2. Known sender.
        if (!_peers.TryGetValue(header.SenderId, out var peer))
        {
            rejection = PeerRejection.UnknownSender;
            return false;
        }
        // 3. Authenticate and decrypt.
        if (!PeerFrame.TryOpen(datagram, peer.Key, out var plaintext, out rejection))
        {
            return false;
        }
        // 4. Schema.
        var payload = PeerJson.Decode<StatePayload>(plaintext);
        if (payload is null || !payload.IsValid(type))
        {
            rejection = PeerRejection.Schema;
            return false;
        }
        // 5 + 6. Clock skew, then replay.
        if (!peer.Guard.TryAccept(payload.Session, payload.Seq, payload.Timestamp, nowMs, out rejection))
        {
            return false;
        }
        accepted = new AcceptedMessage(header.SenderId, type, payload);
        return true;
    }
}
