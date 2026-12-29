using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace FluxDesk
{
    public class App : Application
    {
        private static Mutex _mutex;
        private static bool _mutexOwned;
        private TrayIconManager _trayManager;
        private VirtualDesktopService _vdService;
        private WallpaperRotator _rotator;
        private HotkeyManager _hotkeyManager;
        private AppConfig _config;
        private MainWindow _mainWindow;

        public HotkeyManager Hotkeys
        {
            get { return _hotkeyManager; }
        }

        public App()
        {
            this.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        [STAThread]
        public static void Main(string[] args)
        {
            try
            {
                bool createdNew;
                _mutex = new Mutex(true, "FluxDesk_SingleInstance_Mutex", out createdNew);
                _mutexOwned = createdNew;

                if (!createdNew)
                {
                    _mutex.Dispose();
                    _mutex = null;
                    MessageBox.Show("FluxDesk is already running in your system tray.", "FluxDesk", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                App app = new App();
                app.Execute(args);
            }
            catch (Exception ex)
            {
                string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDesk", "error.log");
                try { File.WriteAllText(logPath, ex.ToString()); } catch { }
                MessageBox.Show("FluxDesk Startup Error: " + ex.Message, "FluxDesk Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public void Execute(string[] args)
        {
            try
            {
                // 1. Initialize services
                _vdService = new VirtualDesktopService();
                _config = ConfigManager.Load();
                _rotator = new WallpaperRotator(_vdService, _config);

                // 2. Initialize System Tray
                _trayManager = new TrayIconManager(
                    onOpenWindow: () =>
                    {
                        Dispatcher.Invoke(new Action(() =>
                        {
                            if (_mainWindow == null)
                            {
                                _mainWindow = new MainWindow(_vdService, _rotator, _config, _trayManager, _hotkeyManager);
                            }
                            _mainWindow.Show();
                            _mainWindow.WindowState = WindowState.Normal;
                            _mainWindow.Activate();
                            _mainWindow.RefreshAll();
                        }));
                    },
                    onRotateNow: () =>
                    {
                        _rotator.RotateAll();
                        _rotator.ResetTimer();
                    },
                    onToggleShuffle: () =>
                    {
                        _rotator.SetShuffle(!_config.Shuffle);
                        _rotator.RotateAll();
                    },
                    onTogglePause: () =>
                    {
                        if (_config.IntervalMinutes > 0)
                        {
                            _rotator.SetInterval(0);
                        }
                        else
                        {
                            _rotator.SetInterval(10);
                        }
                    },
                    onExit: () =>
                    {
                        Dispatcher.Invoke(new Action(() =>
                        {
                            if (_trayManager != null) _trayManager.Dispose();
                            ConfigManager.Save(_config);
                            Shutdown();
                        }));
                    }
                );

                // 3. Snapshot existing wallpapers, then assign and preload distinct wallpapers for every virtual desktop!
                _rotator.BackupOriginalWallpapers();
                _rotator.RotateAll();
                _rotator.Start();

                // 3b. Initialize global hotkeys
                _hotkeyManager = new HotkeyManager();
                _hotkeyManager.OnCycleTriggered += () =>
                {
                    if (_rotator != null)
                    {
                        _rotator.CycleActiveDesktopWallpaper();
                    }
                };
                _hotkeyManager.OnRefreshTriggered += () =>
                {
                    if (_rotator != null)
                    {
                        _rotator.RefreshFolderAndReassign();
                    }
                };
                string hkError;
                _hotkeyManager.ApplyHotkeys(_config.CycleWallpaperHotkey, _config.RefreshWallpapersHotkey, out hkError);

                // 4. Create Main Window
                _mainWindow = new MainWindow(_vdService, _rotator, _config, _trayManager, _hotkeyManager);

                // 5. Check arguments
                bool startMinimized = args != null && args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

                if (!startMinimized)
                {
                    _mainWindow.Show();
                    _mainWindow.Activate();
                }
                else
                {
                    _trayManager.ShowNotification("FluxDesk Active", "FluxDesk is running in the background. All virtual desktop wallpapers are preloaded.");
                }

                Run();
            }
            catch (Exception ex)
            {
                string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDesk", "error.log");
                try { File.WriteAllText(logPath, ex.ToString()); } catch { }
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_hotkeyManager != null)
            {
                _hotkeyManager.Dispose();
            }
            if (_rotator != null)
            {
                _rotator.Stop();
                _rotator.RestoreOriginalWallpapersOnExit();
                _rotator.Dispose();
            }
            if (_trayManager != null)
            {
                _trayManager.Dispose();
            }
            if (_vdService != null)
            {
                _vdService.Dispose();
            }
            if (_mutex != null)
            {
                if (_mutexOwned)
                {
                    try { _mutex.ReleaseMutex(); } catch { }
                    _mutexOwned = false;
                }
                _mutex.Dispose();
                _mutex = null;
            }
            base.OnExit(e);
        }
    }
}
