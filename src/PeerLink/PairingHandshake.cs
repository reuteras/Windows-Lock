using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace PeerLink;

// Pairing (§9): an ephemeral P-256 key exchange in which the Mac commits to its key before it
// sees the agent's, so a man in the middle has one 1-in-a-million guess at making the two
// comparison codes equal. Both sides derive the pairing key and the code from the transcript.
// Same behaviour as PairingHandshake.swift in MacBook-lock; only .NET built-in cryptography.

/// <summary>The cleartext pairing messages (§9.3). They share the first 22 bytes of a frame.</summary>
public enum PairingMessageType : byte
{
    /// <summary>Mac → agent: <c>pairing_id</c> and the commitment.</summary>
    Hello = 0x10,
    /// <summary>Agent → Mac: the agent's public key and nonce.</summary>
    Key = 0x11,
    /// <summary>Mac → agent: the Mac's public key and nonce, which must match the commitment.</summary>
    Reveal = 0x12,
}

/// <summary>
/// Why a pairing message was refused. <see cref="Size"/>, <see cref="Magic"/>,
/// <see cref="Version"/> and <see cref="Type"/> mean the datagram is not the expected pairing
/// message: drop it. The others mean someone sent a message for this attempt that does not fit
/// it, which may be an attack: abort the attempt and warn the user (§9.3).
/// </summary>
public enum PairingRejection
{
    Size,
    Magic,
    Version,
    /// <summary>Not the message type expected at this step.</summary>
    Type,
    /// <summary><c>pairing_id</c> is not the one of this attempt.</summary>
    PairingId,
    /// <summary><c>sender_id</c> is our own, or not the one that started this attempt.</summary>
    Sender,
    /// <summary>The public key is not a valid uncompressed P-256 point.</summary>
    Point,
    /// <summary>PAIR_REVEAL does not match the commitment in PAIR_HELLO.</summary>
    Commitment,
    /// <summary>A different message arrived for a step that already has one.</summary>
    Conflict,
}

public static class PairingRejections
{
    /// <summary>The name used in <c>vectors.json</c> and in logs.</summary>
    public static string WireName(this PairingRejection rejection) => rejection switch
    {
        PairingRejection.Size => "size",
        PairingRejection.Magic => "magic",
        PairingRejection.Version => "version",
        PairingRejection.Type => "type",
        PairingRejection.PairingId => "pairing_id",
        PairingRejection.Sender => "sender",
        PairingRejection.Point => "point",
        PairingRejection.Commitment => "commitment",
        PairingRejection.Conflict => "conflict",
        _ => "unknown",
    };

    /// <summary>Whether the attempt must be aborted (see <see cref="PairingRejection"/>).</summary>
    public static bool AbortsAttempt(this PairingRejection rejection) =>
        rejection is not (PairingRejection.Size or PairingRejection.Magic or PairingRejection.Version or PairingRejection.Type);
}

/// <summary>What a completed exchange yields on both sides. Dispose it to zero the key.</summary>
public sealed class PairingResult : IDisposable
{
    internal PairingResult(byte[] key, string code, Guid peerId, byte[] transcriptHash)
    {
        Key = key;
        Code = code;
        PeerId = peerId;
        TranscriptHash = transcriptHash;
    }

    /// <summary>
    /// The new 256-bit pairing key. Store it only after the user confirmed the code and
    /// PAIR_CONFIRM was accepted (§9.2).
    /// </summary>
    public byte[] Key { get; }

    /// <summary>Six digits, with leading zeros. Never log it.</summary>
    public string Code { get; }

    /// <summary>The other side's <c>sender_id</c>.</summary>
    public Guid PeerId { get; }

    /// <summary>SHA-256 of PAIR_HELLO ‖ PAIR_KEY ‖ PAIR_REVEAL.</summary>
    public byte[] TranscriptHash { get; }

    /// <summary>The code as shown to the user: <c>123 456</c>.</summary>
    public string DisplayCode => $"{Code[..3]} {Code[3..]}";

    public void Dispose() => CryptographicOperations.ZeroMemory(Key);
}

