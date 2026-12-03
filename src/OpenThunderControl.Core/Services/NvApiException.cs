namespace OpenThunderControl.Services;

public sealed class NvApiException : InvalidOperationException
{
    public NvApiException(string message)
        : base(message)
    {
    }

    public NvApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
