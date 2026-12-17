using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>§10 and the policy rows of the manual test matrix (§15). Mirrors LockPolicyTests.swift.</summary>
public sealed class LockPolicyTests
{
    /// <summary>A minimal stand-in for the Mac's PeerStateMachine.</summary>
    private sealed class FakeMac(string session = "aaaaaaaaaaaaaaaa")
    {
        private ulong _seq;
        public PeerFlags Flags { get; private set; } = PeerFlags.None;
        public uint Episode { get; private set; }

        public void Away(bool away)
        {
            if (away && !Flags.Away)
            {
                Episode++;
            }
            Flags = Flags with { Away = away };
        }

        public void Sleeping(bool sleeping) => Flags = Flags with { Sleeping = sleeping };
        public void Disabled(bool disabled) => Flags = Flags with { Disabled = disabled };

        public LockReason? Send(LockPolicy policy, PeerReason reason = PeerReason.StateChange) =>
            policy.Receive(new StatePayload
            {
                Version = 1,
                Session = session,
                Seq = ++_seq,
                Timestamp = 1_765_894_125_000,
                State = Flags,
                ReasonName = reason.WireName(),
                Episode = Episode,
                IntervalMs = 5_000,
            });
    }

    private readonly FakeMac _mac = new();

    /// <summary>Scenario 1: a new away episode locks.</summary>
    [Fact]
    public void AwayLocks()
    {
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenarios 3, 4 and 10: sleep, goodbye and silence never lock.</summary>
    [Fact]
    public void SleepingAndGoodbyeNeverLock()
    {
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.Sleeping(true);
        Assert.Null(_mac.Send(policy, PeerReason.Sleeping));
        Assert.Null(_mac.Send(policy, PeerReason.Goodbye));
        _mac.Sleeping(false);
        Assert.Null(_mac.Send(policy));
    }

    /// <summary>Scenarios 5 and 6: one lock per episode; a new episode locks again.</summary>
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

    /// <summary>A restarted Mac app starts again at episode 1 in a new session: a new episode.</summary>
    [Fact]
    public void NewSessionWithSameEpisodeLocks()
    {
        var policy = new LockPolicy();
        var first = new FakeMac("aaaaaaaaaaaaaaaa");
        Assert.Null(first.Send(policy));
        first.Away(true);
        Assert.Equal(LockReason.Away, first.Send(policy));
        var second = new FakeMac("bbbbbbbbbbbbbbbb");
        second.Away(true);
        Assert.Equal(1u, second.Episode);
        Assert.Equal(LockReason.Away, second.Send(policy));
    }

    /// <summary>Scenario 9: the first message after an agent restart (or a pairing) is a baseline.</summary>
    [Fact]
    public void RestartMidEpisodeDoesNotLock()
    {
        _mac.Away(true);
        var policy = new LockPolicy();
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.Away(false);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenario 7: away together with disabled never locks; the episode counts once disabled clears.</summary>
    [Fact]
    public void DisabledSuppressesAway()
    {
        var policy = new LockPolicy();
        _mac.Disabled(true);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Null(_mac.Send(policy));
        _mac.Disabled(false);
        Assert.Equal(LockReason.Away, _mac.Send(policy));
    }

    /// <summary>Scenario 8: Lock Now always locks and consumes the current episode.</summary>
    [Fact]
    public void LockNowAlwaysLocksAndConsumesEpisode()
    {
        var policy = new LockPolicy();
        Assert.Equal(LockReason.LockNow, _mac.Send(policy, PeerReason.LockNow));
        Assert.Equal(LockReason.LockNow, _mac.Send(policy, PeerReason.LockNow));
        _mac.Away(true);
        Assert.Equal(LockReason.LockNow, _mac.Send(policy, PeerReason.LockNow));
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
    }

    [Fact]
    public void TestAndPairConfirmNeverLockAndAreNotTheBaseline()
    {
        var policy = new LockPolicy();
        _mac.Away(true);
        Assert.Null(_mac.Send(policy, PeerReason.Test));
        Assert.Null(_mac.Send(policy, PeerReason.PairConfirm));
        // The first STATE after them is the baseline, so this episode still does not lock.
        Assert.Null(_mac.Send(policy, PeerReason.Heartbeat));
        _mac.Away(false);
        Assert.Null(_mac.Send(policy));
        _mac.Away(true);
        Assert.Null(_mac.Send(policy, PeerReason.Test));
        Assert.Equal(LockReason.Away, _mac.Send(policy, PeerReason.Heartbeat));
    }

    [Fact]
    public void WireNames()
    {
        Assert.Equal("away", LockReason.Away.WireName());
        Assert.Equal("lock_now", LockReason.LockNow.WireName());
        Assert.Equal(2, Enum.GetValues<LockReason>().Length);
    }
}
