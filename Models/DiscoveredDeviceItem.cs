using System.ComponentModel;
using System.Runtime.CompilerServices;
using Windows.Devices.Enumeration;

namespace BluetoothTrayWidget.Models;

public sealed class DiscoveredDeviceItem : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private int? _rssi;
    private bool _isPairing;
    private string? _statusText;
    private DeviceCategory _category = DeviceCategory.Generic;

    public required string Id { get; init; }
    public string AddressKey { get; init; } = string.Empty;
    public required DeviceInformation DeviceInfo { get; set; }
    public bool IsLowEnergy { get; init; }
    public bool CanPair { get; set; }

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }

    public int? Rssi
    {
        get => _rssi;
        set
        {
            if (_rssi != value)
            {
                _rssi = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Subtitle));
            }
        }
    }

    public bool IsPairing
    {
        get => _isPairing;
        set
        {
            if (_isPairing != value)
            {
                _isPairing = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanClickPair));
                OnPropertyChanged(nameof(Subtitle));
            }
        }
    }

    public string? StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Subtitle));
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

    public bool CanClickPair => !IsPairing;

    public string Subtitle
    {
        get
        {
            if (!string.IsNullOrEmpty(StatusText))
                return StatusText;
            string proto = IsLowEnergy ? "Bluetooth LE" : "Bluetooth";
            if (Rssi.HasValue)
            {
                string sig = Rssi.Value >= -60 ? "отличный сигнал" : Rssi.Value >= -78 ? "хороший сигнал" : "слабый сигнал";
                return $"{proto} • {sig}";
            }
            return proto;
        }
    }

    public string CategoryGlyph => Category switch
    {
        DeviceCategory.Headphones or DeviceCategory.Earbuds => "\uE7F6",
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
