#if NATIVE_TASKBAR_FADE
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using DesktopIconHider;

// The strip must show what the bar paints while the pointer is on it (--taskbar-hover).
internal static partial class Integration
{
    static partial class TaskbarSim
    {
        // A bar on its own thread that paints like Explorer: one finished picture at a time.
        private sealed class HoverBar : NativeWindow
        {
            internal const int Button = 48;
            private readonly int[] pixels;
            private readonly Size size;
            internal volatile int Lit = -1, Level;
            internal volatile bool Shifted;

            internal HoverBar(Rectangle area)
            {
                size = area.Size;
                pixels = new int[size.Width * size.Height];
                CreateHandle(new CreateParams { Caption = "hover bar", Style = unchecked((int)0x90000000), ExStyle = 0x88,
                    X = area.X, Y = area.Y, Width = area.Width, Height = area.Height });
            }

            // Like the real bar, mostly clear with a premultiplied highlight and opaque pictures.
            internal int Paint(int x, int y)
            {
                int picture = (Shifted ? x + 24 : x) % Button;
                if (picture is >= 12 and < 36 && y is >= 8 and < 32)
                    return unchecked((int)0xff000000) | (x * 7 % 256) << 16 | (y * 6) << 8 | x * 3 % 256;
                return Shifted ? 0x40404040 : x / Button == Lit ? Level * 0x01010101 : 0;
            }

            internal void Draw(nint dc)
            {
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = Paint(i % size.Width, i / size.Width);
                var info = ArtworkBitmap.BitmapInfo.For(size);
                SetDIBitsToDevice(dc, 0, 0, size.Width, size.Height, 0, 0, 0, size.Height, pixels, in info, 0);
            }

            internal void Show(int button, int level)
            {
                (Lit, Level) = (button, level);
                Repaint();
            }

            internal void Repaint()
            {
                nint dc = GetDC(Handle);
                Draw(dc);
                ReleaseDC(Handle, dc);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0xF)
                {
                    nint dc = Native.BeginPaint(m.HWnd, out var paint);
                    Draw(dc);
                    Native.EndPaint(m.HWnd, in paint);
                }
                else if (m.Msg is 0x317 or 0x318)
                    Draw(m.WParam);
                else
                    base.WndProc(ref m);
            }
        }

