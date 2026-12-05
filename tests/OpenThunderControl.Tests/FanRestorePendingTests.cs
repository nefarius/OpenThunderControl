using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class FanRestorePendingTests
{
    [Theory]
    [InlineData(0u, false, false)]
    [InlineData(2u, false, false)]
    [InlineData(5u, false, false)]
    [InlineData(1u, false, true)]
    [InlineData(1u, true, true)]
    [InlineData(0u, true, true)]
    [InlineData(2u, true, true)]
    [InlineData(5u, true, true)]
    public void ConfirmationFollowsFailedRestoreOrALeftPendingMarker(uint exitCode, bool pending, bool expected)
    {
        Assert.Equal(expected, FanRestorePending.NeedsConfirmation(exitCode, pending));
    }
}
