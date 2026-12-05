namespace OpenThunderControl.Services;

public sealed class RollingFileLogger
{
    public const int DefaultMaxBytes = 1024 * 1024;

    private readonly object _gate = new();
    private readonly string _path;
    private readonly int _maxBytes;

    public RollingFileLogger(string path, int maxBytes = DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (maxBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        _path = path;
        _maxBytes = maxBytes;
    }

    public void Write(string message)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}";
        lock (_gate)
        {
            string? directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.AppendAllText(_path, line);
            if (new FileInfo(_path).Length <= _maxBytes)
            {
                return;
            }

            string rotated = _path + ".1";
            if (File.Exists(rotated))
            {
                File.Delete(rotated);
            }

            File.Move(_path, rotated);
        }
    }
}
