using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopIconHider;

internal enum ThemeChoice { Windows, Light, Dark }

// Colors for the tray menu and the settings window. Light keeps the standard Windows look.
internal static class AppTheme
{
    internal static readonly Color Back = Color.FromArgb(32, 32, 32);
    internal static readonly Color Field = Color.FromArgb(51, 51, 51);
    internal static readonly Color Border = Color.FromArgb(96, 96, 96);
    internal static readonly Color Hover = Color.FromArgb(65, 65, 65);
    internal static readonly Color Text = Color.FromArgb(240, 240, 240);
    internal static readonly Color Muted = Color.FromArgb(160, 160, 160);
    internal static readonly Color Accent = Color.FromArgb(0, 120, 215);

    internal static bool IsDark(ThemeChoice choice) => !SystemInformation.HighContrast &&
        (choice == ThemeChoice.Dark || choice == ThemeChoice.Windows && WindowsIsDark());

    // Settings, Personalization, Colors: the mode for apps.
    private static bool WindowsIsDark()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static void Apply(ContextMenuStrip menu, bool dark)
    {
        if (menu.Renderer is DarkMenu != dark)
            Style(menu, dark);

        static void Style(ToolStripDropDown strip, bool dark)
        {
            if (dark)
                strip.Renderer = new DarkMenu();
            else
                strip.RenderMode = ToolStripRenderMode.ManagerRenderMode;
            strip.BackColor = dark ? Back : Color.Empty;
            strip.ForeColor = dark ? Text : Color.Empty;
            foreach (ToolStripMenuItem item in strip.Items.OfType<ToolStripMenuItem>())
                if (item.HasDropDownItems)
                    Style(item.DropDown, dark);
        }
    }

    // The form itself only shows as a thin line around its content, like the edge of the menu.
    internal static void Apply(Form form, Control content, bool dark)
    {
        form.BackColor = dark ? Border : SystemColors.ControlDark;
        form.ForeColor = dark ? Text : Control.DefaultForeColor;
        content.BackColor = dark ? Back : Control.DefaultBackColor;
        Style(content.Controls, dark);

        static void Style(Control.ControlCollection controls, bool dark)
        {
            foreach (Control control in controls)
            {
                switch (control)
                {
                    case IThemed themed:
                        themed.Dark = dark;
                        break;
                }
                Style(control.Controls, dark);
            }
        }
    }

    internal static void DrawLines(Graphics graphics, Color color, float width, params PointF[] points)
    {
        var before = graphics.SmoothingMode;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var pen = new Pen(color, width))
            graphics.DrawLines(pen, points);
        graphics.SmoothingMode = before;
    }

    private sealed class DarkMenu() : ToolStripProfessionalRenderer(new DarkColors())
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // The base class always draws disabled text in the light theme's gray.
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? Text : Muted, e.TextFormat);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Text;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // The standard tick is black.
            Rectangle area = e.ImageRectangle;
            float unit = area.Height / 16f;
            DrawLines(e.Graphics, Text, 1.6f * unit, new(area.X + 3.5f * unit, area.Y + 8.5f * unit),
                new(area.X + 6.5f * unit, area.Y + 11.5f * unit), new(area.X + 12.5f * unit, area.Y + 4.5f * unit));
        }
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Back;
        public override Color ImageMarginGradientBegin => Back;
        public override Color ImageMarginGradientMiddle => Back;
        public override Color ImageMarginGradientEnd => Back;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Back;
    }
}

// Windows 10 has no dark version of these controls for desktop apps.
internal interface IThemed
{
    bool Dark { set; }
}

// A square with an X, in place of the title bar's own.
internal sealed class CloseButton : Button, IThemed
{
    private bool dark, hot;

    internal CloseButton()
    {
        AccessibleName = "Close";
        Size = new Size(26, 26);
    }

