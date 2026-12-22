namespace DesktopIconHider;

internal sealed class SettingsForm : Form
{
    private readonly ThemedTrackBar radiusSlider = new()
    {
        Minimum = 0,
        Maximum = FadeSettings.MaximumSlider,
        TickStyle = TickStyle.None,
        AutoSize = false,
        Height = 30,
        SmallChange = 1,
        LargeChange = 10,
        AccessibleName = "Fade radius",
        Width = 275
    };
    private readonly ThemedTrackBar fullSlider = new()
    {
        Minimum = 0,
        Maximum = 100,
        TickStyle = TickStyle.None,
        AutoSize = false,
        Height = 30,
        SmallChange = 1,
        LargeChange = 10,
        AccessibleName = "Fully visible distance",
        Width = 275
    };
    private readonly Label fullValue = new() { AutoSize = true };
    private readonly ThemedTrackBar tailSlider = new()
    {
        Minimum = 0,
        Maximum = FadeSettings.MaximumTail / FadeSettings.TailStep,
        TickStyle = TickStyle.None,
        AutoSize = false,
        Height = 30,
        SmallChange = 1,
        LargeChange = 5,
        AccessibleName = "Fade-out tail",
        Width = 275
    };
    private readonly Label radiusValue = new() { AutoSize = true };
    private readonly Label tailValue = new() { AutoSize = true };
    private readonly ThemedTrackBar smoothingSlider = new()
    {
        Maximum = FadeSettings.MaximumSmoothing / FadeSettings.SmoothingStep,
        TickStyle = TickStyle.None,
        AutoSize = false,
        Height = 30,
        SmallChange = 1,
        LargeChange = 5,
        AccessibleName = "Fade smoothing",
        Width = 275
    };
    private readonly Label smoothingValue = new() { AutoSize = true };
    private readonly ThemedTrackBar idleSlider = new()
    {
        Maximum = FadeSettings.MaximumIdleFade / FadeSettings.IdleFadeStep,
        TickStyle = TickStyle.None,
        AutoSize = false,
        Height = 30,
        SmallChange = 1,
        LargeChange = 10,
        AccessibleName = "Idle fade",
        Width = 275
    };
    private readonly Label idleValue = new() { AutoSize = true };
    private readonly Label saveStatus = new() { AutoSize = true, Visible = false };
    private readonly TableLayoutPanel content;
    private readonly Func<FadePreferences, bool> change;
    private readonly ThemedComboBox theme = new()
    {
        AccessibleName = "Theme",
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 275,
        Items = { "Use Windows setting", "Light", "Dark" }
    };
    private readonly ThemedCheckBox startup = new() { Text = "Start with Windows", AutoSize = true, Margin = new Padding(3, 14, 3, 0) };
    private ComboBox? taskbarMode;
    private Label? taskbarStatus;
    private bool updatingTaskbar;
    private bool styledDark;
    private string? taskbarWaiting;
    private Size display;
    private FadePreferences preferences;
    private bool updatingDisplay;

