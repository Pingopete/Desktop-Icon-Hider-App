using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    private static void CheckDesktopCoverage(StringBuilder report)
    {
        Rectangle primary = new(60, 90, 510, 310);
        using var desktop = new FixtureWindow(primary, Color.Blue);
        using var game = new FixtureWindow(primary, Color.Brown);
        using var otherDisplay = new FixtureWindow(new Rectangle(primary.Right + 20, primary.Top, 180, 90), Color.Green);
        desktop.Show();
        game.Show();
        otherDisplay.Show();
        Application.DoEvents();

        void BringAbove(Form window)
        {
            Check(Native.SetWindowPos(window.Handle, -1, 0, 0, 0, 0,
                Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate), "Could not reorder the test windows.");
            Application.DoEvents();
        }

        void CheckCover(nint expected, string message)
        {
            foreach (bool includeMaximized in new[] { false, true })
                Check(DesktopCoverage.FindCoveringWindow(primary, desktop.Handle, includeMaximized) == expected, message);
        }

        BringAbove(game);
        BringAbove(otherDisplay);
        CheckCover(game.Handle, "A borderless game still covers the desktop while the other display has a window.");
        var inside = new Point(primary.Left + 10, primary.Top + 10);
        Check(ShellCoverage.ForegroundOccludesPoint(game.Handle, inside, desktop.Handle),
            "A game above Explorer did not occlude the pointer.");
        BringAbove(desktop);
        Check(Native.IsWindowVisible(game.Handle), "The test game must remain open behind the desktop.");
        CheckCover(0, "Showing the desktop left the window behind it classified as fullscreen.");
        Check(!ShellCoverage.ForegroundOccludesPoint(game.Handle, inside, desktop.Handle),
            "A stale foreground handle prevented the raised desktop from receiving hover.");
        BringAbove(game);
        CheckCover(game.Handle, "Returning to the game failed to suspend again.");
        game.Opacity = 0;
        Application.DoEvents();
        CheckCover(0, "An invisible layered overlay paused the desktop.");
        game.Opacity = 1;
        game.WindowState = FormWindowState.Minimized;
        Application.DoEvents();
        CheckCover(0, "A minimized game paused the desktop.");
        game.WindowState = FormWindowState.Normal;
        game.Bounds = Rectangle.Inflate(primary, -30, -30);
        BringAbove(game);
        CheckCover(0, "A windowed app with desktop around it paused the effect.");
        game.WindowState = FormWindowState.Maximized;
        BringAbove(game);
        Check(DesktopCoverage.FindCoveringWindow(primary, desktop.Handle, includeMaximized: true) == game.Handle &&
            DesktopCoverage.FindCoveringWindow(primary, desktop.Handle, includeMaximized: false) == 0,
            "An ordinary maximized window should pause icon fading and still allow taskbar edge access.");
        report.AppendLine("PASS: borderless game above and behind the desktop, stale focus, return to game, another display, transparent overlay, minimized game, and ordinary windowed and maximized apps.");
    }
}
