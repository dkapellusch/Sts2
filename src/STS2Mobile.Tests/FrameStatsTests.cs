using STS2Mobile;
using Xunit;

public class FrameStatsTests
{
    [Fact]
    public void CountsDroppedAndSlowFrames()
    {
        var stats = new FrameStats();
        stats.Add(16, 0);
        stats.Add(50, 10);
        stats.Add(234, 200);

        Assert.Equal(
            "3 frames, average 100.0 ms, 2 over 34 ms, 1 over 100 ms, worst 234 ms, compiling 210 ms",
            stats.ToString()
        );
    }

    [Fact]
    public void ResetStartsOver()
    {
        var stats = new FrameStats();
        stats.Add(234, 200);
        stats.Reset();

        Assert.StartsWith("0 frames, average 0.0 ms, 0 over", stats.ToString());
    }
}
