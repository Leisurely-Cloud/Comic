using Comic.WinUI.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class CoverAccentTests
{
    [TestMethod]
    public void PicksDominantSaturatedColorAndIgnoresTransparentOrGrayPixels()
    {
        byte[] pixels =
        [
            180, 60, 30, 255,
            190, 65, 32, 255,
            20, 25, 230, 255,
            0, 0, 255, 0,
            235, 235, 235, 255,
            8, 8, 8, 255,
        ];

        var color = CoverAccent.Choose(pixels);

        Assert.IsNotNull(color);
        Assert.IsGreaterThan(180, (int)color.Value.B);
        Assert.IsLessThan(40, (int)color.Value.R);
    }

    [TestMethod]
    public void MonochromeCoverUsesTheStandardThemeBackground() =>
        Assert.IsNull(CoverAccent.Choose([128, 128, 128, 255, 250, 250, 250, 255]));
}
