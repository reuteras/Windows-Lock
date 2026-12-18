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
    public void AckPausedUntilIsOmittedUnlessPaused()
    {
        var pc = new PcStatus { Locked = false, AgentVersion = "1.0.0" };
        var ack = new AckPayload { AckSession = "0a1b2c3d4e5f6071", AckSeq = 1, Timestamp = 1, Pc = pc };
        Assert.DoesNotContain("paused_until", Encoding.UTF8.GetString(PeerJson.Encode(ack)), StringComparison.Ordinal);

        var paused = ack with { Pc = pc with { PausedUntil = 1_765_897_723_456 } };
        var json = Encoding.UTF8.GetString(PeerJson.Encode(paused));
        Assert.Contains("\"paused_until\":1765897723456", json, StringComparison.Ordinal);
        var decoded = PeerJson.Decode<AckPayload>(Encoding.UTF8.GetBytes(json));
        Assert.Equal(paused, decoded);
        Assert.True(decoded!.IsValid);
        Assert.False((ack with { Pc = pc with { PausedUntil = 0 } }).IsValid);
    }

    /// <summary>Two fresh receivers for the same Mac and key; each frame goes to the one it names.</summary>
    [Fact]
    public void FramesThroughReceiver()
    {
        var skew = Root.GetProperty("skew_window_ms").GetInt64();
        var sender = Guid.Parse(Root.GetProperty("sender_id").GetString()!);
        using var state = new PeerReceiver(PeerMessageType.State, sender, Key, skew);
        using var pairConfirm = new PeerReceiver(PeerMessageType.PairConfirm, sender, Key, skew);
        var now = Root.GetProperty("now_ms").GetInt64();
        var checkedCount = 0;
        foreach (var vector in Frames.Where(f => f.GetProperty("direction").GetString() == "to_agent"))
        {
            var receiver = vector.GetProperty("receiver").GetString() switch
            {
                "state" => state,
                "pair_confirm" => pairConfirm,
                var other => throw new InvalidOperationException($"unknown receiver {other}"),
            };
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
    public void AckLockResultIsOmittedBeforeTheFirstLock()
    {
        var pc = new PcStatus { Locked = false, AgentVersion = "1.0.0" };
        var ack = new AckPayload { AckSession = "0a1b2c3d4e5f6071", AckSeq = 1, Timestamp = 1, Pc = pc };
        var json = Encoding.UTF8.GetString(PeerJson.Encode(ack));
        Assert.DoesNotContain("\"lock\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("lock_req", json, StringComparison.Ordinal);
        Assert.DoesNotContain("IsValid", json, StringComparison.Ordinal);
        Assert.True(ack.IsValid);
    }

    [Fact]
    public void AckWithALockResultRoundTrips()
    {
        var ack = new AckPayload
        {
            AckSession = "0a1b2c3d4e5f6071",
            AckSeq = 3,
            Timestamp = 1_765_894_125_030,
            Pc = new PcStatus
            {
                Locked = true,
                Lock = LockOutcome.Locked.WireName(),
                LockReq = new LockRequest { Session = "0a1b2c3d4e5f6071", Seq = 2 },
                LastLockReason = "lock_now",
                AgentVersion = "1.0.0",
            },
        };
        var json = Encoding.UTF8.GetString(PeerJson.Encode(ack));
        Assert.DoesNotContain("IsValid", json, StringComparison.Ordinal);
        Assert.Contains("\"lock\":\"locked\",\"lock_req\":{\"session\":\"0a1b2c3d4e5f6071\",\"seq\":2}", json, StringComparison.Ordinal);
        var decoded = PeerJson.Decode<AckPayload>(Encoding.UTF8.GetBytes(json));
        Assert.NotNull(decoded);
        Assert.Equal(ack.Pc.LockReq, decoded.Pc.LockReq);
        Assert.Equal("locked", decoded.Pc.Lock);
        Assert.True(decoded.IsValid);
    }

    [Fact]
    public void AckLockAndLockReqComeTogether()
    {
        var pc = new PcStatus { Locked = false, AgentVersion = "1.0.0" };
        var ack = new AckPayload { AckSession = "0a1b2c3d4e5f6071", AckSeq = 1, Timestamp = 1, Pc = pc };
        var request = new LockRequest { Session = "0a1b2c3d4e5f6071", Seq = 1 };
        Assert.False((ack with { Pc = pc with { Lock = "pending" } }).IsValid);
        Assert.False((ack with { Pc = pc with { LockReq = request } }).IsValid);
        Assert.False((ack with { Pc = pc with { Lock = "pending", LockReq = request with { Seq = 0 } } }).IsValid);
        Assert.False((ack with { Pc = pc with { Lock = "pending", LockReq = request with { Session = "0A1B2C3D4E5F6071" } } }).IsValid);
        // A value this agent does not know is still valid: the Mac ignores it (§8.3).
        Assert.True((ack with { Pc = pc with { Lock = "something_new", LockReq = request } }).IsValid);
        Assert.False((ack with { Pc = pc with { AgentVersion = new string('9', PcStatus.MaxAgentVersionLength + 1) } }).IsValid);
    }

    private static JsonElement Budget => Root.GetProperty("budget");

    /// <summary>§13.3: the largest ACK this agent can send fits in the smallest STATE the Mac sends.</summary>
    [Fact]
    public void LargestAckFitsTheBudget()
    {
        var largest = new AckPayload
        {
            AckSession = "ffffffffffffffff",
            AckSeq = ulong.MaxValue,
            Timestamp = 9_999_999_999_999,
            Pc = new PcStatus
            {
                Locked = false,
                Lock = LockOutcome.Pending.WireName(),
                LockReq = new LockRequest { Session = "ffffffffffffffff", Seq = ulong.MaxValue },
                LastLockReason = LockReason.LockNow.WireName(),
                PausedUntil = 9_999_999_999_999,
                AgentVersion = new string('9', Budget.GetProperty("max_agent_version_length").GetInt32()),
            },
        };
        Assert.True(largest.IsValid);
        // The longest outcome name is the one used above.
        Assert.All(Enum.GetValues<LockOutcome>(), o => Assert.True(o.WireName().Length <= LockOutcome.Pending.WireName().Length));
        Assert.Equal(PcStatus.MaxAgentVersionLength, Budget.GetProperty("max_agent_version_length").GetInt32());
        var size = PeerJson.Encode(largest).Length;
        Assert.Equal(Budget.GetProperty("largest_ack_bytes").GetInt32(), size);
        Assert.Equal(Encoding.UTF8.GetByteCount(Budget.GetProperty("largest_ack").GetString()!), size);
        Assert.True(size <= Budget.GetProperty("min_state_plaintext_bytes").GetInt32());
    }

    /// <summary>The smallest padded STATE is valid for the agent: <c>pad</c> is ignored.</summary>
    [Fact]
    public void SmallestStateIsPaddedAndAccepted()
    {
        var smallest = Encoding.UTF8.GetBytes(Budget.GetProperty("smallest_state").GetString()!);
        Assert.Equal(Budget.GetProperty("smallest_state_bytes").GetInt32(), smallest.Length);
        Assert.True(smallest.Length >= Budget.GetProperty("min_state_plaintext_bytes").GetInt32());
        var payload = PeerJson.Decode<StatePayload>(smallest);
        Assert.NotNull(payload);
        Assert.True(payload.IsValid(PeerMessageType.State));
    }

    private static JsonElement Handshake => Root.GetProperty("handshake");

    private static byte[] Hex(string name) => Convert.FromHexString(Handshake.GetProperty(name).GetString()!);

    private static Guid Id(string name) => Guid.Parse(Handshake.GetProperty(name).GetString()!);

    private static PairingResponder Agent() => new(
        Id("agent_sender_id"),
        PairingWire.FixedKey(Hex("agent_private_key_hex"), Hex("agent_public_key_hex")),
        Hex("agent_nonce_hex"));

    private static PairingInitiator Mac() => new(
        Id("mac_sender_id"),
        PairingWire.FixedKey(Hex("mac_private_key_hex"), Hex("mac_public_key_hex")),
        Hex("mac_nonce_hex"),
        Hex("pairing_id_hex"));

    /// <summary>§9.3 and §9.4: fixed ephemeral keys and nonces give exactly these messages, key and code.</summary>
    [Fact]
    public void HandshakeMatchesFromBothSides()
    {
        Assert.Equal(Hex("mac_public_key_hex"), PairingWire.PublicKey(PairingWire.FixedKey(Hex("mac_private_key_hex"), Hex("mac_public_key_hex"))));
        Assert.Equal(Hex("commitment_hex"), PairingWire.Commitment(Hex("mac_public_key_hex"), Hex("mac_nonce_hex")));

        using var mac = Mac();
        Assert.Equal(Hex("hello_hex"), mac.Hello);

        using var agent = Agent();
        Assert.True(agent.TryReceiveHello(mac.Hello, out var pairKey, out _));
        Assert.Equal(Hex("pair_key_hex"), pairKey);
        Assert.Equal(Id("mac_sender_id"), agent.PeerId);

        Assert.True(mac.TryReceiveKey(pairKey, out var macResult, out _));
        Assert.Equal(Hex("reveal_hex"), mac.Reveal);

        Assert.True(agent.TryReceiveReveal(mac.Reveal, out var agentResult, out _));
        foreach (var result in new[] { macResult!, agentResult! })
        {
            Assert.Equal(Hex("transcript_hash_hex"), result.TranscriptHash);
            Assert.Equal(Hex("pairing_key_hex"), result.Key);
            Assert.Equal(Handshake.GetProperty("code").GetString(), result.Code);
        }
        Assert.Equal(Id("agent_sender_id"), macResult!.PeerId);
        Assert.Equal(Id("mac_sender_id"), agentResult!.PeerId);
        Assert.Equal("007 181", agentResult.DisplayCode);
    }

    [Fact]
    public void SharedSecretMatches()
    {
        using var mac = PairingWire.FixedKey(Hex("mac_private_key_hex"), Hex("mac_public_key_hex"));
        using var agent = PairingWire.FixedKey(Hex("agent_private_key_hex"), Hex("agent_public_key_hex"));
        Assert.Equal(Hex("shared_secret_hex"), mac.DeriveRawSecretAgreement(agent.PublicKey));
        Assert.Equal(Hex("shared_secret_hex"), agent.DeriveRawSecretAgreement(mac.PublicKey));
    }

    /// <summary>
    /// Each entry runs on a fresh side. Agent: byte 5 = 0x12 goes to the reveal step, anything
    /// else to the hello step. Mac: it has sent hello_hex; every message goes to the PAIR_KEY step.
    /// All but the last message must be accepted; the last gives expect.
    /// </summary>
    [Fact]
    public void HandshakeRejects()
    {
        var checkedCount = 0;
        foreach (var vector in Root.GetProperty("handshake_rejects").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString();
            var messages = vector.GetProperty("messages_hex").EnumerateArray()
                .Select(m => Convert.FromHexString(m.GetString()!)).ToList();
            var recipient = vector.GetProperty("recipient").GetString();
            using var agent = Agent();
            using var mac = Mac();
            var result = "";
            for (var index = 0; index < messages.Count; index++)
            {
                var message = messages[index];
                bool accepted;
                PairingRejection rejection;
                if (recipient == "agent")
                {
                    accepted = message.Length > 5 && message[5] == (byte)PairingMessageType.Reveal
                        ? agent.TryReceiveReveal(message, out _, out rejection)
                        : agent.TryReceiveHello(message, out _, out rejection);
                }
                else
                {
                    Assert.Equal("mac", recipient);
                    accepted = mac.TryReceiveKey(message, out _, out rejection);
                }
                result = accepted ? "accept" : rejection.WireName();
                if (index < messages.Count - 1)
                {
                    Assert.Equal($"{name} #{index}: accept", $"{name} #{index}: {result}");
                }
            }
            Assert.Equal($"{name}: {vector.GetProperty("expect").GetString()}", $"{name}: {result}");
            checkedCount++;
        }
        Assert.True(checkedCount >= 30);
    }

    /// <summary>§9.3: the explicit check rejects every invalid point in the vectors on its own.</summary>
    [Fact]
    public void InvalidPointsFailTheExplicitCheck()
    {
        Assert.True(PairingWire.IsValidPoint(Hex("mac_public_key_hex")));
        Assert.True(PairingWire.IsValidPoint(Hex("agent_public_key_hex")));
        var points = Root.GetProperty("handshake_rejects").EnumerateArray()
            .Where(v => v.GetProperty("expect").GetString() == "point")
            .Select(v => Convert.FromHexString(v.GetProperty("messages_hex").EnumerateArray().Last().GetString()!))
            .Select(m => m.AsSpan(PairingWire.PrefixSize, PairingWire.PublicKeySize).ToArray())
            .ToList();
        Assert.True(points.Count >= 14);
        Assert.All(points, point => Assert.False(PairingWire.IsValidPoint(point)));
    }
}
