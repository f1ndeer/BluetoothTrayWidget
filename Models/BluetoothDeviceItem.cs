using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BluetoothTrayWidget.Models;

public enum DeviceCategory
{
    Generic,
    Headphones,
    Earbuds,
    Speaker,
    Mouse,
    Keyboard,
    Gamepad,
    Phone,
    Computer
}

public sealed class BluetoothDeviceItem : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private bool _isConnected;
    private bool _isDisabled;
    private int? _batteryLevel;
    private bool _isBusy;
    private string? _transientStatus;
    private DeviceCategory _category = DeviceCategory.Generic;

    public required string Id { get; init; }
    public string? ClassicId { get; set; }
    public string? BleId { get; set; }
    public string? PnpInstanceId { get; set; }
    public ulong BluetoothAddress { get; set; }
    public string AddressHex => BluetoothAddress > 0 ? BluetoothAddress.ToString("X12") : string.Empty;
    public Guid ContainerId { get; set; }
    public bool IsLowEnergy { get; set; }
    public bool IsRadio24Ghz { get; set; }
    public bool SupportsAudio { get; set; }

    public bool IsDisabled
    {
        get => _isDisabled;
        set
        {
            if (_isDisabled != value)
            {
                _isDisabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ActionText));
                OnPropertyChanged(nameof(ActionTooltip));
            }
        }
    }

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (_isConnected != value)
            {
                _isConnected = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasBattery));
                OnPropertyChanged(nameof(BatteryText));
                OnPropertyChanged(nameof(IsLowBattery));
                OnPropertyChanged(nameof(BatteryFillRatio));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ActionTooltip));
                OnPropertyChanged(nameof(ActionText));
            }
        }
    }

    public int? BatteryLevel
    {
        get => _batteryLevel;
        set
        {
            if (_batteryLevel != value)
            {
                _batteryLevel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasBattery));
                OnPropertyChanged(nameof(BatteryText));
                OnPropertyChanged(nameof(IsLowBattery));
                OnPropertyChanged(nameof(BatteryFillRatio));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy != value)
            {
                _isBusy = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(CanClickAction));
            }
        }
    }

    public string? TransientStatus
    {
        get => _transientStatus;
        set
        {
            if (_transientStatus != value)
            {
                _transientStatus = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public DeviceCategory Category
    {
        get => _category;
        set
        {
            if (_category != value)
            {
                _category = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CategoryGlyph));
            }
        }
    }

    public bool HasBattery => IsConnected && BatteryLevel.HasValue && BatteryLevel.Value is >= 0 and <= 100;
    public string BatteryText => HasBattery ? $"{BatteryLevel}%" : string.Empty;
    public bool IsLowBattery => HasBattery && BatteryLevel!.Value <= 20;
    public double BatteryFillRatio => HasBattery ? Math.Clamp(BatteryLevel!.Value / 100.0, 0.08, 1.0) : 0;

    public string StatusText => !string.IsNullOrEmpty(TransientStatus)
        ? TransientStatus
        : IsRadio24Ghz
            ? (IsConnected ? "2.4 ГГц • Подключено" : "2.4 ГГц • Отключено")
            : IsConnected
                ? "Подключено"
                : IsDisabled
                    ? "Отключено"
                    : "Не подключено";

    public bool CanClickAction => !IsBusy;
    public string ActionText => IsConnected ? "Откл." : "Подкл.";
    public string ActionTooltip => IsConnected ? "Отключить устройство" : "Подключить устройство";

    // Segoe Fluent Icons / Segoe MDL2 Assets glyphs
    public string CategoryGlyph => Category switch
    {
        DeviceCategory.Headphones => "\uE7F6",
        DeviceCategory.Earbuds => "\uE7F6",
        DeviceCategory.Speaker => "\uE7F5",
        DeviceCategory.Mouse => "\uE962",
        DeviceCategory.Keyboard => "\uE765",
        DeviceCategory.Gamepad => "\uE7FC",
        DeviceCategory.Phone => "\uE8EA",
        DeviceCategory.Computer => "\uE7F8",
        _ => "\uE702"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
