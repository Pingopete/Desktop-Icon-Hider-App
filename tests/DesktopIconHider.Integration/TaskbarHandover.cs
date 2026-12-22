#if NATIVE_TASKBAR_FADE
using System.Diagnostics;
using System.Runtime.InteropServices;
using DesktopIconHider;

// Who lights the whole bar, and what is on the screen while Windows' bar and the artwork take turns.
internal static partial class Integration
{
    static partial class TaskbarSim
    {
        private const int Near = 300, Far = 3500;

        // The brightness a viewer sees in two columns, noted on every single change.
        private sealed class Eye
        {
            internal int LastNear, LastFar, Jump, Lowest, Brightest;

            internal void Note(Mem m)
            {
                int near = Level(m, Near), far = Level(m, Far);
                Jump = Math.Max(Jump, Math.Max(Math.Abs(near - LastNear), Math.Abs(far - LastFar)));
                Lowest = Math.Min(Lowest, near);
                Brightest = Math.Max(Brightest, far);
                (LastNear, LastFar) = (near, far);
            }

            internal void Restart(Mem m)
            {
                Note(m);
                (Jump, Lowest, Brightest) = (0, LastNear, LastFar);
            }

            private static int Level(Mem m, int x)
            {
                int strip = m.Art is { Shown: true } art && art.Columns.Length != 0 ? art.Columns[Math.Min(x, art.Columns.Length - 1)] : 0;
                return m.A <= 1 ? strip : 255 - (255 - m.A) * (255 - strip) / 255;
            }

            public override string ToString() => $"near {LastNear} (lowest {Lowest}), far {LastFar} (brightest {Brightest}), largest jump {Jump}";
        }

        // What TaskbarInputReader would see.
        private sealed class Hands(Rectangle dock)
        {
            private readonly FocusActivity focus = new();
            internal Point? Pointer;
            internal bool BarFocused, Button, Shortcut, Popup;
            internal int Keys;

            internal TaskbarInput Read()
            {
                long now = Environment.TickCount64;
                bool click = Button && Pointer is { } at && dock.Contains(at), hold = click || Popup;
                return new(Pointer, hold, false, false,
                    focus.Sample(BarFocused, hold, click, Shortcut, BarFocused ? Keys : 0, now));
            }
        }