    public bool Dark
    {
        set
        {
            dark = value;
            Invalidate();
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        hot = true;
        base.OnMouseEnter(e);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hot = false;
        base.OnMouseLeave(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(hot ? dark ? AppTheme.Hover : SystemColors.ControlLight : dark ? AppTheme.Field : SystemColors.Control);
        using (var edge = new Pen(Focused && ShowFocusCues ? AppTheme.Accent : dark ? AppTheme.Border : SystemColors.ControlDark))
            e.Graphics.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
        float unit = DeviceDpi / 96f, x = (Width - 1) / 2f, y = (Height - 1) / 2f, arm = 4.5f * unit;
        Color ink = dark ? AppTheme.Text : SystemColors.ControlText;
        AppTheme.DrawLines(e.Graphics, ink, 1.4f * unit, new(x - arm, y - arm), new(x + arm, y + arm));
        AppTheme.DrawLines(e.Graphics, ink, 1.4f * unit, new(x - arm, y + arm), new(x + arm, y - arm));
    }
}

internal sealed class ThemedCheckBox : CheckBox, IThemed
{
    private bool dark;

    public bool Dark
    {
        set
        {
            dark = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!dark)
        {
            base.OnPaint(e);
            return;
        }
        e.Graphics.Clear(BackColor);
        float unit = DeviceDpi / 96f;
        int side = (int)Math.Round(13 * unit), top = (Height - side) / 2;
        bool hot = ClientRectangle.Contains(PointToClient(MousePosition));
        using (var fill = new SolidBrush(Checked ? AppTheme.Accent : hot ? AppTheme.Hover : AppTheme.Field))
            e.Graphics.FillRectangle(fill, 0, top, side, side);
        using (var edge = new Pen(Checked ? AppTheme.Accent : AppTheme.Muted))
            e.Graphics.DrawRectangle(edge, 0, top, side - 1, side - 1);
        if (Checked)
            AppTheme.DrawLines(e.Graphics, Color.White, 1.6f * unit, new(2.5f * unit, top + 6.5f * unit),
                new(5.2f * unit, top + 9.2f * unit), new(10.3f * unit, top + 3.6f * unit));
        int left = side + (int)Math.Round(4 * unit);
        var label = new Rectangle(left, 0, Width - left, Height);
        TextRenderer.DrawText(e.Graphics, Text, Font, label, ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, label, ForeColor, BackColor);
    }
}

internal sealed class ThemedComboBox : ComboBox, IThemed
{
    private bool dark;

    public bool Dark
    {
        set
        {
            if (dark == value)
                return;
            dark = value;
            BackColor = dark ? AppTheme.Field : Color.Empty;
            ForeColor = dark ? AppTheme.Text : Color.Empty;
            // Otherwise Windows paints a changed selection in its own colors, outside of WM_PAINT.
            DrawMode = dark ? DrawMode.OwnerDrawFixed : DrawMode.Normal;
            if (dark)
                ItemHeight = RowHeight;
            Invalidate();
        }
    }

    private int RowHeight => TextRenderer.MeasureText("0", Font).Height + 2;

    // Owner-drawn lists keep their height when the font changes, as on a monitor with another scale.
    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (dark)
            ItemHeight = RowHeight;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        bool field = (e.State & DrawItemState.ComboBoxEdit) != 0, selected = !field && (e.State & DrawItemState.Selected) != 0;
        using (var fill = new SolidBrush(selected ? AppTheme.Accent : AppTheme.Field))
            e.Graphics.FillRectangle(fill, e.Bounds);
        if (e.Index >= 0)
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, e.Bounds, AppTheme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void WndProc(ref Message message)
    {
        const int paint = 0x0F, print = 0x317;
        base.WndProc(ref message);
        if (!dark || message.Msg is not (paint or print))
            return;
        // Over the frame and arrow that Windows just drew.
        using Graphics graphics = message.WParam == 0 ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(message.WParam);
        using (var fill = new SolidBrush(AppTheme.Field))
            graphics.FillRectangle(fill, ClientRectangle);
        using (var edge = new Pen(Focused ? AppTheme.Accent : AppTheme.Border))
            graphics.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
        float unit = DeviceDpi / 96f, x = Width - 10 * unit, y = Height / 2f;
        AppTheme.DrawLines(graphics, AppTheme.Text, 1.2f * unit, new(x - 4 * unit, y - 2 * unit), new(x, y + 2 * unit), new(x + 4 * unit, y - 2 * unit));
        var label = Rectangle.FromLTRB((int)(3 * unit), 0, (int)(Width - 18 * unit), Height);
        TextRenderer.DrawText(graphics, Text, Font, label, AppTheme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class ThemedTrackBar : TrackBar, IThemed
{
    private bool dark;

    public bool Dark
    {
        set
        {
            if (dark == value)
                return;
            dark = value;
            if (IsHandleCreated)
                RecreateHandle(); // Windows keeps its finished picture of the slider
        }
    }

    protected override void WndProc(ref Message message)
    {
        const int reflectedNotify = 0x204E, customDraw = -12, beforePaint = 1, beforeItem = 0x10001, groove = 3;
        if (dark && message.Msg == reflectedNotify && Marshal.PtrToStructure<CustomDraw>(message.LParam) is { Code: customDraw } draw)
        {
            if (draw.Stage == beforePaint)
            {
                message.Result = 0x20; // CDRF_NOTIFYITEMDRAW
                return;
            }
            if (draw.Stage == beforeItem && draw.Item == groove)
            {
                using Graphics graphics = Graphics.FromHdc(draw.Context);
                using var fill = new SolidBrush(AppTheme.Border);
                graphics.FillRectangle(fill, Rectangle.FromLTRB(draw.Left, draw.Top, draw.Right, draw.Bottom));
                message.Result = 4; // CDRF_SKIPDEFAULT
                return;
            }
        }
        base.WndProc(ref message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CustomDraw
    {
        internal nint Window, Id;
        internal int Code;
        private int unused; // NMHDR ends on 8 bytes
        internal int Stage;
        internal nint Context;
        internal int Left, Top, Right, Bottom;
        internal nint Item;
        internal uint State;
        internal nint Data;
    }
}