/// <summary>
/// Agent side of the exchange, for one pairing window. Feed it the datagrams of the attempt;
/// it answers PAIR_HELLO with PAIR_KEY and checks PAIR_REVEAL against the commitment. After a
/// rejection that aborts the attempt it refuses everything with that rejection; the caller
/// should dispose it and close the window. Not thread-safe.
/// </summary>
public sealed class PairingResponder : IDisposable
{
    private readonly ECDiffieHellman _privateKey;
    private readonly byte[] _nonce;
    private byte[]? _hello;
    private byte[]? _keyMessage;
    private byte[]? _reveal;
    private PairingRejection? _abortedWith;

    public PairingResponder(Guid senderId)
        : this(senderId, ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256), RandomNumberGenerator.GetBytes(PairingWire.NonceSize))
    {
    }

    /// <summary>Fixed inputs, for the test vectors only. Takes ownership of <paramref name="privateKey"/>.</summary>
    internal PairingResponder(Guid senderId, ECDiffieHellman privateKey, byte[] nonce)
    {
        if (nonce.Length != PairingWire.NonceSize)
        {
            throw new ArgumentException($"Nonce must be {PairingWire.NonceSize} bytes.", nameof(nonce));
        }
        SenderId = senderId;
        _privateKey = privateKey;
        _nonce = nonce;
    }

    /// <summary>This agent's <c>sender_id</c>.</summary>
    public Guid SenderId { get; }

    /// <summary>The Mac that started this attempt, once PAIR_HELLO has arrived.</summary>
    public Guid? PeerId { get; private set; }

    /// <summary>Set once a valid PAIR_REVEAL has arrived.</summary>
    public PairingResult? Result { get; private set; }

    /// <summary>
    /// Handles PAIR_HELLO and returns PAIR_KEY to send back. The first PAIR_HELLO binds the
    /// attempt; a repeat of it gets the same reply, and any other one is a <see cref="PairingRejection.Conflict"/>.
    /// </summary>
    public bool TryReceiveHello(ReadOnlySpan<byte> datagram, out byte[] reply, out PairingRejection rejection)
    {
        reply = [];
        if (_abortedWith is { } aborted)
        {
            rejection = aborted;
            return false;
        }
        if (!ReceiveHello(datagram, out reply, out rejection))
        {
            Remember(rejection);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Handles PAIR_REVEAL: checks the commitment, then the point, and derives the key and code.
    /// A repeat of the same message returns the same result.
    /// </summary>
    public bool TryReceiveReveal(ReadOnlySpan<byte> datagram, out PairingResult? result, out PairingRejection rejection)
    {
        result = null;
        if (_abortedWith is { } aborted)
        {
            rejection = aborted;
            return false;
        }
        if (!ReceiveReveal(datagram, out result, out rejection))
        {
            Remember(rejection);
            return false;
        }
        return true;
    }

    private bool ReceiveHello(ReadOnlySpan<byte> datagram, out byte[] reply, out PairingRejection rejection)
    {
        reply = [];
        if (!PairingWire.TryParse(datagram, PairingMessageType.Hello, out var message, out rejection))
        {
            return false;
        }
        if (_hello is not null && _keyMessage is not null)
        {
            if (!datagram.SequenceEqual(_hello))
            {
                rejection = PairingRejection.Conflict;
                return false;
            }
            reply = _keyMessage;
            return true;
        }
        if (message.SenderId == SenderId)
        {
            rejection = PairingRejection.Sender;
            return false;
        }
        var keyMessage = PairingWire.Prefix(PairingMessageType.Key, SenderId, message.PairingId);
        PairingWire.PublicKey(_privateKey).CopyTo(keyMessage.AsSpan(PairingWire.PrefixSize));
        _nonce.CopyTo(keyMessage.AsSpan(PairingWire.PrefixSize + PairingWire.PublicKeySize));
        _hello = datagram.ToArray();
        _keyMessage = keyMessage;
        PeerId = message.SenderId;
        reply = keyMessage;
        return true;
    }

    private bool ReceiveReveal(ReadOnlySpan<byte> datagram, out PairingResult? result, out PairingRejection rejection)
    {
        result = null;
        if (_hello is null || _keyMessage is null || PeerId is not { } peerId)
        {
            rejection = PairingRejection.Type;
            return false;
        }
        if (!PairingWire.TryParse(datagram, PairingMessageType.Reveal, out var message, out rejection))
        {
            return false;
        }
        if (_reveal is not null && Result is not null)
        {
            if (!datagram.SequenceEqual(_reveal))
            {
                rejection = PairingRejection.Conflict;
                return false;
            }
            result = Result;
            return true;
        }
        ReadOnlySpan<byte> helloPairingId = _hello.AsSpan(PairingWire.PairingIdOffset, PairingWire.PairingIdSize);
        if (!message.PairingId.SequenceEqual(helloPairingId))
        {
            rejection = PairingRejection.PairingId;
            return false;
        }
        if (message.SenderId != peerId)
        {
            rejection = PairingRejection.Sender;
            return false;
        }
        var publicKey = message.Body[..PairingWire.PublicKeySize];
        var peerNonce = message.Body[PairingWire.PublicKeySize..];
        var expected = PairingWire.Commitment(publicKey, peerNonce);
        if (!CryptographicOperations.FixedTimeEquals(expected, _hello.AsSpan(PairingWire.PrefixSize)))
        {
            rejection = PairingRejection.Commitment;
            return false;
        }
        if (!PairingWire.TryDerive(_privateKey, publicKey, peerId, [_hello, _keyMessage, datagram.ToArray()], out var derived))
        {
            rejection = PairingRejection.Point;
            return false;
        }
        _reveal = datagram.ToArray();
        Result = derived;
        result = derived;
        rejection = default;
        return true;
    }

    private void Remember(PairingRejection rejection)
    {
        if (rejection.AbortsAttempt())
        {
            _abortedWith = rejection;
        }
    }

    /// <summary>Discards the ephemeral private key and zeroes the derived key.</summary>
    public void Dispose()
    {
        _privateKey.Dispose();
        CryptographicOperations.ZeroMemory(_nonce);
        Result?.Dispose();
    }
}

/// <summary>
/// Mac side of the exchange. The agent never runs it; it exists so the tests can check the
/// vectors from both sides and run whole exchanges against <see cref="PairingResponder"/>.
/// </summary>
internal sealed class PairingInitiator : IDisposable
{
    private readonly ECDiffieHellman _privateKey;
    private readonly byte[] _nonce;
    private byte[]? _keyMessage;

    public PairingInitiator(Guid senderId)
        : this(
            senderId,
            ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256),
            RandomNumberGenerator.GetBytes(PairingWire.NonceSize),
            RandomNumberGenerator.GetBytes(PairingWire.PairingIdSize))
    {
    }

    /// <summary>Fixed inputs, for the test vectors only. Takes ownership of <paramref name="privateKey"/>.</summary>
    public PairingInitiator(Guid senderId, ECDiffieHellman privateKey, byte[] nonce, byte[] pairingId)
    {
        if (nonce.Length != PairingWire.NonceSize || pairingId.Length != PairingWire.PairingIdSize)
        {
            throw new ArgumentException("Nonce and pairing_id must be 16 bytes.");
        }
        SenderId = senderId;
        _privateKey = privateKey;
        _nonce = nonce;
        PairingId = pairingId;
        Hello = PairingWire.Prefix(PairingMessageType.Hello, senderId, pairingId);
        PairingWire.Commitment(PairingWire.PublicKey(privateKey), nonce).CopyTo(Hello.AsSpan(PairingWire.PrefixSize));
    }

    public Guid SenderId { get; }
    public byte[] PairingId { get; }

    /// <summary>PAIR_HELLO, ready to send.</summary>
    public byte[] Hello { get; }

    /// <summary>PAIR_REVEAL, once PAIR_KEY has arrived.</summary>
    public byte[]? Reveal { get; private set; }

    public PairingResult? Result { get; private set; }

    /// <summary>Handles PAIR_KEY. A repeat of the same message returns the same result.</summary>
    public bool TryReceiveKey(ReadOnlySpan<byte> datagram, out PairingResult? result, out PairingRejection rejection)
    {
        result = null;
        // Parse first: a stray datagram is dropped, only a well-formed different PAIR_KEY conflicts.
        if (!PairingWire.TryParse(datagram, PairingMessageType.Key, out var message, out rejection))
        {
            return false;
        }
        if (_keyMessage is not null && Result is not null)
        {
            if (!datagram.SequenceEqual(_keyMessage))
            {
                rejection = PairingRejection.Conflict;
                return false;
            }
            result = Result;
            return true;
        }
        if (!message.PairingId.SequenceEqual(PairingId))
        {
            rejection = PairingRejection.PairingId;
            return false;
        }
        if (message.SenderId == SenderId)
        {
            rejection = PairingRejection.Sender;
            return false;
        }
        var reveal = PairingWire.Prefix(PairingMessageType.Reveal, SenderId, PairingId);
        PairingWire.PublicKey(_privateKey).CopyTo(reveal.AsSpan(PairingWire.PrefixSize));
        _nonce.CopyTo(reveal.AsSpan(PairingWire.PrefixSize + PairingWire.PublicKeySize));
        var keyMessage = datagram.ToArray();
        var peerKey = message.Body[..PairingWire.PublicKeySize];
        if (!PairingWire.TryDerive(_privateKey, peerKey, message.SenderId, [Hello, keyMessage, reveal], out var derived))
        {
            rejection = PairingRejection.Point;
            return false;
        }
        _keyMessage = keyMessage;
        Reveal = reveal;
        Result = derived;
        result = derived;
        return true;
    }

    public void Dispose()
    {
        _privateKey.Dispose();
        Result?.Dispose();
    }
}

