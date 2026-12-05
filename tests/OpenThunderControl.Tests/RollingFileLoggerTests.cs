using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class RollingFileLoggerTests
{
    [Fact]
    public void RotatesWhenTheLogExceedsTheCap()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"otc-log-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "otc.log");
        try
        {
            RollingFileLogger logger = new(path, maxBytes: 32);
            logger.Write("first line that is long enough to rotate");
            logger.Write("second");
            Assert.True(File.Exists(path + ".1"));
            Assert.Contains("second", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
