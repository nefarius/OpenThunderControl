using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class FanWriterLockTests
{
    [Fact]
    public void SecondAcquireFailsUntilTheFirstIsReleased()
    {
        FanWriterLock? acquired = FanWriterLock.TryAcquire(TimeSpan.FromSeconds(5));
        Assert.True(acquired is not null, "Expected to acquire the fan writer lock within 5 seconds.");
        using FanWriterLock first = acquired;
        FanWriterLock? blocked = null;
        Thread contender = new(() => blocked = FanWriterLock.TryAcquire(TimeSpan.Zero));
        contender.Start();
        contender.Join();
        Assert.Null(blocked);

        first.Dispose();
        Exception? releaseError = null;
        Thread retry = new(() =>
        {
            try
            {
                using FanWriterLock? acquired = FanWriterLock.TryAcquire(TimeSpan.Zero);
                blocked = acquired;
                if (acquired is null)
                {
                    releaseError = new InvalidOperationException("Expected the lock to be free.");
                }
            }
            catch (Exception ex)
            {
                releaseError = ex;
            }
        });
        retry.Start();
        retry.Join();
        Assert.Null(releaseError);
        Assert.NotNull(blocked);
    }

    [Fact]
    public void TheOwningThreadCanAcquireTheLockAgain()
    {
        FanWriterLock? acquired = FanWriterLock.TryAcquire(TimeSpan.FromSeconds(5));
        Assert.True(acquired is not null, "Expected to acquire the fan writer lock within 5 seconds.");
        using FanWriterLock outer = acquired;
        using FanWriterLock inner = FanWriterLock.TryAcquire(TimeSpan.Zero)
            ?? throw new InvalidOperationException("The owning thread could not acquire the fan writer lock again.");
        FanWriterLock? blocked = null;
        Thread contender = new(() => blocked = FanWriterLock.TryAcquire(TimeSpan.Zero));
        contender.Start();
        contender.Join();
        Assert.Null(blocked);
    }
}
