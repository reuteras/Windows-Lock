using System.Text;

namespace PeerLink;

/// <summary>
/// The pairing string a user copies from the Mac (§9.2):
/// <c>mbl1:</c> + Base32(sender_id ‖ key ‖ crc16) in groups of four, 104 characters in all.
/// The CRC catches typing mistakes; it is not a security check.
/// </summary>
public sealed class PairingCode
{
    public const string Prefix = "mbl1:";
    internal const int PayloadSize = 16 + PeerFrame.KeySize;
    internal const int EncodedLength = 80;

    public Guid SenderId { get; }

    /// <summary>The raw 32-byte key. Store it with DPAPI and drop this object.</summary>
    public byte[] Key { get; }

    public PairingCode(Guid senderId, byte[] key)
    {
        if (key.Length != PeerFrame.KeySize)
        {
            throw new ArgumentException($"Key must be {PeerFrame.KeySize} bytes.", nameof(key));
        }
        SenderId = senderId;
        Key = (byte[])key.Clone();
    }

    public enum DecodeError
    {
        None,
        MissingPrefix,
        BadLength,
        BadCharacter,
        ChecksumMismatch,
    }

    /// <summary>The string shown to the user.</summary>
    public override string ToString()
    {
        var bytes = new byte[PayloadSize + 2];
        SenderId.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        Key.CopyTo(bytes, 16);
        var crc = Crc16(bytes.AsSpan(0, PayloadSize));
        bytes[PayloadSize] = (byte)(crc >> 8);
        bytes[PayloadSize + 1] = (byte)(crc & 0xFF);
        var encoded = Base32.Encode(bytes);
        var builder = new StringBuilder(Prefix, Prefix.Length + encoded.Length + encoded.Length / 4);
        for (var index = 0; index < encoded.Length; index += 4)
        {
            if (index > 0)
            {
                builder.Append('-');
            }
            builder.Append(encoded, index, Math.Min(4, encoded.Length - index));
        }
        return builder.ToString();
    }

    /// <summary>Parses a pasted string. Case, whitespace and dashes are ignored.</summary>
    public static bool TryParse(string input, out PairingCode? code, out DecodeError error)
    {
        code = null;
        var trimmed = input.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = DecodeError.MissingPrefix;
            return false;
        }
        var body = new StringBuilder(EncodedLength);
        foreach (var character in trimmed.AsSpan(Prefix.Length))
        {
            if (!char.IsWhiteSpace(character) && character != '-')
            {
                body.Append(char.ToUpperInvariant(character));
            }
        }
        if (body.Length != EncodedLength)
        {
            error = DecodeError.BadLength;
            return false;
        }
        var bytes = Base32.Decode(body.ToString());
        if (bytes is null || bytes.Length != PayloadSize + 2)
        {
            error = DecodeError.BadCharacter;
            return false;
        }
        var crc = (ushort)((bytes[PayloadSize] << 8) | bytes[PayloadSize + 1]);
        if (crc != Crc16(bytes.AsSpan(0, PayloadSize)))
        {
            error = DecodeError.ChecksumMismatch;
            return false;
        }
        code = new PairingCode(new Guid(bytes.AsSpan(0, 16), bigEndian: true), bytes[16..PayloadSize]);
        Array.Clear(bytes);
        error = DecodeError.None;
        return true;
    }

    /// <summary>CRC-16/CCITT-FALSE: poly 0x1021, init 0xFFFF, no reflection. Check: "123456789" → 0x29B1.</summary>
    internal static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xFFFF;
        foreach (var value in bytes)
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }
        return crc;
    }
}

/// <summary>RFC 4648 Base32, upper case, no padding. Small enough to not need a dependency.</summary>
internal static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        var output = new StringBuilder((bytes.Length * 8 + 4) / 5);
        uint buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                output.Append(Alphabet[(int)((buffer >> bits) & 0x1F)]);
            }
        }
        if (bits > 0)
        {
            output.Append(Alphabet[(int)((buffer << (5 - bits)) & 0x1F)]);
        }
        return output.ToString();
    }

    /// <summary>Returns null on a character outside the alphabet, or on non-zero trailing bits.</summary>
    public static byte[]? Decode(string text)
    {
        var output = new List<byte>(text.Length * 5 / 8);
        uint buffer = 0;
        var bits = 0;
        foreach (var character in text)
        {
            var value = Alphabet.IndexOf(character, StringComparison.Ordinal);
            if (value < 0)
            {
                return null;
            }
            buffer = (buffer << 5) | (uint)value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        if (bits >= 5 || (buffer & ((1u << bits) - 1)) != 0)
        {
            return null;
        }
        return [.. output];
    }
}
