using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

// Clicking off the taskbar makes Explorer reorder its windows while the app
// arranges its covers and reads the icons. None of that may bare the icons.
internal static partial class Integration
{
    private const uint KeepPlace = Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate;

    // A stand-in for Explorer with its own thread: a real icon list in the real
    // window classes, a wallpaper below it, an app and a topmost bar above it.
    private sealed class ShellSim : IDisposable
    {
        private readonly Thread thread;
        private readonly ManualResetEventSlim ready = new();
        private readonly Rectangle area;
        private Control? invoker;
        private nint front;
        internal nint Desktop, List, Wallpaper, OtherWallpaper, App, Bar;

        internal ShellSim(Rectangle area)
        {
            this.area = area;
            thread = new Thread(Run) { IsBackground = true, Name = "Shell stand-in" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Check(ready.Wait(10000) && List != 0, "The sample desktop did not start.");
        }

        private void Run()
        {
            nint procedure = NativeLibrary.GetExport(NativeLibrary.Load("user32.dll"), "DefWindowProcW");
            foreach (string name in new[] { "Progman", "WorkerW", "SHELLDLL_DefView", "SampleApp" })
                RegisterClassW(new SimClass { Procedure = procedure, Name = name });
            NativeLibrary.Load("comctl32.dll");
            const uint popup = 0x90000000, child = 0x50000000;
            const int quiet = Native.WsExNoActivate | Native.WsExToolWindow;
            // Windows pins the shell window itself to the bottom. With a live wallpaper the
            // icons are in a WorkerW instead, which can come forward.
            nint program = CreateWindowExW(quiet, "Progman", "", popup, area.X, area.Y, area.Width, area.Height, 0, 0, 0, 0);
            SetShellWindow(program);
            Wallpaper = CreateWindowExW(quiet, "WorkerW", "", popup, area.X, area.Y, area.Width, area.Height, 0, 0, 0, 0);
            OtherWallpaper = CreateWindowExW(quiet, "WorkerW", "", popup, area.X, area.Y, area.Width, area.Height, 0, 0, 0, 0);
            Desktop = CreateWindowExW(Native.WsExToolWindow, "WorkerW", "", popup, area.X, area.Y, area.Width, area.Height, 0, 0, 0, 0);
            nint view = CreateWindowExW(0, "SHELLDLL_DefView", "", child, 0, 0, area.Width, area.Height, Desktop, 0, 0, 0);
            nint list = CreateWindowExW(0, "SysListView32", "", child | 0x2A40, 0, 0, area.Width, area.Height, view, 0, 0, 0);
            App = CreateWindowExW(quiet, "SampleApp", "", popup, area.X + 900, area.Y + 300, 500, 300, 0, 0, 0, 0);
            Bar = CreateWindowExW(quiet | Native.WsExTopmost, "SampleApp", "", popup, area.X, area.Bottom - 40, area.Width, 40, 0, 0, 0, 0);
            front = CreateWindowExW(quiet, "SampleApp", "", 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
            Order(front, 0);
            PSend(list, 0x1035, 0, (101 << 16) | 75);
            for (int i = 0; i < 12; i++)
            {
                nint label = Marshal.StringToHGlobalUni($"Item {i}");
                var item = new PItem { mask = 1, i = i, t = label };
                PSend(list, 0x104D, 0, ref item);
                Marshal.FreeHGlobal(label);
            }
            invoker = new Control();
            _ = invoker.Handle;
            List = list;
            ready.Set();
            Application.Run();
            foreach (nint window in new[] { Desktop, Wallpaper, OtherWallpaper, App, Bar, front, program })
                DestroyWindow(window);
        }

        internal void Do(Action action) => invoker!.Invoke(action);
        internal void Start(Action action) => invoker!.BeginInvoke(action);

        internal void Order(nint window, nint after) => Native.SetWindowPos(window, after, 0, 0, 0, 0, KeepPlace);

        // HWND_TOP stops short of some windows. The hidden front window marks the real top.
        internal void Raise(nint window) => Order(window, front);

        internal void Lower()
        {
            foreach (nint window in new[] { Desktop, OtherWallpaper, Wallpaper })
                Order(window, 1);
        }

        // The desktop comes forward, the bar loses its activation, the desktop goes back.
        internal void Click()
        {
            Raise(Desktop);
            Order(Bar, -1);
            Lower();
        }

        public void Dispose()
        {
            Do(Application.ExitThread);
            thread.Join(3000);
        }
    }

    // The icons whose wallpaper mask is up, opaque and in front of the desktop.
    private static int CountMasked(nint desktop, Rectangle[] items)
    {
        var masks = new List<Tile>();
        foreach (nint window in WindowStack.Snapshot())
        {
            if (window == desktop)
                break;
            if (Native.WindowProcess(window) == (uint)Environment.ProcessId && Native.IsWindowVisible(window) &&
                Native.GetLayeredWindowAttributes(window, out _, out byte alpha, out _) && alpha == 255 &&
                Native.TryGetWindowBounds(window, out Rectangle bounds))
                masks.Add(new Tile(window, bounds, alpha));
        }
        return items.Count(item => masks.Any(mask => ContainsRegion(mask, TileCenter(item))));
    }

    private static void RunDesktopReturn(StringBuilder report, string path)
    {
        Check(Native.GetShellWindow() == 0, "This needs a private desktop.");
        Rectangle area = Screen.PrimaryScreen!.Bounds;
        using var shell = new ShellSim(area);
        Rectangle[] icons = DesktopItems.ReadBounds(shell.List);
        Check(icons.Length == 12, "Unexpected sample icon layout.");
        var layer = new WallpaperEngineLayer(shell.Wallpaper, shell.Wallpaper, Native.WindowProcess(shell.Wallpaper), area);
        var failures = new List<string>();
        void Expect(bool condition, string text)
        {
            report.AppendLine($"{(condition ? "PASS" : "MISSED")}: {text}");
            if (!condition)
                failures.Add(text);
        }

        int lost = 0, reads = 20000;
        using (var stop = new CancellationTokenSource())
        {
            // Popups and thumbnails come and go in front of the desktop.
            var churn = new Thread(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    nint popup = CreateWindowExW(Native.WsExNoActivate, "SampleApp", "", 0x90000000, area.X, area.Y, 10, 10, 0, 0, 0, 0);
                    Thread.Yield();
                    DestroyWindow(popup);
                }
            });
            churn.Start();
            for (int i = 0; i < reads; i++)
                if (DesktopItems.FindExplorerList().List == 0)
                    lost++;
            stop.Cancel();
            churn.Join();
        }
        Expect(lost == 0, $"the icon list was missed by {lost} of {reads} searches while the window order changed.");

