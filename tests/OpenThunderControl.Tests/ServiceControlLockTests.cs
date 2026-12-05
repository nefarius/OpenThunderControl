using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class ServiceControlLockTests
{
    [Fact]
    public void AHeldLockRejectsAnotherAcquireUntilItIsReleased()
    {
        using TempDir dir = new();
        string path = ServiceControlLock.PathFor(dir.Path);
        using FileStream first = ServiceControlLock.Acquire(path, TimeSpan.Zero);
        NvApiException ex = Assert.Throws<NvApiException>(() => ServiceControlLock.Acquire(path, TimeSpan.Zero));
        Assert.Contains("still updating the service", ex.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(path));

        first.Dispose();
        Assert.False(File.Exists(path));
        using FileStream second = ServiceControlLock.Acquire(path, TimeSpan.Zero);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AFailedProtectDeletesTheLockFile()
    {
        using TempDir dir = new();
        string path = ServiceControlLock.PathFor(dir.Path);
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            ServiceControlLock.Acquire(path, TimeSpan.Zero, _ => throw new InvalidOperationException("acl")));
        Assert.Contains("acl", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "otc-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
