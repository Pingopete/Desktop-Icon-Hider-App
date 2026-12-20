using System.Diagnostics;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunVisibleLatency(StringBuilder report, int tailMilliseconds = 0)
    {
        Rectangle scope = FindFixtureSpace();
        Color marker = Color.FromArgb(236, 15, 141);
        Color wallpaper = Color.FromArgb(24, 124, 220);
        using var host = new FixtureWindow(scope, marker);
        host.Show();
        Pump();
        using var backdrop = new IconCover(scope, wallpaper);
        Check(backdrop.SetOpacity(255) && backdrop.PlaceAfter(host.Handle), "Latency fixture backdrop setup failed.");
        var layer = new WallpaperEngineLayer(backdrop.Handle, backdrop.Handle,
            Native.WindowProcess(backdrop.Handle), scope);
        Point testIcon = new(scope.Left + 20, scope.Top + 35);
        Rectangle[] icons = [TraceTile(testIcon, 0, 0), TraceTile(testIcon, 24, 15),
            TraceTile(testIcon, 58, -17), TraceTile(testIcon, 100, 10)];
        Point farPointer = new(scope.Right - 11, testIcon.Y);
        var radius = new FadeRadius(485.4169957975004);
        using var effect = new FadeEffect(() => host.Handle);
        Check(effect.Update(new DesktopItems(host.Handle, 0, scope, Color.Empty, icons, Live: layer),
            scope, 1), "Latency fixture layout failed.");

        Frame(effect, scope, testIcon, radius);
        Frame(effect, scope, farPointer, radius);
        Frame(effect, scope, testIcon, radius);
        int learnedFar = radius.CoverOpacity(icons[0], farPointer);
        int cutoff = learnedFar / 2;
        Check(learnedFar > 12, "The owned test movement did not produce a visible opacity change.");

        var samples = new List<(double Time, bool Far)>();
        var updates = new List<double>();
        var work = new List<double>();
        nint hostHandle = host.Handle;
        using var cancel = new CancellationTokenSource();
        var elapsed = Stopwatch.StartNew();
        Task measure = Task.Run(() =>
        {
            while (!cancel.IsCancellationRequested)
            {
                DwmFlush();
                double time = elapsed.Elapsed.TotalMilliseconds;
                if (Native.GetAncestor(Native.WindowFromPoint(testIcon), 2) != hostHandle)
                    continue;
                bool far = ReadAlpha(testIcon, marker, wallpaper) >= cutoff;
                samples.Add((time, far));
                Thread.Sleep(1);
            }
        });
        const int spacing = 145;
        const int switches = 10;
        Point Target() => (int)(elapsed.Elapsed.TotalMilliseconds / spacing) % 2 == 1 ? farPointer : testIcon;
        using var context = new ApplicationContext();
        using var scheduler = new FrameClock { Interval = 8 };
        string? failure = null;
        scheduler.Tick += (_, _) =>
        {
            double time = elapsed.Elapsed.TotalMilliseconds;
            if (time >= (switches + 1) * spacing)
            {
                context.ExitThread();
                return;
            }

            updates.Add(time);
            long started = Stopwatch.GetTimestamp();
            if (!effect.Apply(scope, Target(), out bool exposed, radius, tailMilliseconds, () => Target()) || !exposed)
            {
                failure = "Owned latency fixture application failed: " + effect.Failure;
                context.ExitThread();
            }
            work.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        };
        scheduler.Start();
        Application.Run(context);
        cancel.Cancel();
        measure.GetAwaiter().GetResult();
        Check(failure is null, failure ?? "");

        var results = new Dictionary<string, List<double>>();
        for (int index = 1; index < updates.Count; index++)
            Add(results, "8 ms clock delivered intervals", updates[index] - updates[index - 1]);
        foreach (double ms in work)
            Add(results, "owned fixture Apply time", ms);
        for (int transition = 1; transition <= switches; transition++)
        {
            double time = transition * spacing;
            bool expectFar = transition % 2 == 1;
            var hit = samples.FirstOrDefault(sample => sample.Time >= time && sample.Time < time + spacing && sample.Far == expectFar);
            if (hit.Time != 0)
                Add(results, "visible response after target moved", hit.Time - time);
        }
        report.AppendLine($"Owned visible fixture at 485 px and {tailMilliseconds} ms tail: {samples.Count} samples, {switches} target reversals, expected far cover alpha {learnedFar}.");
        Report(results, report);
        Check(results.TryGetValue("visible response after target moved", out var visible) && visible.Count >= 8,
            "The owned target did not follow enough visible position changes.");
        report.AppendLine("PASS: visible opacity followed the faster clock and rapid bidirectional pointer changes.");
    }
}

