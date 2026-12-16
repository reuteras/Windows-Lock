using System.Security.Cryptography;
using System.Text;
using PeerLink;
using Xunit;

namespace PeerLink.Tests;

public sealed class PeerFrameTests
{
    private readonly byte[] _key = PeerFrame.MakeKey();
    private readonly Guid _sender = Guid.NewGuid();

    [Fact]
    public void RoundTrip()
    {
        var payload = "{\"hello\":\"world\"}"u8.ToArray();
        var frame = PeerFrame.Seal(PeerMessageType.State, _sender, payload, _key);
        Assert.Equal(PeerFrame.MinSize + payload.Length, frame.Length);
        Assert.True(PeerFrame.TryParseHeader(frame, out var header, out _));
        Assert.Equal(PeerMessageType.State, header.Type);
        Assert.Equal(_sender, header.SenderId);
        Assert.True(PeerFrame.TryOpen(frame, _key, out var plaintext, out _));
        Assert.Equal(payload, plaintext);
    }

    [Fact]
    public void NonceIsFreshPerMessage()
    {
        var first = PeerFrame.Seal(PeerMessageType.State, _sender, "x"u8, _key);
        var second = PeerFrame.Seal(PeerMessageType.State, _sender, "x"u8, _key);
        Assert.NotEqual(first.AsSpan(22, 12).ToArray(), second.AsSpan(22, 12).ToArray());
    }

    [Fact]
    public void WrongKeyFails()
    {
        var frame = PeerFrame.Seal(PeerMessageType.State, _sender, "x"u8, _key);
        Assert.False(PeerFrame.TryOpen(frame, PeerFrame.MakeKey(), out _, out var rejection));
        Assert.Equal(PeerRejection.Auth, rejection);
    }

    [Fact]
    public void EveryByteAfterTypeIsAuthenticated()
    {
        var frame = PeerFrame.Seal(PeerMessageType.State, _sender, "x"u8, _key);
        for (var index = 6; index < frame.Length; index++)
        {
            var tampered = (byte[])frame.Clone();
            tampered[index] ^= 0x01;
            Assert.False(PeerFrame.TryOpen(tampered, _key, out _, out _), $"byte {index}");
        }
    }

    [Fact]
    public void SizeLimits()
    {
        var largest = new byte[PeerFrame.MaxPayloadSize];
        var frame = PeerFrame.Seal(PeerMessageType.State, _sender, largest, _key);
        Assert.Equal(PeerFrame.MaxSize, frame.Length);
        Assert.True(PeerFrame.TryOpen(frame, _key, out _, out _));
        Assert.Throws<ArgumentException>(() =>
            PeerFrame.Seal(PeerMessageType.State, _sender, new byte[PeerFrame.MaxPayloadSize + 1], _key));
        Assert.Throws<ArgumentException>(() =>
            PeerFrame.Seal(PeerMessageType.State, _sender, "x"u8, new byte[16]));
        Assert.Throws<ArgumentException>(() =>
            PeerFrame.Seal(PeerMessageType.State, _sender, "x"u8, _key, [1, 2, 3]));
    }

    [Fact]
    public void GuidBytesAreBigEndianLikeSwiftUuid()
    {
        var frame = PeerFrame.Seal(
            PeerMessageType.State, Guid.Parse("00112233-4455-6677-8899-AABBCCDDEEFF"), "x"u8, _key);
        Assert.Equal("00112233445566778899aabbccddeeff", Convert.ToHexStringLower(frame.AsSpan(6, 16)));
    }

    /// <summary>
    /// A cheap stand-in for a fuzz target (§13.3): random and mutated datagrams are rejected
    /// without throwing, and never accepted.
    /// </summary>
    [Fact]
    public void RandomInputIsRejected()
    {
        var receiver = new PeerReceiver();
        receiver.Pair(_sender, _key);
        const long now = 1_765_894_125_000;
        var payload = Encoding.UTF8.GetBytes(
            "{\"v\":1,\"session\":\"b3f1c2d4e5a6f708\",\"seq\":1,\"ts\":1765894125000,"
            + "\"state\":{\"away\":false,\"mac_locked\":false,\"sleeping\":false,\"disabled\":false},"
            + "\"reason\":\"heartbeat\",\"episode\":0,\"interval_ms\":5000}");
        var valid = PeerFrame.Seal(PeerMessageType.State, _sender, payload, _key);
        for (var round = 0; round < 20_000; round++)
        {
            byte[] bytes;
            if (RandomNumberGenerator.GetInt32(2) == 0)
            {
                bytes = RandomNumberGenerator.GetBytes(RandomNumberGenerator.GetInt32(601));
            }
            else
            {
                bytes = (byte[])valid.Clone();
                var flips = RandomNumberGenerator.GetInt32(1, 5);
                for (var flip = 0; flip < flips; flip++)
                {
                    bytes[RandomNumberGenerator.GetInt32(bytes.Length)] ^= (byte)RandomNumberGenerator.GetInt32(1, 256);
                }
                // Two flips of the same byte by the same value cancel out, giving back the valid frame.
                if (bytes.AsSpan().SequenceEqual(valid))
                {
                    continue;
                }
            }
            Assert.False(receiver.TryReceive(bytes, now, out _, out _));
        }
        Assert.True(receiver.TryReceive(valid, now, out _, out _));
    }
}