    internal SettingsForm(FadePreferences preferences, Size display, Func<FadePreferences, bool> change,
        bool taskbarActive = false, Func<bool, string?>? toggleTaskbar = null)
    {
        this.change = change;
        this.preferences = preferences;
        this.display = display;
        Text = "Desktop Icon Hider Settings";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.None;
        Padding = new Padding(1);
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;

        content = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            ColumnCount = 1
        };
        var title = new Label { Text = Text, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Anchor = AnchorStyles.Left };
        var close = new CloseButton { Anchor = AnchorStyles.Right, Margin = new Padding(3, 0, 3, 0) };
        close.Click += (_, _) => Close();
        var header = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Margin = new Padding(0, 0, 0, 10),
            ColumnCount = 2,
            RowCount = 1,
            ColumnStyles = { new ColumnStyle(SizeType.Percent, 100), new ColumnStyle() }
        };
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(close, 1, 0);
        content.Controls.Add(header);
        content.Controls.Add(new Label { Text = "Fade radius", AutoSize = true });
        content.Controls.Add(radiusSlider);
        content.Controls.Add(radiusValue);
        content.Controls.Add(new Label { Text = "Fully visible distance", AutoSize = true, Margin = new Padding(3, 12, 3, 0) });
        content.Controls.Add(fullSlider);
        content.Controls.Add(fullValue);
        content.Controls.Add(new Label { Text = "Fade smoothing", AutoSize = true, Margin = new Padding(3, 12, 3, 0) });
        content.Controls.Add(smoothingSlider);
        content.Controls.Add(smoothingValue);
        content.Controls.Add(new Label { Text = "Fade-out tail", AutoSize = true, Margin = new Padding(3, 12, 3, 0) });
        content.Controls.Add(tailSlider);
        content.Controls.Add(tailValue);
        content.Controls.Add(new Label { Text = "Idle fade", AutoSize = true, Margin = new Padding(3, 12, 3, 0) });
        content.Controls.Add(idleSlider);
        content.Controls.Add(idleValue);
        var cacheArtwork = new ThemedCheckBox
        {
            Text = "Cache icon and taskbar artwork",
            AutoSize = true,
            Checked = preferences.CacheIconArtwork,
            Margin = new Padding(3, 12, 3, 3)
        };
        cacheArtwork.CheckedChanged += (_, _) =>
        {
            this.preferences = this.preferences with { CacheIconArtwork = cacheArtwork.Checked };
            Publish();
        };
        content.Controls.Add(cacheArtwork);
        if (toggleTaskbar is not null)
        {
            content.Controls.Add(new Label { Text = "Taskbar", AutoSize = true, Margin = new Padding(3, 14, 3, 3) });
            taskbarMode = new ThemedComboBox
            {
                AccessibleName = "Taskbar",
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 275,
                Items = { "Off", "Follow cursor", "Whole bar" },
                SelectedIndex = (int)(taskbarActive && !preferences.FadeTaskbar
                    ? (preferences.LocalTaskbarFade ? TaskbarMode.FollowCursor : TaskbarMode.WholeBar)
                    : preferences.Mode)
            };
            taskbarStatus = new Label { AutoSize = true, MaximumSize = new Size(290, 0) };
            content.Controls.Add(taskbarMode);
            content.Controls.Add(taskbarStatus);
            taskbarMode.SelectedIndexChanged += (_, _) =>
            {
                if (updatingTaskbar)
                    return;
                var mode = (TaskbarMode)taskbarMode.SelectedIndex;
                bool enable = mode != TaskbarMode.Off;
                string? error = toggleTaskbar(enable);
                if (error is null || !enable)
                {
                    this.preferences = this.preferences with
                    {
                        FadeTaskbar = enable,
                        LocalTaskbarFade = !enable ? this.preferences.LocalTaskbarFade : mode == TaskbarMode.FollowCursor
                    };
                    Publish();
                }
                if (error is not null)
                    TaskbarStopped(error);
                else
                    ShowTaskbarState(taskbarWaiting);
            };
        }
        content.Controls.Add(new Label { Text = "Theme", AutoSize = true, Margin = new Padding(3, 14, 3, 3) });
        content.Controls.Add(theme);
        theme.SelectedIndex = (int)preferences.Theme;
        theme.SelectedIndexChanged += (_, _) =>
        {
            if (theme.SelectedIndex == (int)this.preferences.Theme)
                return;
            this.preferences = this.preferences with { Theme = (ThemeChoice)theme.SelectedIndex };
            Publish();
            ShowTheme(this.preferences.Theme);
        };
        theme.DropDownClosed += (_, _) =>
        {
            if (IsHandleCreated)
                BeginInvoke(() => Restyle());
        };
        startup.Checked = StartupApps.Enabled;
        startup.CheckedChanged += (_, _) =>
        {
            if (startup.Checked == StartupApps.Enabled)
                return;
            ShowSaved(StartupApps.Set(startup.Checked));
            startup.Checked = StartupApps.Enabled;
        };
        content.Controls.Add(startup);
        content.Controls.Add(saveStatus);
        header.TabIndex = content.Controls.Count; // after the settings
        Controls.Add(content);
        foreach (Control handle in content.Controls.OfType<Label>().Concat<Control>([content, header, title]))
            handle.MouseDown += (_, mouse) =>
            {
                handle.Capture = false;
                Drag(mouse.Button);
            };
        CancelButton = close;

        radiusSlider.Value = FadeSettings.ToSlider(preferences.Multiplier, display);
        fullSlider.Value = (int)Math.Round(FadeSettings.ClampReach(preferences.FullyVisibleReach) * 100);
        smoothingSlider.Value = Math.Clamp((int)Math.Round(preferences.SmoothingMilliseconds / (double)FadeSettings.SmoothingStep),
            smoothingSlider.Minimum, smoothingSlider.Maximum);
        tailSlider.Value = Math.Clamp((int)Math.Round(preferences.TailMilliseconds / (double)FadeSettings.TailStep),
            tailSlider.Minimum, tailSlider.Maximum);
        idleSlider.Value = Math.Clamp((int)Math.Round(preferences.IdleFadeMilliseconds / (double)FadeSettings.IdleFadeStep),
            idleSlider.Minimum, idleSlider.Maximum);
        UpdateLabels();
        radiusSlider.ValueChanged += (_, _) =>
        {
            if (updatingDisplay)
                return;
            this.preferences = this.preferences with { Multiplier = FadeSettings.FromSlider(radiusSlider.Value, this.display) };
            Publish();
        };
        fullSlider.ValueChanged += (_, _) =>
        {
            this.preferences = this.preferences with { FullyVisibleReach = fullSlider.Value / 100.0 };
            Publish();
        };
        tailSlider.ValueChanged += (_, _) =>
        {
            this.preferences = this.preferences with { TailMilliseconds = tailSlider.Value * FadeSettings.TailStep };
            Publish();
        };
        smoothingSlider.ValueChanged += (_, _) =>
        {
            this.preferences = this.preferences with { SmoothingMilliseconds = smoothingSlider.Value * FadeSettings.SmoothingStep };
            Publish();
        };
        idleSlider.ValueChanged += (_, _) =>
        {
            this.preferences = this.preferences with { IdleFadeMilliseconds = idleSlider.Value * FadeSettings.IdleFadeStep };
            Publish();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams window = base.CreateParams;
            window.ClassStyle |= 0x20000; // CS_DROPSHADOW, as menus have
            return window;
        }
    }

    // There is no title bar, so every empty place moves the window.
    private void Drag(MouseButtons button)
    {
        if (button != MouseButtons.Left)
            return;
        var message = Message.Create(Handle, 0xA1, 2, 0); // WM_NCLBUTTONDOWN on HTCAPTION
        DefWndProc(ref message);
    }

    // The choice can also come from the tray menu.
    internal void ShowTheme(ThemeChoice choice)
    {
        preferences = preferences with { Theme = choice };
        theme.SelectedIndex = (int)choice;
        // Later, because it creates some controls anew, and the choice can come from inside one of them.
        if (IsHandleCreated)
            BeginInvoke(() => Restyle());
    }

    private void Restyle(bool always = false)
    {
        bool dark = AppTheme.IsDark(preferences.Theme);
        // A new style closes an open list; DropDownClosed comes back here.
        if (!always && (styledDark == dark || theme.DroppedDown))
            return;
        styledDark = dark;
        AppTheme.Apply(this, content, dark);
    }

    // Startup Apps in Windows can change it too.
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        startup.Checked = StartupApps.Enabled;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Restyle(always: true);
    }

    // Waiting is the reason the taskbar is with Windows for now, or null.
    internal void ShowTaskbarState(string? waiting)
    {
        taskbarWaiting = waiting;
        if (taskbarStatus is null || taskbarMode is null)
            return;
        taskbarStatus.Text = (TaskbarMode)taskbarMode.SelectedIndex switch
        {
            TaskbarMode.Off => "Windows controls the taskbar.",
            _ when waiting is not null => $"Windows has the taskbar for now: {waiting}.",
            _ when !preferences.FadeTaskbar => "Active for this session.",
            TaskbarMode.FollowCursor => "Fades around the cursor using your icon settings.",
            _ => "Fades evenly across the bar using your icon settings."
        };
    }

    internal void TaskbarStopped(string error)
    {
        if (taskbarMode is null || taskbarStatus is null)
            return;
        updatingTaskbar = true;
        taskbarMode.SelectedIndex = (int)preferences.Mode;
        updatingTaskbar = false;
        taskbarStatus.Text = error;
    }
    internal void UpdateDisplay(Size size)
    {
        if (display == size)
            return;
        display = size;
        updatingDisplay = true;
        radiusSlider.Value = FadeSettings.ToSlider(preferences.Multiplier, display);
        updatingDisplay = false;
        UpdateLabels();
    }

    private void Publish()
    {
        UpdateLabels();
        ShowSaved(change(preferences));
    }

    private void ShowSaved(bool saved)
    {
        saveStatus.Text = saved ? "" : "Windows could not save these settings.";
        saveStatus.Visible = !saved;
    }

    private void UpdateLabels()
    {
        double factor = FadeSettings.Clamp(preferences.Multiplier, display);
        FadeRadius radius = FadeSettings.Radius(factor, display, preferences.FullyVisibleReach);
        radiusValue.Text = $"{radius.Outer:N0} px ({factor:0.##}×)";
        fullValue.Text = preferences.FullyVisibleReach == 0 ? $"{radius.Full:N0} px (default reach)" : $"{radius.Full:N0} px";
        tailValue.Text = preferences.TailMilliseconds == 0 ? "Off" : $"{preferences.TailMilliseconds / 1000.0:0.0} s";
        smoothingValue.Text = preferences.SmoothingMilliseconds == 0 ? "Off" : $"{preferences.SmoothingMilliseconds / 1000.0:0.00} s";
        idleValue.Text = preferences.IdleFadeMilliseconds == 0 ? "Off" :
            $"{preferences.IdleFadeMilliseconds / 1000.0:0.0} s after {IdleFade.DelayMilliseconds / 1000} s without movement";
    }
}

