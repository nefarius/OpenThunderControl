using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class FanWriterLockTests
{
    [Fact]
    public void SecondAcquireFailsUntilTheFirstIsReleased()
    {
        using FanWriterLock first = FanWriterLock.Acquire();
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
}
