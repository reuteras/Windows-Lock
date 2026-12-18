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
    public void StateIsNullUntilTheFirstMessage()
    {
        var guard = new ReplayGuard();
        Assert.Null(guard.State);
        Assert.Equal(PeerRejection.ClockSkew, Offer(guard, SessionA, 1, Now - 99_000));
        Assert.Null(guard.State);
        Assert.Null(Offer(guard, SessionA, 7, Now - 1_000));
        Assert.Equal(new ReplayState(SessionA, 7, Now - 1_000, Now), guard.State);
    }

    [Fact]
    public void RestoredGuardRejectsWhatItAcceptedBeforeARestart()
    {
        var before = new ReplayGuard();
        Assert.Null(Offer(before, SessionA, 1, Now - 2_000));
        Assert.Null(Offer(before, SessionA, 2, Now - 1_000));

        // The agent restarts 5 s later; both messages are still within the skew window.
        var after = new ReplayGuard(restore: before.State);
        Assert.Equal(PeerRejection.Replay, Offer(after, SessionA, 1, Now - 2_000, now: Now + 5_000));
        Assert.Equal(PeerRejection.Replay, Offer(after, SessionA, 2, Now - 1_000, now: Now + 5_000));
        // The Mac carries on in the same session, or starts a newer one.
        Assert.Null(Offer(after, SessionA, 3, Now + 5_000, now: Now + 5_000));
        Assert.Null(Offer(after, SessionB, 1, Now + 6_000, now: Now + 6_000));
    }

    [Fact]
    public void WithoutRestoreAReplayIsAcceptedAfterARestart()
    {
        // The baseline behaviour the saved state exists to close (§8.7).
        var before = new ReplayGuard();
        Assert.Null(Offer(before, SessionA, 1, Now));
        Assert.Null(Offer(new ReplayGuard(), SessionA, 1, Now, now: Now + 5_000));
    }

    [Fact]
    public void RestoredGuardStillStopsAnOlderSession()
    {
        var before = new ReplayGuard();
        Assert.Null(Offer(before, SessionB, 1, Now - 1_000));
        var after = new ReplayGuard(restore: before.State);
        Assert.Equal(PeerRejection.Replay, Offer(after, SessionA, 9, Now - 1_500));
    }

    [Theory]
    [InlineData("", 1UL)]
    [InlineData("AAAAAAAAAAAAAAAA", 1UL)]
    [InlineData("aaaaaaaaaaaaaaa", 1UL)]
    [InlineData(SessionA, 0UL)]
    public void InvalidSavedStateIsIgnored(string session, ulong seq)
    {
        var guard = new ReplayGuard(restore: new ReplayState(session, seq, Now, Now));
        Assert.Null(guard.CurrentSession);
        Assert.Null(guard.State);
        Assert.Null(Offer(guard, SessionA, 1, Now));
    }

    [Fact]
    public void SavedStateMattersForTwoSkewWindows()
    {
        var state = new ReplayState(SessionA, 1, Now, AcceptedAtMs: Now);
        Assert.True(state.CanStillMatter(Now, 30_000));
        Assert.True(state.CanStillMatter(Now + 60_000, 30_000));
        Assert.False(state.CanStillMatter(Now + 60_001, 30_000));
        // A clock that went back keeps it: that is the safe side.
        Assert.True(state.CanStillMatter(Now - 3_600_000, 30_000));
        Assert.False(state.CanStillMatter(long.MaxValue, PeerTiming.MaxSkewWindowMs));
        Assert.True(state.CanStillMatter(long.MinValue, PeerTiming.MaxSkewWindowMs));
    }

    [Fact]
    public void AMessageAcceptedTwoWindowsAgoCannotPassTheSkewCheck()
    {
        // Why CanStillMatter may drop the state: the worst case is a message stamped a full window ahead.
        var guard = new ReplayGuard(30_000);
        Assert.Null(Offer(guard, SessionA, 1, Now + 30_000));
        Assert.False(guard.State!.CanStillMatter(Now + 60_001, 30_000));
        Assert.Equal(PeerRejection.ClockSkew, Offer(new ReplayGuard(30_000), SessionA, 1, Now + 30_000, now: Now + 60_001));
    }

    [Fact]
    public void SavedStateRoundTripsThroughJson()
    {
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };
        var state = new ReplayState(SessionA, ulong.MaxValue, Now - 1, Now);
        var json = System.Text.Json.JsonSerializer.Serialize(state, options);
        Assert.DoesNotContain("valid", json, StringComparison.Ordinal);
        Assert.Equal(state, System.Text.Json.JsonSerializer.Deserialize<ReplayState>(json, options));
    }

    [Fact]
    public void NotRespondingFloor()
    {
        Assert.Equal(10_000, PeerTiming.NotRespondingMs(2_000));
        Assert.Equal(15_000, PeerTiming.NotRespondingMs(5_000));
        Assert.Equal(90_000, PeerTiming.NotRespondingMs(30_000));
    }
}
