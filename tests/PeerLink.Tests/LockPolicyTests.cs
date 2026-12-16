using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>§10 and the policy rows of the manual test matrix (§15). Mirrors LockPolicyTests.swift.</summary>
public sealed class LockPolicyTests
{
    /// <summary>A minimal stand-in for the Mac's PeerStateMachine.</summary>
    private sealed class FakeMac(string session = "aaaaaaaaaaaaaaaa", int intervalMs = 5_000)
    {
        private ulong _seq;
        public PeerFlags Flags { get; private set; } = PeerFlags.None;
        public uint Episode { get; private set; }
        public long Now { get; set; } = 1_000_000;

        public void Away(bool away)
        {
            if (away && !Flags.Away)
            {
                Episode++;
            }
            Flags = Flags with { Away = away };
        }

        public void ScreenLocked(bool locked) => Flags = Flags with { MacLocked = locked };
        public void Sleeping(bool sleeping) => Flags = Flags with { Sleeping = sleeping };
        public void Disabled(bool disabled) => Flags = Flags with { Disabled = disabled };

        public LockReason? Send(LockPolicy policy, PeerReason reason = PeerReason.StateChange)
        {
            Now += 1_000;
            var payload = new StatePayload
            {
                Version = 1,
                Session = session,
                Seq = ++_seq,
                Timestamp = Now,
                State = Flags,
                ReasonName = reason.WireName(),
                Episode = Episode,
                IntervalMs = intervalMs,
            };
            return policy.Receive(payload, Now);
        }
    }

    private readonly FakeMac _mac = new();

    [Fact]
    public void DefaultsLockOnAwayOnly()
    {
        Assert.Equal(new LockPolicyOptions(), new LockPolicyOptions
        {
            LockOnAway = true,
            LockOnMacLocked = false,
            LockOnSleeping = false,
            TimeoutMs = null,
            RespectDisabled = true,
        });
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy));
        _mac.ScreenLocked(true);
        Assert.Null(_mac.Send(policy));
        _mac.Sleeping(true);
        Assert.Null(_mac.Send(policy, PeerReason.Sleeping));
        _mac.Sleeping(false);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenarios 6 and 7: one lock per episode; a new episode locks again.</summary>
    [Fact]
    public void EpisodeLocksOnce()
    {
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.Away(false);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenario 13: the first message after an agent restart is a baseline.</summary>
    [Fact]
    public void RestartMidEpisodeDoesNotLock()
    {
        _mac.Away(true);
        _mac.ScreenLocked(true);
        var policy = new LockPolicy(new LockPolicyOptions { LockOnMacLocked = true });
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.Away(false);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenario 8: emergency override.</summary>
    [Fact]
    public void DisabledSuppressesAwayButNotMacLocked()
    {
        var policy = new LockPolicy(new LockPolicyOptions { LockOnMacLocked = true });
        _mac.Disabled(true);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Null(_mac.Send(policy));
        _mac.ScreenLocked(true);
        Assert.Equal(LockReason.MacLocked, _mac.Send(policy));
        _mac.Disabled(false);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    [Fact]
    public void DisabledIgnoredWhenNotRespected()
    {
        var policy = new LockPolicy(new LockPolicyOptions { RespectDisabled = false });
        _mac.Disabled(true);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenarios 3 and 5: rising edges only.</summary>
    [Fact]
    public void MacLockedAndSleepingAreEdges()
    {
        var policy = new LockPolicy(new LockPolicyOptions { LockOnMacLocked = true, LockOnSleeping = true });
        Assert.Null(_mac.Send(policy));
        _mac.ScreenLocked(true);
        Assert.Equal(LockReason.MacLocked, _mac.Send(policy));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.ScreenLocked(false);
        Assert.Null(_mac.Send(policy));
        _mac.ScreenLocked(true);
        Assert.Equal(LockReason.MacLocked, _mac.Send(policy));
        _mac.Sleeping(true);
        Assert.Equal(LockReason.Sleeping, _mac.Send(policy, PeerReason.Sleeping));
        Assert.Null(_mac.Send(policy, PeerReason.Sleeping));
    }

    [Fact]
    public void LockNowAlwaysLocksAndConsumesEpisode()
    {
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy));
        Assert.Equal(LockReason.LockNow, _mac.Send(policy, PeerReason.LockNow));
        Assert.Equal(LockReason.LockNow, _mac.Send(policy, PeerReason.LockNow));
        _mac.Away(true);
        Assert.Equal(LockReason.LockNow, _mac.Send(policy, PeerReason.LockNow));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
    }

    [Fact]
    public void TestMessagesNeverLockAndKeepEdges()
    {
        var policy = new LockPolicy(new LockPolicyOptions { LockOnMacLocked = true });
        Assert.Null(_mac.Send(policy));
        _mac.ScreenLocked(true);
        Assert.Null(_mac.Send(policy, PeerReason.Test));
        Assert.Equal(LockReason.MacLocked, _mac.Send(policy, PeerReason.Heartbeat));
    }

    /// <summary>Scenarios 4 and 9: fail-closed timeout, once per silence.</summary>
    [Fact]
    public void TimeoutFiresOncePerSilence()
    {
        var policy = new LockPolicy(new LockPolicyOptions { TimeoutMs = 30_000 });
        Assert.Null(policy.Tick(_mac.Now + 999_999));
        Assert.Null(_mac.Send(policy));
        var last = _mac.Now;
        Assert.Null(policy.Tick(last + 30_000));
        Assert.Equal(LockReason.Timeout, policy.Tick(last + 30_001));
        Assert.Null(policy.Tick(last + 90_000));
        _mac.Now = last + 100_000;
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        Assert.Equal(LockReason.Timeout, policy.Tick(_mac.Now + 30_001));
    }

    [Fact]
    public void TimeoutRespectsSenderIntervalFloor()
    {
        var mac = new FakeMac(intervalMs: 20_000);
        var policy = new LockPolicy(new LockPolicyOptions { TimeoutMs = 10_000 });
        Assert.Null(mac.Send(policy));
        Assert.Null(policy.Tick(mac.Now + 60_000));
        Assert.Equal(LockReason.Timeout, policy.Tick(mac.Now + 60_001));
    }

    [Fact]
    public void GoodbyeDisarmsTimeout()
    {
        var policy = new LockPolicy(new LockPolicyOptions { TimeoutMs = 30_000 });
        Assert.Null(_mac.Send(policy));
        Assert.Null(_mac.Send(policy, PeerReason.Goodbye));
        Assert.Null(policy.Tick(_mac.Now + 999_999));
    }

    [Fact]
    public void TimeoutOffByDefault()
    {
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy));
        Assert.Null(policy.Tick(_mac.Now + 999_999));
    }
}