/// <summary>Encoding, parsing and derivation shared by both roles (§9.3, §9.4).</summary>
internal static class PairingWire
{
    public const int PrefixSize = 38;
    public const int SenderOffset = 6;
    public const int PairingIdOffset = 22;
    public const int PairingIdSize = 16;
    public const int NonceSize = 16;
    public const int PublicKeySize = 65;
    public const int CommitmentSize = 32;

    private static ReadOnlySpan<byte> CommitLabel => "MBL1 pair commit"u8;
    private static ReadOnlySpan<byte> KeyInfo => "MBL1 pairing key"u8;
    private static ReadOnlySpan<byte> CodeInfo => "MBL1 pairing code"u8;

    /// <summary>The P-256 field prime p and curve coefficient b (SEC 2, §2.4.2); a = −3.</summary>
    private static readonly BigInteger FieldPrime = Unsigned(Convert.FromHexString(
        "FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF"));
    private static readonly BigInteger CurveB = Unsigned(Convert.FromHexString(
        "5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B"));

    public readonly ref struct Message(Guid senderId, ReadOnlySpan<byte> pairingId, ReadOnlySpan<byte> body)
    {
        public Guid SenderId { get; } = senderId;
        public ReadOnlySpan<byte> PairingId { get; } = pairingId;
        public ReadOnlySpan<byte> Body { get; } = body;
    }

