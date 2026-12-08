using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NovaPlayInstaller;

public sealed class InstallerForm : Form
{
    private readonly bool _uninstallMode;
    private int _step = 0; // 0 = Welcome/Options, 1 = Progress, 2 = Done

    private string _installDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "NovaPlay");

    private bool _createDesktopShortcut = true;
    private bool _createStartMenuShortcut = true;
    private bool _autoStart = false;
    private bool _launchAfter = true;

    private double _progress = 0;
    private string _statusText = "Подготовка к установке...";

    // Controls
    private TextBox _pathBox = null!;
    private Button _browseBtn = null!;
    private CheckBox _chkDesktop = null!;
    private CheckBox _chkStartMenu = null!;
    private CheckBox _chkAutoStart = null!;
    private CheckBox _chkLaunch = null!;
    private CheckBox _chkRemoveUserData = null!;
    private bool _removeUserData = false;
    private string? _deferredCleanupDir;
    private Button _primaryBtn = null!;
    private Button _cancelBtn = null!;
    private Button _closeTopBtn = null!;
    private Button _minTopBtn = null!;
    private Panel _rightPanel = null!;

    private Point _dragStart;
    private bool _dragging;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public InstallerForm(bool uninstallMode = false)
    {
        _uninstallMode = uninstallMode;
        Text = uninstallMode ? "Удаление NovaPlay" : "Установка NovaPlay";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(760, 480);
        BackColor = Color.FromArgb(20, 22, 34);
        DoubleBuffered = true;

        ApplyWindows11Style();
        BuildUi();
    }

    private void ApplyWindows11Style()
    {
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
            int mica = 2; // DWMSBT_MAINWINDOW
            DwmSetWindowAttribute(Handle, 38, ref mica, sizeof(int)); // DWMWA_SYSTEMBACKDROP_TYPE
        }
        catch { }
    }

    private void BuildUi()
    {
        // Left Brand Sidebar
        var leftPanel = new Panel
        {
            Dock = DockStyle.Left,
            Width = 250,
            BackColor = Color.FromArgb(14, 15, 28)
        };
        leftPanel.Paint += PaintLeftSidebar;
        leftPanel.MouseDown += StartDrag;
        leftPanel.MouseMove += DoDrag;
        leftPanel.MouseUp += EndDrag;
        Controls.Add(leftPanel);

        // Right Fluent Content Area
        _rightPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(24, 26, 40),
            Padding = new Padding(32)
        };
        _rightPanel.Paint += PaintRightPanel;
        _rightPanel.MouseDown += StartDrag;
        _rightPanel.MouseMove += DoDrag;
        _rightPanel.MouseUp += EndDrag;
        Controls.Add(_rightPanel);
        _rightPanel.BringToFront();

        // Top-right window buttons (Win11 style)
        _closeTopBtn = CreateTitleBtn("✕", new Point(468, 10), true);
        _closeTopBtn.Click += (_, _) => Close();
        _minTopBtn = CreateTitleBtn("—", new Point(430, 10), false);
        _minTopBtn.Click += (_, _) => WindowState = FormWindowState.Minimized;
        _rightPanel.Controls.Add(_closeTopBtn);
        _rightPanel.Controls.Add(_minTopBtn);

        // Path selector
        _pathBox = new TextBox
        {
            Text = _installDir,
            Location = new Point(34, 168),
            Size = new Size(346, 28),
            BackColor = Color.FromArgb(34, 37, 56),
            ForeColor = Color.FromArgb(236, 240, 255),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 10f)
        };
        _pathBox.TextChanged += (_, _) => _installDir = _pathBox.Text.Trim();

        _browseBtn = new Button
        {
            Text = "Обзор...",
            Location = new Point(388, 167),
            Size = new Size(88, 28),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(42, 46, 70),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5f),
            Cursor = Cursors.Hand
        };
        _browseBtn.FlatAppearance.BorderColor = Color.FromArgb(72, 78, 114);
        _browseBtn.Click += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog { SelectedPath = _installDir };
            if (fbd.ShowDialog() == DialogResult.OK)
                _pathBox.Text = Path.Combine(fbd.SelectedPath, "NovaPlay");
        };

        _chkDesktop = CreateCheck("Создать ярлык на Рабочем столе", 224, _createDesktopShortcut);
        _chkDesktop.CheckedChanged += (_, _) => _createDesktopShortcut = _chkDesktop.Checked;

        _chkStartMenu = CreateCheck("Добавить ярлык в меню «Пуск»", 258, _createStartMenuShortcut);
        _chkStartMenu.CheckedChanged += (_, _) => _createStartMenuShortcut = _chkStartMenu.Checked;

        _chkAutoStart = CreateCheck("Запускать NovaPlay вместе с Windows", 292, _autoStart);
        _chkAutoStart.CheckedChanged += (_, _) => _autoStart = _chkAutoStart.Checked;

        _chkLaunch = CreateCheck("Запустить NovaPlay сейчас", 215, _launchAfter);
        _chkLaunch.Visible = false;
        _chkLaunch.CheckedChanged += (_, _) => _launchAfter = _chkLaunch.Checked;

        _chkRemoveUserData = CreateCheck("Удалить также библиотеку, настройки и кэш", 180, _removeUserData);
        _chkRemoveUserData.Visible = _uninstallMode;
        _chkRemoveUserData.CheckedChanged += (_, _) => _removeUserData = _chkRemoveUserData.Checked;

        _primaryBtn = new Button
        {
            Text = _uninstallMode ? "Удалить" : "Установить",
            Location = new Point(332, 412),
            Size = new Size(144, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(99, 102, 241),
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 10.5f),
            Cursor = Cursors.Hand
        };
        _primaryBtn.FlatAppearance.BorderSize = 0;
        _primaryBtn.Click += OnPrimaryClick;

        _cancelBtn = new Button
        {
            Text = "Отмена",
            Location = new Point(220, 412),
            Size = new Size(102, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(38, 41, 62),
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font("Segoe UI", 10f),
            Cursor = Cursors.Hand
        };
        _cancelBtn.FlatAppearance.BorderColor = Color.FromArgb(65, 70, 100);
        _cancelBtn.Click += (_, _) => Close();

        _rightPanel.Controls.AddRange(new Control[]
        {
            _pathBox, _browseBtn, _chkDesktop, _chkStartMenu, _chkAutoStart, _chkLaunch, _chkRemoveUserData, _primaryBtn, _cancelBtn
        });

        if (_uninstallMode)
        {
            _pathBox.Visible = false;
            _browseBtn.Visible = false;
            _chkDesktop.Visible = false;
            _chkStartMenu.Visible = false;
            _chkAutoStart.Visible = false;
        }
    }

    private Button CreateTitleBtn(string text, Point loc, bool isClose)
    {
        var b = new Button
        {
            Text = text,
            Location = loc,
            Size = new Size(34, 28),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = Color.FromArgb(180, 190, 210),
            Font = new Font("Segoe UI", 10f),
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = isClose ? Color.FromArgb(196, 43, 28) : Color.FromArgb(48, 52, 76);
        return b;
    }

    private CheckBox CreateCheck(string text, int y, bool check)
    {
        return new CheckBox
        {
            Text = text,
            Checked = check,
            Location = new Point(34, y),
            AutoSize = true,
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Segoe UI", 10f),
            Cursor = Cursors.Hand
        };
    }

    private void StartDrag(object? s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { _dragging = true; _dragStart = e.Location; }
    }
    private void DoDrag(object? s, MouseEventArgs e)
    {
        if (_dragging) Location = new Point(Left + e.X - _dragStart.X, Top + e.Y - _dragStart.Y);
    }
    private void EndDrag(object? s, MouseEventArgs e) => _dragging = false;

    private void PaintLeftSidebar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, 250, Height);
        using var bg = new LinearGradientBrush(rect, Color.FromArgb(26, 22, 64), Color.FromArgb(12, 13, 24), 135f);
        g.FillRectangle(bg, rect);

        // Ambient glow
        using var glowPath = new GraphicsPath();
        glowPath.AddEllipse(35, 70, 180, 180);
        using var pgb = new PathGradientBrush(glowPath)
        {
            CenterColor = Color.FromArgb(95, 99, 102, 241),
            SurroundColors = new[] { Color.Transparent }
        };
        g.FillEllipse(pgb, 35, 70, 180, 180);

        // Original NovaPlay N-Play Prism Emblem
        float cx = 125, cy = 160;
        using (var pen = new Pen(Color.FromArgb(160, 56, 189, 248), 2.5f))
            g.DrawArc(pen, cx - 50, cy - 50, 100, 100, 200, 120);
        using (var pen2 = new Pen(Color.FromArgb(160, 192, 132, 252), 2.5f))
            g.DrawArc(pen2, cx - 50, cy - 50, 100, 100, 20, 120);

        var pLeft = new[] { new PointF(96, 126), new PointF(109, 134), new PointF(109, 186), new PointF(96, 194) };
        using (var b1 = new LinearGradientBrush(new PointF(96, 126), new PointF(96, 194), Color.FromArgb(224, 231, 255), Color.FromArgb(129, 140, 248)))
            g.FillPolygon(b1, pLeft);

        var pTop = new[] { new PointF(96, 126), new PointF(156, 160), new PointF(140, 167), new PointF(109, 148) };
        using (var b2 = new LinearGradientBrush(new PointF(96, 126), new PointF(156, 160), Color.FromArgb(56, 189, 248), Color.FromArgb(192, 132, 252)))
            g.FillPolygon(b2, pTop);

        var pBot = new[] { new PointF(109, 172), new PointF(140, 153), new PointF(156, 160), new PointF(96, 194) };
        using (var b3 = new LinearGradientBrush(new PointF(109, 172), new PointF(156, 160), Color.FromArgb(168, 85, 247), Color.FromArgb(79, 70, 229)))
            g.FillPolygon(b3, pBot);

        // Brand title & version
        using var fTitle = new Font("Segoe UI", 18f, FontStyle.Bold);
        using var fSub = new Font("Segoe UI", 9.5f);
        var sf = new StringFormat { Alignment = StringAlignment.Center };
        g.DrawString("NOVAPLAY", fTitle, Brushes.White, new PointF(125, 236), sf);
        using var mutedBrush = new SolidBrush(Color.FromArgb(165, 180, 252));
        g.DrawString("GAME LAUNCHER · v1.0.0", fSub, mutedBrush, new PointF(125, 272), sf);

        using var fFoot = new Font("Segoe UI", 8.5f);
        using var footBrush = new SolidBrush(Color.FromArgb(110, 120, 145));
        g.DrawString("Windows 11 Fluent Installer", fFoot, footBrush, new PointF(125, 434), sf);
    }

    private void PaintRightPanel(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var fH1 = new Font("Segoe UI Semibold", 20f);
        using var fSub = new Font("Segoe UI", 10.5f);
        using var fLbl = new Font("Segoe UI Semibold", 9.5f);
        using var white = new SolidBrush(Color.FromArgb(245, 247, 255));
        using var muted = new SolidBrush(Color.FromArgb(160, 170, 195));

        if (_step == 0)
        {
            if (_uninstallMode)
            {
                g.DrawString("Удаление NovaPlay", fH1, white, 32, 52);
                g.DrawString("Будут удалены файлы приложения, ярлыки и запись\nиз системы. Ваши игры и Steam останутся нетронутыми.", fSub, muted, 34, 98);
            }
            else
            {
                g.DrawString("Добро пожаловать в NovaPlay", fH1, white, 32, 52);
                g.DrawString("Консольный игровой лаунчер для Windows 11.\nВыберите папку и параметры установки:", fSub, muted, 34, 94);
                g.DrawString("Папка установки", fLbl, muted, 34, 144);
            }
        }
        else if (_step == 1)
        {
            g.DrawString(_uninstallMode ? "Удаление..." : "Установка NovaPlay", fH1, white, 32, 52);
            g.DrawString(_statusText, fSub, muted, 34, 102);

            // Fluent Progress Bar
            var barRect = new Rectangle(34, 160, 440, 10);
            using var bgBrush = new SolidBrush(Color.FromArgb(44, 48, 72));
            FillRoundRect(g, bgBrush, barRect, 5);

            int fillW = Math.Max(10, (int)(barRect.Width * Math.Clamp(_progress, 0, 100) / 100.0));
            var fillRect = new Rectangle(barRect.X, barRect.Y, fillW, barRect.Height);
            using var accent = new LinearGradientBrush(barRect, Color.FromArgb(99, 102, 241), Color.FromArgb(56, 189, 248), 0f);
            FillRoundRect(g, accent, fillRect, 5);

            using var pctBrush = new SolidBrush(Color.FromArgb(165, 180, 252));
            g.DrawString($"{(int)_progress}%", fLbl, pctBrush, 34, 182);
        }
        else
        {
            g.DrawString(_uninstallMode ? "Удаление завершено" : "NovaPlay установлен!", fH1, white, 32, 52);
            g.DrawString(_uninstallMode
                ? "NovaPlay полностью удалён с вашего компьютера."
                : "Приложение готово к запуску. Вы можете найти его\nна Рабочем столе и в меню «Пуск».",
                fSub, muted, 34, 102);
        }
    }

    private static void FillRoundRect(Graphics g, Brush b, Rectangle r, int radius)
    {
        using var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(b, path);
    }

    private async void OnPrimaryClick(object? sender, EventArgs e)
    {
        if (_step == 0)
        {
            if (_uninstallMode) await RunUninstallAsync();
            else await RunInstallAsync();
        }
        else if (_step == 2)
        {
            if (!_uninstallMode && _launchAfter)
            {
                var exe = Path.Combine(_installDir, "NovaPlay.exe");
                if (File.Exists(exe))
                    Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
            }
            Close();
        }
    }

    private static bool IsWebView2RuntimeInstalled()
    {
        const string clientGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        string?[] versions =
        {
            Registry.GetValue($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{clientGuid}", "pv", null) as string,
            Registry.GetValue($@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\EdgeUpdate\Clients\{clientGuid}", "pv", null) as string,
            Registry.GetValue($@"HKEY_CURRENT_USER\Software\Microsoft\EdgeUpdate\Clients\{clientGuid}", "pv", null) as string
        };
        return versions.Any(v => !string.IsNullOrWhiteSpace(v) && v != "0.0.0.0");
    }

    private async Task RunInstallAsync()
    {
        if (!IsWebView2RuntimeInstalled())
        {
            var ask = MessageBox.Show(
                "На этом ПК не найден Microsoft Edge WebView2 Runtime, необходимый для работы NovaPlay.\n\nОткрыть официальную страницу загрузки WebView2 Runtime?",
                "NovaPlay — требуется WebView2 Runtime",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Warning);
            if (ask == DialogResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo("https://developer.microsoft.com/en-us/microsoft-edge/webview2/") { UseShellExecute = true }); } catch { }
            }
            if (ask == DialogResult.Cancel) return;
        }

        _step = 1;
        _pathBox.Visible = _browseBtn.Visible = _chkDesktop.Visible = _chkStartMenu.Visible = _chkAutoStart.Visible = false;
        _primaryBtn.Enabled = false;
        _cancelBtn.Visible = false;

        try
        {
            SetProg(12, "Остановка запущенных экземпляров...");
            foreach (var p in Process.GetProcessesByName("NovaPlay"))
            {
                try { p.Kill(); p.WaitForExit(1500); } catch { }
                finally { p.Dispose(); }
            }
            await Task.Delay(250);

            SetProg(28, "Распаковка NovaPlay.exe...");
            Directory.CreateDirectory(_installDir);
            var targetExe = Path.Combine(_installDir, "NovaPlay.exe");
            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream("NovaPlayInstaller.Payload.NovaPlay.exe")
                ?? throw new InvalidOperationException("Payload NovaPlay.exe не найден внутри установщика."))
            using (var fs = new FileStream(targetExe, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[1024 * 256];
                long total = stream.Length, written = 0;
                int read;
                while ((read = await stream.ReadAsync(buf)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read));
                    written += read;
                    _progress = 28 + (written * 48.0 / Math.Max(1, total));
                    _rightPanel.Invalidate();
                }
            }

            SetProg(80, "Копирование деинсталлятора...");
            var uninstallerExe = Path.Combine(_installDir, "NovaPlaySetup.exe");
            var selfPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(selfPath) && File.Exists(selfPath) &&
                !string.Equals(selfPath, uninstallerExe, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfPath, uninstallerExe, true);
            }

            SetProg(88, "Создание ярлыков...");
            if (_createDesktopShortcut)
            {
                var desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NovaPlay.lnk");
                CreateShortcut(desk, targetExe, _installDir, "NovaPlay Game Launcher");
            }
            if (_createStartMenuShortcut)
            {
                var smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NovaPlay");
                Directory.CreateDirectory(smDir);
                CreateShortcut(Path.Combine(smDir, "NovaPlay.lnk"), targetExe, _installDir, "NovaPlay Game Launcher");
            }

            SetProg(95, "Регистрация в Windows...");
            using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (_autoStart) runKey?.SetValue("NovaPlay", $"\"{targetExe}\"");
                else runKey?.DeleteValue("NovaPlay", false);
            }
            using (var uninst = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\NovaPlay"))
            {
                uninst.SetValue("DisplayName", "NovaPlay Game Launcher");
                uninst.SetValue("DisplayVersion", "1.0.0");
                uninst.SetValue("Publisher", "NovaPlay");
                uninst.SetValue("InstallLocation", _installDir);
                uninst.SetValue("DisplayIcon", targetExe);
                uninst.SetValue("UninstallString", $"\"{uninstallerExe}\" --uninstall");
                uninst.SetValue("NoModify", 1, RegistryValueKind.DWord);
                uninst.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            SetProg(100, "Готово!");
            await Task.Delay(300);
            _step = 2;
            _chkLaunch.Visible = true;
            _primaryBtn.Text = "Готово";
            _primaryBtn.Enabled = true;
            _rightPanel.Invalidate();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Ошибка установки: {ex.Message}", "NovaPlay", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private async Task RunUninstallAsync()
    {
        _step = 1;
        _chkRemoveUserData.Visible = false;
        _primaryBtn.Enabled = false;
        _cancelBtn.Visible = false;

        SetProg(25, "Остановка NovaPlay...");
        foreach (var p in Process.GetProcessesByName("NovaPlay"))
        {
            try { p.Kill(); p.WaitForExit(1500); } catch { }
            finally { p.Dispose(); }
        }
        await Task.Delay(300);

        SetProg(60, "Удаление ярлыков и записей...");
        try
        {
            var desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NovaPlay.lnk");
            if (File.Exists(desk)) File.Delete(desk);
            var smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NovaPlay");
            if (Directory.Exists(smDir)) Directory.Delete(smDir, true);
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            runKey?.DeleteValue("NovaPlay", false);
            using var uninst = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", true);
            var dir = uninst?.OpenSubKey("NovaPlay")?.GetValue("InstallLocation") as string;
            uninst?.DeleteSubKeyTree("NovaPlay", false);

            SetProg(80, "Удаление файлов приложения...");
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                var exe = Path.Combine(dir, "NovaPlay.exe");
                if (File.Exists(exe)) File.Delete(exe);
                _deferredCleanupDir = dir;
            }

            if (_removeUserData)
            {
                SetProg(92, "Удаление библиотеки и кэша...");
                var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovaPlay");
                if (Directory.Exists(userData)) Directory.Delete(userData, true);
            }
        }
        catch { }

        SetProg(100, "Готово!");
        await Task.Delay(250);
        _step = 2;
        _primaryBtn.Text = "Готово";
        _primaryBtn.Enabled = true;
        _rightPanel.Invalidate();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_deferredCleanupDir) && Directory.Exists(_deferredCleanupDir))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{_deferredCleanupDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch { }
        }
        base.OnFormClosed(e);
    }

    private void SetProg(double pct, string status)
    {
        _progress = pct;
        _statusText = status;
        _rightPanel.Invalidate();
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workDir, string description)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null) return;
        dynamic shell = Activator.CreateInstance(t)!;
        dynamic lnk = shell.CreateShortcut(shortcutPath);
        lnk.TargetPath = targetPath;
        lnk.WorkingDirectory = workDir;
        lnk.Description = description;
        lnk.IconLocation = targetPath;
        lnk.Save();
    }
}
