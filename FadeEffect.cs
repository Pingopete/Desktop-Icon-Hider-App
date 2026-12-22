using System.Diagnostics;

namespace DesktopIconHider;

internal sealed class FadeEffect : IDisposable
{
    private sealed class BandWindow(IconCover window)
    {
        internal IconCover Window { get; } = window;
        internal HashSet<Rectangle> Region { get; set; } = [];
        internal long LastRepaint { get; set; }
        internal byte Alpha { get; set; }
        internal bool Activated { get; set; }
    }

    private readonly Dictionary<Rectangle, IconCover> covers = [];
    private readonly Dictionary<Rectangle, ArtworkTile> artworkTiles = [];
    private readonly Dictionary<Rectangle, ArtworkSurface.Frame> artworkFrame = [];
    private ArtworkSurface? artworkSurface;
    private Rectangle artworkBounds, artworkArea;
    private Rectangle? hot;
    // Explorer draws these itself for now: a rename, a marquee, a drop target.
    private readonly HashSet<Rectangle> native = [];
    private readonly HashSet<Point> handedOver = [];
    // The focused title can be longer than its icon's normal bounds.
    private Rectangle focusItem, focusWhole, strip;
    private uint plateDpi = 96;
    private readonly VisibilityTail tail = new();
    private readonly Dictionary<Rectangle, double> smoothed = [];
    private bool tailFading, smoothingActive, smoothingEnabled;
    private int lastSmoothingDuration;
    private long lastFadeFrame;
    private double smoothingStep;
    private readonly HashSet<Rectangle> selected = [];
    private readonly IdleFade idle = new();
    private readonly IdleFade selectionIdle = new();
    private byte selectionStrength = 255;
    private byte lastStrength;
    private readonly Dictionary<Rectangle, byte> displayedTailBands = [];
    private readonly BandWindow?[] bands = new BandWindow?[FadeBands.Opaque + 1];
    // Masks from before a rebuild. They stay up until the new ones can take over.
    private readonly List<IconCover> retired = [];
    private long retiredUntil;
    private readonly HashSet<nint> handles = [];
    private readonly List<IconCover> stack = [];
    private readonly List<(nint Window, Rectangle Frame, bool Opaque)> occluders = [];
    private Dictionary<Rectangle, Rectangle> layout = [];
    private Magnifier? magnifier;
    private Color background;
    private StaticWallpaper? picture;
    private Rectangle monitor;
    private nint desktop;
    private WallpaperEngineLayer? live;
    private Rectangle bandBounds;
    private Point? lastPointer;
    private FadeRadius lastRadius;
    private bool placementChecked;
    private bool layoutChanged;
    private long filterRefreshAt;
    private long filterRetryAt;
    private long failingSince, failedAt;
    private long arrangedAt, reportedAt;
    private int unreported;
    private long repaintAt;
    private nint lastAnchor;
    private long nextWarmup;
    private long forcedWarmup;
    private long lastPointerMotion;
    private Point? warmupPointer;
    private int partialDemand;
    private int lastIdleDuration;
    private int lastTailDuration;
    private bool blending;
    private bool copies; // some bands copy the screen instead of showing a live view
    private long sourceCheckAt;

    private readonly Func<nint> foregroundWindow;

    internal FadeEffect(Func<nint>? foregroundWindow = null)
    {
        this.foregroundWindow = foregroundWindow ?? Native.GetForegroundWindow;
    }

    // A held button keeps the current highlight and cannot start another one,
    // as while Explorer or another app has the mouse captured.
    internal bool PointerHeld { get; set; }
    internal Rectangle? HotItem => hot;
    internal int Count => layout.Count;
    internal int CachedArtworkCount => artworkTiles.Count;
    internal string? Failure { get; private set; }
    internal Action<string, double>? Timing { get; set; }
    internal Func<IconCover, nint[], bool>? ApplyFilter { get; set; }

    // Copies take video memory and time to start. They are for when Windows refuses the views.
    internal bool PreferCopies { get; set; }
    internal (nint Window, Point Location) ShownWallpaper => bands[FadeBands.Opaque]?.Window.Wallpaper ?? default;
    internal bool RetryingWallpaperFilter => filterRetryAt != 0;

    // For the log: only trouble with the covers and changes to them.
    internal Action<string>? Report { get; set; }

    // Explorer reorders its windows around ours all the time, and popups close
    // while we look at them. Dropping the covers bares every icon until new ones
    // are ready, so only a failure that lasts may do that.
    internal const int Patience = 1000;
    private const int AppPatience = 100;

