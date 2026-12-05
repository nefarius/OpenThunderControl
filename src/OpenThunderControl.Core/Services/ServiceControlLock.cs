namespace OpenThunderControl.Services;

internal static class ServiceControlLock
{
    internal const string FileName = "service-control.lock";

    internal static string PathFor(string directory)
    {
        return Path.Combine(directory, FileName);
    }

    internal static FileStream Acquire(string path, TimeSpan timeout, Action? prepare = null)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (true)
        {
            try
            {
                return new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (prepare is not null && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw;
                }

                prepare();
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new NvApiException(
                        "Another OpenThunderControl service install, stop, or uninstall is still updating the service.");
                }

                Thread.Sleep(TimeSpan.FromMilliseconds(200));
            }
        }
    }

    private static bool IsSharingViolation(IOException ex)
    {
        // 32 is ERROR_SHARING_VIOLATION on Windows. 11 is the Unix EAGAIN that .NET reports for the same lock.
        int code = ex.HResult & 0xFFFF;
        return code is 32 or 11;
    }
}
