#if NATIVE_TASKBAR_FADE
using System.Reflection;
using System.Text;
using DesktopIconHider;

internal static partial class Integration
{
    // Opens the settings window and the tray menu in both themes, and saves their pictures next to the report.
    private static void RunTheme(StringBuilder report, string path)
    {
        const BindingFlags inside = BindingFlags.Instance | BindingFlags.NonPublic;
        string file = path + ".theme.json";
        // Never the real startup entry.
        string home = @"Software\DesktopIconHider.Test" + Environment.ProcessId;
        StartupApps.Root = home;
        try { CheckTheme(); }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(home, throwOnMissingSubKey: false); }

        void CheckTheme()
        {
        Size display = new(3840, 2160);
        File.WriteAllText(file, """{"Multiplier":2.5}""");
        Check(FadeSettings.Load(file, display, 1).Theme == ThemeChoice.Windows, "Older profiles must follow Windows.");
        File.WriteAllText(file, """{"Multiplier":2.5,"Theme":7}""");
        Check(FadeSettings.Load(file, display, 1).Theme == ThemeChoice.Windows, "An unknown theme must follow Windows.");

        // Never the real taskbar: an installed copy may be using it.
        using (var context = new HiderContext(file, registerHotkey: false, taskbarController: new TaskbarFadeController(
            new FixtureTaskbar(file + ".bar"), file + ".lease", "--taskbar-guard-fixture", _ => new TaskbarInput(null, false, false))))
        {
            T Field<T>(string name) => (T)typeof(HiderContext).GetField(name, inside)!.GetValue(context)!;
            var menu = Field<ContextMenuStrip>("menu");
            var themes = Field<ToolStripMenuItem>("themes");
            typeof(HiderContext).GetMethod("OpenSettings", inside)!.Invoke(context, null);
            var settings = Field<SettingsForm>("settings");
            ComboBox list = settings.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<ComboBox>().Single(box => box.AccessibleName == "Theme");
            TrackBar tail = settings.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TrackBar>().Single(bar => bar.AccessibleName == "Fade-out tail");

            void Expect(ThemeChoice choice, string how)
            {
                Application.DoEvents();
                bool dark = AppTheme.IsDark(choice);
                Check(FadeSettings.Load(file, display, 1).Theme == choice && list.SelectedIndex == (int)choice &&
                    themes.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Checked).Tag is ThemeChoice shown && shown == choice,
                    $"{how}: {choice} was not saved or not shown in both places.");
                foreach (Control control in new Control[] { settings, menu, themes.DropDown })
                    Check(control.BackColor.GetBrightness() < 0.5 == dark && control.ForeColor.GetBrightness() > 0.5 == dark,
                        $"{how}: {control.GetType().Name} has the wrong colors for {choice}: {control.BackColor} {control.ForeColor}.");
            }

            Expect(ThemeChoice.Windows, "start");
            var close = (Button)settings.CancelButton!;
            Rectangle corner = settings.RectangleToClient(close.RectangleToScreen(close.ClientRectangle));
            Check(close.Width == close.Height && corner.Top < 30 && settings.ClientSize.Width - corner.Right < 30, $"The X is not a square in the top right corner: {corner}.");
            Check(settings.ActiveControl is TrackBar { AccessibleName: "Fade radius" }, $"Settings starts on {settings.ActiveControl?.AccessibleName}.");
            Check(settings.Height <= settings.LogicalToDeviceUnits(680), $"Settings is too high for a 1080p screen at 150%: {settings.Height}.");
            foreach (ThemeChoice choice in new[] { ThemeChoice.Dark, ThemeChoice.Light, ThemeChoice.Dark, ThemeChoice.Windows })
            {
                themes.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Tag is ThemeChoice tag && tag == choice).PerformClick();
                Expect(choice, "menu");
            }
            settings.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<CheckBox>().Single(box => box.Text.StartsWith("Cache")).Checked = true;
            foreach (ThemeChoice choice in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                list.SelectedIndex = (int)choice;
                Expect(choice, "settings");
                tail.Value = (int)choice; // another setting must not undo the theme, or the other way round
                Expect(choice, "slider");
                Save(settings, $"{path}.settings-{choice}.png");
                using (var bar = new Bitmap(tail.Width, tail.Height))
                {
                    tail.DrawToBitmap(bar, new Rectangle(Point.Empty, tail.Size));
                    bool groove = Enumerable.Range(0, bar.Height).Any(y => bar.GetPixel(bar.Width - 20, y).ToArgb() == AppTheme.Border.ToArgb());
                    Check(groove == AppTheme.IsDark(choice), $"The slider kept the groove of the other theme for {choice}.");
                }
                menu.Show(new Point(300, 200));
                themes.ShowDropDown();
                themes.DropDownItems[1].Select();
                Application.DoEvents();
                Save(menu, $"{path}.menu-{choice}.png");
                Save(themes.DropDown, $"{path}.submenu-{choice}.png");
                menu.Close();
            }
            Check(FadeSettings.Load(file, display, 1).TailMilliseconds == 200, "The tail was lost with the theme.");
            var startup = settings.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<CheckBox>().Single(box => box.Text == "Start with Windows");
            using (var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(home))
            {
                byte State() => ((byte[])root.OpenSubKey(@"Explorer\StartupApproved\Run")!.GetValue("Desktop Icon Hider")!)[0];
                string? Entry() => root.OpenSubKey("Run")?.GetValue("Desktop Icon Hider") as string;
                Check(!startup.Checked, "Start with Windows was on without an entry.");
                startup.Checked = true;
                Check(startup.Checked && StartupApps.Enabled && Entry() == $"\"{Environment.ProcessPath}\"" && State() == 2, "Start with Windows did not register this copy.");
                startup.Checked = false;
                Check(!startup.Checked && !StartupApps.Enabled && Entry() is not null && State() == 3, "Switching off must keep the entry in the list of Windows.");
                string installed = $"\"{Path.Combine(Environment.SystemDirectory, "notepad.exe")}\"";
                root.CreateSubKey("Run").SetValue("Desktop Icon Hider", installed);
                Check(!StartupApps.Enabled, "An update of the entry switched it on again.");
                startup.Checked = true;
                Check(Entry() == installed && StartupApps.Enabled, "Switching on replaced the entry of the installed copy.");
                root.DeleteSubKeyTree("Explorer");
                Check(StartupApps.Enabled, "A new installation starts with Windows.");
                root.CreateSubKey("Run").SetValue("Desktop Icon Hider", @"""C:\gone\DesktopIconHider.exe""");
                Check(!StartupApps.Enabled && StartupApps.Set(true) && Entry() == $"\"{Environment.ProcessPath}\"", "An entry for a missing copy was kept.");
            }
            close.PerformClick();
            Check(typeof(HiderContext).GetField("settings", inside)!.GetValue(context) is null, "The X did not close Settings.");
        }
        File.Delete(file);
        }
        report.AppendLine("PASS: Start with Windows uses the entry and switch of Startup Apps. The theme follows Windows or the choice in the menu and settings, and is saved.");

        static void Save(Control control, string file)
        {
            // What the window really painted, not what it prints on request.
            control.Refresh();
            Application.DoEvents();
            using var picture = new Bitmap(control.ClientSize.Width, control.ClientSize.Height);
            using (Graphics from = control.CreateGraphics(), to = Graphics.FromImage(picture))
            {
                nint source = from.GetHdc(), target = to.GetHdc();
                BitBlt(target, 0, 0, picture.Width, picture.Height, source, 0, 0, 0x00CC0020);
                to.ReleaseHdc(target);
                from.ReleaseHdc(source);
            }
            picture.Save(file);
        }
    }
}
#endif
