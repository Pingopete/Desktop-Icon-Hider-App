using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunPerformance(StringBuilder report)
    {
        Screen display = Screen.PrimaryScreen ?? throw new InvalidOperationException("Primary screen unavailable.");
        var metrics = new Dictionary<string, List<double>>();
        string timerKey = "33 ms WinForms timer";
        long prior = Stopwatch.GetTimestamp();
        using (var timer = new System.Windows.Forms.Timer { Interval = 33 })
        {
            timer.Tick += (_, _) =>
            {
                Add(metrics, timerKey, Stopwatch.GetElapsedTime(prior).TotalMilliseconds);
                prior = Stopwatch.GetTimestamp();
            };
            timer.Start();
            long end = Environment.TickCount64 + 520;
            while (Environment.TickCount64 < end)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
        }
        Report(metrics, report);

        DesktopItems snapshot = DesktopItems.ReadPrimary(display.Bounds);
        Check(snapshot.Live is not null, snapshot.Unavailable ?? "Wallpaper Engine was expected.");
        Rectangle scope = display.WorkingArea;
        Rectangle[] items = snapshot.Items.Where(scope.Contains).ToArray();
        Check(items.Length > 0, "Production icon layout was empty.");
        report.AppendLine($"Primary {display.Bounds.Width}x{display.Bounds.Height}, selected desktop Hz {CurrentDisplayFrequency(display.DeviceName)}, {items.Length} icons.");
        Point[] candidates = items.Select(icon => new Point(icon.Left + icon.Width / 2, icon.Top + Math.Min(20, icon.Height / 2)))
            .Where(point => Native.GetAncestor(Native.WindowFromPoint(point), 2) == snapshot.Desktop).ToArray();
        Check(candidates.Length >= 2, "Need two exposed live icons for a sweep.");
        Point a = candidates[0];
        Point b = candidates.Where(point => Math.Abs(point.X - a.X) + Math.Abs(point.Y - a.Y) > 90).FirstOrDefault(a);
        Point[] path = Enumerable.Range(0, 9).Select(index =>
            new Point(a.X + (b.X - a.X) * index / 8, a.Y + (b.Y - a.Y) * index / 8))
            .Where(point => Native.GetAncestor(Native.WindowFromPoint(point), 2) == snapshot.Desktop).ToArray();
        Check(path.Length >= 2, "The sweep path was obstructed.");

        using var effect = new FadeEffect { Timing = (label, elapsed) => Add(metrics, label, elapsed) };
        uint dpi = Native.GetDpiForSystem();
        Check(effect.Update(snapshot, scope, dpi == 0 ? 1 : dpi / 96d), "Could not prepare live icon layout.");
        foreach (var scenario in new (string Label, FadeRadius Radius, int Tail, bool Cold)[]
        {
            ("normal radius, tail off, cold", new FadeRadius(180), 0, true),
            ("saved radius, 500 ms tail", new FadeRadius(485.4169957975004), 500, false),
            ("wide radius, tail off", FadeSettings.Radius(FadeSettings.MaximumMultiplier(display.Bounds.Size), display.Bounds.Size), 0, false)
        })
        {
            metrics.Clear();
            // Settle the normal first-use contexts, then time a cold motion sample
            // separately from the same sweep once the native bands are ready.
            if (scenario.Cold && typeof(FrameClock).Assembly == typeof(Integration).Assembly)
            {
                for (int warm = 0; warm < 28; ++warm)
                {
                    Check(effect.Apply(scope, null, out _, scenario.Radius, 0, () => null),
                        $"Deferred warm-up failed: {effect.Failure}.");
                    Application.DoEvents();
                    Thread.Sleep(65);
                }
                Report(metrics, report);
                report.AppendLine("Preceding timings are the paced idle warm-up.");
                metrics.Clear();
            }

            for (int frame = 0; frame < 16; ++frame)
            {
                Point point = path[frame < 8 ? frame % path.Length : (15 - frame) % path.Length];
                long start = Stopwatch.GetTimestamp();
                Check(effect.Apply(scope, point, out _, scenario.Radius, scenario.Tail, () => point),
                    $"Sweep frame failed: {effect.Failure}.");
                Add(metrics, "Apply total", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                start = Stopwatch.GetTimestamp();
                Application.DoEvents();
                DwmFlush();
                Add(metrics, "pump and compositor", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            report.AppendLine(scenario.Label);
            Report(metrics, report);
        }
    }

    private static void RunRefreshProbe(StringBuilder report)
    {
        Rectangle scope = FindFixtureSpace();
        Color blue = Color.FromArgb(24, 124, 220);
        Color yellow = Color.FromArgb(222, 178, 18);
        Color marker = Color.FromArgb(236, 15, 141);
        using var host = new FixtureWindow(scope, marker);
        host.Show();
        Pump();
        using var first = new IconCover(scope, blue);
        using var second = new IconCover(scope, yellow);
        Check(first.SetOpacity(255) && first.PlaceAfter(host.Handle), "Refresh probe source was unavailable.");
        Check(second.SetOpacity(0) && second.PlaceAfter(host.Handle), "Refresh probe alternate source was unavailable.");
        using var magnifier = new Magnifier();
        Check(magnifier.Initialize(), "Could not initialize refresh probe.");
        using var cover = new IconCover(scope, Color.Empty);
        Check(cover.CreateMagnifier() && cover.SetMagnifierFilter([host.Handle, cover.Handle]), "Cover creation failed.");
        Check(cover.PlaceAfter(Native.GetWindow(host.Handle, Native.GwPrevious)) && cover.SetOpacity(255), "Cover position failed.");
        var center = new Point(scope.X + 60, scope.Y + 45);
        for (int frame = 0; frame < 4; ++frame)
        {
            Check(cover.RefreshMagnifier(), "Initial source failed.");
            Pump();
        }
        AssertColor("initial capture", Pixels(center), blue, report);

        Check(second.SetOpacity(255), "Cannot animate refresh probe.");
        for (int frame = 0; frame < 6; ++frame)
        {
            cover.RepaintMagnifier();
            Pump();
        }
        Color passive = Pixels(center);
        report.AppendLine($"Invalidate-only after changing source: error {Difference(passive, yellow):F2} against new frame, {Difference(passive, blue):F2} against old frame.");

        var metrics = new Dictionary<string, List<double>>();
        for (int frame = 0; frame < 10; ++frame)
        {
            Check(second.SetOpacity(frame % 2 == 0 ? (byte)255 : (byte)0), "Source animation failed.");
            long start = Stopwatch.GetTimestamp();
            Task<bool> request = Task.Run(() => cover.RefreshMagnifier());
            while (!request.IsCompleted && Stopwatch.GetElapsedTime(start).TotalSeconds < 1)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            Check(request.IsCompletedSuccessfully && request.Result, "Cross-thread magnifier request failed or timed out.");
            Add(metrics, "cross-thread refresh wall time", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Pump();
            double error = Difference(Pixels(center), frame % 2 == 0 ? yellow : blue);
            Add(metrics, "cross-thread resulting pixel error", error);
        }
        Report(metrics, report);
    }

    private static void Add(Dictionary<string, List<double>> metrics, string label, double elapsed)
    {
        if (!metrics.TryGetValue(label, out var samples))
            metrics.Add(label, samples = []);
        samples.Add(elapsed);
    }

    private static void Report(Dictionary<string, List<double>> metrics, StringBuilder report)
    {
        foreach ((string label, List<double> samples) in metrics)
        {
            double[] sorted = samples.Order().ToArray();
            int p95 = (int)Math.Ceiling(sorted.Length * 0.95) - 1;
            report.AppendLine($"{label}: n={sorted.Length}, median={sorted[sorted.Length / 2]:F2}, p95={sorted[p95]:F2}, max={sorted[^1]:F2}");
        }
    }

    private static int CurrentDisplayFrequency(string name)
    {
        byte[] settings = new byte[220];
        BitConverter.GetBytes((short)settings.Length).CopyTo(settings, 68);
        return EnumDisplaySettings(name, -1, settings) ? BitConverter.ToInt32(settings, 184) : 0;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string name, int mode, [In, Out] byte[] settings);
}

