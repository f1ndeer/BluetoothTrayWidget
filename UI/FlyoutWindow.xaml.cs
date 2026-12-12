using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BluetoothTrayWidget.Models;
using BluetoothTrayWidget.Services;
using Windows.Devices.Enumeration;

namespace BluetoothTrayWidget.UI;

public partial class FlyoutWindow : Window
{
    private readonly BluetoothService _bluetoothService;
    private readonly AudioVolumeService _audioService;
    private readonly ObservableCollection<BluetoothDeviceItem> _devices = [];
    private readonly ObservableCollection<DiscoveredDeviceItem> _discovered = [];
    private readonly Dictionary<string, DiscoveredDeviceItem> _discoveredById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DiscoveredDeviceItem> _discoveredByAddr = new(StringComparer.OrdinalIgnoreCase);

    private DeviceWatcher? _nearbyWatcher;
    private TaskCompletionSource<(bool Accepted, string? Pin)>? _pairingTcs;
    private bool _isScanMode;
    private bool _isUpdatingToggle;
    private bool _isUpdatingVolume;
    private bool _isRefreshing;
    private bool _refreshQueued;
    private bool _refreshQueuedForceFresh;
    private int _suppressAutoHideCount;
    private DateTime _lastHiddenUtc = DateTime.MinValue;

    public event Action<bool, IReadOnlyList<BluetoothDeviceItem>>? SnapshotUpdated;
    public event Action<bool>? StartupChanged;
    public event Action<bool>? VisibilityModeChanged;

    public bool RecentlyClosed => (DateTime.UtcNow - _lastHiddenUtc).TotalMilliseconds < 180;

    public FlyoutWindow(BluetoothService bluetoothService, AudioVolumeService audioService)
    {
        InitializeComponent();
        _bluetoothService = bluetoothService;
        _audioService = audioService;
        DevicesItemsControl.ItemsSource = _devices;
        ScanItemsControl.ItemsSource = _discovered;
        UpdateStartupVisual(StartupService.IsEnabled());
        ApplyCurrentTheme();
        RefreshVolumeUi();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDwmStyling();
    }

    public void ApplyCurrentTheme()
    {
        ThemeService.ApplyModernDarkTheme(System.Windows.Application.Current.Resources);
        ApplyDwmStyling();
    }

    private void ApplyDwmStyling()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        bool isWin11 = Environment.OSVersion.Version.Build >= 22000;
        OuterFrame.BorderThickness = isWin11 ? new Thickness(0) : new Thickness(1);

