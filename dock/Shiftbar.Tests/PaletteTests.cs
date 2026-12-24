using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

[Collection("flyout")] // sets Palette.ForceDark, which is process-wide
public class PaletteTests
{
    /// Light's lines and fills were FromArgb(0, 0, 0, a): alpha 0, so meter rails, dividers, outlines and hover never showed.
    [Fact]
    public void LightLinesAndFillsShowAtTheWeightDarksDo()
    {
        try
        {
            Palette.ForceDark = true;
            var dark = Palette.Current;
            Palette.ForceDark = false;
            var light = Palette.Current;
            foreach (var (name, l, d) in new[]
            {
                ("track", light.Track, dark.Track), ("border", light.Border, dark.Border),
                ("hover", light.Hover, dark.Hover), ("pressed", light.Pressed, dark.Pressed),
            })
            {
                Assert.True(l.A > 0, $"light {name} is invisible");
                Assert.True(l is { R: 0, G: 0, B: 0 }, $"light {name} is not black");
                Assert.InRange(l.A, d.A * 0.75, d.A * 1.25);
            }
        }
        finally { Palette.ForceDark = null; }
    }
}
