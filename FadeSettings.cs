using System.Text.Json;

namespace DesktopIconHider;

internal readonly record struct FadeRadius(double Outer, double FullyVisibleReach = 0)
{
    internal double Full => Outer * (1.0 / 15.0 + FadeSettings.ClampReach(FullyVisibleReach) * (0.9 - 1.0 / 15.0));

    internal static byte WithStrength(byte brightness, byte strength) => (byte)((brightness * strength + 127) / 255);

    internal byte CoverOpacity(Rectangle icon, Point pointer)
    {
        // Anchor the reveal to the icon position rather than giving long labels a larger radius.
        double x = icon.Left + icon.Width / 2.0;
        double y = icon.Top + Math.Min(icon.Height / 2.0, 20);
        double dx = pointer.X - x;
        double dy = pointer.Y - y;
        return CoverAtDistance(Math.Sqrt(dx * dx + dy * dy));
    }

    internal byte CoverAtDistance(double distance)
    {
        if (distance <= Full)
            return 0;
        if (distance >= Outer)
            return 255;
        return (byte)Math.Clamp(Math.Round(ExactCover(distance)), 1, 254);
    }

    // The same curve before rounding, from 0 to 255.
    internal double ExactCover(double distance)
    {
        double t = Math.Clamp((distance - Full) / (Outer - Full), 0, 1);
        return 255 * t * t * (3 - 2 * t);
    }
}

internal enum TaskbarMode { Off, FollowCursor, WholeBar }

internal readonly record struct FadePreferences(double Multiplier, int TailMilliseconds = 0, double FullyVisibleReach = 0,
    int IdleFadeMilliseconds = FadeSettings.DefaultIdleFade, bool FadeTaskbar = false,
    bool LocalTaskbarFade = true, bool CacheIconArtwork = false, int SmoothingMilliseconds = 0,
    ThemeChoice Theme = ThemeChoice.Windows)
{
    internal TaskbarMode Mode => !FadeTaskbar ? TaskbarMode.Off :
        LocalTaskbarFade ? TaskbarMode.FollowCursor : TaskbarMode.WholeBar;
}