        foreach (string kind in new[] { "live", "copied", "static" })
        {
            bool live = kind != "static";
            using var effect = new FadeEffect(() => shell.Desktop) { PreferCopies = kind == "copied" };
            var items = new DesktopItems(shell.Desktop, shell.List, area, live ? Color.Empty : Color.SteelBlue, icons, Live: live ? layer : null);
            Check(effect.Update(items, area, 1), "The sample covers were not created.");
            bool Frame()
            {
                bool applied = effect.Apply(area, null, out _, new FadeRadius(5));
                Application.DoEvents();
                return applied;
            }
            void Settle()
            {
                for (int i = 0; i < 40; i++)
                {
                    Frame();
                    Thread.Sleep(8);
                }
                Check(CountMasked(shell.Desktop, icons) == icons.Length, $"The sample {kind} covers were not placed. {effect.Failure}");
            }
            Settle();

            // Exactly between the placement and its check.
            int raises = 0;
            using (new PlacementHook(shell.Desktop, 1, () => { raises++; shell.Raise(shell.Desktop); }))
            {
                shell.Raise(shell.Desktop);
                bool applied = Frame();
                Expect(raises == 1 && applied && CountMasked(shell.Desktop, icons) == icons.Length,
                    $"{kind}: the desktop came forward {raises} time while the covers were placed: frame accepted {applied}, {CountMasked(shell.Desktop, icons)}/{icons.Length} masked.");
            }
            Settle();

            // Fails for longer, then recovers with the same covers.
            nint[] before = OwnCovers(shell.Desktop);
            bool kept = true;
            using (new PlacementHook(shell.Desktop, int.MaxValue, () => shell.Raise(shell.Desktop)))
            {
                shell.Raise(shell.Desktop);
                var time = Stopwatch.StartNew();
                while (time.ElapsedMilliseconds < 400)
                {
                    kept &= Frame();
                    Thread.Sleep(8);
                }
            }
            kept &= Frame();
            Expect(kept && CountMasked(shell.Desktop, icons) == icons.Length && before.All(Native.IsWindow),
                $"{kind}: covers that could not be placed for 400 ms were kept: {kept}, {CountMasked(shell.Desktop, icons)}/{icons.Length} masked afterwards.");

            // Nothing is tried behind a full-screen app, so that time does not count as failing.
            bool OneBad()
            {
                shell.Do(shell.Lower);
                using var hook = new PlacementHook(shell.Desktop, int.MaxValue, () => shell.Raise(shell.Desktop));
                shell.Raise(shell.Desktop);
                return Frame();
            }
            Settle();
            bool early = OneBad();
            effect.MaskAll();
            Thread.Sleep(1200);
            Expect(early && OneBad(), $"{kind}: one failure before and one after an app covered the desktop kept the covers.");

            // But not for ever.
            long GiveUp(Action<nint> action, Action<long>? sample = null)
            {
                Settle();
                nint cover = OwnCovers(shell.Desktop)[0];
                using var hook = new PlacementHook(shell.Desktop, int.MaxValue, () => action(cover));
                action(cover);
                var time = Stopwatch.StartNew();
                while (time.ElapsedMilliseconds < 3000)
                {
                    if (!Frame())
                        return time.ElapsedMilliseconds;
                    sample?.Invoke(time.ElapsedMilliseconds);
                    Thread.Sleep(8);
                }
                return -1;
            }
            long gaveUp = GiveUp(_ => shell.Raise(shell.Desktop));
            Expect(gaveUp is > 900 and < 1500, $"{kind}: a lasting failure was reported after {gaveUp} ms ({effect.Failure}).");

            // An app that always ends up behind the covers must not stay there.
            long lastOver = 0;
            gaveUp = GiveUp(cover =>
            {
                if (IsAbove(cover, shell.Desktop))
                    shell.Order(shell.App, OwnCovers(shell.Desktop)[^1]);
            }, at =>
            {
                if (IsAbove(shell.App, shell.Desktop) && OwnCovers(shell.Desktop).Any(cover => IsAbove(cover, shell.App)))
                    lastOver = at;
            });
            Expect(gaveUp is > 900 and < 1500 && lastOver < 300, $"{kind}: covers stayed in front of an app for {lastOver} ms while the placement failed for {gaveUp} ms.");
            shell.Raise(shell.App);

            // The taskbar can change the work area, and a live wallpaper can start or stop.
            Settle();
            int least = icons.Length;
            void Change(DesktopItems next, Rectangle scope)
            {
                Check(effect.Update(next, scope, 1), "The changed layout was refused.");
                for (int i = 0; i < 40; i++)
                {
                    Check(effect.Apply(scope, null, out _, new FadeRadius(5)), "A changed layout failed.");
                    least = Math.Min(least, CountMasked(shell.Desktop, icons));
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
            }
            Rectangle work = area with { Height = area.Height - 40 };
            Change(items, work);
            Expect(least == icons.Length, $"{kind}: at least {least}/{icons.Length} masked through a new work area.");
            least = icons.Length;
            var other = live ? items with { Live = null, Background = Color.SteelBlue } : items with { Live = layer, Background = Color.Empty };
            Change(other, work);
            Change(items, work);
            int left = OwnCovers(shell.Desktop).Length;
            Expect(least == icons.Length && left <= (live ? FadeBands.Opaque : icons.Length),
                $"{kind}: at least {least}/{icons.Length} masked while the wallpaper changed its kind and back, {left} covers left.");
        }

#if NATIVE_TASKBAR_FADE
        CheckContextReturn(report, path, shell, layer, icons, Expect);
#endif
        foreach (string failure in failures)
            report.AppendLine($"FAIL: {failure}");
        Check(failures.Count == 0, $"{failures.Count} ways to bare the icons.");
    }

#if NATIVE_TASKBAR_FADE
    // The whole tray context against the same desktop, with the real icon reads.
    private static void CheckContextReturn(StringBuilder report, string path, ShellSim shell, WallpaperEngineLayer first,
        Rectangle[] icons, Action<bool, string> expect)
    {
        string settings = Path.ChangeExtension(path, ".settings.json");
        Rectangle area = Screen.PrimaryScreen!.Bounds;
        Check(FadeSettings.Save(settings, new FadePreferences(FadeSettings.MinimumMultiplier, CacheIconArtwork: true, SmoothingMilliseconds: 200), area.Size),
            "Could not save the sample settings.");
        WallpaperEngineLayer? layer = first;
        DesktopItems Real(Rectangle monitor, bool names, DesktopItems? previous)
        {
            DesktopItems read = DesktopItems.ReadPrimary(monitor, names, previous);
            if (read.WallpaperBlocked) // the picture file of this user's own wallpaper can be missing
                read = new(shell.Desktop, shell.List, monitor, Color.SteelBlue, icons);
            return read.Unavailable is not null || layer is null ? read : read with { Live = layer, Background = Color.Empty, Picture = null };
        }
        Func<Rectangle, bool, DesktopItems?, DesktopItems>? fault = null;
        int faults = 0, reads = 0;
        DesktopItems Read(Rectangle monitor, bool names, DesktopItems? previous)
        {
            if (Volatile.Read(ref faults) > 0)
            {
                Interlocked.Decrement(ref faults);
                return fault!(monitor, names, previous);
            }
            DesktopItems result = Real(monitor, names, previous);
            Interlocked.Increment(ref reads);
            return result;
        }

        Native.SetWindowPos(shell.App, 0, area.X, area.Y, area.Width, area.Height, 0x10);
        Native.ShowWindow(shell.App, 8);
        shell.Raise(shell.App);
        using var context = new HiderContext(settings, registerHotkey: false, readDesktop: Read, taskbarController:
            new TaskbarFadeController(new FixtureTaskbar(settings + ".bar"), settings + ".lease", "--taskbar-guard-fixture",
                _ => new TaskbarInput(null, false, false)));
        (double Longest, double Total, int Least) Watch(int milliseconds, Action? during = null)
        {
            var time = Stopwatch.StartNew();
            double longest = 0, total = 0, good = 0, last = 0;
            int least = icons.Length;
            while (time.ElapsedMilliseconds < milliseconds)
            {
                during?.Invoke();
                Application.DoEvents();
                int masked = CountMasked(shell.Desktop, icons);
                double now = time.Elapsed.TotalMilliseconds;
                least = Math.Min(least, masked);
                if (masked == icons.Length)
                    good = now;
                else
                {
                    longest = Math.Max(longest, now - good);
                    total += now - last;
                }
                last = now;
                Thread.Sleep(3);
            }
            return (longest, total, least);
        }
        void Settle()
        {
            Check(PumpUntil(() => CountMasked(shell.Desktop, icons) == icons.Length), "The tray context did not mask the sample icons.");
            Watch(400);
        }
        void Reread() => NotifyWinEvent(0x800B, shell.List, -4, 2);
        void Case(string name, int milliseconds, Action start, Action? during = null, int limit = 40)
        {
            Settle();
            start();
            var (longest, total, least) = Watch(milliseconds, during);
            Interlocked.Exchange(ref faults, 0);
            // A frame can sample the instant between the desktop's move and the next tick.
            expect(longest < limit, $"{name}: at least {least}/{icons.Length} icons masked, longest exposure {longest:0} ms, total {total:0} ms.");
        }
        void Fail(int count, Func<Rectangle, bool, DesktopItems?, DesktopItems> how)
        {
            fault = how;
            Interlocked.Exchange(ref faults, count);
            Reread();
        }
        static DesktopItems Missing(Rectangle monitor, string reason) => new(0, 0, monitor, Color.Empty, [], reason);

        // Started behind a full-size app, there is nothing to do until the desktop is back.
        Watch(1000);
        int before = Volatile.Read(ref reads);
        Watch(2000);
        int idleReads = Volatile.Read(ref reads) - before;
        expect(OwnCovers(shell.Desktop).Length == 0 && before > 0 && idleReads <= 2,
            $"context: started behind an app, the icons were read {idleReads} times in 2 s.");
        Native.ShowWindow(shell.App, 0);
        Native.SetWindowPos(shell.App, 0, area.X + 900, area.Y + 300, 500, 300, 0x14);

        PlacementHook? hook = null;
        Case("context: desktop raised during one placement", 1500, () =>
        {
            hook = new PlacementHook(shell.Desktop, 1, () => shell.Raise(shell.Desktop));
            shell.Raise(shell.Desktop);
        });
        hook!.Dispose();
        // An app covers the desktop for a while, then goes away again.
        foreach (var (covered, raised) in new[] { (300, false), (2000, false), (2000, true) })
        {
            Settle();
            int during = 0;
            Case($"context: an app covered the desktop for {covered} ms{(raised ? ", then Win+D" : "")}", covered + 1500, () =>
            {
                Native.SetWindowPos(shell.App, 0, area.X, area.Y, area.Width, area.Height, 0x10);
                Native.ShowWindow(shell.App, 8);
                shell.Raise(shell.App);
                Watch(covered);
                during = OwnCovers(shell.Desktop).Length;
                if (raised)
                    shell.Raise(shell.Desktop); // in front of the app and the masks
                else
                    Native.ShowWindow(shell.App, 0);
            }, limit: raised ? 220 : 40); // Here nothing gets the focus as in a real Win+D, so the app only notices at its next look.
            Native.ShowWindow(shell.App, 0);
            Native.SetWindowPos(shell.App, 0, area.X + 900, area.Y + 300, 500, 300, 0x14);
            int after = OwnCovers(shell.Desktop).Length;
            expect((covered < 1000 || during == 1) && after >= 2, $"context: {during} window left while covered for {covered} ms, {after} afterwards.");
        }
        var random = new Random(7);
        long next = 0;
        Case("context: 150 clicks from the bar to the desktop", 6000, () => { }, () =>
        {
            if (Environment.TickCount64 < next)
                return;
            next = Environment.TickCount64 + 40;
            int delay = random.Next(12);
            shell.Start(() => { Thread.Sleep(delay); shell.Click(); });
        });
        Case("context: one read without the icon list", 1500, () => Fail(1, (monitor, _, _) => Missing(monitor, "Waiting for visible Explorer desktop icons")));
        Case("context: three reads without details", 1500, () => Fail(3, (monitor, _, _) => Missing(monitor, DesktopItems.DetailsUnavailable)));
        Case("context: one faulted read", 1500, () => Fail(1, (_, _, _) => throw new InvalidOperationException()));
        Case("context: one read that missed the live wallpaper", 2500, () => Fail(1, DesktopItems.ReadPrimary));
        Case("context: live wallpaper hidden for 200 ms", 1500, () =>
        {
            Native.ShowWindow(shell.Wallpaper, 0);
            Watch(200);
            Native.ShowWindow(shell.Wallpaper, 8);
        });
        Case("context: another live wallpaper window", 1500, () =>
        {
            layer = first with { Source = shell.OtherWallpaper, Renderer = shell.OtherWallpaper };
            Reread();
        });

        // As on an idle PC: the renderer closes, and the window that hosted it stays.
        Case("context: the live renderer closed under its host for 4 s", 4000, () =>
        {
            layer = first with { Source = shell.OtherWallpaper };
            int seen = Volatile.Read(ref reads);
            Reread();
            Check(PumpUntil(() => Volatile.Read(ref reads) > seen), "The icons were not read again.");
            Watch(300);
            Native.ShowWindow(shell.Wallpaper, 0);
            layer = null;
            Reread();
        });
        expect(OwnCovers(shell.Desktop).All(cover => Native.TryGetWindowBounds(cover, out Rectangle bounds) && bounds.Width == area.Width - 1),
            "context: the covers still copied the screen without the renderer.");

        // Windows can report the wallpaper's picture and no picture in turn.
        bool alternate = false;
        Case("context: live wallpaper stopped, and every second read without a wallpaper", 5000, () =>
        {
            Native.ShowWindow(shell.OtherWallpaper, 0);
            Native.ShowWindow(shell.Wallpaper, 0);
            layer = null;
            Fail(int.MaxValue, (monitor, names, previous) => (alternate = !alternate) ? Missing(monitor, "Windows wallpaper is temporarily unavailable") :
                Real(monitor, names, previous) is { Unavailable: null } read ? read with { Picture = null, Background = Color.SteelBlue } : new DesktopItems(shell.Desktop,
                    shell.List, monitor, Color.SteelBlue, icons));
        });
        fault = null;
        Case("context: live wallpaper started again", 1500, () =>
        {
            Native.ShowWindow(shell.Wallpaper, 8);
            layer = first;
            Reread();
        });

        // A lasting failure must still end the masks.
        Settle();
        Fail(int.MaxValue, (monitor, _, _) => Missing(monitor, "Waiting for visible Explorer desktop icons"));
        var lasting = Stopwatch.StartNew();
        while (lasting.ElapsedMilliseconds < 4000 && CountMasked(shell.Desktop, icons) != 0)
            Watch(20);
        expect(lasting.ElapsedMilliseconds is > 900 and < 2500, $"context: masks dropped {lasting.ElapsedMilliseconds} ms after the icon list went away.");
        Interlocked.Exchange(ref faults, 0);
        Settle();
        string[] log = TaskbarLog.Recent().Split(Environment.NewLine).Where(line => line.Contains(" icons: ")).ToArray();
        expect(log.Any(line => line.Contains("covers kept despite")) && log.Any(line => line.Contains("covers dropped")) &&
            log.Any(line => line.Contains("new covers")) && !log.Any(line => line.Contains("Item ")),
            $"context: the log has {log.Length} lines on the covers, and no icon names.");
        foreach (string line in log)
            report.AppendLine("  " + line[(line.IndexOf(' ') + 1)..]);
        File.Delete(settings);
    }
#endif

    private static nint[] OwnCovers(nint desktop) => WindowStack.Snapshot().TakeWhile(window => window != desktop)
        .Where(window => Native.WindowProcess(window) == (uint)Environment.ProcessId && Native.IsWindowVisible(window) &&
            Native.GetWindowThreadProcessId(window, out _) == GetCurrentThreadId() && (Native.GetWindowLong(window, -20) & Native.WsExLayered) != 0).ToArray();

    // Runs an action as soon as the last of the covers got its new place. That is
    // the one now in front.
    private sealed class PlacementHook : NativeWindow, IDisposable
    {
        private readonly Action action;
        private int left;

        internal PlacementHook(nint desktop, int times, Action action)
        {
            this.action = action;
            left = times;
            AssignHandle(OwnCovers(desktop)[0]);
        }

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg != 0x47 || left == 0) // WM_WINDOWPOSCHANGED
                return;
            left--;
            action();
        }

        public void Dispose() => ReleaseHandle();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SimClass
    {
        internal uint Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? Menu;
        internal string Name;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(in SimClass info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(int ex, string name, string title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool SetShellWindow(nint window);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
