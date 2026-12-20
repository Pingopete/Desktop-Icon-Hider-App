namespace DesktopIconHider;

internal static class FadeBands
{
    internal const int PartialCapacity = 11;
    internal const int Opaque = PartialCapacity + 1;
    internal const byte Faint = 244;

    // For crowded gradients, an icon can share several filtered wallpaper
    // layers. Their transmissions multiply. Fix the layer weights so nearby
    // icons entering the radius cannot change the chosen shade.
    internal static ReadOnlySpan<byte> Layers => [2, 4, 8, 15, 29, 53, 94, 148, 202, 242, 253];
    internal readonly record struct Blend(int Mask, byte Opacity);
    private static readonly Blend[] blends = BuildBlends();

    internal static Blend ForOpacity(byte opacity) => blends[opacity];

    private static Blend[] BuildBlends()
    {
        var table = new Blend[256];
        // Restrict overdraw to four layers per icon, preferring fewer layers
        // when two combinations give the same byte after rounding.
        for (int mask = 1; mask < 1 << Layers.Length; mask++)
        {
            int count = System.Numerics.BitOperations.PopCount((uint)mask);
            if (count > 4)
                continue;
            double transmission = 255;
            for (int layer = 0; layer < Layers.Length; layer++)
            {
                if ((mask & (1 << layer)) != 0)
                    transmission *= (255 - Layers[layer]) / 255.0;
            }
            byte opacity = (byte)Math.Round(255 - transmission);
            int prior = table[opacity].Mask;
            if (opacity < 255 && (prior == 0 || count < System.Numerics.BitOperations.PopCount((uint)prior)))
                table[opacity] = new(mask, opacity);
        }
        for (int alpha = 1; alpha < 255; alpha++)
        {
            if (table[alpha].Mask != 0)
                continue;
            // Every missing intermediate step has a neighbour within one byte.
            table[alpha] = table[alpha + 1].Mask != 0 ? table[alpha + 1] : table[alpha - 1];
        }
        table[255] = new(0, 255);
        return table;
    }

    // A crowded middle ought not to change whether an icon at the
    // outer boundary is perceptible. The faint groups never render
    // brighter than the distance/tail curve requests.
    internal static void Group(ReadOnlySpan<byte> sorted, ReadOnlySpan<byte> releaseFloor,
        int capacity, Span<byte> palette)
    {
        if (sorted.Length <= capacity)
        {
            foreach (byte shade in sorted)
                palette[shade] = shade;
            return;
        }

        int firstFaint = 0;
        while (firstFaint < sorted.Length && sorted[firstFaint] < Faint)
            firstFaint++;

        int middleSlots = capacity;
        if (firstFaint < sorted.Length && (firstFaint == 0 || capacity >= 2))
        {
            int available = firstFaint == 0 ? capacity : Math.Min(3, Math.Max(1, capacity / 3));
            int width = (255 - Faint + available - 1) / available;
            int previousBand = -1;
            for (int index = firstFaint; index < sorted.Length; index++)
            {
                int band = (sorted[index] - Faint) / width;
                if (band != previousBand)
                    middleSlots--;
                previousBand = band;
                palette[sorted[index]] = (byte)Math.Min(254, Faint + (band + 1) * width - 1);
            }
            sorted = sorted[..firstFaint];
        }

        if (sorted.IsEmpty)
            return;

        int low = 0;
        int high = 253;
        while (low < high)
        {
            int span = (low + high) / 2;
            int count = 0;
            for (int start = 0; start < sorted.Length; count++)
                start = End(sorted, start, span);
            if (count <= middleSlots)
                high = span;
            else
                low = span + 1;
        }

        for (int start = 0; start < sorted.Length;)
        {
            int end = End(sorted, start, low);
            byte last = sorted[end - 1];
            byte value = last >= Faint ? last : (byte)((sorted[start] + last + 1) / 2);
            for (int shade = start; shade < end; shade++)
                value = Math.Max(value, releaseFloor[sorted[shade]]);
            for (int shade = start; shade < end; shade++)
                palette[sorted[shade]] = value;
            start = end;
        }
    }

    private static int End(ReadOnlySpan<byte> sorted, int start, int span)
    {
        int limit = sorted[start] + span;
        int end = start + 1;
        while (end < sorted.Length && sorted[end] <= limit)
            end++;
        return end;
    }
}
