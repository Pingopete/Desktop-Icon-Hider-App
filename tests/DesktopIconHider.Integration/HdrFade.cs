using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    // Draws icon colors at every opacity and puts the pixels through the blend
    // that Windows applies in HDR. An icon has to keep its colors as it dims.
    private static void RunHdrFade(StringBuilder report)
    {
        report.AppendLine($"The primary display runs in HDR: {HdrBlend.PrimaryIsHdr()}.");
        static double Linear(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        static double Encoded(double light) => 255 * (light <= 0.0031308 ? light * 12.92 : 1.055 * Math.Pow(light, 1 / 2.4) - 0.055);

        // Light over black, averaged over the tile as the eye does with the dither.
        static double[] Seen(int[] drawn)
        {
            var sum = new double[3];
            foreach (int pixel in drawn)
            {
                double alpha = (uint)pixel >> 24;
                if (alpha == 0)
                    continue;
                double[] light = [Linear((pixel >> 16 & 255) / alpha), Linear((pixel >> 8 & 255) / alpha), Linear((pixel & 255) / alpha)];
                double opacity = HdrBlend.Seen(alpha / 255, light[0] / 4 + light[1] / 2 + light[2] / 4);
                for (int i = 0; i < 3; i++)
                    sum[i] += light[i] * opacity / drawn.Length;
            }
            return sum;
        }

        var place = new Rectangle(40, 40, 32, 32);
        nint bits = 0;
        using var surface = ArtworkSurface.TryCreate(place) ?? throw new InvalidOperationException("No surface.");
        bits = (nint)typeof(ArtworkSurface).GetField("pixels",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        int[] Draw(int color, byte opacity)
        {
            var tile = new ArtworkTile(place.Size, Enumerable.Repeat(unchecked((int)0xff000000) | color, place.Width * place.Height).ToArray());
            Check(surface.Draw(new Dictionary<Rectangle, ArtworkSurface.Frame> { [place] = new(tile, opacity) }), "The tile was not drawn.");
            var copy = new int[place.Width * place.Height];
            System.Runtime.InteropServices.Marshal.Copy(bits, copy, 0, copy.Length);
            Check(copy.All(ArtworkBitmap.IsPremultiplied), $"Color {color:X6} at {opacity} is brighter than its opacity.");
            return copy;
        }

        try
        {
            double[] errors = new double[2];
            foreach (bool corrected in new[] { false, true })
            {
                HdrBlend.Override = corrected;
                foreach (int color in new[] { 0x007ACC, 0x2496ED, 0x1ED760, 0xF5792A, 0x202020, 0xC02020, 0xFFFFFF })
                {
                    foreach (byte opacity in new byte[] { 224, 160, 96, 48, 24, 12 })
                    {
                        double[] seen = Seen(Draw(color, opacity));
                        for (int i = 0; i < 3; i++)
                        {
                            double wanted = Linear((color >> (16 - 8 * i) & 255) / 255.0) * HdrBlend.Seen(opacity / 255.0, 1);
                            double error = Math.Abs(Encoded(seen[i]) - Encoded(wanted));
                            errors[corrected ? 1 : 0] = Math.Max(errors[corrected ? 1 : 0], error);
                            if (corrected)
                                Check(error <= 3, $"Color {color:X6} at {opacity}: channel {i} looks like {Encoded(seen[i]):F1}, not {Encoded(wanted):F1}.");
                        }
                    }
                }
            }
            report.AppendLine($"Largest color error while fading: {errors[0]:F1} of 255 before the correction, {errors[1]:F1} after.");
            Check(errors[0] > 20, "The uncorrected blend should have shown the problem.");

            int[] full = Draw(0x2496ED, 255);
            Check(full.All(pixel => pixel == unchecked((int)0xff2496ed)) && Draw(0x2496ED, 0).All(pixel => pixel == 0),
                "Fully shown and hidden pixels have to stay exact.");
            HdrBlend.Override = false;
            Check(Draw(0x2496ED, 128).All(pixel => pixel == ArtworkBitmap.ScalePixel(unchecked((int)0xff2496ed), (byte)128)),
                "Without HDR the plain opacity applies, also right after a switch.");
        }
        finally { HdrBlend.Override = false; }
    }
}
