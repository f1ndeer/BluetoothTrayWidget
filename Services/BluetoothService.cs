using System.Diagnostics;
using BluetoothTrayWidget.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace BluetoothTrayWidget.Services;

public sealed class BluetoothSnapshot
{
    public bool HasRadio { get; init; }
    public bool IsRadioOn { get; init; }
    public List<BluetoothDeviceItem> Devices { get; init; } = [];
}

public sealed class BluetoothService : IDisposable
{
    private const string ClassicProtocolId = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}";
    private const string BleProtocolId = "{bb7bb05e-5972-42b5-94fc-76eaa7084d49}";

    private static readonly string[] PairedProperties =
    [
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.ContainerId",
        "System.Devices.Aep.Category"
    ];

    private static readonly string[] NearbyProperties =
    [
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.CanPair",
        "System.Devices.Aep.Category",
        "System.Devices.Aep.SignalStrength",
        "System.Devices.Aep.ProtocolId"
    ];

    private static readonly Guid BatteryServiceUuid = new("0000180F-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryLevelCharUuid = new("00002A19-0000-1000-8000-00805F9B34FB");

    private DeviceWatcher? _pairedWatcher;
    private Radio? _monitoredRadio;
    private bool _disposed;

    public event Action? StateChanged;

    public async Task StartLiveMonitoringAsync()
    {
        if (_disposed)
            return;

        // 1. Subscribe to live Bluetooth Radio ON/OFF state changes
        try
        {
            await Radio.RequestAccessAsync();
            var radios = await Radio.GetRadiosAsync();
            var btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (btRadio is not null && _monitoredRadio is null)
            {
                _monitoredRadio = btRadio;
                _monitoredRadio.StateChanged += OnRadioStateChanged;
            }
        }
        catch { }

        // 2. Watch all paired Classic + BLE devices for real-time connection / pairing changes
        if (_pairedWatcher is null)
        {
            try
            {
                string aqs =
                    $"(System.Devices.Aep.ProtocolId:=\"{ClassicProtocolId}\" OR System.Devices.Aep.ProtocolId:=\"{BleProtocolId}\") " +
                    "AND System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";

                _pairedWatcher = DeviceInformation.CreateWatcher(
                    aqs,
                    ["System.Devices.Aep.IsConnected", "System.Devices.Aep.IsPaired"],
                    DeviceInformationKind.AssociationEndpoint);

                _pairedWatcher.Added += (_, _) => StateChanged?.Invoke();
                _pairedWatcher.Updated += (_, _) => StateChanged?.Invoke();
                _pairedWatcher.Removed += (_, _) => StateChanged?.Invoke();
                _pairedWatcher.Start();
            }
            catch { }
        }
    }

    private void OnRadioStateChanged(Radio sender, object args) => StateChanged?.Invoke();

    public async Task<BluetoothSnapshot> GetSnapshotAsync(bool forceFresh = false, CancellationToken ct = default)
    {
        var radioTask = QueryRadioStateAsync(ct);
        var pnpTask = Task.Run(NativeMethods.QueryAllPnpDevices, ct);
        var classicTask = FindPairedSafeAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true), ct);
        var bleTask = FindPairedSafeAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), ct);

        await Task.WhenAll(radioTask, pnpTask, classicTask, bleTask);

        var (hasRadio, isRadioOn) = radioTask.Result;
        var (pnpByContainer, usbRadioDevices) = pnpTask.Result;
        var merged = new Dictionary<string, BluetoothDeviceItem>(StringComparer.OrdinalIgnoreCase);

        if (isRadioOn)
        {
            MergeInfos(classicTask.Result, isLowEnergy: false, merged, pnpByContainer);
            MergeInfos(bleTask.Result, isLowEnergy: true, merged, pnpByContainer);
        }

        // Merge connected 2.4 GHz USB radio-channel wireless devices (e.g., SIGMA-W420, 2.4G mice/headsets)
        foreach (var usb in usbRadioDevices)
        {
            string key = usb.ContainerId != Guid.Empty ? $"C:{usb.ContainerId:N}" : $"U:{usb.InstanceId}";
            if (merged.ContainsKey(key))
                continue;

            var cat = InferUsbCategory(usb);
            merged[key] = new BluetoothDeviceItem
            {
                Id = $"USB24G:{usb.InstanceId}",
                PnpInstanceId = usb.InstanceId,
                ContainerId = usb.ContainerId,
                Name = usb.Name,
                IsRadio24Ghz = true,
                IsDisabled = usb.IsDisabled,
                IsConnected = !usb.IsDisabled,
                BatteryLevel = usb.Battery,
                Category = cat,
                SupportsAudio = usb.HasAudio
            };
        }

        // Fresh or cached GATT Battery fallback for connected BLE devices
        foreach (var item in merged.Values)
        {
            if (item.IsConnected && !item.IsRadio24Ghz && !string.IsNullOrEmpty(item.BleId) && (forceFresh || !item.HasBattery))
            {
                var gattBattery = await TryReadBleBatteryAsync(item.BleId, forceFresh, ct);
                if (gattBattery.HasValue)
                    item.BatteryLevel = gattBattery.Value;
            }
        }

        var ordered = merged.Values
            .OrderByDescending(d => d.IsConnected)
            .ThenBy(d => d.IsDisabled)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new BluetoothSnapshot
        {
            HasRadio = hasRadio,
            IsRadioOn = isRadioOn,
            Devices = ordered
        };
    }

    private static DeviceCategory InferUsbCategory(UsbRadioDeviceInfo usb)
    {
        if (usb.HasAudio) return DeviceCategory.Headphones;
        if (usb.HasMouse) return DeviceCategory.Mouse;
        if (usb.HasKeyboard) return DeviceCategory.Keyboard;
        return InferCategory(usb.Name, new Dictionary<string, object>());
    }

    private async Task<(bool HasRadio, bool IsRadioOn)> QueryRadioStateAsync(CancellationToken ct)
    {
        try
        {
            if (_monitoredRadio is not null)
                return (true, _monitoredRadio.State == RadioState.On);

            var radios = await Radio.GetRadiosAsync().AsTask(ct);
            var btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (btRadio is not null)
                return (true, btRadio.State == RadioState.On);
        }
        catch { }

        return (true, true);
    }

    private static async Task<IReadOnlyList<DeviceInformation>> FindPairedSafeAsync(string selector, CancellationToken ct)
    {
        try
        {
            return await DeviceInformation.FindAllAsync(selector, PairedProperties).AsTask(ct);
        }
        catch
        {
            return [];
        }
    }

    private static void MergeInfos(
        IReadOnlyList<DeviceInformation> infos,
        bool isLowEnergy,
        Dictionary<string, BluetoothDeviceItem> merged,
        Dictionary<Guid, PnpBluetoothInfo> pnpByContainer)
    {
        foreach (var info in infos)
        {
            if (string.IsNullOrWhiteSpace(info.Name))
                continue;

            bool aepConnected = TryGetBool(info.Properties, "System.Devices.Aep.IsConnected");
            Guid containerId = TryGetGuid(info.Properties, "System.Devices.Aep.ContainerId");
            ulong address = ParseMacAddress(TryGetString(info.Properties, "System.Devices.Aep.DeviceAddress"));
            var category = InferCategory(info.Name, info.Properties);

            string mergeKey = containerId != Guid.Empty
                ? $"C:{containerId:N}"
                : address > 0
                    ? $"A:{address:X12}"
                    : $"N:{info.Name.Trim()}";

            pnpByContainer.TryGetValue(containerId, out var pnp);

            // Live kernel PnP DEVPKEY_Device_IsConnected is authoritative (no WinRT AEP cache lag)
            bool isDisabled = pnp?.IsDisabled ?? false;
            bool isConnected = !isDisabled && (pnp?.IsConnected ?? aepConnected);
            int? battery = pnp?.Battery;
            string? instanceId = pnp?.PrimaryInstanceId;

            if (merged.TryGetValue(mergeKey, out var existing))
            {
                existing.IsDisabled = existing.IsDisabled || isDisabled;
                existing.IsConnected = !existing.IsDisabled && (existing.IsConnected || isConnected);
                if (isLowEnergy) existing.BleId ??= info.Id;
                else existing.ClassicId ??= info.Id;

                existing.PnpInstanceId ??= instanceId;

                if (existing.BluetoothAddress == 0 && address > 0)
                    existing.BluetoothAddress = address;

                if (!existing.BatteryLevel.HasValue && battery.HasValue)
                    existing.BatteryLevel = battery;

                if (existing.Category == DeviceCategory.Generic && category != DeviceCategory.Generic)
                    existing.Category = category;

                if (!isLowEnergy)
                    existing.SupportsAudio = existing.SupportsAudio || category is DeviceCategory.Headphones or DeviceCategory.Earbuds or DeviceCategory.Speaker;
            }
            else
            {
                merged[mergeKey] = new BluetoothDeviceItem
                {
                    Id = info.Id,
                    ClassicId = isLowEnergy ? null : info.Id,
                    BleId = isLowEnergy ? info.Id : null,
                    PnpInstanceId = instanceId,
                    BluetoothAddress = address,
                    ContainerId = containerId,
                    IsLowEnergy = isLowEnergy,
                    Name = info.Name.Trim(),
                    IsDisabled = isDisabled,
                    IsConnected = isConnected,
                    BatteryLevel = battery,
                    Category = category,
                    SupportsAudio = !isLowEnergy && category is DeviceCategory.Headphones or DeviceCategory.Earbuds or DeviceCategory.Speaker
                };
            }
        }
    }

    private static async Task<int?> TryReadBleBatteryAsync(string bleId, bool forceFresh, CancellationToken ct)
    {
        try
        {
            using var ble = await BluetoothLEDevice.FromIdAsync(bleId).AsTask(ct);
            if (ble is null) return null;

            var cacheMode = forceFresh ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
            var servicesResult = await ble.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Cached).AsTask(ct);
            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
                return null;

            using var service = servicesResult.Services[0];
            var charsResult = await service.GetCharacteristicsForUuidAsync(BatteryLevelCharUuid, BluetoothCacheMode.Cached).AsTask(ct);
            if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
                return null;

            var readResult = await charsResult.Characteristics[0].ReadValueAsync(cacheMode).AsTask(ct);
            if (readResult.Status != GattCommunicationStatus.Success || readResult.Value is null || readResult.Value.Length == 0)
                return null;

            using var reader = DataReader.FromBuffer(readResult.Value);
            byte level = reader.ReadByte();
            return level <= 100 ? level : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> SetRadioEnabledAsync(bool enable)
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed)
                return false;

            var btRadio = _monitoredRadio;
            if (btRadio is null)
            {
                var radios = await Radio.GetRadiosAsync();
                btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            }

            if (btRadio is null)
                return false;

            var result = await btRadio.SetStateAsync(enable ? RadioState.On : RadioState.Off);
            return result == RadioAccessStatus.Allowed;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> TryDisconnectDeviceAsync(BluetoothDeviceItem item, CancellationToken ct = default)
    {
        try
        {
            // 0. 2.4 GHz USB wireless dongle device: disable its USB PnP node cleanly
            if (item.IsRadio24Ghz && !string.IsNullOrEmpty(item.PnpInstanceId))
            {
                return await Task.Run(() => NativeMethods.TrySetPnpDeviceEnabled(item.PnpInstanceId, enable: false), ct);
            }

            // 1. Official Windows Quick Settings API for Bluetooth Audio (zero UAC, stays disconnected)
            if (item.ContainerId != Guid.Empty && (item.SupportsAudio || !item.IsLowEnergy))
            {
                bool audioSent = await Task.Run(() => BluetoothAudioController.TrySetAudioConnection(item.ContainerId, connect: false), ct);
                if (audioSent)
                {
                    if (await WaitForConnectionStateAsync(item.ContainerId, desiredConnected: false, timeoutMs: 2200, ct))
                        return true;
                }
            }

            // 2. Classic BR/EDR radio ACL disconnect (works without Admin for non-audio Classic BT)
            if (!item.IsLowEnergy && item.BluetoothAddress != 0)
            {
                bool aclDropped = await Task.Run(() => NativeMethods.DisconnectBluetoothAddress(item.BluetoothAddress), ct);
                if (aclDropped && await WaitForConnectionStateAsync(item.ContainerId, desiredConnected: false, timeoutMs: 1400, ct))
                    return true;
            }

            // 3. BLE HID / stubborn devices (e.g. BLE mouse R1mouse2): Windows forbids user-mode BLE link drop,
            //    so cleanly disable the PnP device node (can be re-enabled anytime with "Подкл.")
            string? instanceId = item.PnpInstanceId ?? ResolveInstanceId(item.ContainerId);
            if (!string.IsNullOrEmpty(instanceId))
            {
                bool disabled = await Task.Run(() => NativeMethods.TrySetPnpDeviceEnabled(instanceId, enable: false), ct);
                if (disabled)
                {
                    await WaitForConnectionStateAsync(item.ContainerId, desiredConnected: false, timeoutMs: 2000, ct);
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public async Task<bool> TryConnectDeviceAsync(BluetoothDeviceItem item, CancellationToken ct = default)
    {
        try
        {
            // 0. 2.4 GHz USB wireless dongle device: re-enable its USB PnP node cleanly
            if (item.IsRadio24Ghz && !string.IsNullOrEmpty(item.PnpInstanceId))
            {
                return await Task.Run(() => NativeMethods.TrySetPnpDeviceEnabled(item.PnpInstanceId, enable: true), ct);
            }

            // 1. If the device was previously disabled in PnP (e.g., BLE mouse R1mouse2), re-enable it first
            string? instanceId = item.PnpInstanceId ?? ResolveInstanceId(item.ContainerId);
            if (item.IsDisabled && !string.IsNullOrEmpty(instanceId))
            {
                bool enabled = await Task.Run(() => NativeMethods.TrySetPnpDeviceEnabled(instanceId, enable: true), ct);
                if (!enabled)
                    return false;

                if (await WaitForConnectionStateAsync(item.ContainerId, desiredConnected: true, timeoutMs: 3500, ct))
                    return true;
            }

            // 2. Official Windows Quick Settings API for Bluetooth Audio (actually connects A2DP + HFP!)
            if (item.ContainerId != Guid.Empty && (item.SupportsAudio || !item.IsLowEnergy))
            {
                bool audioSent = await Task.Run(() => BluetoothAudioController.TrySetAudioConnection(item.ContainerId, connect: true), ct);
                if (audioSent && await WaitForConnectionStateAsync(item.ContainerId, desiredConnected: true, timeoutMs: 4000, ct))
                    return true;
            }

            // 3. Classic RFCOMM / BLE GATT wake fallback
            if (!string.IsNullOrEmpty(item.ClassicId))
            {
                using var btDevice = await BluetoothDevice.FromIdAsync(item.ClassicId).AsTask(ct);
                if (btDevice is not null)
                {
                    var rfcomm = await btDevice.GetRfcommServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                    foreach (var s in rfcomm.Services) s.Dispose();
                    if (btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        return true;
                }
            }

            if (!string.IsNullOrEmpty(item.BleId))
            {
                using var bleDevice = await BluetoothLEDevice.FromIdAsync(item.BleId).AsTask(ct);
                if (bleDevice is not null)
                {
                    var gatt = await bleDevice.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                    foreach (var s in gatt.Services) s.Dispose();
                    if (bleDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        return true;
                }
            }

            return await WaitForConnectionStateAsync(item.ContainerId, desiredConnected: true, timeoutMs: 1200, ct);
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveInstanceId(Guid containerId)
    {
        if (containerId == Guid.Empty) return null;
        var map = NativeMethods.QueryBluetoothPnpInfoByContainer();
        return map.TryGetValue(containerId, out var info) ? info.PrimaryInstanceId : null;
    }

    private static async Task<bool> WaitForConnectionStateAsync(Guid containerId, bool desiredConnected, int timeoutMs, CancellationToken ct)
    {
        if (containerId == Guid.Empty)
        {
            await Task.Delay(Math.Min(timeoutMs, 600), ct);
            return false;
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(250, ct);
            var pnp = await Task.Run(NativeMethods.QueryBluetoothPnpInfoByContainer, ct);
            if (pnp.TryGetValue(containerId, out var info))
            {
                bool currentConnected = !info.IsDisabled && (info.IsConnected ?? false);
                if (currentConnected == desiredConnected)
                    return true;
            }
        }

        return false;
    }

    public async Task<bool> TryUnpairDeviceAsync(BluetoothDeviceItem item, CancellationToken ct = default)
    {
        try
        {
            if (item.IsDisabled)
            {
                string? instanceId = item.PnpInstanceId ?? ResolveInstanceId(item.ContainerId);
                if (!string.IsNullOrEmpty(instanceId))
                    await Task.Run(() => NativeMethods.TrySetPnpDeviceEnabled(instanceId, enable: true), ct);
            }

            if (item.IsConnected && item.ContainerId != Guid.Empty && item.SupportsAudio)
                await Task.Run(() => BluetoothAudioController.TrySetAudioConnection(item.ContainerId, connect: false), ct);

            bool anyUnpaired = false;
            string?[] ids = [item.ClassicId, item.BleId, item.Id];
            foreach (var id in ids.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var info = await DeviceInformation.CreateFromIdAsync(id!).AsTask(ct);
                    if (info?.Pairing is { IsPaired: true })
                    {
                        var res = await info.Pairing.UnpairAsync().AsTask(ct);
                        if (res.Status is DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired)
                            anyUnpaired = true;
                    }
                }
                catch { }
            }

            return anyUnpaired;
        }
        catch
        {
            return false;
        }
    }

    // --- In-Widget Nearby Bluetooth Discovery & Pairing ---
    public DeviceWatcher CreateNearbyWatcher()
    {
        string aqs =
            $"(System.Devices.Aep.ProtocolId:=\"{ClassicProtocolId}\" OR System.Devices.Aep.ProtocolId:=\"{BleProtocolId}\") " +
            "AND System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#False";

        return DeviceInformation.CreateWatcher(aqs, NearbyProperties, DeviceInformationKind.AssociationEndpoint);
    }

    public static DiscoveredDeviceItem? TryBuildDiscoveredItem(DeviceInformation info)
    {
        if (string.IsNullOrWhiteSpace(info.Name))
            return null;

        string proto = TryGetString(info.Properties, "System.Devices.Aep.ProtocolId") ?? string.Empty;
        bool isBle = proto.Equals(BleProtocolId, StringComparison.OrdinalIgnoreCase) ||
                     info.Id.StartsWith("BluetoothLE#", StringComparison.OrdinalIgnoreCase);

        int? rssi = null;
        if (info.Properties.TryGetValue("System.Devices.Aep.SignalStrength", out var sigObj))
        {
            if (sigObj is int i) rssi = i;
            else if (sigObj is short s) rssi = s;
            else if (sigObj is sbyte sb) rssi = sb;
        }

        string? mac = TryGetString(info.Properties, "System.Devices.Aep.DeviceAddress");

        return new DiscoveredDeviceItem
        {
            Id = info.Id,
            AddressKey = !string.IsNullOrWhiteSpace(mac) ? mac.Replace(":", "").Replace("-", "").ToUpperInvariant() : info.Id,
            DeviceInfo = info,
            Name = info.Name.Trim(),
            IsLowEnergy = isBle,
            CanPair = info.Pairing.CanPair || TryGetBool(info.Properties, "System.Devices.Aep.CanPair"),
            Rssi = rssi,
            Category = InferCategory(info.Name, info.Properties)
        };
    }

    public async Task<DevicePairingResultStatus> PairDeviceAsync(
        DeviceInformation info,
        Func<DevicePairingRequestedEventArgs, Task> onInteractivePrompt)
    {
        var custom = info.Pairing.Custom;

        async void Handler(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
        {
            if (args.PairingKind == DevicePairingKinds.ConfirmOnly)
            {
                args.Accept();
                return;
            }

            var deferral = args.GetDeferral();
            try
            {
                await onInteractivePrompt(args);
            }
            catch { }
            finally
            {
                deferral.Complete();
            }
        }

        custom.PairingRequested += Handler;
        try
        {
            var kinds = DevicePairingKinds.ConfirmOnly
                      | DevicePairingKinds.ConfirmPinMatch
                      | DevicePairingKinds.ProvidePin
                      | DevicePairingKinds.DisplayPin;

            var result = await custom.PairAsync(kinds, DevicePairingProtectionLevel.Default);
            return result.Status;
        }
        finally
        {
            custom.PairingRequested -= Handler;
        }
    }

    public static void OpenWindowsBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:bluetooth",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static DeviceCategory InferCategory(string rawName, IReadOnlyDictionary<string, object> props)
    {
        if (props.TryGetValue("System.Devices.Aep.Category", out var catObj))
        {
            string combined = catObj switch
            {
                string[] arr => string.Join(" ", arr),
                IEnumerable<string> seq => string.Join(" ", seq),
                string s => s,
                _ => string.Empty
            };

            if (!string.IsNullOrEmpty(combined))
            {
                var lower = combined.ToLowerInvariant();
                if (lower.Contains("mouse")) return DeviceCategory.Mouse;
                if (lower.Contains("keyboard")) return DeviceCategory.Keyboard;
                if (lower.Contains("game") || lower.Contains("controller")) return DeviceCategory.Gamepad;
                if (lower.Contains("headphone") || lower.Contains("headset")) return DeviceCategory.Headphones;
                if (lower.Contains("speaker")) return DeviceCategory.Speaker;
                if (lower.Contains("phone")) return DeviceCategory.Phone;
                if (lower.Contains("computer") || lower.Contains("laptop")) return DeviceCategory.Computer;
            }
        }

        string name = rawName.ToLowerInvariant();
        if (name.Contains("mouse") || name.Contains("mx master") || name.Contains("mx anywhere") || name.Contains("logi m") || name.Contains("мышь"))
            return DeviceCategory.Mouse;
        if (name.Contains("keyboard") || name.Contains("keychron") || name.Contains("kbd") || name.Contains("клав"))
            return DeviceCategory.Keyboard;
        if (name.Contains("xbox") || name.Contains("dualsense") || name.Contains("dualshock") || name.Contains("gamepad") || name.Contains("controller") || name.Contains("joy-con"))
            return DeviceCategory.Gamepad;
        if (name.Contains("buds") || name.Contains("tws") || name.Contains("pods") || name.Contains("ear") || name.Contains("head") || name.Contains("wh-") || name.Contains("wf-") || name.Contains("proove") || name.Contains("bw89") || name.Contains("airpods") || name.Contains("freebuds"))
            return DeviceCategory.Headphones;
        if (name.Contains("speaker") || name.Contains("jbl") || name.Contains("marshall") || name.Contains("boombox") || name.Contains("charge") || name.Contains("flip"))
            return DeviceCategory.Speaker;
        if (name.Contains("iphone") || name.Contains("pixel") || name.Contains("galaxy") || name.Contains("xiaomi") || name.Contains("redmi") || name.Contains("phone"))
            return DeviceCategory.Phone;

        return DeviceCategory.Generic;
    }

    private static bool TryGetBool(IReadOnlyDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var val) && val is bool b && b;

    private static Guid TryGetGuid(IReadOnlyDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var val) && val is Guid g ? g : Guid.Empty;

    private static string? TryGetString(IReadOnlyDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var val) ? val?.ToString() : null;

    private static ulong ParseMacAddress(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
            return 0;

        string clean = mac.Replace(":", "").Replace("-", "").Trim();
        return ulong.TryParse(clean, System.Globalization.NumberStyles.HexNumber, null, out ulong result) ? result : 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (_monitoredRadio is not null)
                _monitoredRadio.StateChanged -= OnRadioStateChanged;
        }
        catch { }

        try
        {
            if (_pairedWatcher is not null && _pairedWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                _pairedWatcher.Stop();
        }
        catch { }
    }
}
