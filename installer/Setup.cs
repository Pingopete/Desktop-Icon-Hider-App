// The setup program. Built with the C# compiler that is part of Windows, so it runs on any Windows 10
// and is limited to C# 5. It carries the MSI and does what that cannot: close the running copy, then start the new one.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class Setup
{
    private const string Product = "Desktop Icon Hider";
    private const string Instance = @"Local\DesktopIconHider";
    private const string UpgradeCode = "{31203541-1316-4FE9-BB43-51A326D81E4B}";
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Desktop Icon Hider");
    private static readonly string App = Path.Combine(Folder, "DesktopIconHider.exe");
    private static readonly Version Own = Assembly.GetExecutingAssembly().GetName().Version;

    private sealed class SetupException : Exception
    {
        internal SetupException(string message) : base(message) { }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        SetDefaultDllDirectories(0x800); // System32 only: a downloads folder can hold a DLL with the name of a Windows one.
        bool quiet = args.Any(arg => arg.Equals("/quiet", StringComparison.OrdinalIgnoreCase));
        if (quiet)
        {
            try { Install(); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var window = new SetupWindow())
            Application.Run(window);
        return Environment.ExitCode;
    }

    // Null when it is not installed.
    private static Version InstalledVersion()
    {
        Version newest = null;
        for (uint index = 0; ; index++)
        {
            var product = new StringBuilder(39);
            if (MsiEnumRelatedProductsW(UpgradeCode, 0, index, product) != 0)
                return newest;
            var text = new StringBuilder(64);
            int length = text.Capacity;
            Version version;
            if (MsiGetProductInfoW(product.ToString(), "VersionString", text, ref length) == 0 &&
                Version.TryParse(text.ToString(), out version) && (newest == null || version > newest))
                newest = version;
        }
    }

    private static void Install()
    {
        if (!Environment.Is64BitOperatingSystem || Environment.OSVersion.Version.Major < 10)
            throw new SetupException(Product + " needs 64-bit Windows 10 or later.");
        string owner = SessionUser();
        if (owner.Length > 0 && !owner.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase))
            throw new SetupException("This would install it for " + Environment.UserName + " instead of " + owner +
                ". Run the setup normally, not as administrator.");
        Version installed = InstalledVersion();
        if (installed != null && installed > new Version(Own.Major, Own.Minor, Own.Build))
            throw new SetupException("A newer version (" + installed + ") is already installed.");

        string work = Path.Combine(Path.GetTempPath(), "DesktopIconHider-" + Guid.NewGuid().ToString("N"));
        string log = Path.Combine(Path.GetTempPath(), "DesktopIconHider-setup.log");
        Directory.CreateDirectory(work);
        bool closed = false;
        try
        {
            string package = Path.Combine(work, "DesktopIconHider.msi");
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopIconHider.msi"))
            using (FileStream target = File.Create(package))
                source.CopyTo(target);
            closed = CloseRunningCopy();
            // Installing the same version again repairs it.
            string repair = MsiQueryProductStateW(ProductInfo.Code) == 5 ? " REINSTALL=ALL REINSTALLMODE=amus" : "";
            string arguments = "/i \"" + package + "\" /qn /norestart /l*v \"" + log +
                "\" REBOOT=ReallySuppress MSIRESTARTMANAGERCONTROL=Disable" + repair;
            int code = 0;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                using (Process run = Process.Start(new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "msiexec.exe"), arguments) { UseShellExecute = false }))
                {
                    run.WaitForExit();
                    code = run.ExitCode;
                }
                if (code != 1618) // another installation is running
                    break;
                Thread.Sleep(5000);
            }
            if (code == 1618)
                throw new SetupException("Windows is busy with another installation. Try again when it has finished.");
            if (code != 0 && code != 3010)
                throw new SetupException("Windows could not install it (code " + code + ").\nDetails: " + log);
            if (!File.Exists(App))
                throw new SetupException("The installed app is missing.\nDetails: " + log);
        }
        catch
        {
            // Windows has put the previous version back.
            if (closed && File.Exists(App))
            {
                try { Start(); }
                catch (Exception) { }
            }
            throw;
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try { File.Delete(log); }
        catch (IOException) { }
        Start();
    }

    // The same path as Exit in the tray menu, so the icons and the taskbar are back before files are replaced.
    private static bool CloseRunningCopy()
    {
        bool closed = false;
        const string manual = "Desktop Icon Hider is still running. Choose Exit in its tray menu, then try again.";
        try
        {
            Mutex running;
            if (Mutex.TryOpenExisting(Instance, out running))
            {
                using (running)
                {
                    EventWaitHandle request;
                    if (!EventWaitHandle.TryOpenExisting(Instance + ".Exit", out request))
                        throw new SetupException(manual);
                    using (request)
                        request.Set();
                    try
                    {
                        if (!running.WaitOne(20000))
                            throw new SetupException(manual);
                    }
                    catch (AbandonedMutexException) { } // Expected: the app ends while it owns the mutex.
                    running.ReleaseMutex();
                    closed = true;
                }
            }
        }
        catch (UnauthorizedAccessException) { throw new SetupException(manual); } // started as administrator

        // The process that restores the taskbar ends a moment later.
        int session = Process.GetCurrentProcess().SessionId;
        for (int i = 0; i < 100; i++)
        {
            Process[] left = Process.GetProcessesByName("DesktopIconHider");
            bool any = left.Any(process => process.SessionId == session);
            foreach (Process process in left)
                process.Dispose();
            if (!any)
                return closed;
            Thread.Sleep(100);
        }
        throw new SetupException(manual);
    }

    // Explorer starts it, so that it never runs as administrator because the setup did.
    private static void Start()
    {
        Process.Start(new ProcessStartInfo(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + App + "\"") { UseShellExecute = false }).Dispose();
        for (int i = 0; i < 150; i++)
        {
            Mutex running;
            if (Mutex.TryOpenExisting(Instance, out running))
            {
                running.Dispose();
                return;
            }
            Thread.Sleep(100);
        }
        throw new SetupException("It is installed, but did not start. Open Desktop Icon Hider from the Start menu.");
    }

    private sealed class SetupWindow : Form
    {
        private readonly Label title = new Label();
        private readonly Label text = new Label();
        private readonly ProgressBar progress = new ProgressBar();
        private readonly Button action = new Button();
        private readonly Button cancel = new Button();
        private bool busy, done;

        internal SetupWindow()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(460, 232);
            Font = new Font("Segoe UI", 9.75f);
            BackColor = Color.White;
            ForeColor = Color.FromArgb(32, 32, 32);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Text = Product + " Setup";
            using (Stream icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopIconHider.ico"))
                Icon = new Icon(icon);

            var picture = new PictureBox { Bounds = new Rectangle(24, 24, 48, 48), SizeMode = PictureBoxSizeMode.Zoom };
            using (Stream icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopIconHider.ico"))
                picture.Image = LargestPicture(icon);
            title.SetBounds(88, 22, 350, 28);
            title.Font = new Font("Segoe UI Semibold", 14f);
            text.SetBounds(90, 58, 346, 84);
            progress.SetBounds(90, 146, 346, 8);
            progress.Style = ProgressBarStyle.Marquee;
            progress.Visible = false;
            var footer = new Panel { Bounds = new Rectangle(0, 176, 460, 56), BackColor = Color.FromArgb(243, 243, 243) };
            action.SetBounds(244, 13, 94, 30);
            cancel.SetBounds(346, 13, 94, 30);
            action.FlatStyle = cancel.FlatStyle = FlatStyle.System;
            cancel.Text = "Cancel";
            footer.Controls.AddRange(new Control[] { action, cancel });
            Controls.AddRange(new Control[] { picture, title, text, progress, footer });
            AcceptButton = action;
            CancelButton = cancel;
            ResumeLayout(true);

            string own = Own.Major + "." + Own.Minor + "." + Own.Build;
            title.Text = Product + " " + own;
            Version installed = InstalledVersion();
            action.Text = installed == null ? "Install" : installed == new Version(own) ? "Repair" : "Update";
            text.Text = (installed == null ? "Fades your desktop icons and taskbar until your mouse comes near them." :
                "Version " + installed + " is installed. Your settings are kept.") +
                "\n\nIt installs for your account only and starts with Windows. You can turn that off in its Settings.";
            action.Click += (sender, e) => { if (done) Close(); else Begin(); };
            cancel.Click += (sender, e) => Close();
            Environment.ExitCode = 2; // closed without installing
        }

        // Icon.ToBitmap fails on the PNG pictures inside an icon file, so this reads the largest one itself.
        private static Image LargestPicture(Stream icon)
        {
            var reader = new BinaryReader(icon);
            byte[] file = reader.ReadBytes((int)icon.Length);
            int best = 0, bestSize = 0;
            for (int i = 0; i < BitConverter.ToUInt16(file, 4); i++)
            {
                int entry = 6 + 16 * i, start = BitConverter.ToInt32(file, entry + 12);
                int size = file[entry] == 0 ? 256 : file[entry];
                if (size > bestSize && file[start] == 0x89 && file[start + 1] == 'P')
                {
                    best = entry;
                    bestSize = size;
                }
            }
            if (bestSize == 0)
                return null;
            using (var picture = new MemoryStream(file, BitConverter.ToInt32(file, best + 12), BitConverter.ToInt32(file, best + 8)))
            using (Image image = Image.FromStream(picture))
                return new Bitmap(image);
        }

        private void Begin()
        {
            busy = true;
            action.Enabled = cancel.Enabled = false;
            text.Text = "Installing…";
            progress.Visible = true;
            var work = new Thread(() =>
            {
                string problem = null;
                try { Install(); }
                catch (Exception error) { problem = error.Message; }
                BeginInvoke(new Action(() => Finish(problem)));
            });
            work.IsBackground = false; // never stop halfway
            work.Start();
        }

        private void Finish(string problem)
        {
            busy = false;
            progress.Visible = false;
            action.Enabled = cancel.Enabled = true;
            Environment.ExitCode = problem == null ? 0 : 1;
            if (problem != null)
            {
                text.Text = problem;
                action.Text = "Try again";
                return;
            }
            done = true;
            text.Text = "It's installed and running.\n\nLook for its icon next to the clock (it may be behind the small arrow). Double-click it for Settings.";
            action.Text = "Close";
            cancel.Visible = false;
            action.Left = cancel.Left;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            e.Cancel = busy;
            base.OnFormClosing(e);
        }
    }

    // The user whose desktop this is, or nothing when Windows does not say.
    private static string SessionUser()
    {
        IntPtr name;
        int bytes;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 5, out name, out bytes))
            return "";
        try { return Marshal.PtrToStringUni(name) ?? ""; }
        finally { WTSFreeMemory(name); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int kind, out IntPtr value, out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr value);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProductsW(string upgradeCode, uint reserved, uint index, StringBuilder product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoW(string product, string property, StringBuilder value, ref int length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductStateW(string product);
}
