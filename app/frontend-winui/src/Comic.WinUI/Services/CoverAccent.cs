using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace Comic.WinUI.Services;

internal static class CoverAccent
{
    public static async Task<Color?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = 16, ScaledHeight = 16 },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb)
            .AsTask(cancellationToken).ConfigureAwait(false);

        return Choose(pixels.DetachPixelData());
    }

    internal static Color? Choose(ReadOnlySpan<byte> bgra)
    {
        // Combine nearby hues even when brightness differs across the cover.
        var buckets = new Sample[12];
        for (var index = 0; index + 3 < bgra.Length; index += 4)
        {
            var blue = bgra[index];
            var green = bgra[index + 1];
            var red = bgra[index + 2];
            var high = Math.Max(red, Math.Max(green, blue));
            var low = Math.Min(red, Math.Min(green, blue));
            var chroma = high - low;
            if (bgra[index + 3] < 180 || high < 45 || low > 210 || chroma < 26) continue;

            var hue = high == red ? (green - blue) / (double)chroma
                : high == green ? 2 + (blue - red) / (double)chroma
                : 4 + (red - green) / (double)chroma;
            var bucket = ((int)Math.Round(hue * 2) + buckets.Length) % buckets.Length;
            ref var sample = ref buckets[bucket];
            sample.Weight += chroma;
            sample.Red += red * chroma;
            sample.Green += green * chroma;
            sample.Blue += blue * chroma;
        }

        var strongest = new Sample();
        foreach (var sample in buckets)
            if (sample.Weight > strongest.Weight) strongest = sample;

        if (strongest.Weight == 0) return null;
        return Color.FromArgb(255, (byte)(strongest.Red / strongest.Weight),
            (byte)(strongest.Green / strongest.Weight), (byte)(strongest.Blue / strongest.Weight));
    }

    private struct Sample
    {
        public int Weight;
        public int Red;
        public int Green;
        public int Blue;
    }
}