internal static class FadeSettings
{
    internal const double MinimumMultiplier = 0.03;
    internal const double DefaultMultiplier = 2.696761087763891;
    internal const int DefaultTailMilliseconds = 500;
    internal const int DefaultSlider = 100;
    internal const int MaximumSlider = 300;
    internal const int TailStep = 100;
    internal const int MaximumTail = 2000;
    internal const int MaximumSmoothing = 1000;
    internal const int SmoothingStep = 50;
    internal const int DefaultIdleFade = 3000;
    internal const int MaximumIdleFade = 10000;
    internal const int IdleFadeStep = 100;

    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "DesktopIconHider", "settings.json");

    internal static double Basis(Size display) => Math.Max(1, Math.Min(display.Width, display.Height) / 12.0);

    internal static double MaximumMultiplier(Size display) =>
        Math.Max(2, Math.Sqrt((double)display.Width * display.Width + (double)display.Height * display.Height) * 1.25 / Basis(display));

    internal static double Clamp(double multiplier, Size display) => double.IsFinite(multiplier)
        ? Math.Clamp(multiplier, MinimumMultiplier, MaximumMultiplier(display))
        : DefaultMultiplier;

    internal static double ClampReach(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    internal static FadeRadius Radius(double multiplier, Size display, double fullyVisibleReach = 0) =>
        new(Clamp(multiplier, display) * Basis(display), ClampReach(fullyVisibleReach));

    internal static int ToSlider(double multiplier, Size display)
    {
        double current = Clamp(multiplier, display);
        return current <= 1 ? (int)Math.Round(DefaultSlider * (1 - Math.Log(current) / Math.Log(MinimumMultiplier))) :
            DefaultSlider + (int)Math.Round((MaximumSlider - DefaultSlider) * Math.Log(current) / Math.Log(MaximumMultiplier(display)));
    }

    internal static double FromSlider(int value, Size display)
    {
        int position = Math.Clamp(value, 0, MaximumSlider);
        return position <= DefaultSlider ? Math.Pow(MinimumMultiplier, 1 - position / (double)DefaultSlider) :
            Math.Pow(MaximumMultiplier(display), (position - DefaultSlider) / (double)(MaximumSlider - DefaultSlider));
    }

    internal static FadePreferences Load(string path, Size display, double legacyScale)
    {
        var defaults = new FadePreferences(DefaultMultiplier, DefaultTailMilliseconds);
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return defaults;
            int tail = root.TryGetProperty("TailMilliseconds", out JsonElement duration) &&
                duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out int milliseconds)
                ? Math.Clamp(milliseconds, 0, MaximumTail) : 0;
            double reach = root.TryGetProperty("FullyVisibleReach", out JsonElement inner) &&
                inner.ValueKind == JsonValueKind.Number && inner.TryGetDouble(out double configuredReach)
                ? ClampReach(configuredReach) : 0;
            int idleFade = root.TryGetProperty("IdleFadeMilliseconds", out JsonElement idle) &&
                idle.ValueKind == JsonValueKind.Number && idle.TryGetInt32(out int idleMilliseconds)
                ? Math.Clamp(idleMilliseconds, 0, MaximumIdleFade) : DefaultIdleFade;
            bool fadeTaskbar = root.TryGetProperty(nameof(FadePreferences.FadeTaskbar), out JsonElement taskbar) &&
                taskbar.ValueKind == JsonValueKind.True;
            bool localFade = !root.TryGetProperty(nameof(FadePreferences.LocalTaskbarFade), out JsonElement local) ||
                local.ValueKind != JsonValueKind.False;
            bool cacheArtwork = root.TryGetProperty(nameof(FadePreferences.CacheIconArtwork), out JsonElement artwork) &&
                artwork.ValueKind == JsonValueKind.True;
            int smoothing = root.TryGetProperty(nameof(FadePreferences.SmoothingMilliseconds), out JsonElement smooth) &&
                smooth.ValueKind == JsonValueKind.Number && smooth.TryGetInt32(out int smoothingMilliseconds)
                ? Math.Clamp(smoothingMilliseconds, 0, MaximumSmoothing) : 0;
            ThemeChoice theme = root.TryGetProperty(nameof(FadePreferences.Theme), out JsonElement look) &&
                look.ValueKind == JsonValueKind.Number && look.TryGetInt32(out int chosen) && Enum.IsDefined((ThemeChoice)chosen)
                ? (ThemeChoice)chosen : ThemeChoice.Windows;
            if (root.TryGetProperty("Multiplier", out JsonElement saved) && saved.TryGetDouble(out double multiplier))
                return new(Clamp(multiplier, display), tail, reach, idleFade, fadeTaskbar, localFade, cacheArtwork, smoothing, theme);
            if (root.TryGetProperty("Begin", out JsonElement legacy) && legacy.TryGetInt32(out int pixels))
            {
                var migrated = new FadePreferences(Clamp(Math.Clamp(pixels, 24, 320) * legacyScale / Basis(display), display),
                    tail, reach, idleFade, fadeTaskbar, localFade, cacheArtwork, smoothing, theme);
                Save(path, migrated, display);
                return migrated;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return defaults;
        }
        return defaults;
    }

    internal static bool Save(string path, FadePreferences preferences, Size display)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var stored = preferences with
            {
                Multiplier = Clamp(preferences.Multiplier, display),
                TailMilliseconds = Math.Clamp(preferences.TailMilliseconds, 0, MaximumTail),
                FullyVisibleReach = ClampReach(preferences.FullyVisibleReach),
                SmoothingMilliseconds = Math.Clamp(preferences.SmoothingMilliseconds, 0, MaximumSmoothing),
                IdleFadeMilliseconds = Math.Clamp(preferences.IdleFadeMilliseconds, 0, MaximumIdleFade)
            };
            File.WriteAllText(pending, JsonSerializer.Serialize(stored));
            File.Move(pending, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(pending); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}

