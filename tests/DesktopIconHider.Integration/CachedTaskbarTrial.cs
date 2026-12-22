using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void RunNativeCachedTaskbar(StringBuilder report, string path)
    {
        var shell = new NativeTaskbar();
        var original = shell.Read() ?? throw new InvalidOperationException("The taskbar was unavailable.");
        Check(original.CanLease && (original.AppBarState & TaskbarSnapshot.AutoHide) != 0 &&
            !PrimaryFullscreen(original.Primary.Bounds), "The primary desktop was busy or the native taskbar was unavailable.");
        var before = TaskbarArtwork.Capture(original.Window.Hwnd, original.Dock.Size);
        Check(before is not null, "The resting taskbar did not provide a usable snapshot.");
        using var background = new MaximizedTaskbarFixture(original.Primary.Bounds);
        nint foreground = Native.GetForegroundWindow();
        background.Show();
        Pump();

        Rectangle dock = original.Dock;
        var center = new Point(dock.Left + dock.Width / 2, dock.Top + dock.Height / 2);
        var lease = new TaskbarLease(shell, original);
        DesktopItems items = DesktopItems.ReadPrimary(original.Primary.Bounds);
        using var icons = new FadeEffect();
        Check(items.Items.Length > 0 && icons.Update(items, original.Primary.Work, 1), "The real icon layout was unavailable.");
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string journal = Path.Combine(directory, "native-test-lease.json");
        string? prior = Environment.GetEnvironmentVariable(NativeTrialDirectory);
        var input = new TaskbarInput(null, false, false);
        using var controller = new TaskbarFadeController(shell, journal, "--native-taskbar-guard", _ => input);
        controller.StatusChanged += () => report.AppendLine(controller.Status);

        try
        {
            Environment.SetEnvironmentVariable(NativeTrialDirectory, directory);
            const double scale = 3;
            FadeRadius radius = FadeSettings.Radius(scale, original.Primary.Bounds.Size);
            var near = new Point(center.X, dock.Top - (int)Math.Round((radius.Outer + radius.Full) / 2));
            var side = new Point(center.X + (int)Math.Ceiling(radius.Outer) + 32, center.Y);
            Color full = Color.FromArgb(before!.Pixels[(center.Y - dock.Top) * dock.Width + center.X - dock.Left]);
            Color sideFull = Color.FromArgb(before.Pixels[(side.Y - dock.Top) * dock.Width + side.X - dock.Left]);
            Color paper = background.BackColor;
            byte half = (byte)(255 - radius.CoverAtDistance(dock.Top - near.Y));
            foreach (bool local in new[] { false, true })
            {
                controller.Configure(new(scale, IdleFadeMilliseconds: 0, LocalTaskbarFade: local, CacheIconArtwork: true));
                Check(controller.Toggle(true) is null, "Could not lease the taskbar for the fixture.");
                Check(PumpUntil(() => controller.HasCachedArtwork && lease.Validate(0)), "The native cache was not ready before hover.");
                input = new(near, false, false);
                Check(PumpUntil(() => controller.HasCachedArtwork && lease.Validate(1)), "The cached renderer did not take over.");
                Pump();
                AssertColor("cached taskbar midpoint", Pixels(center), Blend(paper, full, half), report);
                AssertColor("cached taskbar side", Pixels(side), local ? paper : Blend(paper, sideFull, half), report);
                Check(Native.GetAncestor(Native.WindowFromPoint(center), 2) == original.Window.Hwnd &&
                    ShellCoverage.IsOverPrimaryTaskbar(center) && icons.AllowsFadePointer(original.Primary.Work, center),
                    "The cached bar lost native input or blocked desktop icon hover.");
                input = input with { Hold = true };
                Check(PumpUntil(() => lease.Validate(255)), "The native bar did not take over for interaction.");
                input = new(near, false, false, OverApp: true);
                Check(PumpUntil(() => lease.Validate(0)), "The cached bar did not hide over an app.");
            }
            Check(Native.GetForegroundWindow() == foreground, "The cached taskbar test changed focus.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativeTrialDirectory, prior);
            string? error = controller.Toggle(false);
            Check(error is null && !File.Exists(journal) && shell.Read() is { } after &&
                after.AppBarState == original.AppBarState && after.ExtendedStyle == original.ExtendedStyle &&
                after.Primary.Work == original.Primary.Work && after.SameSecondaryWork(original),
                error ?? "Normal taskbar state was not restored.");
        }
        report.AppendLine("PASS: both cached taskbar fades, native hit test, taskbar icon-hover exception, and restore.");
    }
}
