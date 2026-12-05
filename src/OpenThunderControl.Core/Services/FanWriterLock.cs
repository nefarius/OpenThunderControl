using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenThunderControl.Services;

public sealed class FanWriterLock : IDisposable
{
    public const string BusyMessage =
        "Another OpenThunderControl process already owns the fans. Stop the service or the running floor, curve, or run command before changing fan policy.";

    private const string GlobalName = @"Global\OpenThunderControl.FanWriter";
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

        return OpenGlobalMutex();
    }

    [SupportedOSPlatform("windows")]
    private static Mutex OpenGlobalMutex()
    {
        MutexSecurity security = new();
        security.AddAccessRule(new MutexAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            MutexRights.Synchronize | MutexRights.Modify,
            AccessControlType.Allow));
        try
        {
            return MutexAcl.Create(false, GlobalName, out _, security);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new NvApiException(
                "Cannot open the machine-wide OpenThunderControl fan writer lock.",
                ex);
        }
    }
}