        try
        {
            int darkMode = 1;
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

            if (isWin11)
            {
                int cornerPref = NativeMethods.DWMWCP_ROUND;
                NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                int borderColor = 0x003B3636; // #36363B in COLORREF
                NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

                int backdrop = NativeMethods.DWMSBT_NONE;
                NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            }
        }
        catch { }
    }

    public void UpdateStartupVisual(bool isEnabled)
    {
        StartupCheckGlyph.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowFlyout()
    {
        ApplyCurrentTheme();
        PositionNearTaskbar();

        Opacity = 0;
        SlideTransform.Y = 8;

        Show();
        UpdateLayout();
        PositionNearTaskbar();

        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeMethods.SetForegroundWindow(hwnd);

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(145)) { EasingFunction = ease });

        VisibilityModeChanged?.Invoke(true);
        RefreshVolumeUi();
        _ = RefreshAsync(forceFresh: false);
    }

    public void HideFlyout()
    {
        if (!IsVisible)
            return;

        if (_isScanMode)
            ExitScanMode();

        AudioOutputsPanel.Visibility = Visibility.Collapsed;
        OutputChevron.Text = "\uE70D";
        AudioInputsPanel.Visibility = Visibility.Collapsed;
        InputChevron.Text = "\uE70D";

        _lastHiddenUtc = DateTime.UtcNow;
        Hide();
        VisibilityModeChanged?.Invoke(false);
    }

    public void RefreshVolumeUi()
    {
        try
        {
            var vol = _audioService.GetSnapshot();
            _isUpdatingVolume = true;

            // Output sound
            VolumeSlider.Value = vol.Percent;
            VolumePercentText.Text = vol.IsMuted ? "Выкл" : $"{vol.Percent}%";
            AudioOutputNameText.Text = vol.DefaultDeviceName;
            MuteButton.Content = vol.IsMuted || vol.Percent == 0 ? "\uE74F"
                : vol.Percent < 35 ? "\uE993"
                : vol.Percent < 70 ? "\uE994"
                : "\uE995";
            AudioOutputsList.ItemsSource = vol.Outputs;

            // Microphone (USB / Capture input)
            if (vol.HasMicrophone)
            {
                MicSection.Visibility = Visibility.Visible;
                MicVolumeSlider.Value = vol.MicPercent;
                MicPercentText.Text = vol.IsMicMuted ? "Выкл" : $"{vol.MicPercent}%";
                MicInputNameText.Text = vol.DefaultMicName;
                UpdateMicMuteVisual(vol.IsMicMuted || vol.MicPercent == 0);
                AudioInputsList.ItemsSource = vol.Inputs;
            }
            else
            {
                MicSection.Visibility = Visibility.Collapsed;
            }

            _isUpdatingVolume = false;
        }
        catch { }
    }

    private void UpdateMicMuteVisual(bool isMuted)
    {
        MicMuteButton.Content = isMuted ? "\uEC54" : "\uE720";
        MicMuteButton.Foreground = isMuted
            ? (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["BatteryLowBrush"]
            : (System.Windows.Media.Brush)System.Windows.Application.Current.Resources["PrimaryTextBrush"];
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingVolume)
            return;

        int pct = (int)Math.Round(e.NewValue);
        _audioService.SetVolumePercent(pct);
        VolumePercentText.Text = pct == 0 ? "0%" : $"{pct}%";
        MuteButton.Content = pct == 0 ? "\uE74F" : pct < 35 ? "\uE993" : pct < 70 ? "\uE994" : "\uE995";
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _audioService.ToggleMute();
        RefreshVolumeUi();
    }

    private void AudioCard_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        int delta = e.Delta > 0 ? 2 : -2;
        _audioService.StepVolume(delta);
        RefreshVolumeUi();
        e.Handled = true;
    }

    private void ToggleOutputsList_Click(object sender, RoutedEventArgs e)
    {
        bool open = AudioOutputsPanel.Visibility != Visibility.Visible;
        if (open)
        {
            AudioInputsPanel.Visibility = Visibility.Collapsed;
            InputChevron.Text = "\uE70D";
            RefreshVolumeUi();
        }
        AudioOutputsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        OutputChevron.Text = open ? "\uE70E" : "\uE70D";
        UpdateLayout();
        PositionNearTaskbar();
    }

    private void SelectAudioOutput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: AudioOutputDevice dev })
        {
            _audioService.SetDefaultOutputDevice(dev.Id);
            AudioOutputsPanel.Visibility = Visibility.Collapsed;
            OutputChevron.Text = "\uE70D";
            RefreshVolumeUi();
            UpdateLayout();
            PositionNearTaskbar();
        }
    }

    // --- Microphone Controls ---
    private void MicVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingVolume)
            return;

        int pct = (int)Math.Round(e.NewValue);
        _audioService.SetMicVolumePercent(pct);
        MicPercentText.Text = pct == 0 ? "0%" : $"{pct}%";
        UpdateMicMuteVisual(pct == 0);
    }

    private void MicMuteButton_Click(object sender, RoutedEventArgs e)
    {
        _audioService.ToggleMicMute();
        RefreshVolumeUi();
    }

    private void MicSection_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        int delta = e.Delta > 0 ? 2 : -2;
        _audioService.StepMicVolume(delta);
        RefreshVolumeUi();
        e.Handled = true;
    }

    private void ToggleInputsList_Click(object sender, RoutedEventArgs e)
    {
        bool open = AudioInputsPanel.Visibility != Visibility.Visible;
        if (open)
        {
            AudioOutputsPanel.Visibility = Visibility.Collapsed;
            OutputChevron.Text = "\uE70D";
            RefreshVolumeUi();
        }
        AudioInputsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        InputChevron.Text = open ? "\uE70E" : "\uE70D";
        UpdateLayout();
        PositionNearTaskbar();
    }

    private void SelectAudioInput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: AudioOutputDevice dev })
        {
            _audioService.SetDefaultInputDevice(dev.Id);
            AudioInputsPanel.Visibility = Visibility.Collapsed;
            InputChevron.Text = "\uE70D";
            RefreshVolumeUi();
            UpdateLayout();
            PositionNearTaskbar();
        }
    }

    public void PositionNearTaskbar()
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens.First();
        var workArea = screen.WorkingArea;

        double dpiX = 1.0;
        double dpiY = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            dpiX = source.CompositionTarget.TransformToDevice.M11;
            dpiY = source.CompositionTarget.TransformToDevice.M22;
        }
        else
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            dpiX = dpi.DpiScaleX;
            dpiY = dpi.DpiScaleY;
        }

        double workRight = workArea.Right / dpiX;
        double workBottom = workArea.Bottom / dpiY;
        double workLeft = workArea.Left / dpiX;
        double workTop = workArea.Top / dpiY;

        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = ActualHeight > 0 ? ActualHeight : 320;

        const double margin = 12.0;

        double left = workRight - width - margin;
        double top = workBottom - height - margin;

        if (left < workLeft + margin) left = workLeft + margin;
        if (top < workTop + margin) top = workTop + margin;

        Left = Math.Round(left);
        Top = Math.Round(top);
    }

    public async Task RefreshAsync(bool forceFresh = false, bool animateSpinner = false)
    {
        if (_isRefreshing)
        {
            _refreshQueued = true;
            _refreshQueuedForceFresh |= forceFresh;
            return;
        }

        _isRefreshing = true;
        try
        {
            do
            {
                _refreshQueued = false;
                bool useFresh = forceFresh || _refreshQueuedForceFresh;
                _refreshQueuedForceFresh = false;
                forceFresh = false;

                var snapshot = await _bluetoothService.GetSnapshotAsync(forceFresh: useFresh);
                ApplySnapshot(snapshot);
                RefreshVolumeUi();
                SnapshotUpdated?.Invoke(snapshot.IsRadioOn, snapshot.Devices);

                if (IsVisible)
                {
                    UpdateLayout();
                    PositionNearTaskbar();
                }
            }
            while (_refreshQueued);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ApplySnapshot(BluetoothSnapshot snapshot)
    {
        _isUpdatingToggle = true;
        RadioToggle.IsEnabled = snapshot.HasRadio;
        RadioToggle.IsChecked = snapshot.IsRadioOn;
        FooterAddButton.IsEnabled = snapshot.IsRadioOn;
        _isUpdatingToggle = false;

        var existingByKey = _devices.ToDictionary(GetDeviceKey, StringComparer.OrdinalIgnoreCase);
        var incomingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int targetIndex = 0; targetIndex < snapshot.Devices.Count; targetIndex++)
        {
            var fresh = snapshot.Devices[targetIndex];
            string key = GetDeviceKey(fresh);
            incomingKeys.Add(key);

            if (existingByKey.TryGetValue(key, out var current))
            {
                current.Name = fresh.Name;
                current.IsDisabled = fresh.IsDisabled;
                current.IsConnected = fresh.IsConnected;
                current.BatteryLevel = fresh.BatteryLevel;
                current.Category = fresh.Category;
                current.ClassicId ??= fresh.ClassicId;
                current.BleId ??= fresh.BleId;
                current.PnpInstanceId = fresh.PnpInstanceId ?? current.PnpInstanceId;
                current.SupportsAudio = current.SupportsAudio || fresh.SupportsAudio;
                if (current.BluetoothAddress == 0) current.BluetoothAddress = fresh.BluetoothAddress;

                int curIdx = _devices.IndexOf(current);
                if (curIdx >= 0 && curIdx != targetIndex)
                    _devices.Move(curIdx, targetIndex);
            }
            else
            {
                _devices.Insert(Math.Min(targetIndex, _devices.Count), fresh);
            }
        }

        for (int i = _devices.Count - 1; i >= 0; i--)
        {
            if (!incomingKeys.Contains(GetDeviceKey(_devices[i])))
                _devices.RemoveAt(i);
        }

        if (_devices.Count == 0)
        {
            DevicesScroll.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Visible;
            EmptyStateText.Text = snapshot.IsRadioOn ? "Нет подключённых устройств" : "Bluetooth выключен";
        }
        else
        {
            DevicesScroll.Visibility = Visibility.Visible;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private static string GetDeviceKey(BluetoothDeviceItem d)
        => d.ContainerId != Guid.Empty ? $"C:{d.ContainerId:N}" : d.BluetoothAddress > 0 ? $"A:{d.AddressHex}" : $"I:{d.Id}";

    private void RowContextMenu_Opened(object sender, RoutedEventArgs e) => _suppressAutoHideCount++;

    private void RowContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoHideCount > 0)
            _suppressAutoHideCount--;
    }

    private async void DeviceAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: BluetoothDeviceItem item })
            return;

        await ToggleDeviceConnectionAsync(item);
    }

    private async void ContextToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { DataContext: BluetoothDeviceItem item })
            await ToggleDeviceConnectionAsync(item);
    }

    private async void ContextUnpair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem { DataContext: BluetoothDeviceItem item } || item.IsBusy)
            return;

        item.IsBusy = true;
        item.TransientStatus = "Удаление...";
        _suppressAutoHideCount++;
        try
        {
            bool ok = await _bluetoothService.TryUnpairDeviceAsync(item);
            if (!ok)
            {
                item.TransientStatus = "Не удалось удалить";
                await Task.Delay(1400);
            }
        }
        finally
        {
            if (_suppressAutoHideCount > 0) _suppressAutoHideCount--;
            item.TransientStatus = null;
            item.IsBusy = false;
        }

        await RefreshAsync(forceFresh: true);
    }

    private async Task ToggleDeviceConnectionAsync(BluetoothDeviceItem item)
    {
        if (item.IsBusy)
            return;

        item.IsBusy = true;
        bool wasConnected = item.IsConnected;
        item.TransientStatus = wasConnected ? "Отключение..." : "Подключение...";
        _suppressAutoHideCount++;

        try
        {
            bool ok = wasConnected
                ? await _bluetoothService.TryDisconnectDeviceAsync(item)
                : await _bluetoothService.TryConnectDeviceAsync(item);

            if (!ok)
            {
                item.TransientStatus = wasConnected ? "Отменено / не отключено" : "Устройство не отвечает";
                await Task.Delay(1500);
            }
        }
        finally
        {
            if (_suppressAutoHideCount > 0) _suppressAutoHideCount--;
            item.TransientStatus = null;
            item.IsBusy = false;
        }

        await RefreshAsync(forceFresh: true);

        if (IsVisible)
            Activate();
    }

    // --- In-Widget Device Scanner & Pairing ---
    private void AddDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanMode)
        {
            ExitScanMode();
            return;
        }

        EnterScanMode();
    }

    private void BackFromScanButton_Click(object sender, RoutedEventArgs e) => ExitScanMode();

    private void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        StopNearbyWatcher();
        _discovered.Clear();
        _discoveredById.Clear();
        _discoveredByAddr.Clear();
        UpdateScanEmptyState();
        StartNearbyWatcher();
    }

    private void EnterScanMode()
    {
        _isScanMode = true;
        MainHeader.Visibility = Visibility.Collapsed;
        AudioControlCard.Visibility = Visibility.Collapsed;
        MainBody.Visibility = Visibility.Collapsed;
        ScanHeader.Visibility = Visibility.Visible;
        ScanBody.Visibility = Visibility.Visible;
        FooterAddButton.Visibility = Visibility.Collapsed;

        _discovered.Clear();
        _discoveredById.Clear();
        _discoveredByAddr.Clear();
        PairingPromptCard.Visibility = Visibility.Collapsed;
        UpdateScanEmptyState();
        StartNearbyWatcher();

        var pulse = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(750))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        ScanPulseDot.BeginAnimation(OpacityProperty, pulse);

        UpdateLayout();
        PositionNearTaskbar();
    }

    private void ExitScanMode()
    {
        _isScanMode = false;
        CancelPendingPairingPrompt();
        StopNearbyWatcher();
        ScanPulseDot.BeginAnimation(OpacityProperty, null);

        ScanHeader.Visibility = Visibility.Collapsed;
        ScanBody.Visibility = Visibility.Collapsed;
        MainHeader.Visibility = Visibility.Visible;
        AudioControlCard.Visibility = Visibility.Visible;
        MainBody.Visibility = Visibility.Visible;
        FooterAddButton.Visibility = Visibility.Visible;

        UpdateLayout();
        PositionNearTaskbar();
        _ = RefreshAsync(forceFresh: true);
    }

    private void StartNearbyWatcher()
    {
        StopNearbyWatcher();

        try
        {
            _nearbyWatcher = _bluetoothService.CreateNearbyWatcher();
            _nearbyWatcher.Added += NearbyWatcher_Added;
            _nearbyWatcher.Updated += NearbyWatcher_Updated;
            _nearbyWatcher.Removed += NearbyWatcher_Removed;
            _nearbyWatcher.Start();
        }
        catch { }
    }

    private void StopNearbyWatcher()
    {
        if (_nearbyWatcher is null)
            return;

        try
        {
            _nearbyWatcher.Added -= NearbyWatcher_Added;
            _nearbyWatcher.Updated -= NearbyWatcher_Updated;
            _nearbyWatcher.Removed -= NearbyWatcher_Removed;
            if (_nearbyWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                _nearbyWatcher.Stop();
        }
        catch { }
        finally
        {
            _nearbyWatcher = null;
        }
    }

    private void NearbyWatcher_Added(DeviceWatcher sender, DeviceInformation info)
    {
        var built = BluetoothService.TryBuildDiscoveredItem(info);
        if (built is null)
            return;

        Dispatcher.BeginInvoke(() => UpsertDiscoveredItem(built));
    }

    private void NearbyWatcher_Updated(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (!_isScanMode)
                return;

            if (_discoveredById.TryGetValue(update.Id, out var existing))
            {
                existing.DeviceInfo.Update(update);
                if (!string.IsNullOrWhiteSpace(existing.DeviceInfo.Name))
                    existing.Name = existing.DeviceInfo.Name.Trim();

                if (update.Properties.TryGetValue("System.Devices.Aep.SignalStrength", out var sigObj))
                {
                    if (sigObj is int i) existing.Rssi = i;
                    else if (sigObj is short s) existing.Rssi = s;
                    else if (sigObj is sbyte sb) existing.Rssi = sb;
                }
            }
            else
            {
                try
                {
                    var fullInfo = await DeviceInformation.CreateFromIdAsync(update.Id,
                        ["System.Devices.Aep.DeviceAddress", "System.Devices.Aep.CanPair", "System.Devices.Aep.Category", "System.Devices.Aep.SignalStrength", "System.Devices.Aep.ProtocolId"],
                        DeviceInformationKind.AssociationEndpoint);

                    var built = BluetoothService.TryBuildDiscoveredItem(fullInfo);
                    if (built is not null && _isScanMode)
                        UpsertDiscoveredItem(built);
                }
                catch { }
            }
        });
    }

    private void UpsertDiscoveredItem(DiscoveredDeviceItem built)
    {
        if (!_isScanMode)
            return;

        if (_discoveredById.TryGetValue(built.Id, out var existing) ||
            (!string.IsNullOrEmpty(built.AddressKey) && _discoveredByAddr.TryGetValue(built.AddressKey, out existing)))
        {
            existing.Name = built.Name;
            if (built.Rssi.HasValue) existing.Rssi = built.Rssi;
            if (existing.Category == DeviceCategory.Generic && built.Category != DeviceCategory.Generic)
                existing.Category = built.Category;
            _discoveredById[built.Id] = existing;
            return;
        }

        _discoveredById[built.Id] = built;
        if (!string.IsNullOrEmpty(built.AddressKey))
            _discoveredByAddr[built.AddressKey] = built;

        int insertIdx = 0;
        int newRssi = built.Rssi ?? -999;
        while (insertIdx < _discovered.Count && (_discovered[insertIdx].Rssi ?? -999) >= newRssi)
            insertIdx++;

        _discovered.Insert(insertIdx, built);
        UpdateScanEmptyState();
        UpdateLayout();
        PositionNearTaskbar();
    }

    private void NearbyWatcher_Removed(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_discoveredById.Remove(update.Id, out var existing))
            {
                if (!string.IsNullOrEmpty(existing.AddressKey))
                    _discoveredByAddr.Remove(existing.AddressKey);
                _discovered.Remove(existing);
                UpdateScanEmptyState();
            }
        });
    }

    private void UpdateScanEmptyState()
    {
        bool hasAny = _discovered.Count > 0;
        ScanScroll.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        ScanEmptyPanel.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void PairDiscovered_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: DiscoveredDeviceItem item } || item.IsPairing)
            return;

        item.IsPairing = true;
        item.StatusText = "Сопряжение...";
        _suppressAutoHideCount++;

        try
        {
            var status = await _bluetoothService.PairDeviceAsync(item.DeviceInfo, async args =>
            {
                var response = await Dispatcher.InvokeAsync(() => ShowInlinePairingPromptAsync(item.Name, args)).Task.Unwrap();
                if (response.Accepted)
                {
                    if (args.PairingKind == DevicePairingKinds.ProvidePin)
                        args.Accept(response.Pin ?? string.Empty);
                    else
                        args.Accept();
                }
            });

            if (status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
            {
                item.StatusText = "Добавлено!";
                await Task.Delay(700);
                ExitScanMode();
            }
            else
            {
                item.StatusText = status switch
                {
                    DevicePairingResultStatus.AuthenticationFailure => "Неверный PIN / отказ",
                    DevicePairingResultStatus.RejectedByHandler => "Отменено",
                    DevicePairingResultStatus.ConnectionRejected => "Устройство отклонило запрос",
                    _ => "Не удалось подключить"
                };
                await Task.Delay(1800);
                item.StatusText = null;
            }
        }
        catch
        {
            item.StatusText = "Ошибка сопряжения";
            await Task.Delay(1500);
            item.StatusText = null;
        }
        finally
        {
            if (_suppressAutoHideCount > 0) _suppressAutoHideCount--;
            PairingPromptCard.Visibility = Visibility.Collapsed;
            item.IsPairing = false;
        }
    }

    private Task<(bool Accepted, string? Pin)> ShowInlinePairingPromptAsync(string deviceName, DevicePairingRequestedEventArgs args)
    {
        CancelPendingPairingPrompt();
        _pairingTcs = new TaskCompletionSource<(bool, string?)>();

        PairingPromptTitle.Text = deviceName;
        PairingPinDisplay.Visibility = Visibility.Collapsed;
        PairingPinInput.Visibility = Visibility.Collapsed;
        PairingConfirmButton.Visibility = Visibility.Visible;

        switch (args.PairingKind)
        {
            case DevicePairingKinds.ConfirmPinMatch:
                PairingPromptMessage.Text = "Убедитесь, что код совпадает на устройстве:";
                PairingPinDisplay.Text = args.Pin;
                PairingPinDisplay.Visibility = Visibility.Visible;
                PairingConfirmButton.Content = "Подтвердить";
                break;

            case DevicePairingKinds.DisplayPin:
                PairingPromptMessage.Text = "Введите этот код на устройстве и нажмите Enter:";
                PairingPinDisplay.Text = args.Pin;
                PairingPinDisplay.Visibility = Visibility.Visible;
                PairingConfirmButton.Content = "Готово";
                break;

            case DevicePairingKinds.ProvidePin:
                PairingPromptMessage.Text = "Введите PIN-код устройства (обычно 0000 или 1234):";
                PairingPinInput.Text = "0000";
                PairingPinInput.Visibility = Visibility.Visible;
                PairingConfirmButton.Content = "Подключить";
                break;

            default:
                PairingPromptMessage.Text = "Подтвердить сопряжение с устройством?";
                PairingConfirmButton.Content = "Подтвердить";
                break;
        }

        PairingPromptCard.Visibility = Visibility.Visible;
        UpdateLayout();
        PositionNearTaskbar();

        if (PairingPinInput.Visibility == Visibility.Visible)
        {
            PairingPinInput.Focus();
            PairingPinInput.SelectAll();
        }

        return _pairingTcs.Task;
    }

    private void PairingConfirm_Click(object sender, RoutedEventArgs e)
    {
        string? pin = PairingPinInput.Visibility == Visibility.Visible ? PairingPinInput.Text.Trim() : null;
        PairingPromptCard.Visibility = Visibility.Collapsed;
        _pairingTcs?.TrySetResult((true, pin));
        _pairingTcs = null;
    }

    private void PairingCancel_Click(object sender, RoutedEventArgs e) => CancelPendingPairingPrompt();

    private void CancelPendingPairingPrompt()
    {
        PairingPromptCard.Visibility = Visibility.Collapsed;
        _pairingTcs?.TrySetResult((false, null));
        _pairingTcs = null;
    }

    private async void RadioToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingToggle)
            return;

        bool target = RadioToggle.IsChecked == true;
        RadioToggle.IsEnabled = false;
        await _bluetoothService.SetRadioEnabledAsync(target);
        await Task.Delay(450);
        RadioToggle.IsEnabled = true;
        await RefreshAsync(forceFresh: true);
    }

    private void StartupButton_Click(object sender, RoutedEventArgs e)
    {
        bool next = !StartupService.IsEnabled();
        if (StartupService.SetEnabled(next))
        {
            UpdateStartupVisual(next);
            StartupChanged?.Invoke(next);
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (_pairingTcs is null && _suppressAutoHideCount == 0)
            HideFlyout();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isScanMode)
                ExitScanMode();
            else
                HideFlyout();
        }
    }
}
