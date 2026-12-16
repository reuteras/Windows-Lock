using PeerLink;
using Xunit;

namespace PeerLink.Tests;

public sealed class ReplayGuardTests
{
    private const long Now = 1_765_894_125_000;
    private const string SessionA = "aaaaaaaaaaaaaaaa";
    private const string SessionB = "bbbbbbbbbbbbbbbb";

    private static PeerRejection? Offer(ReplayGuard guard, string session, ulong seq, long at, long now = Now) =>
        guard.TryAccept(session, seq, at, now, out var rejection) ? null : rejection;

    [Fact]
    public void FirstMessageEstablishesSessionAtAnySeq()
    {
        var guard = new ReplayGuard();
        Assert.Null(Offer(guard, SessionA, 1842, Now));
        Assert.Equal(SessionA, guard.CurrentSession);
        Assert.Equal(1842UL, guard.LastSeq);
    }

    [Fact]
    public void SeqMustIncrease()
    {
        var guard = new ReplayGuard();
        Assert.Null(Offer(guard, SessionA, 5, Now));
        Assert.Equal(PeerRejection.Replay, Offer(guard, SessionA, 5, Now));
        Assert.Equal(PeerRejection.Replay, Offer(guard, SessionA, 4, Now));
        Assert.Null(Offer(guard, SessionA, 9, Now));
    }

    [Fact]
    public void SkewWindowIsInclusive()
    {
        var guard = new ReplayGuard(30_000);
        Assert.Null(Offer(guard, SessionA, 1, Now - 30_000));
        Assert.Null(Offer(guard, SessionA, 2, Now + 30_000));
        Assert.Equal(PeerRejection.ClockSkew, Offer(guard, SessionA, 3, Now + 30_001));
    }

    [Fact]
    public void RejectedMessageDoesNotChangeState()
    {
        var guard = new ReplayGuard();
        Assert.Null(Offer(guard, SessionA, 1, Now));
        Assert.Equal(PeerRejection.ClockSkew, Offer(guard, SessionA, 99, Now - 99_000));
        Assert.Equal(1UL, guard.LastSeq);
    }

    [Fact]
    public void OlderSessionCannotRollBack()
    {
        var guard = new ReplayGuard();
        Assert.Null(Offer(guard, SessionA, 1, Now - 2_000));
        Assert.Null(Offer(guard, SessionB, 1, Now - 1_000));
        Assert.Equal(PeerRejection.Replay, Offer(guard, SessionA, 50, Now - 1_500));
        Assert.Equal(SessionB, guard.CurrentSession);
    }

    [Fact]
    public void HostileTimestampsDoNotThrow()
    {
        var guard = new ReplayGuard();
        Assert.Equal(PeerRejection.ClockSkew, Offer(guard, SessionA, 1, long.MaxValue));
        Assert.Equal(PeerRejection.ClockSkew, Offer(guard, SessionA, 1, long.MinValue));
        Assert.Equal(PeerRejection.ClockSkew, Offer(guard, SessionA, 1, long.MaxValue, now: -1));
    }

    [Fact]
    public void TimeoutFloor()
    {
        Assert.Equal(10_000, PeerTiming.MinimumTimeoutMs(2_000));
        Assert.Equal(15_000, PeerTiming.MinimumTimeoutMs(5_000));
        Assert.Equal(90_000, PeerTiming.EffectiveTimeoutMs(5_000, 30_000));
        Assert.Equal(600_000, PeerTiming.EffectiveTimeoutMs(9_000_000, 5_000));
    }
}
