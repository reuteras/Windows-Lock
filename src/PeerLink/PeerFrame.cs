// Section numbers (§) in this project refer to docs/peer-lock.md in reuteras/MacBook-lock.
using System.Security.Cryptography;

namespace PeerLink;

/// <summary>Message types carried in byte 5 of a frame (§8.4).</summary>
public enum PeerMessageType : byte
{
    /// <summary>Mac → agent: heartbeat or state change.</summary>
    State = 0x01,
    /// <summary>Agent → Mac: acknowledgement of an authenticated message.</summary>
    Ack = 0x02,
    /// <summary>Mac → agent: proves both sides hold the same key after pairing.</summary>
    PairConfirm = 0x03,
}

/// <summary>Why a datagram was dropped. One counter per value on the receiving side (§8.6).</summary>
public enum PeerRejection
{
    /// <summary>Shorter than header plus tag, or longer than 512 bytes.</summary>
    Size,
    /// <summary>Does not start with <c>MBL1</c>.</summary>
    Magic,
    /// <summary>Frame version is not 1.</summary>
    Version,
    /// <summary><c>msg_type</c> is not one this side accepts.</summary>
    UnknownType,
    /// <summary><c>sender_id</c> is not a paired peer.</summary>
    UnknownSender,
    /// <summary>AES-GCM open failed: wrong key, or header or ciphertext changed.</summary>
    Auth,
    /// <summary>Payload is not valid JSON for the type, or <c>v</c> is unsupported.</summary>
    Schema,
    /// <summary>Payload timestamp is outside the clock-skew window.</summary>
    ClockSkew,
    /// <summary>The replay guard rejected <c>(session, seq)</c>.</summary>
    Replay,
}

public static class PeerRejectionExtensions
{
    /// <summary>The name used in <c>vectors.json</c> and in logs.</summary>
    public static string WireName(this PeerRejection rejection) => rejection switch
    {
        PeerRejection.Size => "size",
        PeerRejection.Magic => "magic",
        PeerRejection.Version => "version",
        PeerRejection.UnknownType => "unknown_type",
        PeerRejection.UnknownSender => "unknown_sender",
        PeerRejection.Auth => "auth",
        PeerRejection.Schema => "schema",
        PeerRejection.ClockSkew => "clock_skew",
        PeerRejection.Replay => "replay",
        _ => "unknown",
    };
}

/// <summary>The authenticated, unencrypted part of a frame.</summary>
/// <param name="RawType">The raw <c>msg_type</c> byte; may be a type this side does not know.</param>
public readonly record struct PeerFrameHeader(byte RawType, Guid SenderId)
{
    public PeerMessageType? Type => Enum.IsDefined((PeerMessageType)RawType) ? (PeerMessageType)RawType : null;
}

/// <summary>
/// The wire format of one Peer Lock datagram (§8.2):
/// magic "MBL1" (4) · version 0x01 (1) · msg_type (1) · sender_id (16) · nonce (12) ·
/// ciphertext (n) · tag (16). AES-256-GCM with AAD = bytes 0..33.
/// </summary>
public static class PeerFrame
{
    public const byte Version = 0x01;
    public const int HeaderSize = 34;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int MaxSize = 512;
    public const int MinSize = HeaderSize + TagSize;
    public const int MaxPayloadSize = MaxSize - MinSize;
    public const int KeySize = 32;
    private const int SenderOffset = 6;
    private const int NonceOffset = 22;

    public static ReadOnlySpan<byte> Magic => "MBL1"u8;

    /// <summary>Encrypts <paramref name="payload"/> into a frame.</summary>
    /// <param name="nonce">For test vectors only. Leave empty so every message gets a fresh random nonce.</param>
    public static byte[] Seal(
        PeerMessageType type,
        Guid senderId,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce = default)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException($"Key must be {KeySize} bytes.", nameof(key));
        }
        if (payload.Length > MaxPayloadSize)
        {
            throw new ArgumentException($"Payload is larger than {MaxPayloadSize} bytes.", nameof(payload));
        }
        if (!nonce.IsEmpty && nonce.Length != NonceSize)
        {
            throw new ArgumentException($"Nonce must be {NonceSize} bytes.", nameof(nonce));
        }

        var frame = new byte[MinSize + payload.Length];
        Magic.CopyTo(frame);
        frame[4] = Version;
        frame[5] = (byte)type;
        senderId.TryWriteBytes(frame.AsSpan(SenderOffset, 16), bigEndian: true, out _);
        var nonceSpan = frame.AsSpan(NonceOffset, NonceSize);
        if (nonce.IsEmpty)
        {
            RandomNumberGenerator.Fill(nonceSpan);
        }
        else
        {
            nonce.CopyTo(nonceSpan);
        }

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(
            nonceSpan,
            payload,
            frame.AsSpan(HeaderSize, payload.Length),
            frame.AsSpan(HeaderSize + payload.Length, TagSize),
            frame.AsSpan(0, HeaderSize));
        return frame;
    }

    /// <summary>Step 1 of §8.6: size, magic and version. Does not touch any key.</summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> frame, out PeerFrameHeader header, out PeerRejection rejection)
    {
        header = default;
        if (frame.Length < MinSize || frame.Length > MaxSize)
        {
            rejection = PeerRejection.Size;
            return false;
        }
        if (!frame[..4].SequenceEqual(Magic))
        {
            rejection = PeerRejection.Magic;
            return false;
        }
        if (frame[4] != Version)
        {
            rejection = PeerRejection.Version;
            return false;
        }
        header = new PeerFrameHeader(frame[5], new Guid(frame.Slice(SenderOffset, 16), bigEndian: true));
        rejection = default;
        return true;
    }

    /// <summary>Step 3 of §8.6: authenticates header and ciphertext and returns the plaintext.</summary>
    public static bool TryOpen(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> key, out byte[] plaintext, out PeerRejection rejection)
    {
        plaintext = [];
        if (!TryParseHeader(frame, out _, out rejection))
        {
            return false;
        }
        if (key.Length != KeySize)
        {
            rejection = PeerRejection.Auth;
            return false;
        }
        var cipherLength = frame.Length - MinSize;
        var output = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                frame.Slice(NonceOffset, NonceSize),
                frame.Slice(HeaderSize, cipherLength),
                frame[^TagSize..],
                output,
                frame[..HeaderSize]);
        }
        catch (CryptographicException)
        {
            rejection = PeerRejection.Auth;
            return false;
        }
        plaintext = output;
        return true;
    }

    /// <summary>A new random 256-bit pairing key.</summary>
    public static byte[] MakeKey() => RandomNumberGenerator.GetBytes(KeySize);
}
