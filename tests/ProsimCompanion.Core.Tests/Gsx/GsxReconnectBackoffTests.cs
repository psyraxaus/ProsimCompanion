using ProsimCompanion.Gsx;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

public sealed class GsxReconnectBackoffTests
{
    [Theory]
    [InlineData(0, 5000)]
    [InlineData(1, 5000)]
    [InlineData(2, 10000)]
    [InlineData(3, 20000)]
    [InlineData(4, 40000)]
    [InlineData(5, 60000)]
    [InlineData(27, 60000)]
    public void Doubles_FromTheBase_UpToTheCeiling(long failures, int expectedMs)
        => Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), GsxReconnectBackoff.Delay(5000, 60000, failures));

    [Theory]
    [InlineData(0, 2000)]      // the session ended on the announced restart: about 2 s (manual p.269 §4)
    [InlineData(1, 2000)]      // … also when the drop itself counted as the first failure
    [InlineData(2, 10000)]     // the engine did not come back: the backoff of issue #76
    [InlineData(3, 20000)]
    [InlineData(27, 60000)]
    public void AnnouncedRestart_ShortensOnlyTheFirstAttempt(long failures, int expectedMs)
        => Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            GsxReconnectBackoff.Delay(5000, 60000, failures, restartAnnounced: true));

    [Fact]
    public void AnnouncedRestart_NeverWaitsLongerThanTheBase()
        => Assert.Equal(
            TimeSpan.FromMilliseconds(1000),
            GsxReconnectBackoff.Delay(1000, 60000, 0, restartAnnounced: true));

    [Fact]
    public void NoAnnouncedRestart_IsTheThreeArgumentSchedule()
        => Assert.Equal(
            GsxReconnectBackoff.Delay(5000, 60000, 1),
            GsxReconnectBackoff.Delay(5000, 60000, 1, restartAnnounced: false));

    [Fact]
    public void CeilingBelowBase_UsesTheBase()
        => Assert.Equal(TimeSpan.FromMilliseconds(7000), GsxReconnectBackoff.Delay(7000, 1000, 9));

    [Fact]
    public void TinyBase_IsFlooredAtHalfASecond()
        => Assert.Equal(TimeSpan.FromMilliseconds(500), GsxReconnectBackoff.Delay(10, 60000, 1));
}
