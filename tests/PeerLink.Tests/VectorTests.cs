using System.Text;
using System.Text.Json;
using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>
/// The shared interoperability vectors from MacBook-lock (§14). Same checks as VectorTests.swift:
/// these prove the C# agent and the Swift app agree byte for byte.
/// </summary>
public sealed class VectorTests
{
    private static readonly JsonElement Root = Load();

    private static JsonElement Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "vectors.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone();
    }

    private static byte[] Key => Convert.FromHexString(Root.GetProperty("key_hex").GetString()!);

    private static IEnumerable<JsonElement> Frames => Root.GetProperty("frames").EnumerateArray();

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [Fact]
    public void FramesThroughReceiver()
    {
        var receiver = new PeerReceiver(Root.GetProperty("skew_window_ms").GetInt64());
        receiver.Pair(Guid.Parse(Root.GetProperty("sender_id").GetString()!), Key);
        var now = Root.GetProperty("now_ms").GetInt64();
        var checkedCount = 0;
        foreach (var vector in Frames.Where(f => f.GetProperty("direction").GetString() == "to_agent"))
        {
            var frame = Convert.FromHexString(vector.GetProperty("frame_hex").GetString()!);
            var result = receiver.TryReceive(frame, now, out _, out var rejection) ? "accept" : rejection.WireName();
            var name = vector.GetProperty("name").GetString();
            Assert.Equal($"{name}: {vector.GetProperty("expect").GetString()}", $"{name}: {result}");
            checkedCount++;
        }
        Assert.True(checkedCount > 20);
    }

    [Fact]
    public void EncodingMatches()
    {
        var checkedCount = 0;
        foreach (var vector in Frames)
        {
            var sender = OptionalString(vector, "sender_id");
            var nonce = OptionalString(vector, "nonce_hex");
            var payload = OptionalString(vector, "payload");
            if (sender is null || nonce is null || payload is null
                || !vector.TryGetProperty("msg_type", out var typeElement))
            {
                continue;
            }
            var frame = PeerFrame.Seal(
                (PeerMessageType)typeElement.GetByte(),
                Guid.Parse(sender),
                Encoding.UTF8.GetBytes(payload),
                Key,
                Convert.FromHexString(nonce));
            Assert.Equal(vector.GetProperty("frame_hex").GetString(), Convert.ToHexStringLower(frame));
            checkedCount++;
        }
        Assert.True(checkedCount > 5);
    }

    [Fact]
    public void AckFramesOpen()
    {
        var acks = Frames.Where(f => f.GetProperty("direction").GetString() == "to_mac").ToList();
        Assert.NotEmpty(acks);
        foreach (var vector in acks)
        {
            var frame = Convert.FromHexString(vector.GetProperty("frame_hex").GetString()!);
            Assert.True(PeerFrame.TryOpen(frame, Key, out var plaintext, out _));
            var ack = PeerJson.Decode<AckPayload>(plaintext);
            Assert.NotNull(ack);
            Assert.True(ack.IsValid);
        }
    }

    [Fact]
    public void AckWeEncodeRoundTrips()
    {
        var ack = new AckPayload
        {
            AckSession = "0a1b2c3d4e5f6071",
            AckSeq = 2,
            Timestamp = 1_765_894_125_014,
            Pc = new PcStatus { Locked = true, LastLockReason = "lock_now", AgentVersion = "1.0.0" },
        };
        var json = Encoding.UTF8.GetString(PeerJson.Encode(ack));
        Assert.Contains("\"ack_session\":\"0a1b2c3d4e5f6071\"", json, StringComparison.Ordinal);
        Assert.Contains("\"last_lock_reason\":\"lock_now\"", json, StringComparison.Ordinal);
        Assert.Equal(ack, PeerJson.Decode<AckPayload>(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void PairingVectors()
    {
        foreach (var vector in Root.GetProperty("pairing").EnumerateArray())
        {
            var code = new PairingCode(
                Guid.Parse(vector.GetProperty("sender_id").GetString()!),
                Convert.FromHexString(vector.GetProperty("key_hex").GetString()!));
            var expected = vector.GetProperty("code").GetString()!;
            Assert.Equal(expected, code.ToString());
            Assert.True(PairingCode.TryParse(expected, out var parsed, out _));
            Assert.Equal(code.SenderId, parsed!.SenderId);
            Assert.Equal(code.Key, parsed.Key);
        }
    }
}
