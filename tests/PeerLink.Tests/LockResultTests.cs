using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>§10.4: the lock result each ACK reports, and the request it belongs to.</summary>
public sealed class LockResultTests
{
    private const long Now = 1_765_894_125_000;
    private static readonly LockRequest First = new() { Session = "0a1b2c3d4e5f6071", Seq = 2 };
    private static readonly LockRequest Copy = new() { Session = "0a1b2c3d4e5f6071", Seq = 3 };

    [Fact]
    public void NothingBeforeTheFirstLock()
    {
        var result = new LockResult();
        Assert.Null(result.Outcome);
        Assert.Null(result.Request);
        // A Win+L lock or a timeout with no request reports nothing.
        Assert.False(result.SessionLocked(Now));
        result.TimedOut();
        Assert.Null(result.Outcome);
    }

    [Fact]
    public void PendingThenLocked()
    {
        var result = new LockResult();
        result.Requested(First, alreadyLocked: false, Now);
        Assert.Equal(LockOutcome.Pending, result.Outcome);
        Assert.Equal(First, result.Request);
        Assert.True(result.SessionLocked(Now + 500));
        Assert.Equal(LockOutcome.Locked, result.Outcome);
        // The timeout after the lock event changes nothing.
        result.TimedOut();
        Assert.Equal(LockOutcome.Locked, result.Outcome);
    }

    [Fact]
    public void PendingThenFailed()
    {
        var result = new LockResult();
        result.Requested(First, alreadyLocked: false, Now);
        result.TimedOut();
        Assert.Equal(LockOutcome.Failed, result.Outcome);
        Assert.Equal(First, result.Request);
    }

    [Fact]
    public void ALateLockStillAnswersTheRequestForAMinute()
    {
        var result = new LockResult();
        result.Requested(First, alreadyLocked: false, Now);
        result.TimedOut();
        Assert.True(result.SessionLocked(Now + LockResult.LateLockMs - 1));
        Assert.Equal(LockOutcome.Locked, result.Outcome);
    }

    [Fact]
    public void ALockAfterAMinuteIsTheUsersOwn()
    {
        var result = new LockResult();
        result.Requested(First, alreadyLocked: false, Now);
        result.TimedOut();
        Assert.False(result.SessionLocked(Now + LockResult.LateLockMs));
        Assert.Equal(LockOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void AlreadyLockedIsLockedForThatRequest()
    {
        // §10.2: the agent skips LockWorkStation, and reports the request as locked.
        var result = new LockResult();
        result.Requested(First, alreadyLocked: true, Now);
        Assert.Equal(LockOutcome.Locked, result.Outcome);
        Assert.Equal(First, result.Request);
    }

    [Fact]
    public void ALaterCopyOfTheBurstReplacesTheRequest()
    {
        // The Mac matches a result to its request by session and a seq at or after the first copy (§11.3).
        var result = new LockResult();
        result.Requested(First, alreadyLocked: false, Now);
        result.Requested(Copy, alreadyLocked: false, Now + 250);
        Assert.Equal(LockOutcome.Pending, result.Outcome);
        Assert.Equal(Copy, result.Request);
        Assert.True(result.SessionLocked(Now + 400));
        Assert.Equal(LockOutcome.Locked, result.Outcome);
    }

    [Fact]
    public void ANewRequestReplacesAnOldResult()
    {
        var result = new LockResult();
        result.Requested(First, alreadyLocked: false, Now);
        result.TimedOut();
        var next = new LockRequest { Session = "ffffffffffffffff", Seq = 1 };
        result.Requested(next, alreadyLocked: false, Now + 120_000);
        Assert.Equal(LockOutcome.Pending, result.Outcome);
        Assert.Equal(next, result.Request);
    }

    [Fact]
    public void WireNames()
    {
        Assert.Equal("pending", LockOutcome.Pending.WireName());
        Assert.Equal("locked", LockOutcome.Locked.WireName());
        Assert.Equal("failed", LockOutcome.Failed.WireName());
    }
}