    /// <summary>The exact size of each message type.</summary>
    public static int SizeOf(PairingMessageType type) => type switch
    {
        PairingMessageType.Hello => PrefixSize + CommitmentSize,
        _ => PrefixSize + PublicKeySize + NonceSize,
    };

    /// <summary>A message of the right size with its first 38 bytes filled in.</summary>
    public static byte[] Prefix(PairingMessageType type, Guid senderId, ReadOnlySpan<byte> pairingId)
    {
        var message = new byte[SizeOf(type)];
        PeerFrame.Magic.CopyTo(message);
        message[4] = PeerFrame.Version;
        message[5] = (byte)type;
        senderId.TryWriteBytes(message.AsSpan(SenderOffset, 16), bigEndian: true, out _);
        pairingId.CopyTo(message.AsSpan(PairingIdOffset, PairingIdSize));
        return message;
    }

    /// <summary>Checks in order: size bounds, magic, version, type, exact size.</summary>
    public static bool TryParse(ReadOnlySpan<byte> datagram, PairingMessageType type, out Message message, out PairingRejection rejection)
    {
        message = default;
        if (datagram.Length < PrefixSize || datagram.Length > PeerFrame.MaxSize)
        {
            rejection = PairingRejection.Size;
            return false;
        }
        if (!datagram[..4].SequenceEqual(PeerFrame.Magic))
        {
            rejection = PairingRejection.Magic;
            return false;
        }
        if (datagram[4] != PeerFrame.Version)
        {
            rejection = PairingRejection.Version;
            return false;
        }
        if (datagram[5] != (byte)type)
        {
            rejection = PairingRejection.Type;
            return false;
        }
        if (datagram.Length != SizeOf(type))
        {
            rejection = PairingRejection.Size;
            return false;
        }
        message = new Message(
            new Guid(datagram.Slice(SenderOffset, 16), bigEndian: true),
            datagram.Slice(PairingIdOffset, PairingIdSize),
            datagram[PrefixSize..]);
        rejection = default;
        return true;
    }