        private static void FocusAndHandover()
        {
            var dock = new Rectangle(0, 2120, 3840, 40);
            int count = 0;

            void Run(string name, Func<Mem, Hands, bool> body)
            {
                var m = new Mem(Snap(1000, dock));
                var hands = new Hands(dock);
                string journal = Path.Combine(Dir, $"h{count++}.json");
                File.Delete(journal);
                using var c = new TaskbarFadeController(m, journal, "--taskbar-sim-guard", _ => hands.Read());
                c.Configure(new(1, CacheIconArtwork: true, LocalTaskbarFade: true, IdleFadeMilliseconds: 400, SmoothingMilliseconds: 200));
                c.Toggle(true);
                Pump(500);
                bool ok = body(m, hands);
                L($"{(ok ? "PASS" : "FAIL")} {name} | alpha {m.A}, strip {m.Art?.Shown}, {m.Seen}");
                c.Toggle(false);
            }

            void Hover(Hands hands, int milliseconds)
            {
                for (int i = 0; i * 20 < milliseconds; i++)
                {
                    hands.Pointer = new(Near + i % 2, 2130);
                    Pump(20);
                }
            }

            void Click(Hands hands)
            {
                Hover(hands, 300);
                hands.Button = true;
                Pump(80);
                hands.Button = false;
                hands.BarFocused = true;
            }

            bool Partial(Mem m) => m.A == 1 && m.Art!.Shown && m.Seen.LastNear == 255 && m.Seen.LastFar == 0;

            Run("Start closed with Esc, focus left on the bar: later hovers are partial", (m, hands) =>
            {
                hands.Popup = true;
                Pump(500);
                bool open = m.A == 255;
                hands.Popup = false;
                hands.BarFocused = true;
                Pump(40);
                Pump(500);
                m.Seen.Restart(m);
                Hover(hands, 400);
                return open && Partial(m) && m.Seen.Brightest == 0;
            });
            Run("Task View closed with Enter, focus left on the bar: partial", (m, hands) =>
            {
                hands.Keys = 2;
                Pump(60);
                hands.BarFocused = true;
                Pump(60);
                hands.Keys = 0;
                Hover(hands, 500);
                return Partial(m) && m.Seen.Brightest == 0;
            });
            Run("a click keeps the whole bar up, and after it idled out hovers are partial", (m, hands) =>
            {
                Click(hands);
                Pump(400);
                hands.Pointer = new(900, 700);
                Pump(1000);
                bool kept = m.A == 255 && !m.Art!.Shown && TaskbarLog.Recent().Contains("native: bar in use");
                Pump(1800);
                bool idled = m.A == 0;
                m.Seen.Restart(m);
                Hover(hands, 500);
                bool partial = Partial(m) && m.Seen.Brightest == 0;
                Click(hands);
                Pump(400);
                L($"   kept {kept}, idled out {idled}, partial {partial}");
                return kept && idled && partial && m.A == 255;
            });
            Run("a used bar that idled out stays partial while the pointer rests at the screen edge", (m, hands) =>
            {
                Click(hands);
                Pump(400);
                hands.Pointer = new(900, 700);
                Pump(3300);
                bool idled = m.A == 0;
                m.Seen.Restart(m);
                hands.Pointer = new(Near, 2159);
                Pump(600);
                return idled && Partial(m) && m.Seen.Brightest == 0;
            });
            Run("moving on a bar in use keeps it up", (m, hands) =>
            {
                Click(hands);
                Hover(hands, 3500);
                return m.A == 255 && !m.Art!.Shown;
            });
            Run("a click elsewhere returns to the partial fade without a jump", (m, hands) =>
            {
                Click(hands);
                Pump(500);
                bool whole = m.A == 255;
                m.Seen.Restart(m);
                hands.BarFocused = false;
                Pump(600);
                return whole && Partial(m) && m.Seen.Jump < 100 && m.Seen.Lowest == 255;
            });
            Run("Win+T and arrow keys show the whole bar until they stop", (m, hands) =>
            {
                hands.Shortcut = true;
                Pump(60);
                hands.BarFocused = true;
                Pump(60);
                hands.Shortcut = false;
                bool lit = true;
                for (int i = 0; i < 6; i++)
                {
                    Pump(i == 0 ? 300 : 440);
                    lit &= m.A == 255;
                    hands.Keys = 256;
                    Pump(60);
                    hands.Keys = 0;
                }
                Pump(2900);
                return lit && m.A == 0 && m.Seen.Jump < 100;
            });
            Run("an arrow key wakes a bar that was only left with the focus", (m, hands) =>
            {
                hands.BarFocused = true;
                Pump(300);
                bool dark = m.A == 0;
                hands.Keys = 256;
                Pump(400);
                return dark && m.A == 255;
            });
            Run("a menu opens and closes without a jump or a dark frame", (m, hands) =>
            {
                Hover(hands, 500);
                m.Seen.Restart(m);
                hands.Popup = true;
                Pump(500);
                bool whole = m.A == 255 && !m.Art!.Shown;
                hands.Popup = false;
                Pump(600);
                return whole && Partial(m) && m.Seen.Jump < 100 && m.Seen.Lowest == 255;
            });
            Run("the strip is refused for 60 ms: the last picture stays", (m, hands) =>
            {
                Hover(hands, 500);
                m.Seen.Restart(m);
                m.StripOk = false;
                Pump(60);
                m.StripOk = true;
                Pump(300);
                return Partial(m) && m.Seen.Brightest == 0 && m.Seen.Lowest == 255;
            });
            Run("the strip is refused for 60 ms as the bar appears: no whole bar", (m, hands) =>
            {
                m.StripOk = false;
                hands.Pointer = new(Near, 2130);
                Pump(60);
                m.StripOk = true;
                Pump(400);
                return Partial(m) && m.Seen.Brightest == 0;
            });
            Run("the bar is behind the desktop for a moment: no whole bar", (m, hands) =>
            {
                Hover(hands, 500);
                m.Seen.Restart(m);
                m.Front = false;
                Pump(300);
                return m.Raises > 0 && Partial(m) && m.Seen.Brightest == 0 && m.Seen.Lowest == 255;
            });
            Run("the strip is refused for good: blends to the native bar and back", (m, hands) =>
            {
                Hover(hands, 500);
                m.Seen.Restart(m);
                m.StripOk = false;
                Pump(600);
                bool native = m.A == 255 && !m.Art!.Shown && TaskbarLog.Recent().Contains("native: strip behind TestPopup");
                m.StripOk = true;
                Pump(600);
                return native && Partial(m) && m.Seen.Jump < 100 && m.Seen.Lowest == 255;
            });
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

        // Explorer moves the bar and its popups in front at any time. None of that may light the whole bar.
        private static void Popups(Live shell, nint bar, nint tip, System.Collections.Concurrent.ConcurrentQueue<Action> explorer,
            Action hover, Action leave, Func<bool> strip)
        {
            const uint Keep = NA | NM | NS;
            var over = new Rectangle(280, 540, 90, 40);
            void Repeat(int milliseconds, Action action)
            {
                for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < milliseconds;)
                {
                    action();
                    Thread.SpinWait(2000);
                }
            }
            void ShowTip() => Native.SetWindowPos(tip, -1, over.X, over.Y, over.Width, over.Height, NA | 0x40);
            var events = new (string Name, Action Act)[]
            {
                ("tooltip opens over the strip", ShowTip),
                ("tooltip and bar keep coming to the front", () => Repeat(500, () =>
                {
                    ShowTip();
                    Native.SetWindowPos(bar, -1, 0, 0, 0, 0, Keep);
                })),
                ("bar keeps coming to the front", () => Repeat(500, () => Native.SetWindowPos(bar, -1, 0, 0, 0, 0, Keep))),
                ("popups open and close right above the bar", () => Repeat(500, () =>
                {
                    var popup = new Win("popup", over, 0x88);
                    Native.SetWindowPos(bar, popup.Handle, 0, 0, 0, 0, Keep);
                    popup.DestroyHandle();
                })),
            };
            foreach (var (name, act) in events)
            {
                hover();
                Pump(500);
                bool before = strip();
                explorer.Enqueue(act);
                long whole = 0, last = 0;
                for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 1200;)
                {
                    Pump(1);
                    long at = time.ElapsedMilliseconds;
                    if (shell.ReadAlpha(default, out byte alpha) && alpha > 1)
                        whole += at - last;
                    last = at;
                }
                L($"{(before && strip() && whole == 0 ? "PASS" : "FAIL")} {name}: whole bar lit for {whole} ms, strip before {before}, back {strip()}");
                explorer.Enqueue(() => Native.ShowWindow(tip, 0));
                Pump(100);
            }

