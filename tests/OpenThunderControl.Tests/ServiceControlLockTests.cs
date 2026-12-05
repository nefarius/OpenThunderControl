using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class ServiceControlLockTests
{
    [Fact]
    public void AHeldLockRejectsAnotherAcquireUntilItIsReleased()
    {
        using TempDir dir = new();
        string path = ServiceControlLock.PathFor(dir.Path);
        File.WriteAllBytes(path, []);
        using FileStream first = ServiceControlLock.Acquire(path, TimeSpan.Zero);
        NvApiException ex = Assert.Throws<NvApiException>(() => ServiceControlLock.Acquire(path, TimeSpan.Zero));
        Assert.Contains("still updating the service", ex.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(path));

        first.Dispose();
        Assert.False(File.Exists(path));
        File.WriteAllBytes(path, []);
        using FileStream second = ServiceControlLock.Acquire(path, TimeSpan.Zero);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AMissingLockFileIsCreatedByThePrepareCallback()
    {
        using TempDir dir = new();
        string path = ServiceControlLock.PathFor(dir.Path);
        int created = 0;
        using FileStream stream = ServiceControlLock.Acquire(path, TimeSpan.FromSeconds(2), () =>
        {
            created++;
            File.WriteAllBytes(path, []);
        });
        Assert.Equal(1, created);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AMissingParentDirectoryIsRecreatedBeforeTheLockIsOpened()
    {
        using TempDir dir = new();
        string parent = Path.Combine(dir.Path, "removed");
        string path = ServiceControlLock.PathFor(parent);
        using FileStream stream = ServiceControlLock.Acquire(path, TimeSpan.FromSeconds(2), () =>
        {
            Directory.CreateDirectory(parent);
            File.WriteAllBytes(path, []);
        });
        Assert.True(File.Exists(path));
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
