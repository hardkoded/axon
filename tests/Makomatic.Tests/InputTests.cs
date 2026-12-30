namespace Makomatic.Tests;

public sealed class InputTests
{
    [Fact]
    public void Accumulates_exact_rounded_delta_across_small_interpolated_steps()
    {
        // 10 pt spread over 30 sub-pixel steps (0.333 pt each) must still sum to 10, not 0.
        var points = Mouse.Waypoints((100.0, 20.0), (110.0, 20.0), 30, true);
        var previous = 100.0;
        var total = 0L;
        foreach (var (x, _) in points)
        {
            total += Input.RoundedDelta(previous, x);
            previous = x;
        }

        Assert.Equal(10, total);
    }
}