        private static T Field<T>(object owner, string name) =>
            (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;

        // What was last handed to Windows, not what the cache believes.
        private static int Submitted(TaskbarArtworkCache art, int x, int y, int width) =>
            Field<ArtworkSurface?>(art, "surface") is { } surface
                ? Marshal.ReadInt32(Field<nint>(surface, "pixels"), (y * width + x) * 4) : 0;

        internal static void Hover()
        {
            // The app waits for messages. This loop sleeps, by default for whole ticks of 15.6 ms.
            timeBeginPeriod(1);
            try { FollowHighlight(); }
            finally { timeEndPeriod(1); }
        }

        private static void FollowHighlight()
        {
            var dock = new Rectangle(0, 560, 960, 40);
            HoverBar? bar = null;
            nint handle = 0;
            bool quit = false;
            var work = new System.Collections.Concurrent.ConcurrentQueue<Action>();
            var desk = new Win("desk", new(0, 0, 960, 600), 0);
            var thread = new Thread(() =>
            {
                bar = new HoverBar(dock with { Y = 598 }); // hidden, as when the app starts
                handle = bar.Handle;
                while (!quit)
                {
                    Application.DoEvents();
                    while (work.TryDequeue(out var action))
                        action();
                    Thread.Sleep(1);
                }
                bar.DestroyHandle();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            while (handle == 0)
                Thread.Sleep(1);

            var shell = new Live(handle, desk.Handle, Snap(handle, dock));
            string journal = Path.Combine(Dir, "hover.json");
            File.Delete(journal);
            var idle = new TaskbarInput(null, false, false);
            TaskbarInput On(int button) => new(new Point(button * HoverBar.Button + 24, 580), false, false);
            var input = idle;
            using var controller = new TaskbarFadeController(shell, journal, "--taskbar-sim-guard", _ => input);
            // Fully lit well beyond one button.
            controller.Configure(new(6, FullyVisibleReach: 0.12, CacheIconArtwork: true, LocalTaskbarFade: true, IdleFadeMilliseconds: 0));
            controller.Toggle(true);
            Pump(1500);
            L($"leased: {controller.Status}, artwork {controller.HasCachedArtwork}");
            int Seen(int button) => Submitted(shell.Art!, button * HoverBar.Button + 4, 4, dock.Width) & 255;
            long Wait(Func<bool> ready, int limit)
            {
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < limit)
                {
                    if (ready())
                        return clock.ElapsedMilliseconds;
                    Pump(1);
                }
                return -1;
            }
            void Result(bool ok, string text) => L($"{(ok ? "PASS" : "FAIL")} {text}");

            // On the first visit the pointer may not rest at all.
            long first = -1;
            for (int i = 0; i < 80 && first < 0; i++)
            {
                input = new(new Point(4 * HoverBar.Button + 8 + i % 30, 580), false, false);
                Pump(16);
                if (i == 10)
                    work.Enqueue(() => bar!.Show(4, 61));
                if (Seen(4) == 61)
                    first = (i - 10) * 16;
            }
            Result(first >= 0, $"first visit, pointer always moving: highlight shown after {first} ms");
            work.Enqueue(() => bar!.Show(-1, 0));

            input = On(3);
            Pump(400);
            shell.ReadAlpha(default, out byte alpha);
            Result(alpha == 1 && Seen(3) == 0, $"the strip is up and nothing is highlighted: alpha {alpha}, level {Seen(3)}");

            // The highlight moves from button to button with the pointer.
            var delays = new List<long>();
            worst = 0;
            for (int i = 0; i < 40; i++)
            {
                int button = 1 + i * 7 % 18, level = 20 + i;
                input = On(button);
                Pump(60);
                work.Enqueue(() => bar!.Show(button, level));
                delays.Add(Wait(() => Seen(button) == level, 300));
            }
            int missed = delays.Count(d => d < 0);
            long[] sorted = [.. delays.Where(d => d >= 0).Order()];
            Result(missed == 0 && sorted[^3] <= 50, $"40 highlights: {missed} not shown within 300 ms" +
                (sorted.Length == 0 ? "" : $", median {sorted[sorted.Length / 2]} ms, 95% {sorted[^3]} ms, worst {sorted[^1]} ms") + $"; longest UI tick {worst:F0} ms");

            // Explorer fades a highlight in and out.
            input = On(5);
            Pump(400);
            foreach (bool leaves in new[] { false, true })
            {
                var levels = new List<int>();
                if (leaves)
                    input = new(new Point(5 * HoverBar.Button + 24, 555), false, false);
                work.Enqueue(() =>
                {
                    for (int step = 1; step <= 10; step++)
                    {
                        bar!.Show(5, leaves ? 50 - step * 5 : step * 5);
                        Thread.Sleep(16);
                    }
                });
                int last = leaves ? 0 : 50;
                Wait(() =>
                {
                    int level = Seen(5);
                    if (levels.Count == 0 || levels[^1] != level)
                        levels.Add(level);
                    return levels.Count > 1 && level == last;
                }, 600);
                Result(levels.Count >= 6 && levels[^1] == last, $"fade {(leaves ? "out after the pointer left" : "in")}: levels shown {string.Join(' ', levels)}");
            }

            // One bad picture between two good ones is not shown.
            input = On(5);
            Pump(300);
            int blank = 0;
            for (int i = 0; i < 20; i++)
            {
                work.Enqueue(() =>
                {
                    bar!.Shifted = true;
                    bar.Repaint();
                    Thread.Sleep(4);
                    bar.Shifted = false;
                    bar.Repaint();
                });
                Wait(() => { if (Seen(5) == 0x40) blank++; return false; }, 60 + i);
            }
            Result(blank == 0, $"20 half painted bars: shown on {blank} frames");

            // A larger change that stays is shown too, as when a window opens and the buttons move.
            work.Enqueue(() => { bar!.Shifted = true; bar.Repaint(); });
            long large = Wait(() => Seen(5) == 0x40, 1000);
            work.Enqueue(() => { bar!.Shifted = false; bar.Repaint(); });
            long back = Wait(() => Seen(5) == 0, 1000);
            Result(large is >= 0 and < 150 && back is >= 0 and < 150, $"the whole bar changes: shown after {large} ms and {back} ms");

            // Explorer stops responding right after it painted.
            Pump(200);
            worst = 0;
            work.Enqueue(() => { bar!.Show(5, 33); Thread.Sleep(700); });
            long busy = Wait(() => Seen(5) == 33, 600);
            Pump(400);
            Result(busy is >= 0 and < 150 && worst < 100, $"Explorer busy: highlight shown after {busy} ms, longest UI tick {worst:F0} ms");

            // No picture may be allocated for each frame.
            Pump(500);
            long before = GC.GetTotalAllocatedBytes();
            int large0 = GC.CollectionCount(2), painted = 0;
            var time = Stopwatch.StartNew();
            while (time.ElapsedMilliseconds < 3000)
            {
                int level = 10 + painted++ % 40;
                work.Enqueue(() => bar!.Show(5, level));
                Pump(16);
            }
            long each = (GC.GetTotalAllocatedBytes() - before) / painted;
            Result(each < dock.Width * dock.Height * 4 / 4, $"{painted} animation frames: {each / 1024.0:F1} KB allocated for each, {GC.CollectionCount(2) - large0} full collections");

            // Nothing is read while the bar is hidden.
            input = idle;
            Pump(600);
            work.Enqueue(() => bar!.Show(5, 77));
            Pump(300);
            int hidden = Field<ArtworkTile>(shell.Art!, "current").Pixels[4 * dock.Width + 5 * HoverBar.Button + 4] & 255;
            input = On(5);
            long reveal = Wait(() => Seen(5) == 77, 1000);
            Result(hidden != 77 && reveal is >= 0 and < 200, $"hidden bar was {(hidden == 77 ? "read" : "left alone")}; on return its change is shown after {reveal} ms");
            Pump(300);
            Compose(bar!, handle, dock);

            controller.Toggle(false);
            quit = true;
            thread.Join();
            desk.DestroyHandle();
        }

        // A translucent bar over a textured backdrop: the pieces must add up to what Windows would show.
        private static void Compose(HoverBar bar, nint handle, Rectangle dock)
        {
            int Backdrop(int x, int y) => 0x010101 * (27 + (x * 31 + y * 17) % 4);
            int[] Expected()
            {
                var whole = new int[dock.Width * dock.Height];
                for (int i = 0; i < whole.Length; i++)
                    whole[i] = ArtworkBitmap.Over(bar.Paint(i % dock.Width, i / dock.Width),
                        unchecked((int)0xff000000) | Backdrop(i % dock.Width, i / dock.Width));
                return whole;
            }
            using var paint = TaskbarPaint.TryCreate(handle, dock)!;
            bar.Show(2, 0x30);
            int[]? own = paint.Copy();
            if (own is null)
            {
                L("FAIL the bar's own paint could not be read");
                return;
            }
            paint.Adopt(Expected(), own);
            bool ready = paint.Ready;
            bar.Show(9, 0x22);
            bool sampled = paint.Sample(out int left, out int right);
            int[] wanted = Expected();
            int error = 0;
            for (int i = 0; i < wanted.Length; i++)
                for (int shift = 0; shift < 24; shift += 8)
                    error = Math.Max(error, Math.Abs((wanted[i] >> shift & 255) - (paint.Picture[i] >> shift & 255)));
            bool known = paint.Explains(wanted, paint.Copy()), other = paint.Explains([.. wanted.Select(p => p ^ 0x040404)], paint.Copy());
            L($"{(known && !other ? "PASS" : "FAIL")} a moved highlight needs no new backdrop ({known}), another backdrop does ({!other})");
            L($"{(ready && sampled && (left, right) == (96, 480) && error <= 2 ? "PASS" : "FAIL")} translucent bar: columns {left}-{right}, largest error {error} of 255");
            paint.Adopt([.. wanted.Select(p => ~p | unchecked((int)0xff000000))], paint.Copy());
            L($"{(!paint.Ready ? "PASS" : "FAIL")} a picture that does not match the paint is refused");
        }

        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint milliseconds);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint milliseconds);
        [DllImport("user32.dll")] private static extern nint GetDC(nint window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
        [DllImport("gdi32.dll")] private static extern int SetDIBitsToDevice(nint dc, int x, int y, int width, int height,
            int sourceX, int sourceY, int firstLine, int lines, int[] pixels, in ArtworkBitmap.BitmapInfo info, uint usage);
    }
}
#endif
