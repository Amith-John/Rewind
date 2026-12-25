using Rewind.App.Theme;

namespace Rewind.App.Tests;

public sealed class ClockRainTests
{
    [Theory]
    [InlineData(1280, 820, 25, 30)]
    [InlineData(2560, 1400, 90, 120)]
    [InlineData(300, 200, 1, 4)]
    public void Clocks_keep_apart_and_come_back_at_the_top(int width, int height, int fewest, int most)
    {
        const double cell = 3.5;
        var rain = new Rain(width, height, cell, new Random(4));
        rain.Fill();
        Assert.InRange(rain.Clocks.Count, fewest, most);
        var first = rain.Clocks.ToHashSet();
        for (var step = 0; step < 3000; step++)
        {
            rain.Step(0.09);
            foreach (var lane in rain.Clocks.GroupBy(clock => clock.Lane))
            {
                var falling = lane.OrderBy(clock => clock.Top).ToList();
                for (var i = 1; i < falling.Count; i++) Assert.True(falling[i].Top - falling[i - 1].Top >= falling[i - 1].Cells * cell + Rain.Between);
            }
            foreach (var clock in rain.Clocks) Assert.True(clock.Left >= 0 && clock.Left + clock.Cells * cell <= Math.Max(width, 53));
        }
        Assert.DoesNotContain(rain.Clocks, first.Contains);
    }
}
