using System.Security.Cryptography;
using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>§9 beyond the fixed vectors: random keys, a man in the middle, aborts and random input.</summary>
public sealed class PairingHandshakeTests
{
    private readonly Guid _macId = Guid.NewGuid();
    private readonly Guid _agentId = Guid.NewGuid();

    [Fact]
    public void RandomExchangeAgreesAndHasFixedSizes()
    {
        using var mac = new PairingInitiator(_macId);
        using var agent = new PairingResponder(_agentId);
        Assert.Equal(70, mac.Hello.Length);
        Assert.True(agent.TryReceiveHello(mac.Hello, out var pairKey, out _));
        Assert.Equal(119, pairKey.Length);
        Assert.True(mac.TryReceiveKey(pairKey, out var macResult, out _));
        Assert.Equal(119, mac.Reveal!.Length);
        Assert.True(agent.TryReceiveReveal(mac.Reveal, out var agentResult, out _));
        Assert.Equal(macResult!.Key, agentResult!.Key);
        Assert.Equal(macResult.Code, agentResult.Code);
        Assert.Matches("^[0-9]{6}$", agentResult.Code);
        Assert.Matches("^[0-9]{3} [0-9]{3}$", agentResult.DisplayCode);
        Assert.Equal(32, agentResult.Key.Length);
    }

    [Fact]
    public void RepeatsGetTheSameAnswer()
    {
        using var mac = new PairingInitiator(_macId);
        using var agent = new PairingResponder(_agentId);
        Assert.True(agent.TryReceiveHello(mac.Hello, out var first, out _));
        Assert.True(agent.TryReceiveHello(mac.Hello, out var second, out _));
        Assert.Equal(first, second);
        Assert.True(mac.TryReceiveKey(first, out _, out _));
        Assert.True(agent.TryReceiveReveal(mac.Reveal, out var one, out _));
        Assert.True(agent.TryReceiveReveal(mac.Reveal, out var two, out _));
        Assert.Same(one, two);
    }

    /// <summary>
    /// §9.5: an attacker that runs one exchange with the Mac and another with the agent ends up
    /// with two different keys, so the codes match only by chance (1 in 10⁶).
    /// </summary>
    [Fact]
    public void ManInTheMiddleGetsDifferentKeys()
    {
        using var mac = new PairingInitiator(_macId);
        using var agent = new PairingResponder(_agentId);
        // The attacker poses as the agent to the Mac, and as a Mac to the agent.
        using var fakeAgent = new PairingResponder(Guid.NewGuid());
        using var fakeMac = new PairingInitiator(_macId);

        Assert.True(fakeAgent.TryReceiveHello(mac.Hello, out var toMac, out _));
        Assert.True(mac.TryReceiveKey(toMac, out var macResult, out _));
        Assert.True(agent.TryReceiveHello(fakeMac.Hello, out var toFakeMac, out _));
        Assert.True(fakeMac.TryReceiveKey(toFakeMac, out _, out _));
        Assert.True(agent.TryReceiveReveal(fakeMac.Reveal, out var agentResult, out _));
        Assert.NotEqual(macResult!.Key, agentResult!.Key);

        // Relaying the Mac's real reveal to the agent fails: it does not match the fake commitment.
        using var agent2 = new PairingResponder(_agentId);
        Assert.True(agent2.TryReceiveHello(fakeMac.Hello, out _, out _));
        Assert.False(agent2.TryReceiveReveal(mac.Reveal, out _, out var rejection));
        Assert.True(rejection is PairingRejection.PairingId or PairingRejection.Commitment);
    }

    [Fact]
    public void AbortIsFinal()
    {
        using var mac = new PairingInitiator(_macId);
        using var other = new PairingInitiator(Guid.NewGuid());
        using var agent = new PairingResponder(_agentId);
        Assert.True(agent.TryReceiveHello(mac.Hello, out var pairKey, out _));
        Assert.False(agent.TryReceiveHello(other.Hello, out _, out var rejection));
        Assert.Equal(PairingRejection.Conflict, rejection);
        Assert.True(rejection.AbortsAttempt());
        // Even the right messages are refused once the attempt is aborted.
        Assert.False(agent.TryReceiveHello(mac.Hello, out _, out rejection));
        Assert.Equal(PairingRejection.Conflict, rejection);
        Assert.True(mac.TryReceiveKey(pairKey, out _, out _));
        Assert.False(agent.TryReceiveReveal(mac.Reveal, out _, out rejection));
        Assert.Equal(PairingRejection.Conflict, rejection);
    }

    [Fact]
    public void StrayDatagramsDoNotAbort()
    {
        using var mac = new PairingInitiator(_macId);
        using var agent = new PairingResponder(_agentId);
        Assert.False(agent.TryReceiveHello(new byte[10], out _, out var rejection));
        Assert.Equal(PairingRejection.Size, rejection);
        Assert.False(rejection.AbortsAttempt());
        var wrongMagic = (byte[])mac.Hello.Clone();
        wrongMagic[0] ^= 1;
        Assert.False(agent.TryReceiveHello(wrongMagic, out _, out rejection));
        Assert.Equal(PairingRejection.Magic, rejection);
        Assert.True(agent.TryReceiveHello(mac.Hello, out _, out _));
    }

    [Fact]
    public void ExplicitPointCheck()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = PairingWire.PublicKey(key);
        Assert.True(PairingWire.IsValidPoint(point));
        var offCurve = (byte[])point.Clone();
        offCurve[64] ^= 1;
        Assert.False(PairingWire.IsValidPoint(offCurve));
        Assert.False(PairingWire.IsValidPoint(point.AsSpan(0, 64)));
        Assert.False(PairingWire.IsValidPoint(new byte[65]));
        var ffs = Enumerable.Repeat((byte)0xFF, 65).ToArray();
        ffs[0] = 0x04;
        Assert.False(PairingWire.IsValidPoint(ffs));
    }

    /// <summary>
    /// A cheap stand-in for a fuzz target (§13.3, AC3): random and mutated pairing messages never
    /// throw, and a mutated reveal is never accepted.
    /// </summary>
    [Fact]
    public void RandomInputIsRejected()
    {
        using var mac = new PairingInitiator(_macId);
        using var reference = new PairingResponder(_agentId);
        Assert.True(reference.TryReceiveHello(mac.Hello, out var pairKey, out _));
        Assert.True(mac.TryReceiveKey(pairKey, out _, out _));
        var reveal = mac.Reveal!;
        for (var round = 0; round < 2_000; round++)
        {
            using var agent = new PairingResponder(_agentId);
            var random = RandomNumberGenerator.GetBytes(RandomNumberGenerator.GetInt32(601));
            agent.TryReceiveHello(random, out _, out _);
            agent.TryReceiveReveal(random, out _, out _);

            using var fresh = new PairingResponder(_agentId);
            Assert.True(fresh.TryReceiveHello(mac.Hello, out _, out _));
            var mutated = (byte[])reveal.Clone();
            var flips = RandomNumberGenerator.GetInt32(1, 5);
            for (var flip = 0; flip < flips; flip++)
            {
                mutated[RandomNumberGenerator.GetInt32(mutated.Length)] ^= (byte)RandomNumberGenerator.GetInt32(1, 256);
            }
            if (mutated.AsSpan().SequenceEqual(reveal))
            {
                continue;
            }
            Assert.False(fresh.TryReceiveReveal(mutated, out _, out _));
        }
    }
}
