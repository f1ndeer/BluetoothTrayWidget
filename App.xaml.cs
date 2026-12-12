using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BluetoothTrayWidget.Services;
using BluetoothTrayWidget.UI;
using Microsoft.Win32;

namespace BluetoothTrayWidget;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private BluetoothService? _bluetoothService;
    private AudioVolumeService? _audioService;
    private TrayIconManager? _trayIconManager;
    private FlyoutWindow? _flyoutWindow;
    private NativeTaskbarStrip? _taskbarStrip;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _debounceTimer;
    private DispatcherTimer? _trimTimer;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Software rendering avoids allocating Direct3D GPU buffers (~50-100 MB RAM saved, 0% GPU)
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "BluetoothTrayWidget_SingleInstance_Mutex", out bool isNewInstance);
        if (!isNewInstance)
        {
            Shutdown();
            return;
        }

        ThemeService.ApplyModernDarkTheme(Resources);

        _bluetoothService = new BluetoothService();
        _audioService = new AudioVolumeService();
        _flyoutWindow = new FlyoutWindow(_bluetoothService, _audioService);
        _taskbarStrip = new NativeTaskbarStrip(_audioService);
        _trayIconManager = new TrayIconManager();

        _flyoutWindow.SnapshotUpdated += (isRadioOn, devices) =>
        {
            _trayIconManager?.UpdateState(isRadioOn, devices);
            _taskbarStrip?.UpdateDevices(isRadioOn, devices);
        };

        _flyoutWindow.StartupChanged += enabled =>
        {
            _trayIconManager?.SetStartupChecked(enabled);
        };

        // Debounced event-driven refresh (zero idle polling overhead)
        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _debounceTimer.Tick += async (_, _) =>
        {
            _debounceTimer.Stop();
            if (_flyoutWindow is not null)
            {
                await _flyoutWindow.RefreshAsync(forceFresh: false);
                if (!_flyoutWindow.IsVisible)
                    NativeMethods.TrimMemory();
            }
        };

        void TriggerDebouncedRefresh()
        {
            Dispatcher.BeginInvoke(() =>
            {
                _debounceTimer.Stop();
                _debounceTimer.Start();
            });
        }

        _bluetoothService.StateChanged += TriggerDebouncedRefresh;
        _taskbarStrip.UsbHardwareChanged += TriggerDebouncedRefresh;
        _taskbarStrip.FlyoutToggleRequested += ToggleFlyout;
        _taskbarStrip.VolumeAdjusted += () =>
        {
            if (_flyoutWindow is { IsVisible: true })
                _flyoutWindow.RefreshVolumeUi();
        };

        // Trim unused memory pages aggressively 1.5s after startup / flyout hide
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer.Stop();
            NativeMethods.TrimMemory();
        };

        // Poll ONLY while the flyout window is visibly open (0 timers running when minimized -> 0.0% CPU, minimal RAM!)
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _pollTimer.Tick += async (_, _) =>
        {
            if (_flyoutWindow is { IsVisible: true })
                await _flyoutWindow.RefreshAsync(forceFresh: false);
        };

        _flyoutWindow.VisibilityModeChanged += isVisible =>
        {
            if (isVisible)
            {
                _trimTimer.Stop();
                _pollTimer.Start();
            }
            else
            {
                _pollTimer.Stop();
                _trimTimer.Stop();
                _trimTimer.Start();
            }
        };

        _trayIconManager.ToggleFlyoutRequested += ToggleFlyout;
        _trayIconManager.RefreshRequested += async () =>
        {
            if (_flyoutWindow is not null)
                await _flyoutWindow.RefreshAsync(forceFresh: true);
        };
        _trayIconManager.TaskbarStripToggled += enabled =>
        {
            if (_taskbarStrip is not null)
                _taskbarStrip.IsBarEnabled = enabled;
        };
        _trayIconManager.SettingsRequested += BluetoothService.OpenWindowsBluetoothSettings;
        _trayIconManager.StartupToggled += enabled =>
        {
            if (StartupService.SetEnabled(enabled))
                _flyoutWindow?.UpdateStartupVisual(enabled);
        };
        _trayIconManager.ExitRequested += ShutdownApp;

        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        await _bluetoothService.StartLiveMonitoringAsync();
        await _flyoutWindow.RefreshAsync(forceFresh: false);

        if (!e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
        {
            _flyoutWindow.ShowFlyout();
        }

        // Always run post-startup trim once initial DeviceWatcher enumeration settles
        _trimTimer.Start();
    }

    private void ToggleFlyout()
    {
        if (_flyoutWindow is null)
            return;

        if (_flyoutWindow.IsVisible)
        {
            _flyoutWindow.HideFlyout();
        }
        else if (!_flyoutWindow.RecentlyClosed)
        {
            _flyoutWindow.ShowFlyout();
        }
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                _flyoutWindow?.ApplyCurrentTheme();
                if (_flyoutWindow is not null)
                    await _flyoutWindow.RefreshAsync();
            });
        }
    }

    private void ShutdownApp()
    {
        _pollTimer?.Stop();
        _debounceTimer?.Stop();
        _trimTimer?.Stop();
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        _bluetoothService?.Dispose();
        _trayIconManager?.Dispose();
        _taskbarStrip?.Dispose();
        _flyoutWindow?.Close();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
