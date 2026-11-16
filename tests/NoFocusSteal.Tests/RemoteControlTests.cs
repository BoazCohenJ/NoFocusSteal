using System.Linq;
using Xunit;

namespace NoFocusSteal.Tests;

public class RemoteControlTests
{
    private static bool Detect(int[] samples, int now) =>
        InputTracker.RemoteControlPattern(samples, samples.Length, now);

    [Fact]
    public void SustainedSoftwarePointerMovementIsRemoteControl()
    {
        int[] steering = Enumerable.Range(0, 16).Select(i => 1000 + i * 50).ToArray();
        Assert.True(Detect(steering, 1800));
    }

    [Fact]
    public void MouseJigglerIsNotRemoteControl()
    {
        int[] jiggles = Enumerable.Range(0, 16).Select(i => i * 60000).ToArray();
        Assert.False(Detect(jiggles, 15 * 60000));
    }

    [Fact]
    public void TooFewSamplesIsNotRemoteControl()
    {
        Assert.False(InputTracker.RemoteControlPattern(new int[16], 5, 100));
    }
}
