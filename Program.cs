using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    private const uint SdcApply = 0x00000080;
    private const uint SdcTopologyInternal = 0x00000001;
    private const uint SdcTopologyClone = 0x00000002;
    private const uint SdcTopologyExtend = 0x00000004;
    private const uint SdcTopologyExternal = 0x00000008;
    private const int ErrorAccessDenied = 5;
    private const int ErrorGenFailure = 31;
    private const string StartupShortcutDescription = "LockDisplaySwitcher managed startup shortcut";

    private enum DisplayAction
    {
        None = 0,
        Internal = 1,
        Clone = 2,
        Extend = 3,
        External = 4
    }

    private sealed class AppSettings
    {
        public bool Enabled = true;
        public DisplayAction LockAction = DisplayAction.External;
        public DisplayAction UnlockAction = DisplayAction.Extend;

        public AppSettings Copy()
        {
            return new AppSettings
            {
                Enabled = Enabled,
                LockAction = LockAction,
                UnlockAction = UnlockAction
            };
        }
    }

    private static readonly object SwitchLock = new object();
    private static readonly object LogLock = new object();
    private static readonly object SettingsLock = new object();
    private static int operationGeneration;
    private static AppSettings settings = new AppSettings();
    private static Icon applicationIcon;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        IntPtr pathArray,
        uint numModeInfoArrayElements,
        IntPtr modeInfoArray,
        uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr windowHandle, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr windowHandle);

    private static string LogPath
    {
        get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "switch.log"); }
    }

    private static string SettingsPath
    {
        get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini"); }
    }

    private static string StartupShortcutPath
    {
        get
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "LockDisplaySwitcher.lnk");
        }
    }

    [STAThread]
    private static void Main()
    {
        bool createdNew;
        using (Mutex instanceMutex = new Mutex(true, "Local\\LockDisplaySwitcher.Tray", out createdNew))
        {
            if (!createdNew)
            {
                return;
            }

            settings = LoadSettings();
            applicationIcon = LoadApplicationIcon();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            try
            {
                bool startMinimized = Array.Exists(
                    Environment.GetCommandLineArgs(),
                    delegate(string argument)
                    {
                        return string.Equals(argument, "--minimized", StringComparison.OrdinalIgnoreCase);
                    });
                Application.Run(new MainForm(startMinimized));
            }
            catch (Exception ex)
            {
                WriteLog("startup error: " + ex);
                MessageBox.Show(
                    "程序启动失败。详细信息已写入 switch.log（若该文件夹可写）。\r\n\r\n" + ex.Message,
                    "LockDisplaySwitcher",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }

    private static Icon LoadApplicationIcon()
    {
        try
        {
            Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("LockDisplaySwitcher.icon.ico");
            if (stream != null)
            {
                using (stream)
                {
                    return new Icon(stream);
                }
            }
        }
        catch (Exception ex)
        {
            WriteLog("icon load error: " + ex.Message);
        }

        return SystemIcons.Application;
    }

    private static AppSettings LoadSettings()
    {
        AppSettings loaded = new AppSettings();
        if (!File.Exists(SettingsPath))
        {
            return loaded;
        }

        try
        {
            string[] lines = File.ReadAllLines(SettingsPath, Encoding.UTF8);
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                string[] pair = trimmed.Split(new char[] { '=' }, 2);
                if (pair.Length != 2)
                {
                    continue;
                }

                string key = pair[0].Trim();
                string value = pair[1].Trim();
                if (string.Equals(key, "enabled", StringComparison.OrdinalIgnoreCase))
                {
                    bool parsed;
                    if (bool.TryParse(value, out parsed))
                    {
                        loaded.Enabled = parsed;
                    }
                }
                else if (string.Equals(key, "lockAction", StringComparison.OrdinalIgnoreCase))
                {
                    loaded.LockAction = ParseAction(value, loaded.LockAction);
                }
                else if (string.Equals(key, "unlockAction", StringComparison.OrdinalIgnoreCase))
                {
                    loaded.UnlockAction = ParseAction(value, loaded.UnlockAction);
                }
            }
        }
        catch (Exception ex)
        {
            WriteLog("settings load error: " + ex.Message);
        }

        return loaded;
    }

    private static DisplayAction ParseAction(string value, DisplayAction fallback)
    {
        DisplayAction parsed;
        if (Enum.TryParse<DisplayAction>(value, true, out parsed) &&
            Enum.IsDefined(typeof(DisplayAction), parsed))
        {
            return parsed;
        }
        return fallback;
    }

    private static AppSettings SnapshotSettings()
    {
        lock (SettingsLock)
        {
            return settings.Copy();
        }
    }

    private static bool StoreSettings(AppSettings replacement)
    {
        lock (SettingsLock)
        {
            settings = replacement.Copy();
        }
        Interlocked.Increment(ref operationGeneration);

        try
        {
            string contents = string.Format(
                "enabled={0}{3}lockAction={1}{3}unlockAction={2}{3}",
                replacement.Enabled.ToString().ToLowerInvariant(),
                replacement.LockAction,
                replacement.UnlockAction,
                Environment.NewLine);
            File.WriteAllText(SettingsPath, contents, new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("settings save error: " + ex.Message);
            return false;
        }
    }

    private static void HandleSessionChange(bool unlocking)
    {
        AppSettings current = SnapshotSettings();
        if (!current.Enabled)
        {
            WriteLog((unlocking ? "unlock" : "lock") + " ignored; automatic switching is disabled");
            return;
        }

        QueueSwitch(
            unlocking ? current.UnlockAction : current.LockAction,
            unlocking ? "unlock" : "lock",
            unlocking ? 750 : 200);
    }

    private static void QueueSwitch(DisplayAction action, string reason, int initialDelay)
    {
        if (action == DisplayAction.None)
        {
            WriteLog(reason + " skipped; action is set to do nothing");
            return;
        }

        uint topology;
        if (!TryGetTopologyFlag(action, out topology))
        {
            WriteLog(reason + " skipped; unknown display action=" + action);
            return;
        }

        int generation = Interlocked.Increment(ref operationGeneration);
        ThreadPool.QueueUserWorkItem(delegate
        {
            if (initialDelay > 0)
            {
                Thread.Sleep(initialDelay);
            }

            int[] retryDelays = new int[] { 0, 400, 800 };
            for (int i = 0; i < retryDelays.Length; i++)
            {
                if (!IsCurrentOperation(generation))
                {
                    return;
                }

                if (retryDelays[i] > 0)
                {
                    Thread.Sleep(retryDelays[i]);
                }

                if (!IsCurrentOperation(generation))
                {
                    return;
                }

                int result;
                try
                {
                    lock (SwitchLock)
                    {
                        if (!IsCurrentOperation(generation))
                        {
                            return;
                        }

                        result = SetDisplayConfig(
                            0,
                            IntPtr.Zero,
                            0,
                            IntPtr.Zero,
                            SdcApply | topology);
                    }
                }
                catch (Exception ex)
                {
                    WriteLog(reason + " -> " + ActionLabel(action) + "; exception=" + ex);
                    return;
                }

                WriteLog(string.Format(
                    "{0} -> {1}; attempt={2}; result={3} (0x{4:X8})",
                    reason,
                    ActionLabel(action),
                    i + 1,
                    result,
                    unchecked((uint)result)));

                if (result == 0)
                {
                    return;
                }

                if (result != ErrorAccessDenied && result != ErrorGenFailure)
                {
                    return;
                }
            }
        });
    }

    private static bool TryGetTopologyFlag(DisplayAction action, out uint topology)
    {
        switch (action)
        {
            case DisplayAction.Internal:
                topology = SdcTopologyInternal;
                return true;
            case DisplayAction.Clone:
                topology = SdcTopologyClone;
                return true;
            case DisplayAction.Extend:
                topology = SdcTopologyExtend;
                return true;
            case DisplayAction.External:
                topology = SdcTopologyExternal;
                return true;
            default:
                topology = 0;
                return false;
        }
    }

    private static bool IsCurrentOperation(int generation)
    {
        return Interlocked.CompareExchange(ref operationGeneration, 0, 0) == generation;
    }

    private static string ActionLabel(DisplayAction action)
    {
        switch (action)
        {
            case DisplayAction.Internal: return "仅内置屏幕";
            case DisplayAction.Clone: return "复制屏幕";
            case DisplayAction.Extend: return "扩展屏幕";
            case DisplayAction.External: return "仅外接屏幕";
            default: return "不执行";
        }
    }

    private static void WriteLog(string message)
    {
        try
        {
            lock (LogLock)
            {
                FileInfo info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 262144)
                {
                    string oldPath = LogPath + ".old";
                    if (File.Exists(oldPath))
                    {
                        File.Delete(oldPath);
                    }
                    File.Move(LogPath, oldPath);
                }

                File.AppendAllText(
                    LogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " +
                    message + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must not prevent a display change.
        }
    }

    private static string[] ActionLabels()
    {
        return new string[] { "不执行", "仅内置屏幕", "复制屏幕", "扩展屏幕", "仅外接屏幕" };
    }

    private static bool IsStartupEnabled()
    {
        string shortcut = StartupShortcutPath;
        if (!File.Exists(shortcut))
        {
            return false;
        }

        try
        {
            return string.Equals(
                GetShortcutProperty(shortcut, "TargetPath"),
                Application.ExecutablePath,
                StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    GetShortcutProperty(shortcut, "Description"),
                    StartupShortcutDescription,
                    StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void SetStartupEnabled(bool enabled)
    {
        string shortcutPath = StartupShortcutPath;
        string executablePath = Application.ExecutablePath;

        if (enabled)
        {
            if (File.Exists(shortcutPath))
            {
                string existingDescription = GetShortcutProperty(shortcutPath, "Description");
                string existingTarget = GetShortcutProperty(shortcutPath, "TargetPath");
                if (string.Equals(existingTarget, executablePath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existingDescription, StartupShortcutDescription, StringComparison.Ordinal))
                {
                    return;
                }

                if (!string.Equals(existingDescription, StartupShortcutDescription, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "启动文件夹已有同名快捷方式，程序没有覆盖它：" + shortcutPath);
                }
            }

            CreateStartupShortcut(shortcutPath, executablePath);
            return;
        }

        if (File.Exists(shortcutPath) &&
            string.Equals(
                GetShortcutProperty(shortcutPath, "Description"),
                StartupShortcutDescription,
                StringComparison.Ordinal))
        {
            File.Delete(shortcutPath);
        }
    }

    private static string GetShortcutProperty(string shortcutPath, string propertyName)
    {
        Type shellType = Type.GetTypeFromProgID("WScript.Shell", true);
        object shell = Activator.CreateInstance(shellType);
        object shortcut = null;
        try
        {
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { shortcutPath });
            object value = shortcut.GetType().InvokeMember(
                propertyName,
                BindingFlags.GetProperty,
                null,
                shortcut,
                null);
            return Convert.ToString(value);
        }
        finally
        {
            ReleaseComObject(shortcut);
            ReleaseComObject(shell);
        }
    }

    private static void CreateStartupShortcut(string shortcutPath, string executablePath)
    {
        Type shellType = Type.GetTypeFromProgID("WScript.Shell", true);
        object shell = Activator.CreateInstance(shellType);
        object shortcut = null;
        try
        {
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { shortcutPath });
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { executablePath });
            shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "--minimized" });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(executablePath) });
            shortcutType.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, shortcut, new object[] { 7 });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { StartupShortcutDescription });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, new object[0]);
        }
        finally
        {
            ReleaseComObject(shortcut);
            ReleaseComObject(shell);
        }
    }

    private static void ReleaseComObject(object value)
    {
        if (value != null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    private sealed class MainForm : Form
    {
        private const int WmWtsSessionChange = 0x02B1;
        private const int WtsSessionLock = 0x7;
        private const int WtsSessionUnlock = 0x8;
        private const uint NotifyForThisSession = 0;

        private readonly CheckBox masterSwitch;
        private readonly ComboBox lockActionCombo;
        private readonly ComboBox unlockActionCombo;
        private readonly Label statusLabel;
        private readonly NotifyIcon trayIcon;
        private readonly ContextMenuStrip trayMenu;
        private readonly ToolStripMenuItem masterMenuItem;
        private bool initializing;
        private bool exitRequested;
        private bool sessionRegistered;

        public MainForm(bool startMinimized)
        {
            Text = "LockDisplaySwitcher";
            Icon = applicationIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(500, 285);
            MaximizeBox = false;

            Label intro = new Label
            {
                AutoSize = false,
                Location = new Point(20, 16),
                Size = new Size(460, 38),
                Text = "分别设置工作站锁定与解锁时的显示布局操作。设置会自动保存。"
            };
            Controls.Add(intro);

            initializing = true;
            AppSettings initial = SnapshotSettings();

            masterSwitch = new CheckBox
            {
                AutoSize = true,
                Location = new Point(22, 63),
                Text = "启用自动切换",
                Checked = initial.Enabled
            };
            Controls.Add(masterSwitch);

            Label lockLabel = new Label
            {
                AutoSize = true,
                Location = new Point(28, 108),
                Text = "锁定时"
            };
            Controls.Add(lockLabel);

            lockActionCombo = CreateActionCombo(new Point(145, 103), initial.LockAction);
            Controls.Add(lockActionCombo);

            Label unlockLabel = new Label
            {
                AutoSize = true,
                Location = new Point(28, 151),
                Text = "解锁时"
            };
            Controls.Add(unlockLabel);

            unlockActionCombo = CreateActionCombo(new Point(145, 146), initial.UnlockAction);
            Controls.Add(unlockActionCombo);

            statusLabel = new Label
            {
                AutoSize = false,
                Location = new Point(22, 193),
                Size = new Size(456, 37)
            };
            Controls.Add(statusLabel);

            Button hideButton = new Button
            {
                Anchor = AnchorStyles.Right | AnchorStyles.Bottom,
                Location = new Point(358, 241),
                Size = new Size(120, 30),
                Text = "隐藏到托盘"
            };
            hideButton.Click += delegate { Hide(); };
            Controls.Add(hideButton);

            initializing = false;

            trayMenu = new ContextMenuStrip();
            masterMenuItem = new ToolStripMenuItem("启用自动切换")
            {
                CheckOnClick = true,
                Checked = initial.Enabled
            };
            masterMenuItem.Click += OnMasterMenuClick;
            trayMenu.Items.Add(masterMenuItem);

            ToolStripMenuItem settingsItem = new ToolStripMenuItem("打开主界面");
            settingsItem.Click += delegate { ShowMainWindow(); };
            trayMenu.Items.Add(settingsItem);
            trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem lockNowItem = new ToolStripMenuItem("立即应用锁定时操作");
            lockNowItem.Click += delegate { QueueManualAction(true); };
            trayMenu.Items.Add(lockNowItem);

            ToolStripMenuItem unlockNowItem = new ToolStripMenuItem("立即应用解锁时操作");
            unlockNowItem.Click += delegate { QueueManualAction(false); };
            trayMenu.Items.Add(unlockNowItem);

            trayMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem startupItem = new ToolStripMenuItem("登录时启动")
            {
                CheckOnClick = true,
                Checked = IsStartupEnabled()
            };
            startupItem.Click += OnStartupItemClick;
            trayMenu.Items.Add(startupItem);

            ToolStripMenuItem logItem = new ToolStripMenuItem("打开切换日志");
            logItem.Click += OnOpenLogClick;
            trayMenu.Items.Add(logItem);

            trayMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += delegate
            {
                exitRequested = true;
                Close();
            };
            trayMenu.Items.Add(exitItem);

            trayIcon = new NotifyIcon
            {
                Icon = applicationIcon,
                Text = "LockDisplaySwitcher",
                ContextMenuStrip = trayMenu,
                Visible = true
            };
            trayIcon.DoubleClick += OnTrayDoubleClick;

            masterSwitch.CheckedChanged += OnSettingsChanged;
            lockActionCombo.SelectedIndexChanged += OnSettingsChanged;
            unlockActionCombo.SelectedIndexChanged += OnSettingsChanged;
            FormClosing += OnFormClosing;
            Resize += OnFormResize;
            Shown += delegate
            {
                if (startMinimized)
                {
                    BeginInvoke(new MethodInvoker(delegate { WindowState = FormWindowState.Minimized; }));
                }
            };

            IntPtr windowHandle = Handle;
            sessionRegistered = WTSRegisterSessionNotification(windowHandle, NotifyForThisSession);
            if (!sessionRegistered)
            {
                int error = Marshal.GetLastWin32Error();
                throw new System.ComponentModel.Win32Exception(
                    error,
                    "Could not subscribe to Windows lock/unlock notifications.");
            }

            UpdateStatus();
            WriteLog("tray started; session notifications registered");
        }

        private ComboBox CreateActionCombo(Point location, DisplayAction selectedAction)
        {
            ComboBox combo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = location,
                Size = new Size(300, 28)
            };
            string[] labels = ActionLabels();
            for (int i = 0; i < labels.Length; i++)
            {
                combo.Items.Add(labels[i]);
            }
            combo.SelectedIndex = (int)selectedAction;
            return combo;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == WmWtsSessionChange)
            {
                int state = message.WParam.ToInt32();
                if (state == WtsSessionLock)
                {
                    HandleSessionChange(false);
                }
                else if (state == WtsSessionUnlock)
                {
                    HandleSessionChange(true);
                }
            }

            base.WndProc(ref message);
        }

        private void OnSettingsChanged(object sender, EventArgs e)
        {
            if (initializing)
            {
                return;
            }

            AppSettings updated = SnapshotSettings();
            updated.Enabled = masterSwitch.Checked;
            updated.LockAction = (DisplayAction)lockActionCombo.SelectedIndex;
            updated.UnlockAction = (DisplayAction)unlockActionCombo.SelectedIndex;
            bool saved = StoreSettings(updated);
            UpdateStatus(saved);
        }

        private void OnMasterMenuClick(object sender, EventArgs e)
        {
            masterSwitch.Checked = masterMenuItem.Checked;
            if (masterSwitch.Checked == SnapshotSettings().Enabled)
            {
                UpdateStatus();
            }
        }

        private void UpdateStatus()
        {
            UpdateStatus(true);
        }

        private void UpdateStatus(bool saved)
        {
            AppSettings current = SnapshotSettings();
            masterMenuItem.Checked = current.Enabled;
            if (!current.Enabled)
            {
                statusLabel.Text = saved
                    ? "总开关已关闭；锁屏与解锁时都不会自动切换。"
                    : "总开关已关闭；设置已生效，但未能写入 settings.ini。";
            }
            else
            {
                string summary = "锁定：" + ActionLabel(current.LockAction) + "；解锁：" + ActionLabel(current.UnlockAction) + "。";
                statusLabel.Text = saved
                    ? "自动切换已开启。" + summary
                    : "设置已生效，但未能写入 settings.ini。" + summary;
            }
        }

        private void QueueManualAction(bool lockAction)
        {
            AppSettings current = SnapshotSettings();
            QueueSwitch(
                lockAction ? current.LockAction : current.UnlockAction,
                lockAction ? "manual-lock-action" : "manual-unlock-action",
                0);
        }

        private void OnStartupItemClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = (ToolStripMenuItem)sender;
            bool requestedState = item.Checked;
            try
            {
                SetStartupEnabled(requestedState);
                item.Checked = IsStartupEnabled();
                trayIcon.ShowBalloonTip(
                    2000,
                    "登录时启动",
                    item.Checked ? "已启用。程序将在登录后最小化启动。" : "已关闭。",
                    ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                item.Checked = !requestedState;
                trayIcon.ShowBalloonTip(4000, "无法更改启动设置", ex.Message, ToolTipIcon.Warning);
                WriteLog("startup shortcut error: " + ex);
            }
        }

        private void OnOpenLogClick(object sender, EventArgs e)
        {
            if (!File.Exists(LogPath))
            {
                MessageBox.Show("目前还没有切换记录。", "LockDisplaySwitcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Process.Start(new ProcessStartInfo("notepad.exe", "\"" + LogPath + "\"")
            {
                UseShellExecute = true
            });
        }

        private void OnTrayDoubleClick(object sender, EventArgs e)
        {
            ShowMainWindow();
        }

        private void ShowMainWindow()
        {
            if (!Visible)
            {
                Show();
            }
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void OnFormResize(object sender, EventArgs e)
        {
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!exitRequested)
            {
                e.Cancel = true;
                Hide();
                trayIcon.ShowBalloonTip(1800, "LockDisplaySwitcher", "程序仍在托盘监听锁定与解锁。", ToolTipIcon.Info);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (sessionRegistered)
            {
                WTSUnRegisterSessionNotification(Handle);
                sessionRegistered = false;
            }
            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
            }
            if (trayMenu != null)
            {
                trayMenu.Dispose();
            }
            base.OnFormClosed(e);
        }
    }
}
