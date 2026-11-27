using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace ShiftConvert
{
    internal sealed class AppController : IDisposable
    {
        private readonly string _baseDir;
        private readonly string _exePath;
        private readonly AppSettings _settings;
        private readonly WorkerClient _worker;
        private readonly RadialMenuWindow _radialMenu;
        private readonly CompanionWindow _companion;
        private readonly WinForms.NotifyIcon _trayIcon;
        private readonly Dispatcher _dispatcher;

        private IntPtr _hookId = IntPtr.Zero;
        private NativeMethods.LowLevelKeyboardProc _hookProc;
        private readonly DispatcherTimer _holdTimer;

        private bool _lshiftDown;
        private DateTime _lshiftDownUtc;
        private bool _otherKeyDuringShift;
        private bool _dragWasAlreadyDown;
        private bool _openedDuringCurrentHold;
        private bool _exiting;

        public AppController(string baseDir, string exePath, bool startHiddenInTray)
        {
            _baseDir = baseDir;
            _exePath = exePath;
            _dispatcher = Dispatcher.CurrentDispatcher;

            _settings = AppSettings.Load(baseDir);
            _worker = new WorkerClient(baseDir);
            _worker.WarmUpAsync();

            _radialMenu = new RadialMenuWindow(_worker, _settings, OnConversionCompleted);
            _companion = new CompanionWindow(baseDir, exePath, _settings, _worker, _radialMenu);

            _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _holdTimer.Tick += OnHoldTimerTick;

            _trayIcon = CreateTrayIcon();
            InstallKeyboardHook();

            if (!startHiddenInTray)
            {
                _companion.Show();
                _trayIcon.ShowBalloonTip(
                    3000,
                    "ShiftConvert is active",
                    "Hover over or drag any file and tap Left Shift to convert.",
                    WinForms.ToolTipIcon.Info);
            }
        }

        private void OnConversionCompleted(ConversionHistoryItem item)
        {
            _companion.AddHistory(item);
        }

        public void ShowCompanion()
        {
            _dispatcher.BeginInvoke((Action)delegate
            {
                _companion.SyncSettingsUI();
                if (!_companion.IsVisible) _companion.Show();
                if (_companion.WindowState == WindowState.Minimized) _companion.WindowState = WindowState.Normal;
                _companion.Activate();
            });
        }

        private WinForms.NotifyIcon CreateTrayIcon()
        {
            WinForms.NotifyIcon icon = new WinForms.NotifyIcon();
            icon.Icon = DrawRadialTrayIcon();
            icon.Text = "ShiftConvert — Hover/Drag + Left Shift";
            icon.Visible = true;

            WinForms.ContextMenuStrip menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Open ShiftConvert", null, delegate { ShowCompanion(); });
            menu.Items.Add(new WinForms.ToolStripSeparator());

            WinForms.ToolStripMenuItem subfolderItem = new WinForms.ToolStripMenuItem("Save in 'Converted' Subfolder");
            subfolderItem.CheckOnClick = true;
            subfolderItem.Checked = _settings.SaveInConvertedSubfolder;
            subfolderItem.CheckedChanged += delegate
            {
                _settings.SaveInConvertedSubfolder = subfolderItem.Checked;
                _settings.Save(_baseDir);
                _companion.SyncSettingsUI();
            };
            menu.Items.Add(subfolderItem);

            WinForms.ToolStripMenuItem revealItem = new WinForms.ToolStripMenuItem("Reveal File After Convert");
            revealItem.CheckOnClick = true;
            revealItem.Checked = _settings.RevealInExplorerAfterConvert;
            revealItem.CheckedChanged += delegate
            {
                _settings.RevealInExplorerAfterConvert = revealItem.Checked;
                _settings.Save(_baseDir);
                _companion.SyncSettingsUI();
            };
            menu.Items.Add(revealItem);

            WinForms.ToolStripMenuItem startupItem = new WinForms.ToolStripMenuItem("Start with Windows");
            startupItem.CheckOnClick = true;
            startupItem.Checked = AppSettings.IsStartupEnabled();
            startupItem.CheckedChanged += delegate
            {
                AppSettings.SetStartupEnabled(startupItem.Checked, _exePath);
                _companion.SyncSettingsUI();
            };
            menu.Items.Add(startupItem);

            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Quit ShiftConvert", null, delegate { ExitApp(); });

            icon.ContextMenuStrip = menu;
            icon.DoubleClick += delegate { ShowCompanion(); };
            return icon;
        }

        private static Icon DrawRadialTrayIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (Pen outer = new Pen(Color.FromArgb(245, 255, 255, 255), 2.5f))
                using (SolidBrush orange = new SolidBrush(Color.FromArgb(255, 72, 22)))
                using (SolidBrush cream = new SolidBrush(Color.FromArgb(245, 255, 248, 240)))
                {
                    g.FillEllipse(cream, 2, 2, 28, 28);
                    g.FillPie(orange, 2, 2, 28, 28, -90, 90);
                    g.DrawEllipse(outer, 2, 2, 28, 28);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    using (SolidBrush hole = new SolidBrush(Color.Transparent))
                    {
                        g.FillEllipse(hole, 10, 10, 12, 12);
                    }
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private void InstallKeyboardHook()
        {
            _hookProc = HookCallback;
            using (Process curProcess = Process.GetCurrentProcess())
            using (ProcessModule curModule = curProcess.MainModule)
            {
                _hookId = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_KEYBOARD_LL,
                    _hookProc,
                    NativeMethods.GetModuleHandle(curModule.ModuleName),
                    0);
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !_exiting)
            {
                int msg = wParam.ToInt32();
                NativeMethods.KBDLLHOOKSTRUCT kb =
                    (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));

                bool isDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
                bool isUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);

                if (kb.vkCode == NativeMethods.VK_LSHIFT)
                {
                    if (isDown && !_lshiftDown)
                    {
                        _lshiftDown = true;
                        _lshiftDownUtc = DateTime.UtcNow;
                        _otherKeyDuringShift = false;
                        _openedDuringCurrentHold = false;
                        _dragWasAlreadyDown = NativeMethods.IsMouseLeftDown();

                        _dispatcher.BeginInvoke((Action)delegate
                        {
                            if (_lshiftDown && !_radialMenu.IsMenuOpen)
                            {
                                _holdTimer.Start();
                            }
                        });
                    }
                    else if (isUp && _lshiftDown)
                    {
                        _lshiftDown = false;
                        bool clean = !_otherKeyDuringShift;
                        bool dragAtStart = _dragWasAlreadyDown;
                        double elapsedMs = (DateTime.UtcNow - _lshiftDownUtc).TotalMilliseconds;

                        _dispatcher.BeginInvoke((Action)delegate
                        {
                            _holdTimer.Stop();
                            HandleLeftShiftReleased(clean, dragAtStart, elapsedMs);
                        });
                    }
                }
                else if (isDown)
                {
                    if (_lshiftDown)
                    {
                        _otherKeyDuringShift = true;
                        _dispatcher.BeginInvoke((Action)delegate { _holdTimer.Stop(); });
                    }
                    if (kb.vkCode == NativeMethods.VK_ESCAPE && _radialMenu.IsMenuOpen)
                    {
                        _dispatcher.BeginInvoke((Action)delegate { _radialMenu.HideMenu(); });
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private void OnHoldTimerTick(object sender, EventArgs e)
        {
            _holdTimer.Stop();
            if (!_lshiftDown || _otherKeyDuringShift || _radialMenu.IsMenuOpen) return;
            if (!_dragWasAlreadyDown && NativeMethods.IsMouseLeftDown()) return;
            if (NativeMethods.IsTextInputFocused()) return;

            if (TryOpenWheelAtCursor(trackHoldHover: true))
            {
                _openedDuringCurrentHold = true;
            }
        }

        private void HandleLeftShiftReleased(bool cleanSoloPress, bool dragAtStart, double elapsedMs)
        {
            if (_openedDuringCurrentHold)
            {
                _openedDuringCurrentHold = false;
                _radialMenu.StopHoldTracking(convertIfHovered: true);
                return;
            }

            if (!cleanSoloPress) return;

            if (_radialMenu.IsMenuOpen)
            {
                _radialMenu.HideMenu();
                return;
            }

            if (elapsedMs > 850) return;

            // Avoid triggering on Shift+Click range selection in Explorer
            if (!dragAtStart && NativeMethods.IsMouseLeftDown()) return;
            if (!dragAtStart && NativeMethods.IsTextInputFocused()) return;

            TryOpenWheelAtCursor(trackHoldHover: false);
        }

        private bool TryOpenWheelAtCursor(bool trackHoldHover)
        {
            NativeMethods.POINT pt;
            if (!NativeMethods.GetCursorPos(out pt)) return false;

            HoverResult hit = FileHoverDetector.DetectAtCursor(pt);
            if (hit == null) return false;

            if (hit.IsDragging && !_settings.EnableDragTrigger) return false;
            if (!hit.IsDragging && !_settings.EnableHoverTrigger) return false;

            InspectInfo info;
            if (hit.Paths != null && hit.Paths.Length > 0)
            {
                info = _worker.Inspect(hit.Paths);
                if (!info.Supported) return false;
                _radialMenu.ShowMenu(pt, info, hit.IsDragging, trackHoldHover && !hit.IsDragging);
                _radialMenu.SetSourcePaths(hit.Paths, info);
                return true;
            }

            if (hit.IsDragging)
            {
                // Generic drop wheel when dragging from a third-party app
                info = new InspectInfo { Supported = false };
                _radialMenu.ShowMenu(pt, info, true, false);
                return true;
            }

            return false;
        }

        public void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            _holdTimer.Stop();
            _companion.AllowRealClose = true;
            try { _companion.Close(); } catch { }
            try { _radialMenu.Close(); } catch { }
            Dispose();
            Application.Current.Shutdown();
        }

        public void Dispose()
        {
            if (_hookId != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                }
            }
            catch { }
            try { _worker.Dispose(); } catch { }
        }
    }

    internal static class Program
    {
        private const string MutexName = "Local\\ShiftConvert_SingleInstance_Mutex";
        private const string WakeEventName = "Local\\ShiftConvert_WakeCompanion_Event";

        [STAThread]
        public static void Main(string[] args)
        {
            NativeMethods.EnablePerMonitorDpi();

            bool startHiddenInTray = false;
            string previewOut = null;
            int testX = int.MinValue, testY = int.MinValue;
            string testDetectOut = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--tray", StringComparison.OrdinalIgnoreCase))
                {
                    startHiddenInTray = true;
                }
                else if (string.Equals(args[i], "--preview", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    previewOut = args[++i];
                }
                else if (string.Equals(args[i], "--test-detect", StringComparison.OrdinalIgnoreCase) && i + 3 < args.Length)
                {
                    int.TryParse(args[++i], out testX);
                    int.TryParse(args[++i], out testY);
                    testDetectOut = args[++i];
                }
            }

            string exePath = Assembly.GetExecutingAssembly().Location;
            string baseDir = Path.GetDirectoryName(exePath);

            if (!string.IsNullOrEmpty(testDetectOut))
            {
                NativeMethods.POINT pt = new NativeMethods.POINT { X = testX, Y = testY };
                HoverResult hit = FileHoverDetector.DetectAtCursor(pt);
                string line = hit == null
                    ? "NONE"
                    : string.Format("{0}|{1}", hit.SourceKind, hit.Paths != null ? string.Join(";", hit.Paths) : "");
                File.WriteAllText(testDetectOut, line);
                return;
            }

            if (!string.IsNullOrEmpty(previewOut))
            {
                Application previewApp = new Application();
                AppSettings s = AppSettings.Load(baseDir);
                using (WorkerClient wc = new WorkerClient(baseDir))
                {
                    RadialMenuWindow rm = new RadialMenuWindow(wc, s, null);
                    rm.RenderPreviewToFile(previewOut);
                }
                return;
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    try
                    {
                        using (EventWaitHandle ev = EventWaitHandle.OpenExisting(WakeEventName))
                        {
                            ev.Set();
                        }
                    }
                    catch { }
                    return;
                }

                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                using (EventWaitHandle wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName))
                using (AppController controller = new AppController(baseDir, exePath, startHiddenInTray))
                {
                    ThreadPool.RegisterWaitForSingleObject(
                        wakeEvent,
                        delegate { controller.ShowCompanion(); },
                        null,
                        -1,
                        false);

                    app.Run();
                }
            }
        }
    }
}
