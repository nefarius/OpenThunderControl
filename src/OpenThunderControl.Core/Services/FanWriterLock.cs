namespace OpenThunderControl.Services;

public sealed class FanWriterLock : IDisposable
{
    public const string BusyMessage =
        "Another OpenThunderControl process already owns the fans. Stop the service or the running floor, curve, or run command before changing fan policy.";

    private const string GlobalName = @"Global\OpenThunderControl.FanWriter";
    private const string LocalName = @"Local\OpenThunderControl.FanWriter";
    private const string PortableName = "OpenThunderControl.FanWriter";

    private readonly Mutex _mutex;
    private bool _released;

    private FanWriterLock(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static FanWriterLock Acquire()
    {
        return TryAcquire(Timeout.InfiniteTimeSpan)
            ?? throw new NvApiException(BusyMessage);
    }

    public static FanWriterLock? TryAcquire(TimeSpan timeout)
    {
        Mutex mutex = OpenMutex();
        try
        {
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(timeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return null;
            }

            return new FanWriterLock(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        try
        {
            _mutex.ReleaseMutex();
        }
        finally
        {
            _mutex.Dispose();
        }
    }

    private static Mutex OpenMutex()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new Mutex(false, PortableName);
        }

        try
        {
            return new Mutex(false, GlobalName);
        }
        catch (UnauthorizedAccessException)
        {
            return new Mutex(false, LocalName);
        }
    }
}