    private long StartTiming() => Timing is null ? 0 : Stopwatch.GetTimestamp();
    private void RecordTiming(string phase, long start)
    {
        if (start != 0)
            Timing?.Invoke(phase, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private bool Fail(string stage)
    {
        Failure = stage;
        return false;
    }

    internal bool Update(DesktopItems items, Rectangle scope, double scale)
    {
        bool renewed = desktop != items.Desktop || background != items.Background || live is null != items.Live is null || picture != items.Picture;
        if (renewed)
        {
            List<IconCover> masks = Retire();
            Reset();
            Hold(masks);
        }
        else if (live != items.Live)
        {
            // The copies show what is on the screen, whichever window draws it.
            filterRefreshAt = repaintAt = 0;
            foreach (BandWindow band in bands.OfType<BandWindow>())
                band.LastRepaint = 0;
            sourceCheckAt = 0;
            Report?.Invoke("live wallpaper window changed");
        }

        desktop = items.Desktop;
        monitor = items.Monitor;
        background = items.Background;
        picture = items.Picture;
        live = items.Live;
        plateDpi = (uint)Math.Round(96 * scale);
        // Explorer never paints outside an item's bounds. A plain cover needs no
        // margin, but the magnifier softens the edges of its window region.
        int pad = live is null ? 0 : (int)Math.Ceiling(3 * scale);
        var next = new Dictionary<Rectangle, Rectangle>();
        foreach (Rectangle item in items.Items)
        {
            if (scope.IntersectsWith(item))
                next.TryAdd(Rectangle.Intersect(scope, Rectangle.Inflate(item, pad, pad)), item);
        }
        Rectangle extra = Rectangle.Empty;
        if (items.FocusedWhole.Height > items.Focused.Height)
        {
            int bottom = Math.Min(scope.Bottom, items.FocusedWhole.Bottom);
            foreach (Rectangle item in next.Values)
                if (item != items.Focused && item.IntersectsWith(items.FocusedWhole) && item.Top >= items.Focused.Bottom)
                    bottom = Math.Min(bottom, item.Top); // that icon's own mask continues from here
            if (bottom > items.Focused.Bottom)
                extra = Rectangle.Intersect(scope, Rectangle.FromLTRB(items.Focused.Left - pad, items.Focused.Bottom,
                    items.Focused.Right + pad, bottom == items.FocusedWhole.Bottom ? bottom + pad : bottom));
        }
        if (extra == strip && focusItem == items.Focused && focusWhole == items.FocusedWhole && next.Count == layout.Count &&
            next.All(entry => layout.TryGetValue(entry.Key, out Rectangle original) && original == entry.Value))
            return true;
        (strip, focusItem, focusWhole) = (extra, items.Focused, items.FocusedWhole);

        foreach (Rectangle gone in layout.Keys.Where(key => !next.TryGetValue(key, out Rectangle item) || item != layout[key]).ToArray())
        {
            tail.Remove(gone);
            smoothed.Remove(gone);
            displayedTailBands.Remove(gone);
        }
        layout = next;
        layoutChanged = true;
        if (renewed)
            Report?.Invoke($"new covers for {layout.Count} icons, {(live is null ? "Windows" : "live")} wallpaper{(retired.Count != 0 ? ", old ones kept until ready" : "")}");
        if (live is not null)
        {
            Rectangle bounds = SurfaceBounds(scope);
            if (bandBounds != bounds)
            {
                List<IconCover> masks = Retire();
                ClearBands();
                Hold(masks);
                bandBounds = bounds;
            }
            artworkArea = bounds;
            return true;
        }

        artworkArea = SurfaceBounds(scope);
        Rectangle[] wanted = strip.IsEmpty ? [.. next.Keys] : [.. next.Keys, strip];
        foreach (Rectangle bounds in covers.Keys.Where(bounds => !wanted.Contains(bounds)).ToArray())
        {
            covers[bounds].Dispose();
            covers.Remove(bounds);
            placementChecked = false;
        }
        foreach (Rectangle bounds in wanted)
        {
            if (!covers.ContainsKey(bounds))
            {
                covers.Add(bounds, new IconCover(bounds, background, picture));
                placementChecked = false;
            }
        }
        return true;
    }

    // Fixed windows: only regions and pixels follow the icons. They stay just
    // short of the display so Windows cannot take one for a full-screen app.
    private static Rectangle SurfaceBounds(Rectangle scope) => scope with { Width = scope.Width - 1, Height = scope.Height - 1 };

    internal bool Apply(Rectangle scope, Point? pointer, out bool overDesktop, FadeRadius radius,
        int tailMilliseconds = 0, Func<Point?>? latest = null, int idleFadeMilliseconds = 0, int smoothingMilliseconds = 0)
    {
        overDesktop = false;
        Failure = null;
        // Without its window the desktop is gone, and the icons with it.
        if (layout.Count != 0 && !Native.IsWindow(desktop))
            return Fail("Explorer window closed");
        bool applied = ApplyFrame(scope, pointer, out overDesktop, radius, tailMilliseconds, latest, idleFadeMilliseconds, smoothingMilliseconds);
        long now = Environment.TickCount64;
        if (retired.Count != 0 && now >= retiredUntil)
            DropRetired();
        if (applied)
        {
            if (failingSince != 0 && now - failingSince >= 100)
                Report?.Invoke($"covers recovered after {now - failingSince} ms");
            failingSince = 0;
            return true;
        }
        layoutChanged = true;
        // A gap means that no frames were tried, e.g. behind a full-screen app.
        if (failingSince == 0 || now - failedAt > 250)
        {
            failingSince = now;
            ReportOften($"covers kept despite: {Failure}");
        }
        failedAt = now;
        return now - failingSince < Patience;
    }

    private bool ApplyFrame(Rectangle scope, Point? pointer, out bool overDesktop, FadeRadius radius,
        int tailMilliseconds, Func<Point?>? latest, int idleFadeMilliseconds, int smoothingMilliseconds)
    {
        overDesktop = false;
        if (tailMilliseconds == 0 && (tail.HasHistory || (idleFadeMilliseconds == 0 && displayedTailBands.Count != 0)))
        {
            tail.Clear();
            displayedTailBands.Clear();
            layoutChanged = true;
        }
        if (layout.Count == 0)
        {
            // Nothing would repaint the wallpaper copies where the last icons were.
            foreach (BandWindow band in bands.OfType<BandWindow>())
            {
                if (!band.Window.SetOpacity(0))
                    return Fail("Cover region or opacity");
                band.Region.Clear();
                band.Activated = false;
            }
            return true;
        }
        if (!Native.IsWindowVisible(desktop))
            return Fail("Explorer window hidden");

        long sampleTiming = StartTiming();
        Point? exposed = pointer is Point point && AllowsFadePointer(scope, point) ? point : null;
        RecordTiming("desktop hit test", sampleTiming);
        overDesktop = exposed.HasValue;

        long now = Environment.TickCount64;
        SampleSelection(pointer, idleFadeMilliseconds, now);
        bool blocked = pointer is Point raw && scope.Contains(raw) && !exposed.HasValue;
        if (live is not null)
            return ApplyLive(scope, exposed, radius, tailMilliseconds, idleFadeMilliseconds, smoothingMilliseconds,
                now, latest, blocked, out overDesktop);

        if (!Arrange(covers.Values))
            return Fail("Cover z-order");
        SampleHover(scope, exposed);
        byte strength = idle.Sample(exposed, idleFadeMilliseconds, now);
        int duration = blocked ? 0 : tailMilliseconds;
        int smoothing = blocked ? 0 : smoothingMilliseconds;
        if (!layoutChanged && FadeUnchanged(exposed, radius, strength, idleFadeMilliseconds, duration, smoothing, now))
            return true;

        layoutChanged = false;
        BeginFadeFrame(exposed, radius, strength, idleFadeMilliseconds, duration, smoothing, now);
        artworkFrame.Clear();
        handedOver.Clear();
        var opacities = new List<(Rectangle Bounds, byte Opacity)>(layout.Count + 1);
        foreach ((Rectangle bounds, Rectangle item) in layout)
        {
            byte opacity = GetCoverOpacity(bounds, item, exposed, radius, duration, now, strength, out _);
            if (UseCachedArtwork(item, opacity))
                opacity = 255;
            opacities.Add((bounds, opacity));
            if (item == focusItem && !strip.IsEmpty)
                opacities.Add((strip, opacity));
        }
        bool drawn = DrawHandover();
        foreach (var (bounds, opacity) in opacities)
            if (!covers[bounds].SetOpacity(opacity))
                return Fail("Cover opacity");
        layoutChanged = !(DrawArtwork() && drawn);
        if (retired.Count != 0)
        {
            foreach (IconCover cover in covers.Values)
                cover.PaintNow();
            DropRetired();
        }
        return true;
    }

    private bool FadeUnchanged(Point? pointer, FadeRadius radius, byte strength, int idleDuration, int tailDuration,
        int smoothing, long now)
    {
        if (tailFading || smoothingActive || pointer != lastPointer || radius != lastRadius || strength != lastStrength ||
            idleDuration != lastIdleDuration || tailDuration != lastTailDuration || smoothing != lastSmoothingDuration)
            return false;
        lastFadeFrame = now;
        tail.AdvanceUnchanged(now);
        return true;
    }

    private void BeginFadeFrame(Point? pointer, FadeRadius radius, byte strength, int idleDuration, int tailDuration,
        int smoothing, long now)
    {
        smoothingEnabled = smoothing > 0;
        if (!smoothingEnabled)
            smoothed.Clear();
        if (tailDuration == 0 && lastTailDuration > 0)
        {
            tail.Clear();
            displayedTailBands.Clear();
        }
        smoothingStep = FadeSmoothing.MaximumChange(smoothing, lastFadeFrame == 0 ? 0 : now - lastFadeFrame);
        lastFadeFrame = now;
        lastSmoothingDuration = smoothing;
        lastPointer = pointer;
        lastRadius = radius;
        lastStrength = strength;
        lastIdleDuration = idleDuration;
        lastTailDuration = tailDuration;
        tailFading = smoothingActive = false;
    }

    internal void SetSelection(IReadOnlySet<Rectangle> selection)
    {
        if (selected.SetEquals(selection))
            return;
        selected.Clear();
        selected.UnionWith(selection);
        selectionIdle.Reset();
        layoutChanged = true;
    }

    // A selected icon is lit wherever the pointer is, so any pointer movement
    // keeps it awake. A new selection, e.g. from the arrow keys, also does.
    private void SampleSelection(Point? pointer, int duration, long now)
    {
        byte strength = selectionIdle.Sample(pointer ?? new Point(int.MinValue, int.MinValue), duration, now);
        layoutChanged |= selected.Count != 0 && strength != selectionStrength;
        selectionStrength = strength;
    }

    internal void SetNative(IReadOnlySet<Rectangle> items)
    {
        if (native.SetEquals(items))
            return;
        native.Clear();
        native.UnionWith(items);
        layoutChanged = true;
    }

    // While another window covers the desktop: every icon stays masked, so the
    // desktop can come back at any moment without showing all of them.
    internal bool MaskAll()
    {
        idle.Reset();
        selectionIdle.Reset();
        tail.Clear();
        smoothed.Clear();
        lastFadeFrame = 0;
        displayedTailBands.Clear();
        native.Clear();
        hot = null;
        layoutChanged = true;
        artworkFrame.Clear();
        foreach (IconCover cover in covers.Values)
            if (!cover.SetOpacity(255))
                return false;
        BandWindow? opaque = bands[FadeBands.Opaque];
        if (opaque is not null && opaque.Window.LiveReady(Environment.TickCount64))
        {
            var desired = new HashSet<Rectangle>?[FadeBands.Opaque + 1];
            desired[FadeBands.Opaque] = [.. layout.Keys];
            if (!strip.IsEmpty)
                desired[FadeBands.Opaque]!.Add(strip);
            Span<byte> alpha = stackalloc byte[FadeBands.Opaque + 1];
            alpha.Clear();
            alpha[FadeBands.Opaque] = 255;
            if (!ApplyRegions(desired, alpha, false))
                return false;
            foreach (BandWindow band in bands.OfType<BandWindow>())
                band.LastRepaint = 0;
        }
        DrawArtwork();
        return true;
    }

    private void SampleHover(Rectangle scope, Point? pointer)
    {
        Rectangle? next = null;
        if (artworkTiles.Count != 0 && pointer is Point point && IsExposedDesktop(scope, point) && !Native.InMenuMode(desktop))
        {
            foreach (var (item, tile) in artworkTiles)
            {
                if (item.Contains(point) && tile.HitTest(new Point(point.X - item.X, point.Y - item.Y)))
                {
                    if (!PointerHeld || hot == item)
                        next = item;
                    break;
                }
            }
        }
        layoutChanged |= next != hot;
        hot = next;
    }

    private PlateState PlateFor(Rectangle item) => (hot == item, selected.Contains(item)) switch
    {
        (true, true) => PlateState.HotSelected,
        (true, false) => PlateState.Hot,
        (false, true) => PlateState.Selected,
        _ => PlateState.None
    };

    internal void SetArtwork(IReadOnlyDictionary<Rectangle, ArtworkTile>? tiles)
    {
        var planned = new Dictionary<Rectangle, ArtworkTile>();
        if (tiles is not null)
        {
            foreach (Rectangle item in layout.Values)
            {
                // Keep overlapping native icons on the normal path. An
                // opaque background for one must not erase part of another.
                if (tiles.TryGetValue(item, out ArtworkTile? tile) && tile.Size == item.Size &&
                    !layout.Values.Any(other => other != item && other.IntersectsWith(item)))
                    planned.Add(item, tile);
            }
        }
        if (planned.Count == artworkTiles.Count && planned.All(p =>
            artworkTiles.TryGetValue(p.Key, out ArtworkTile? old) && old == p.Value))
            return;
        Rectangle bounds = planned.Count == 0 ? Rectangle.Empty : artworkArea;
        if (bounds != artworkBounds)
        {
            RemoveArtwork();
            if (!bounds.IsEmpty)
                artworkSurface = ArtworkSurface.TryCreate(bounds);
            if (artworkSurface is null)
                return;
            artworkBounds = bounds;
        }
        artworkTiles.Clear();
        foreach (var (item, tile) in planned)
            artworkTiles.Add(item, tile);
        layoutChanged = true;
    }

    private void RemoveArtwork()
    {
        artworkSurface?.Dispose();
        artworkSurface = null;
        artworkBounds = Rectangle.Empty;
        hot = null;
        IconPlate.Clear();
        artworkTiles.Clear();
        artworkFrame.Clear();
        placementChecked = false;
        filterRefreshAt = 0;
        layoutChanged = true;
    }

    private bool UseCachedArtwork(Rectangle item, byte coverOpacity)
    {
        bool held = selected.Contains(item);
        if (native.Contains(item) || !artworkTiles.TryGetValue(item, out ArtworkTile? tile) || (held && !tile.Exact))
        {
            handedOver.Add(item.Location);
            return false;
        }
        if (held && item == focusItem)
        {
            ArtworkTile whole = tile.Unfolded ?? tile;
            if (whole.Size == focusWhole.Size)
                tile = whole;
            else if (tile.Size != focusWhole.Size)
            {
                handedOver.Add(item.Location); // wrapped differently from Explorer
                return false;
            }
        }
        if (coverOpacity != 255)
            artworkFrame[new Rectangle(item.Location, tile.Size)] =
                new(tile, (byte)(255 - coverOpacity), IconPlate.For(tile.Size, PlateFor(item), plateDpi));
        return true;
    }

    // When Explorer takes an icon back, or hands it over, both pictures are up
    // for an instant. The other order would show bare wallpaper instead.
    private bool DrawHandover()
    {
        if (artworkSurface is null)
            return true;
        var leaving = artworkSurface.Shown.Where(entry => !artworkFrame.ContainsKey(entry.Key) && handedOver.Contains(entry.Key.Location)).ToArray();
        if (leaving.Length == 0)
            return DrawArtwork();
        var both = new Dictionary<Rectangle, ArtworkSurface.Frame>(artworkFrame);
        foreach (var (area, frame) in leaving)
            both[area] = frame;
        if (artworkSurface.Draw(both))
            return true;
        RemoveArtwork();
        return false;
    }

    private bool DrawArtwork()
    {
        if (artworkSurface?.Draw(artworkFrame) == false)
        {
            RemoveArtwork();
            return false;
        }
        return true;
    }

    private byte GetCoverOpacity(Rectangle bounds, Rectangle item, Point? pointer, FadeRadius radius, int duration, long now,
        byte strength, out bool releasing)
    {
        bool held = selected.Contains(item);
        if (native.Contains(item) || held && selectionStrength == 255)
        {
            tail.Remove(bounds);
            if (smoothingEnabled)
                smoothed[bounds] = 255;
            displayedTailBands.Remove(bounds);
            releasing = false;
            return 0;
        }
        byte brightness = pointer is Point point ? (byte)(255 - radius.CoverOpacity(item, point)) : (byte)0;
        byte target = FadeRadius.WithStrength(brightness, strength);
        bool dimming = strength < 255;
        if (held && selectionStrength >= target)
        {
            target = selectionStrength;
            dimming = true;
        }
        // Idle dimming has its own deadline. Keep only the dimmed brightness
        // in the movement history so waking up cannot revive a departed icon.
        byte shown = duration == 0 ? target : tail.Sample(bounds, target, duration, now, allowTail: !dimming);
        tailFading |= shown > target;
        if (smoothingEnabled)
        {
            double level = FadeSmoothing.Step(smoothed.GetValueOrDefault(bounds), shown, smoothingStep);
            if (level == 0)
                smoothed.Remove(bounds);
            else
                smoothed[bounds] = level;
            smoothingActive |= level != shown;
            shown = (byte)Math.Round(level);
        }
        releasing = dimming || shown > target;
        return (byte)(255 - shown);
    }

    internal bool IsExposedDesktop(Rectangle scope, Point point) => scope.Contains(point) && IsOverDesktop(point);

    internal bool AllowsFadePointer(Rectangle scope, Point point) => IsExposedDesktop(scope, point) ||
        (monitor.Contains(point) && ShellCoverage.IsOverPrimaryTaskbar(point));

    internal bool IsExposedBackground(Rectangle scope, Point point) =>
        IsExposedDesktop(scope, point) && !layout.Values.Any(item => item.Contains(point));

    internal bool SuspendForSelection()
    {
        idle.Reset();
        selectionIdle.Reset();
        tail.Clear();
        smoothed.Clear();
        lastFadeFrame = 0;
        displayedTailBands.Clear();
        layoutChanged = true;
        hot = null;
        artworkFrame.Clear();
        DrawArtwork();
        foreach (IconCover cover in covers.Values)
        {
            if (!cover.SetOpacity(0))
                return false;
        }
        foreach (BandWindow band in bands.OfType<BandWindow>())
        {
            if (!band.Window.SetOpacity(0))
                return false;
            band.Region.Clear();
            band.LastRepaint = 0;
        }
        return true;
    }

    private bool ApplyLive(Rectangle scope, Point? pointer, FadeRadius radius, int duration, int idleDuration,
        int smoothing, long frameTime, Func<Point?>? latest, bool blocked, out bool overDesktop)
    {
        overDesktop = pointer.HasValue;
        if (!EnsureBand(FadeBands.Opaque))
            return Fail("Opaque band creation");
        if (!FollowWallpaper())
            return Fail("Wallpaper view");

        if (pointer != warmupPointer)
        {
            warmupPointer = pointer;
            lastPointerMotion = frameTime;
        }

        bool deferColdSetup = copies && latest is not null;
        int warming = 0;
        if (forcedWarmup == 0)
            forcedWarmup = frameTime + 210;
        if (!deferColdSetup || frameTime >= nextWarmup &&
            (!pointer.HasValue || frameTime - lastPointerMotion >= 80 || frameTime >= forcedWarmup))
        {
            int capacity = (deferColdSetup || !copies) && artworkTiles.Count < layout.Count ? FadeBands.PartialCapacity :
                pointer.HasValue ? partialDemand : Math.Max(1, partialDemand);
            for (int index = 1; index <= capacity; index++)
            {
                if (bands[index] is not null)
                    continue;
                warming = index;
                if (!EnsureBand(index))
                    return Fail("Transition band creation");
                if (copies)
                    break; // they take too long to start several in one frame
            }
            if (warming != 0)
            {
                nextWarmup = Environment.TickCount64 + 55;
                forcedWarmup = nextWarmup + 145;
            }
        }

        bool membershipChanged = !placementChecked;
        long arrangeTiming = StartTiming();
        if (!Arrange(bands.OfType<BandWindow>().Select(band => band.Window)))
            return Fail("Cover z-order");

        RecordTiming("native z-order", arrangeTiming);
        long now = Environment.TickCount64;
        long filterTiming = StartTiming();
        if (RetryingWallpaperFilter && now < filterRetryAt)
            return Fail("Magnification exclusion filter");
        if (copies && (RetryingWallpaperFilter || membershipChanged || now >= filterRefreshAt || OcclusionChanged()))
        {
            if (!UpdateFilters())
            {
                // A popup can disappear while Windows is installing the list.
                // Keep the committed masks and wallpaper frames until a retry
                // succeeds.
                filterRetryAt = now + 25;
                return Fail("Magnification exclusion filter");
            }
            filterRefreshAt = now + 125;
            filterRetryAt = 0;
        }
        RecordTiming("window filters", filterTiming);

        // Refresh the pointer after native setup or filter work. No delayed
        // cursor coordinate is stored in the compositor or replayed.
        if (latest is not null)
        {
            Point? sampled = latest();
            pointer = sampled is Point point && AllowsFadePointer(scope, point) ? point : null;
            blocked = sampled is Point raw && scope.Contains(raw) && !pointer.HasValue;
            overDesktop = pointer.HasValue;
        }

        if (blocked)
            duration = smoothing = 0;
        frameTime = Environment.TickCount64;
        SampleHover(scope, pointer);
        byte strength = idle.Sample(pointer, idleDuration, frameTime);
        int opaque = FadeBands.Opaque;
        BandWindow opaqueBand = bands[opaque]!;
        // Keep the regions in place on unchanged frames. Wallpaper pixels
        // still need repainting, even if all of the icons are hidden.
        if (!layoutChanged && !membershipChanged && warming == 0 && opaqueBand.Window.LiveReady(frameTime) &&
            FadeUnchanged(pointer, radius, strength, idleDuration, duration, smoothing, frameTime))
            return RepaintLive(opaqueBand, frameTime, 0, partialDemand, blending);

        BeginFadeFrame(pointer, radius, strength, idleDuration, duration, smoothing, frameTime);
        long planTiming = StartTiming();
        var requests = new HashSet<Rectangle>?[256];
        Span<byte> floors = stackalloc byte[256];
        floors.Clear();
        artworkFrame.Clear();
        handedOver.Clear();
        bool paintArtwork = opaqueBand.Window.LiveReady(frameTime);
        foreach ((Rectangle bounds, Rectangle item) in layout)
        {
            byte opacity = GetCoverOpacity(bounds, item, pointer, radius, duration, frameTime, strength, out bool releasing);
            HashSet<Rectangle> request;
            if (paintArtwork && UseCachedArtwork(item, opacity))
            {
                request = requests[255] ??= [];
                request.Add(bounds);
                if (item == focusItem && !strip.IsEmpty)
                    request.Add(strip);
                continue;
            }
            if (releasing && displayedTailBands.TryGetValue(bounds, out byte previous))
            {
                opacity = Math.Max(opacity, previous);
                floors[opacity] = Math.Max(floors[opacity], previous);
            }
            request = requests[opacity] ??= [];
            request.Add(bounds);
            if (item == focusItem && !strip.IsEmpty)
                request.Add(strip);
        }

        Span<byte> sorted = stackalloc byte[254];
        int shades = 0;
        for (int alpha = 1; alpha < 255; alpha++)
        {
            if (requests[alpha] is not null)
                sorted[shades++] = (byte)alpha;
        }
        partialDemand = Math.Min(shades, FadeBands.PartialCapacity);
        RecordTiming("opacity geometry", planTiming);

        var ready = new List<int>(FadeBands.PartialCapacity);
        int standby = 0;
        for (int slot = 1; slot <= FadeBands.PartialCapacity; slot++)
        {
            if (bands[slot] is not { } band || !band.Window.LiveReady(frameTime))
                continue;
            if (band.Window.IsView || band.Region.Count != 0 || frameTime - band.LastRepaint < 125 ||
                (blending && shades > 0))
                ready.Add(slot);
            else if (standby == 0 || band.LastRepaint > bands[standby]!.LastRepaint)
                standby = slot;
        }

        BandWindow? reactivated = null;
        if (requests[255] is not null && opaqueBand.Region.Count == 0 && !opaqueBand.Window.FullyOccluded &&
            opaqueBand.Window.LiveReady(frameTime) && !opaqueBand.Activated)
            reactivated = opaqueBand;
        else if (standby != 0 && partialDemand > ready.Count && bands[standby] is { } available && !available.Window.FullyOccluded)
        {
            reactivated = available;
            ready.Add(standby);
        }

        if (reactivated is not null)
        {
            if (!Refresh(reactivated.Window, renewSource: true))
                return Fail("Wallpaper reactivation");
            reactivated.LastRepaint = Environment.TickCount64;
            reactivated.Activated = true;
        }

        int readyCount = ready.Count;
        var desired = new HashSet<Rectangle>?[FadeBands.Opaque + 1];
        Span<byte> opacityBySlot = stackalloc byte[FadeBands.Opaque + 1];
        opacityBySlot.Clear();
        desired[opaque] = requests[255];
        opacityBySlot[opaque] = 255;
        // Avoid switching all visible icons between two ways of compositing
        // when one icon repeatedly crosses the capacity boundary.
        bool blend = (shades > FadeBands.PartialCapacity || (blending && shades > 0)) &&
            readyCount == FadeBands.PartialCapacity;
        if (blend)
        {
            for (int slot = 1; slot <= FadeBands.PartialCapacity; slot++)
                opacityBySlot[slot] = FadeBands.Layers[slot - 1];
            foreach (byte opacity in sorted[..shades])
            {
                int mask = FadeBands.ForOpacity(opacity).Mask;
                for (int slot = 1; mask != 0; slot++, mask >>= 1)
                {
                    if ((mask & 1) != 0)
                        (desired[slot] ??= []).UnionWith(requests[opacity]!);
                }
            }
        }
        else if (readyCount > 0 && shades > 0)
        {
            Span<byte> palette = stackalloc byte[256];
            FadeBands.Group(sorted[..shades], floors, readyCount, palette);
            // Lease the faint slots first so the middle cannot displace a
            // cover already at the right end of the opacity range.
            int firstFaint = 0;
            while (firstFaint < shades && palette[sorted[firstFaint]] < FadeBands.Faint)
                firstFaint++;
            AssignGroups(sorted[firstFaint..shades], palette, requests, ready, desired, opacityBySlot);
            AssignGroups(sorted[..firstFaint], palette, requests, ready, desired, opacityBySlot);
        }
        else if (shades > 0)
        {
            desired[opaque] ??= [];
            for (int index = 0; index < shades; index++)
            {
                foreach (Rectangle tile in requests[sorted[index]]!)
                {
                    if (!displayedTailBands.TryGetValue(tile, out byte previous) || previous != 0)
                        desired[opaque]!.Add(tile);
                }
            }
        }

        if (!opaqueBand.Window.LiveReady(frameTime))
            desired[opaque] = null;

        long commitTiming = StartTiming();
        bool handoverDrawn = DrawHandover();
        if (!ApplyRegions(desired, opacityBySlot, blend && blending))
            return Fail("Cover region or opacity");
        bool artworkDrawn = DrawArtwork() && handoverDrawn;
        if (retired.Count != 0 && opaqueBand.Window.LiveReady(frameTime))
            retiredUntil = Math.Min(retiredUntil, frameTime + 30);
        blending = blend;
        RecordTiming("region commit", commitTiming);

        if (duration > 0 || idleDuration > 0)
        {
            if (requests[0] is { } clear)
            {
                foreach (Rectangle tile in clear)
                    displayedTailBands[tile] = 0;
            }
            if (blend)
            {
                foreach (byte opacity in sorted[..shades])
                {
                    byte actual = FadeBands.ForOpacity(opacity).Opacity;
                    foreach (Rectangle tile in requests[opacity]!)
                        displayedTailBands[tile] = actual;
                }
            }
            for (int slot = blend ? opaque : 1; slot <= opaque; slot++)
            {
                if (desired[slot] is not { } tiles)
                    continue;
                foreach (Rectangle tile in tiles)
                {
                    if (slot == opaque)
                        displayedTailBands.Remove(tile);
                    else
                        displayedTailBands[tile] = opacityBySlot[slot];
                }
            }
        }

        // Repaint the strongest layers more often. They contribute most of
        // the visible wallpaper, while a weak correction can reuse its frame.
        if (reactivated is not null)
        {
            layoutChanged = true;
            return true;
        }

        layoutChanged = !artworkDrawn || readyCount < partialDemand || !opaqueBand.Window.LiveReady(frameTime);
        return RepaintLive(opaqueBand, frameTime, warming, readyCount, blend);
    }

    private bool RepaintLive(BandWindow opaqueBand, long frameTime, int warming, int readyCount, bool blend)
    {
        if (!copies)
            return true;
        BandWindow? refresh = null;
        if (opaqueBand.Window.NeedsLiveFrame && !opaqueBand.Window.FullyOccluded)
            refresh = opaqueBand;
        else if (warming != 0 && bands[warming] is { } created && !created.Window.FullyOccluded)
            refresh = created;
        else
        {
            foreach (BandWindow band in bands.OfType<BandWindow>())
            {
                if (band.Window.FullyOccluded || (band.Region.Count == 0 && band != opaqueBand &&
                    (!band.Window.NeedsLiveFrame || partialDemand <= readyCount)))
                    continue;
                int refreshDelay = blend && band.Alpha < 64 ? 115 : 35;
                if (!band.Window.NeedsLiveFrame && (frameTime < repaintAt || frameTime - band.LastRepaint < refreshDelay))
                    continue;
                if (refresh is null || band.LastRepaint + refreshDelay <
                    refresh.LastRepaint + (blend && refresh.Alpha < 64 ? 115 : 35))
                    refresh = band;
            }
        }
        if (refresh is not null)
        {
            if (!Refresh(refresh.Window, refresh.Window.NeedsLiveFrame && refresh.LastRepaint != 0))
                return Fail("Wallpaper repaint");
            refresh.LastRepaint = Environment.TickCount64;
            repaintAt = refresh.LastRepaint + (blend ? 7 : 11);
        }
        return true;
    }

    private void AssignGroups(ReadOnlySpan<byte> targets, ReadOnlySpan<byte> palette,
        HashSet<Rectangle>?[] requests, List<int> ready, HashSet<Rectangle>?[] desired, Span<byte> opacityBySlot)
    {
        int start = 0;
        while (start < targets.Length)
        {
            byte alpha = palette[targets[start]];
            HashSet<Rectangle> tiles = requests[targets[start++]]!;
            while (start < targets.Length && palette[targets[start]] == alpha)
                tiles.UnionWith(requests[targets[start++]]!);
            int slot = TakeSlot(ready, tiles, alpha);
            desired[slot] = tiles;
            opacityBySlot[slot] = alpha;
        }
    }

    private int TakeSlot(List<int> ready, HashSet<Rectangle> tiles, byte alpha)
    {
        int selected = 0;
        int bestCompatibility = -1;
        int bestOverlap = -1;
        int bestDifference = int.MaxValue;
        for (int candidate = 0; candidate < ready.Count; candidate++)
        {
            BandWindow band = bands[ready[candidate]]!;
            int overlap = 0;
            foreach (Rectangle tile in tiles)
                if (band.Region.Contains(tile))
                    overlap++;
            int difference = Math.Abs(band.Alpha - alpha);
            // Allocate faint destinations first and keep them on covers that
            // were already faint or empty. A new faint tile must not briefly
            // inherit a visibly brighter region during a handoff.
            int compatibility = alpha < FadeBands.Faint || band.Region.Count == 0 || band.Alpha >= FadeBands.Faint ? 1 : 0;
            if (compatibility > bestCompatibility || compatibility == bestCompatibility &&
                (overlap > bestOverlap || overlap == bestOverlap && difference < bestDifference))
            {
                selected = candidate;
                bestCompatibility = compatibility;
                bestOverlap = overlap;
                bestDifference = difference;
            }
        }
        int slot = ready[selected];
        ready.RemoveAt(selected);
        return slot;
    }

    private bool Refresh(IconCover cover, bool renewSource = false)
    {
        long start = StartTiming();
        bool result = cover.RefreshMagnifier(renewSource);
        RecordTiming("magnifier refresh", start);
        return result;
    }

    private bool EnsureBand(int index)
    {
        if (bands[index] is not null)
            return true;

        long start = StartTiming();
        bool wanted = !PreferCopies && !copies;
        if (wanted && WallpaperWindow() is null)
            return false; // the desktop is changing
        if ((wanted ? OpenView() : null) is not { } window)
        {
            magnifier ??= new Magnifier();
            if (!magnifier.Initialize())
                return false;
            window = new IconCover(bandBounds, Color.Empty);
            if (!window.CreateMagnifier())
            {
                window.Dispose();
                return false;
            }
            if (wanted)
                Report?.Invoke("Windows refused a view of the wallpaper, copying it instead");
            copies = true;
        }
        RecordTiming("band setup", start);
        bands[index] = new BandWindow(window);
        placementChecked = false;
        return true;
    }

    private IconCover? OpenView()
    {
        if (WallpaperWindow() is not { } source)
            return null;
        var window = new IconCover(bandBounds, Color.Empty, forView: true);
        if (window.CreateView(source.Window, source.Location))
            return window;
        window.Dispose();
        return null;
    }

    // Wallpaper Engine can hide or replace its window before the icons are read again.
    // Until then, whatever Explorer shows below the icons is the wallpaper.
    private (nint Window, Point Location)? WallpaperWindow()
    {
        // It moves when a display is added to the left of the primary one or above it.
        if (live is { } known && Native.IsWindowVisible(known.Source) && Native.TryGetWindowBounds(known.Source, out Rectangle current))
            return (known.Source, current.Location);
        foreach (nint window in WindowStack.Snapshot().SkipWhile(window => window != desktop).Skip(1))
            if (Native.IsWindowVisible(window) && Native.WindowClass(window) is "WorkerW" or "Progman" &&
                Native.TryGetWindowBounds(window, out Rectangle bounds) && bounds.Contains(monitor))
                return (window, bounds.Location);
        return null;
    }

    // Also while an app covers the desktop, so that the masks are right when it comes back.
    internal bool FollowWallpaper()
    {
        if (live is null || bands[FadeBands.Opaque] is null)
            return true;
        long now = Environment.TickCount64;
        bool check = now >= sourceCheckAt;
        if (check)
            sourceCheckAt = now + 1000;
        if (WallpaperWindow() is not { } source)
            return true; // the desktop is changing
        foreach (BandWindow band in bands.OfType<BandWindow>())
            if (!band.Window.FollowWallpaper(source.Window, source.Location, check))
                return false;
        return true;
    }

    // While an app covers the desktop: only the masks stay, because without them every icon
    // would show for a moment afterwards. The views need no memory for that.
    internal void Rest()
    {
        RemoveArtwork();
        if (retired.Count != 0 && (covers.Count != 0 || bands[FadeBands.Opaque]?.Region.Count > 0))
            DropRetired();
        for (int index = 1; index < FadeBands.Opaque; index++)
        {
            bands[index]?.Window.Dispose();
            bands[index] = null;
        }
        blending = false;
        if (!copies || PreferCopies || retired.Count != 0)
            return;
        // Windows refused a view earlier. That may have been for a moment only.
        if (bands[FadeBands.Opaque] is { Window.IsView: false } copy && OpenView() is { } window)
        {
            bands[FadeBands.Opaque] = new BandWindow(window);
            placementChecked = false;
            PlaceMasks();
            MaskAll();
            copy.Window.Dispose();
        }
        if (bands[FadeBands.Opaque]?.Window.IsView != false)
            CloseMagnifier();
    }

    // First thing when the desktop comes back, because it can be in front of them.
    internal void PlaceMasks()
    {
        if (layout.Count != 0 && Native.IsWindowVisible(desktop))
            Arrange(live is null ? covers.Values : bands.OfType<BandWindow>().Select(band => band.Window));
    }

    private bool ApplyRegions(HashSet<Rectangle>?[] desired, ReadOnlySpan<byte> opacityBySlot, bool fixedLayers)
    {
        // Place every destination before retiring an old region. An icon moving
        // between bands always has either its old cover or a ready replacement.
        for (int index = 1; index <= FadeBands.Opaque; index++)
        {
            // Small corrections keep their fixed weight. Commit those masks
            // once in the final pass, after the backing layers are in place.
            if ((fixedLayers && opacityBySlot[index] < 64) ||
                bands[index] is not { } band || desired[index] is not { } tiles ||
                tiles.IsSubsetOf(band.Region))
                continue;
            var combined = new HashSet<Rectangle>(band.Region);
            combined.UnionWith(tiles);
            byte incoming = opacityBySlot[index];
            if (incoming >= FadeBands.Faint && band.Region.Count != 0 && band.Alpha < FadeBands.Faint &&
                !band.Window.SetOpacity(incoming))
                return false;
            if (!band.Window.SetRegion(combined) ||
                (band.Region.Count == 0 && !band.Window.SetOpacity(incoming)))
                return false;
            band.Region = combined;
        }

        for (int index = 1; index <= FadeBands.Opaque; index++)
        {
            if (bands[index] is not { } band)
                continue;
            if (desired[index] is not { } tiles)
            {
                if (!band.Window.SetOpacity(0))
                    return false;
                band.Region.Clear();
                band.Activated = false;
            }
            else
            {
                if (!band.Region.SetEquals(tiles) && !band.Window.SetRegion(tiles))
                    return false;
                if (!band.Window.SetOpacity(opacityBySlot[index]))
                    return false;
                band.Region = tiles;
                band.Alpha = opacityBySlot[index];
                band.Activated = true;
            }
        }
        return true;
    }

    private bool Arrange(IEnumerable<IconCover> windows)
    {
        stack.Clear();
        stack.AddRange(windows);
        stack.AddRange(retired);
        if (artworkSurface is not null)
            stack.Add(artworkSurface.Window);
        handles.Clear();
        foreach (IconCover window in stack)
            handles.Add(window.Handle);

        long started = Environment.TickCount64;
        for (int pass = 0; ; pass++)
        {
            bool desktopOnTop = IsTopmost(desktop);
            bool arranged = DirectlyAboveDesktop(desktopOnTop, out nint anchor);
            if (anchor != lastAnchor)
            {
                lastAnchor = anchor;
                filterRefreshAt = 0;
            }
            if (arranged)
            {
                if (pass > 1)
                    ReportOften($"covers placed in {pass} passes");
                break;
            }
            if (pass == 0 && placementChecked && Behind(stack[0].Handle))
                ReportOften($"desktop was in front of the covers, last checked {started - arrangedAt} ms ago");
            filterRefreshAt = 0;
            // Explorer can move the desktop again, or the anchor can close, before
            // the last cover is in place.
            if (pass == 4)
            {
                if (failingSince != 0 && started - failingSince >= AppPatience && OverApp())
                    foreach (IconCover window in stack)
                        window.PlaceAfter(1); // HWND_BOTTOM
                return false;
            }
            // Follow Explorer's z-order group while leaving every app above
            // Explorer above the covers as well.
            if (anchor == 0 || IsTopmost(anchor) != desktopOnTop)
                anchor = desktopOnTop ? -1 : 0; // HWND_TOPMOST / HWND_TOP
            foreach (IconCover window in stack)
            {
                nint after = anchor == 0 && IsTopmost(window.Handle) ? -2 : anchor; // HWND_NOTOPMOST
                if (!window.PlaceAfter(after))
                    break;
            }
        }
        arrangedAt = started;
        placementChecked = true;
        return true;
    }

    private bool Behind(nint cover) => Native.IsWindowVisible(cover) && WindowStack.IsAbove(desktop, cover);

    // Whether a cover is in front of another program's window.
    private bool OverApp()
    {
        bool above = false;
        foreach (nint window in WindowStack.Snapshot())
        {
            if (window == desktop)
                return false;
            if (handles.Contains(window))
                above = true;
            else if (above && Native.TryGetVisibleFrame(window, out Rectangle frame) && frame.IntersectsWith(monitor) &&
                !ShellCoverage.IsShellFrame(window))
                return true;
        }
        return false;
    }

    // A click on the desktop can cause these every time.
    private void ReportOften(string text)
    {
        long now = Environment.TickCount64;
        if (now - reportedAt < 2000)
        {
            unreported++;
            return;
        }
        Report?.Invoke(unreported == 0 ? text : $"{text}, {unreported} more since the last line");
        reportedAt = now;
        unreported = 0;
    }

    private bool OcclusionChanged()
    {
        foreach (var (window, frame, _) in occluders)
        {
            if (!Native.TryGetVisibleFrame(window, out Rectangle current) || current != frame)
                return true;
        }
        return false;
    }

    private bool UpdateFilters()
    {
        var previous = occluders.Select(entry => entry.Window).ToHashSet();
        occluders.Clear();
        var visited = new HashSet<nint>();
        for (nint window = Native.GetWindow(desktop, Native.GwPrevious); window != 0 && visited.Add(window);
             window = Native.GetWindow(window, Native.GwPrevious))
        {
            if (handles.Contains(window) || !Native.TryGetVisibleFrame(window, out Rectangle frame) ||
                !frame.IntersectsWith(bandBounds))
                continue;
            int style = Native.GetWindowLong(window, -20);
            bool opaque = (style & (Native.WsExLayered | Native.WsExTransparent)) == 0 &&
                !ShellCoverage.IsShellFrame(window);
            occluders.Add((window, frame, opaque));
        }

        bool sourceChanged = !previous.SetEquals(occluders.Select(entry => entry.Window));
        nint[] excluded = [desktop, .. handles.Order(), .. occluders.Select(entry => entry.Window).Order()];
        bool fullyOccluded = occluders.Any(entry => entry.Opaque && entry.Frame.Contains(bandBounds));
        foreach (IconCover cover in bands.OfType<BandWindow>().Select(band => band.Window))
        {
            cover.FullyOccluded = fullyOccluded;
            if (!SetFilter(cover, excluded))
            {
                // A popup can close between the z-order scan and this call.
                nint[] current = excluded.Where(Native.IsWindow).ToArray();
                if (current.Length == excluded.Length || !SetFilter(cover, current))
                    return false;
                excluded = current;
            }
        }

        // Ordinary focus and shell popups change exclusions, not the wallpaper
        // source. Keep visible bands while submitting a fresh filtered frame.
        if (sourceChanged && !fullyOccluded)
        {
            foreach (BandWindow band in bands.OfType<BandWindow>())
            {
                if (band.Region.Count != 0)
                    band.LastRepaint = 0;
            }
        }
        return true;
    }

    private bool SetFilter(IconCover cover, nint[] excluded) =>
        ApplyFilter is { } filter ? filter(cover, excluded) : cover.SetMagnifierFilter(excluded);

    internal static bool WindowCovers(Rectangle scope, nint window, nint desktop, nint wallpaper)
    {
        if (window == 0 || window == desktop || window == wallpaper ||
            !Native.TryGetVisibleFrame(window, out Rectangle visible) || !visible.Contains(scope) ||
            ShellCoverage.IsShellFrame(window))
            return false;
        int style = Native.GetWindowLong(window, -20);
        if ((style & Native.WsExTransparent) != 0)
            return false;
        // A full-screen layered window can be fading out or transparent.
        return (style & Native.WsExLayered) == 0 ||
            !Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags) ||
            ((flags & 3) == 2 && alpha == 255);
    }

    internal static bool OtherWindowCovers(Rectangle scope, nint foreground, nint desktop, nint wallpaper)
    {
        var visited = new HashSet<nint>();
        for (nint window = Native.GetTopWindow(0); window != 0 && window != desktop && visited.Add(window);
             window = Native.GetWindow(window, Native.GwNext))
        {
            if (window != foreground && WindowCovers(scope, window, desktop, wallpaper))
                return true;
        }
        return false;
    }

    private bool IsOverDesktop(Point point)
    {
        const uint gaRoot = 2;
        nint root = Native.GetAncestor(Native.WindowFromPoint(point), gaRoot);
        if (root != desktop && root != live?.Source && !handles.Contains(root))
            return false;

        nint foreground = foregroundWindow();
        return foreground == desktop || foreground == live?.Source || !ShellCoverage.ForegroundOccludesPoint(foreground, point, desktop);
    }

    private static bool IsTopmost(nint handle) => (Native.GetWindowLong(handle, -20) & Native.WsExTopmost) != 0;

    private bool DirectlyAboveDesktop(bool desktopOnTop, out nint anchor)
    {
        // Win+D can leave Explorer ahead of new non-topmost windows even
        // after HWND_TOP succeeds. A real predecessor in Explorer's z-order
        // group works here, even when that predecessor is an invisible IME.
        int count = 0;
        nint highestCover = 0;
        anchor = 0;
        var visited = new HashSet<nint>();
        for (nint window = Native.GetWindow(desktop, Native.GwPrevious); window != 0 && visited.Add(window);
             window = Native.GetWindow(window, Native.GwPrevious))
        {
            if (handles.Contains(window))
            {
                highestCover = window;
                if (Native.IsWindowVisible(window) && !Native.IsIconic(window) && IsTopmost(window) == desktopOnTop)
                    count++;
                continue;
            }
            if (anchor == 0 && IsTopmost(window) == desktopOnTop &&
                !handles.Contains(Native.GetWindow(window, Native.GwOwner)))
                anchor = window;
            if (Native.IsWindowVisible(window))
            {
                break;
            }
        }
        return count == handles.Count && (artworkSurface is null || highestCover == artworkSurface.Window.Handle);
    }

    // Takes the windows that mask icons now out of the effect, without closing them.
    private List<IconCover> Retire()
    {
        List<IconCover> masks = [.. retired, .. covers.Values];
        retired.Clear();
        covers.Clear();
        for (int index = 1; index < bands.Length; index++)
        {
            if (bands[index] is not { Region.Count: > 0 } band)
                continue;
            masks.Add(band.Window);
            bands[index] = null;
        }
        return masks;
    }

    private void Hold(List<IconCover> masks)
    {
        retired.AddRange(masks);
        retiredUntil = Environment.TickCount64 + 500;
        if (retired.Count == 0)
            CloseMagnifier();
    }

    private void DropRetired()
    {
        foreach (IconCover cover in retired)
            cover.Dispose();
        retired.Clear();
        placementChecked = false;
        if (live is null)
            CloseMagnifier();
    }

    private void CloseMagnifier()
    {
        copies = false;
        magnifier?.Dispose();
        magnifier = null;
    }

    private void ClearBands()
    {
        foreach (BandWindow band in bands.OfType<BandWindow>())
            band.Window.Dispose();
        Array.Clear(bands);
        bandBounds = Rectangle.Empty;
        ResetPlacement();
    }

    private void ResetPlacement()
    {
        placementChecked = false;
        filterRefreshAt = 0;
        filterRetryAt = 0;
        repaintAt = 0;
        lastAnchor = 0;
        partialDemand = 0;
        blending = false;
        nextWarmup = 0;
        forcedWarmup = 0;
    }

    public void Dispose()
    {
        Reset();
        DropRetired();
        CloseMagnifier();
        failingSince = 0;
    }

    private void Reset()
    {
        RemoveArtwork();
        foreach (IconCover cover in covers.Values)
            cover.Dispose();
        covers.Clear();
        ClearBands();
        layout.Clear();
        selected.Clear();
        native.Clear();
        strip = focusItem = focusWhole = Rectangle.Empty;
        idle.Reset();
        selectionIdle.Reset();
        tail.Clear();
        smoothed.Clear();
        lastFadeFrame = 0;
        displayedTailBands.Clear();
        handles.Clear();
        stack.Clear();
        occluders.Clear();
        layoutChanged = true;
        desktop = 0;
        live = null;
        picture = null;
    }
}
