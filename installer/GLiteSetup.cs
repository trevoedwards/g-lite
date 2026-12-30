using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("G-Lite Setup")]
[assembly: AssemblyProduct("G-Lite")]
[assembly: AssemblyCompany("g-lite.org")]
[assembly: AssemblyVersion("0.1.31")]
[assembly: AssemblyFileVersion("0.1.31")]
[assembly: AssemblyInformationalVersion("0.1.31-beta")]

static class SetupProgram
{
    const string AppName = "G-Lite";
    const string ExeName = "GLite.exe";
    const string UninstallerName = "GLiteUninstall.exe";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GLite";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string VersionText = "0.1.31-beta";

    public static string InstallDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GLite"); }
    }

    public static string ExePath { get { return Path.Combine(InstallDir, ExeName); } }
    public static string UninstallerPath { get { return Path.Combine(InstallDir, UninstallerName); } }

    static string StartMenuShortcut
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", AppName + ".lnk"); }
    }

    static string DesktopShortcut
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        bool silent = false, uninstall = false, purge = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();
            if (arg == "/s" || arg == "--silent" || arg == "/silent") silent = true;
            else if (arg == "--uninstall" || arg == "/uninstall") uninstall = true;
            else if (arg == "--purge") purge = true;
        }

        if (uninstall)
        {
            if (silent) { RunUninstall(purge); return 0; }
            var confirm = MessageBox.Show(
                "Remove G-Lite from this PC?\nYour saved settings and backups will be kept.",
                "Uninstall G-Lite", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return 1;
            try
            {
                RunUninstall(purge);
                MessageBox.Show("G-Lite has been uninstalled.", "Uninstall G-Lite", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Couldn't uninstall G-Lite: " + ex.Message, "Uninstall G-Lite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        if (silent)
        {
            Install(true, false, true, false);
            return 0;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
        return 0;
    }

    static void StopRunning()
    {
        foreach (var process in Process.GetProcessesByName("GLite"))
        {
            using (process)
            {
                try
                {
                    if (process.CloseMainWindow())
                    {
                        if (process.WaitForExit(1500)) continue;
                    }
                    process.Kill();
                    process.WaitForExit(3000);
                }
                catch { }
            }
        }
    }

    public static void Install(bool startMenu, bool desktop, bool startup, bool launch)
    {
        StopRunning();
        Directory.CreateDirectory(InstallDir);

        string target = ExePath;
        string temp = target + ".new";
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(ExeName))
        {
            if (source == null) throw new InvalidOperationException("Embedded GLite.exe resource is missing.");
            using (var output = File.Create(temp)) source.CopyTo(output);
        }
        if (File.Exists(target)) File.Replace(temp, target, null, true);
        else File.Move(temp, target);

        string self = Application.ExecutablePath;
        string uninstaller = UninstallerPath;
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(uninstaller), StringComparison.OrdinalIgnoreCase))
            File.Copy(self, uninstaller, true);

        if (startMenu) CreateShortcut(StartMenuShortcut, target, InstallDir);
        else DeleteIfExists(StartMenuShortcut);

        if (desktop) CreateShortcut(DesktopShortcut, target, InstallDir);

        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        using (var approved = Registry.CurrentUser.CreateSubKey(ApprovedKey))
        {
            if (startup)
            {
                key.SetValue("GLite", "\"" + target + "\" --tray");
                approved.SetValue("GLite", new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            }
            else
            {
                key.DeleteValue("GLite", false);
                approved.DeleteValue("GLite", false);
            }
        }

        long sizeKb = new FileInfo(target).Length / 1024;
        using (var uninstallKey = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            uninstallKey.SetValue("DisplayName", AppName);
            uninstallKey.SetValue("DisplayVersion", VersionText);
            uninstallKey.SetValue("Publisher", "g-lite.org");
            uninstallKey.SetValue("DisplayIcon", target + ",0");
            uninstallKey.SetValue("InstallLocation", InstallDir);
            uninstallKey.SetValue("UninstallString", "\"" + uninstaller + "\" --uninstall");
            uninstallKey.SetValue("QuietUninstallString", "\"" + uninstaller + "\" --uninstall --silent");
            uninstallKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
            uninstallKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            uninstallKey.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
        }

        if (launch)
        {
            Process.Start(new ProcessStartInfo(target) { WorkingDirectory = InstallDir, UseShellExecute = true });
        }
    }

    static void RunUninstall(bool purge)
    {
        StopRunning();
        DeleteIfExists(StartMenuShortcut);
        DeleteIfExists(DesktopShortcut);

        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (key != null) key.DeleteValue("GLite", false);
        using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
            if (approved != null) approved.DeleteValue("GLite", false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);

        DeleteIfExists(ExePath);
        if (purge && Directory.Exists(InstallDir))
        {
            try
            {
                foreach (var file in Directory.GetFiles(InstallDir))
                    if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase))
                        DeleteIfExists(file);
            }
            catch { }
        }

        string self = Application.ExecutablePath;
        if (string.Equals(Path.GetFullPath(self), Path.GetFullPath(UninstallerPath), StringComparison.OrdinalIgnoreCase))
        {
            var info = new ProcessStartInfo("cmd.exe", "/c ping -n 2 127.0.0.1 >nul & del /f /q \"" + self + "\"")
            {
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            };
            Process.Start(info);
        }
    }

    static void DeleteIfExists(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    static void CreateShortcut(string shortcutPath, string targetPath, string workingDir)
    {
        string dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        Type shellType = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(shellType);
        object shortcut = null;
        try
        {
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath + ",0" });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "G-Lite Logitech device control" });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            if (shortcut != null) Marshal.ReleaseComObject(shortcut);
            Marshal.ReleaseComObject(shell);
        }
    }

    class SetupForm : Form
    {
        readonly CheckBox startMenuBox, desktopBox, startupBox, launchBox;
        readonly Button installButton;
        readonly Label statusLabel;

        public SetupForm()
        {
            Text = "G-Lite Setup";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(440, 290);
            BackColor = Color.FromArgb(28, 28, 28);
            ForeColor = Color.FromArgb(232, 232, 232);
            Font = new Font("Segoe UI", 9.5f);

            var title = new Label
            {
                Text = "Install G-Lite " + VersionText,
                Font = new Font("Segoe UI Semibold", 14f),
                ForeColor = Color.FromArgb(232, 232, 232),
                Location = new Point(24, 20),
                AutoSize = true
            };
            var dest = new Label
            {
                Text = "Folder: " + InstallDir,
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(163, 163, 163),
                Location = new Point(26, 52),
                Size = new Size(390, 20),
                AutoEllipsis = true
            };

            startMenuBox = Option("Create Start Menu shortcut", 90, true);
            desktopBox = Option("Create Desktop shortcut", 118, false);
            startupBox = Option("Run G-Lite on Windows startup (in tray)", 146, true);
            launchBox = Option("Launch G-Lite when finished", 174, true);

            statusLabel = new Label
            {
                Text = "Per-user install (no administrator prompt required).",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(163, 163, 163),
                Location = new Point(26, 210),
                Size = new Size(290, 36)
            };

            installButton = new Button
            {
                Text = "Install",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(63, 169, 138),
                ForeColor = Color.FromArgb(12, 26, 21),
                Font = new Font("Segoe UI Semibold", 9.5f),
                Size = new Size(104, 34),
                Location = new Point(312, 230),
                Cursor = Cursors.Hand
            };
            installButton.FlatAppearance.BorderSize = 0;
            installButton.Click += OnInstallClick;

            var cancelButton = new Button
            {
                Text = "Cancel",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(43, 43, 43),
                ForeColor = Color.FromArgb(232, 232, 232),
                Size = new Size(88, 34),
                Location = new Point(214, 230),
                DialogResult = DialogResult.Cancel,
                Cursor = Cursors.Hand
            };
            cancelButton.FlatAppearance.BorderColor = Color.FromArgb(58, 58, 58);

            Controls.AddRange(new Control[] { title, dest, startMenuBox, desktopBox, startupBox, launchBox, statusLabel, installButton, cancelButton });
            AcceptButton = installButton;
            CancelButton = cancelButton;
        }

        CheckBox Option(string text, int top, bool checkedByDefault)
        {
            return new CheckBox
            {
                Text = text,
                Checked = checkedByDefault,
                Location = new Point(26, top),
                AutoSize = true,
                ForeColor = Color.FromArgb(232, 232, 232),
                BackColor = Color.FromArgb(28, 28, 28)
            };
        }

        void OnInstallClick(object sender, EventArgs e)
        {
            installButton.Enabled = false;
            statusLabel.Text = "Installing G-Lite...";
            bool startMenu = startMenuBox.Checked, desktop = desktopBox.Checked, startup = startupBox.Checked, launch = launchBox.Checked;
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                try { Install(startMenu, desktop, startup, launch); }
                catch (Exception ex) { error = ex.Message; }
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke((Action)(() =>
                {
                    if (error != null)
                    {
                        statusLabel.ForeColor = Color.FromArgb(229, 83, 75);
                        statusLabel.Text = "Failed: " + error;
                        installButton.Enabled = true;
                        return;
                    }
                    Close();
                }));
            });
        }
    }
}