            // A refusal of an earlier visit must not count against this one.
            void Cloak(int on) => DwmSetWindowAttribute(shell.Art!.Handle, 13, ref on, 4);
            hover(); Pump(500);
            Cloak(1); Pump(300);
            leave(); Pump(300);
            Cloak(0); Pump(1500);
            nint firstArt = shell.Art!.Handle;
            Cloak(1);
            hover(); Pump(40);
            Cloak(0);
            long lit = 0, was = 0;
            for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 1200;)
            {
                Pump(1);
                long at = time.ElapsedMilliseconds;
                if (shell.ReadAlpha(default, out byte alpha) && alpha > 1)
                    lit += at - was;
                was = at;
            }
            L($"{(lit == 0 && strip() ? "PASS" : "FAIL")} a refusal left over from an earlier visit: whole bar lit for {lit} ms, same surface {firstArt == shell.Art!.Handle}");

            // Where only Explorer can put its bar: in front of the strip, with other windows in between.
            nint art = shell.Art!.Handle;
            var dock = new Rectangle(0, 560, 800, 40);
            var wide = new Win("wide", dock with { Y = 540, Height = 60 }, 0x88);
            var small = new Win("small", over, 0x88);
            Native.SetWindowPos(bar, -1, 0, 0, 0, 0, Keep);
            Native.SetWindowPos(wide.Handle, bar, 0, 0, 0, 0, Keep);
            Native.SetWindowPos(small.Handle, bar, 0, 0, 0, 0, Keep);
            bool covered = WindowStack.IsAbove(bar, art) && WindowStack.Obstruction(bar, art, dock) == wide.Handle;
            wide.DestroyHandle();
            bool seen = !WindowStack.Covers(bar, art, dock) && WindowStack.Obstruction(bar, art, dock) == 0;
            small.DestroyHandle();
            var touch = new Win("touch", new Rectangle(0, 0, 800, 560), 0x88);
            Native.SetWindowPos(bar, -1, 0, 0, 0, 0, Keep);
            Native.SetWindowPos(touch.Handle, bar, 0, 0, 0, 0, Keep);
            L($"{(WindowStack.Obstruction(bar, art, dock) == 0 ? "PASS" : "FAIL")} a window ending at the dock is no obstruction");
            touch.DestroyHandle();
            Pump(200);
            L($"{(covered && seen && strip() ? "PASS" : "FAIL")} strip below the bar: covered by a wide window {covered}, seen under a small one {seen}");
        }
    }
}
#endif