    /// <summary>SHA-256("MBL1 pair commit" ‖ public key ‖ nonce).</summary>
    public static byte[] Commitment(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> nonce)
    {
        var input = new byte[CommitLabel.Length + publicKey.Length + nonce.Length];
        CommitLabel.CopyTo(input);
        publicKey.CopyTo(input.AsSpan(CommitLabel.Length));
        nonce.CopyTo(input.AsSpan(CommitLabel.Length + publicKey.Length));
        return SHA256.HashData(input);
    }

    /// <summary>The uncompressed X9.63 form of a key's public point: 0x04 ‖ X ‖ Y.</summary>
    public static byte[] PublicKey(ECDiffieHellman key)
    {
        var parameters = key.ExportParameters(includePrivateParameters: false);
        var output = new byte[PublicKeySize];
        output[0] = 0x04;
        parameters.Q.X!.CopyTo(output.AsSpan(1, 32));
        parameters.Q.Y!.CopyTo(output.AsSpan(33, 32));
        return output;
    }

    /// <summary>
    /// An uncompressed X9.63 P-256 point: prefix 0x04, both coordinates below p, and on the
    /// curve. Checked here, not left to the platform's key import, which checks it again.
    /// </summary>
    public static bool IsValidPoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != PublicKeySize || bytes[0] != 0x04)
        {
            return false;
        }
        var x = Unsigned(bytes.Slice(1, 32));
        var y = Unsigned(bytes.Slice(33, 32));
        if (x >= FieldPrime || y >= FieldPrime)
        {
            return false;
        }
        // y² = x³ − 3x + b (mod p). The point at infinity has no uncompressed encoding.
        var left = BigInteger.ModPow(y, 2, FieldPrime);
        var right = ((BigInteger.ModPow(x, 3, FieldPrime) - 3 * x + CurveB) % FieldPrime + FieldPrime) % FieldPrime;
        return left == right;
    }

    /// <summary>A key from fixed private parameters, for the test vectors.</summary>
    public static ECDiffieHellman FixedKey(ReadOnlySpan<byte> privateScalar, ReadOnlySpan<byte> publicKey) =>
        ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privateScalar.ToArray(),
            Q = new ECPoint { X = publicKey.Slice(1, 32).ToArray(), Y = publicKey.Slice(33, 32).ToArray() },
        });

    /// <summary>
    /// Checks the peer's point, then derives the key and code from the ECDH secret and the
    /// transcript (§9.4). False means the point is not valid.
    /// </summary>
    public static bool TryDerive(
        ECDiffieHellman privateKey,
        ReadOnlySpan<byte> peerPublicKey,
        Guid peerId,
        byte[][] transcriptMessages,
        out PairingResult? result)
    {
        result = null;
        if (!IsValidPoint(peerPublicKey))
        {
            return false;
        }
        byte[] secret;
        try
        {
            using var peer = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = peerPublicKey.Slice(1, 32).ToArray(), Y = peerPublicKey.Slice(33, 32).ToArray() },
            });
            secret = privateKey.DeriveRawSecretAgreement(peer.PublicKey);
        }
        catch (CryptographicException)
        {
            return false;
        }
        try
        {
            var transcript = SHA256.HashData(transcriptMessages.SelectMany(m => m).ToArray());
            var key = new byte[PeerFrame.KeySize];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, transcript, KeyInfo);
            Span<byte> codeBytes = stackalloc byte[8];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, codeBytes, transcript, CodeInfo);
            var code = (BinaryPrimitives.ReadUInt64BigEndian(codeBytes) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            CryptographicOperations.ZeroMemory(codeBytes);
            result = new PairingResult(key, code, peerId, transcript);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static BigInteger Unsigned(ReadOnlySpan<byte> bigEndian) => new(bigEndian, isUnsigned: true, isBigEndian: true);
}
