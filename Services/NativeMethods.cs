using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BluetoothTrayWidget.Services;

internal sealed class PnpBluetoothInfo
{
    public int? Battery { get; set; }
    public bool? IsConnected { get; set; }
    public bool IsDisabled { get; set; }
    public string? PrimaryInstanceId { get; set; }
}

internal sealed class UsbRadioDeviceInfo
{
    public required string InstanceId { get; init; }
    public required string Name { get; init; }
    public Guid ContainerId { get; init; }
    public bool IsDisabled { get; init; }
    public bool HasAudio { get; init; }
    public bool HasMouse { get; init; }
    public bool HasKeyboard { get; init; }
    public int? Battery { get; init; }
}

internal static class NativeMethods
{
    // --- DWM (Windows 10/11 Rounded Corners, Dark Mode, Border Color) ---
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    public const int DWMWCP_ROUND = 2;
    public const int DWMSBT_NONE = 1;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    // --- Taskbar Geometry, Native Child Strip & Layered Window APIs ---
    public const int GWL_EXSTYLE = -20;
    public const int GWLP_HWNDPARENT = -8;
    public const int WS_CHILD = 0x40000000;
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_VISIBLE = 0x10000000;
    public const int WS_CLIPSIBLINGS = 0x04000000;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public static readonly IntPtr HWND_TOP = IntPtr.Zero;
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint ULW_ALPHA = 0x00000002;
    public const byte AC_SRC_OVER = 0x00;
    public const byte AC_SRC_ALPHA = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int CX;
        public int CY;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll")]
    public static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    public static bool IsTrueFullscreenGameActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
                return state == 3; // QUNS_RUNNING_D3D_FULL_SCREEN only
        }
        catch { }
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    public static void TrimMemory()
    {
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            using var proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, -1, -1);
            K32EmptyWorkingSet(proc.Handle);
        }
        catch { }
    }

    // --- Bluetooth Radio IOCTL ---
    private const uint IOCTL_BTH_DISCONNECT_DEVICE = 0x0041000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS { public uint dwSize; }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    public static bool DisconnectBluetoothAddress(ulong bluetoothAddress)
    {
        if (bluetoothAddress == 0)
            return false;

        bool anySucceeded = false;
        var findParams = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
        IntPtr hFind = BluetoothFindFirstRadio(ref findParams, out IntPtr hRadio);
        if (hFind == IntPtr.Zero)
            return false;

        try
        {
            while (hRadio != IntPtr.Zero)
            {
                try
                {
                    ulong addr = bluetoothAddress;
                    if (DeviceIoControl(hRadio, IOCTL_BTH_DISCONNECT_DEVICE, ref addr, sizeof(ulong), IntPtr.Zero, 0, out _, IntPtr.Zero))
                        anySucceeded = true;
                }
                finally { CloseHandle(hRadio); }

                if (!BluetoothFindNextRadio(hFind, out hRadio))
                    break;
            }
        }
        finally { BluetoothFindRadioClose(hFind); }

        return anySucceeded;
    }

    // --- CfgMgr32 (Fast Kernel PnP Queries for Bluetooth & 2.4 GHz USB Radio Devices) ---
    public const uint CR_SUCCESS = 0;
    public const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    public const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
    public const uint DN_HAS_PROBLEM = 0x00000400;
    public const uint CM_PROB_DISABLED = 22;

    [StructLayout(LayoutKind.Sequential)]
    public struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    public static readonly DEVPROPKEY DEVPKEY_Device_ContainerId = new() { fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), pid = 2 };
    public static readonly DEVPROPKEY DEVPKEY_Device_Class = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 9 };
    public static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
    public static readonly DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc = new() { fmtid = new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), pid = 4 };
    public static readonly DEVPROPKEY DEVPKEY_Bluetooth_Battery = new() { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
    public static readonly DEVPROPKEY DEVPKEY_Device_IsConnected = new() { fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), pid = 15 };

    private static readonly HashSet<string> KnownRadioVids = new(StringComparer.OrdinalIgnoreCase)
    {
        "046D", // Logitech (Bolt / Unifying / Lightspeed)
        "1532", // Razer HyperSpeed
        "1038", // SteelSeries
        "0951", // HyperX
        "1B1C", // Corsair Slipstream
        "1D57", // Xenta / Compx / Attack Shark / R1 2.4G
        "3554", // Compx / VXE / ATK / MCHOSE 2.4G
        "248A", // Telink / Maxxter 2.4G
        "25A7", // Areson 2.4G
        "4A54", // Sigma / 2.4G Wireless Audio
        "373B", // 2.4G Wireless Peripherals
        "260D", // Dareu / 2.4G
        "0B05", // ASUS ROG wireless
        "1E7D"  // ROCCAT
    };

    private static readonly string[] WirelessNameKeywords =
    [
        "2.4g", "2.4 g", "wireless", "receiver", "dongle", "lightspeed", "unifying",
        "bolt", "slipstream", "hyperspeed", "radio", "sigma-w", "superlight", "aerox",
        "arctis", "barracuda", "blackshark", "virtuoso", "hs80", "g pro", "cloud ii",
        "cloud iii", "razer", "logi"
    ];

    private static readonly string[] ExcludedUsbKeywords =
    [
        "hub", "camera", "webcam", "microphone", "fifine", "lan", "ethernet",
        "bluetooth", "card reader", "mass storage", "storage", "earpods",
        "fingerprint", "smartcard", "realtek", "intel(r)", "root", "host controller",
        "usb keyboard" // standard wired generic keyboard
    ];

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    /// <summary>
    /// Single ultra-fast (~3ms) kernel PnP scan returning BOTH Bluetooth PnP state/battery
    /// AND connected 2.4 GHz wireless USB dongle devices.
    /// </summary>
    public static (Dictionary<Guid, PnpBluetoothInfo> BluetoothByContainer, List<UsbRadioDeviceInfo> UsbRadioDevices) QueryAllPnpDevices()
    {
        var btMap = new Dictionary<Guid, PnpBluetoothInfo>();
        var usbCandidates = new List<(string InstanceId, string Name, Guid ContainerId, bool IsDisabled, string Vid)>();
        var containerClasses = new Dictionary<Guid, HashSet<string>>();
        var containerBattery = new Dictionary<Guid, int>();

        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint listLen, null, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS || listLen == 0)
                return (btMap, []);

            var buffer = new char[listLen];
            if (CM_Get_Device_ID_ListW(null, buffer, listLen, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS)
                return (btMap, []);

            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] != '\0')
                    continue;
                if (i == start)
                    break;

                var deviceId = new string(buffer, start, i - start);
                start = i + 1;

                bool isPrimaryClassic = deviceId.StartsWith("BTHENUM\\DEV_", StringComparison.OrdinalIgnoreCase);
                bool isPrimaryBle = deviceId.StartsWith("BTHLE\\DEV_", StringComparison.OrdinalIgnoreCase);
                bool isAnyBt = isPrimaryClassic || isPrimaryBle ||
                               deviceId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                               deviceId.StartsWith("BTHHFENUM\\", StringComparison.OrdinalIgnoreCase) ||
                               deviceId.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase);

                bool isUsbRoot = deviceId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) &&
                                 !deviceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase);
                bool isUsbChild = deviceId.StartsWith("HID\\VID_", StringComparison.OrdinalIgnoreCase) ||
                                  (deviceId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) && deviceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase));

                if (!isAnyBt && !isUsbRoot && !isUsbChild)
                    continue;

                if (CM_Locate_DevNodeW(out uint devInst, deviceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                    continue;

                Guid? containerId = ReadGuidProperty(devInst, DEVPKEY_Device_ContainerId);
                if (!containerId.HasValue || containerId.Value == Guid.Empty)
                    continue;

                int? battery = ReadByteOrUint32Property(devInst, DEVPKEY_Bluetooth_Battery);
                if (battery is >= 0 and <= 100)
                    containerBattery[containerId.Value] = battery.Value;

                if (isAnyBt)
                {
                    if (!btMap.TryGetValue(containerId.Value, out var info))
                    {
                        info = new PnpBluetoothInfo();
                        btMap[containerId.Value] = info;
                    }

                    if (battery is >= 0 and <= 100)
                        info.Battery = battery.Value;

                    if (isPrimaryClassic || isPrimaryBle)
                    {
                        info.PrimaryInstanceId ??= deviceId;

                        bool? isConn = ReadBoolProperty(devInst, DEVPKEY_Device_IsConnected);
                        if (isConn.HasValue)
                            info.IsConnected = (info.IsConnected ?? false) || isConn.Value;

                        if (CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) == CR_SUCCESS &&
                            (status & DN_HAS_PROBLEM) != 0 && problem == CM_PROB_DISABLED)
                        {
                            info.IsDisabled = true;
                            info.IsConnected = false;
                        }
                    }
                }
                else if (isUsbChild)
                {
                    string? cls = ReadStringProperty(devInst, DEVPKEY_Device_Class);
                    if (!string.IsNullOrEmpty(cls))
                    {
                        if (!containerClasses.TryGetValue(containerId.Value, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            containerClasses[containerId.Value] = set;
                        }
                        set.Add(cls);
                    }
                }
                else if (isUsbRoot)
                {
                    string? busDesc = ReadStringProperty(devInst, DEVPKEY_Device_BusReportedDeviceDesc);
                    string? friendly = ReadStringProperty(devInst, DEVPKEY_Device_FriendlyName);
                    string name = !string.IsNullOrWhiteSpace(busDesc) ? busDesc.Trim()
                        : !string.IsNullOrWhiteSpace(friendly) ? friendly.Trim()
                        : string.Empty;

                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    string lower = name.ToLowerInvariant();
                    if (ExcludedUsbKeywords.Any(ex => lower.Contains(ex)))
                        continue;

                    string vid = ExtractVid(deviceId);
                    bool isKnownRadioVid = !string.IsNullOrEmpty(vid) && KnownRadioVids.Contains(vid);
                    bool hasRadioKeyword = WirelessNameKeywords.Any(kw => lower.Contains(kw));

                    if (!isKnownRadioVid && !hasRadioKeyword)
                        continue;

                    bool isDisabled = false;
                    if (CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) == CR_SUCCESS &&
                        (status & DN_HAS_PROBLEM) != 0 && problem == CM_PROB_DISABLED)
                    {
                        isDisabled = true;
                    }

                    usbCandidates.Add((deviceId, name, containerId.Value, isDisabled, vid));
                }
            }
        }
        catch { }

        var radioDevices = new List<UsbRadioDeviceInfo>();
        var seenContainers = new HashSet<Guid>();

        foreach (var c in usbCandidates)
        {
            if (btMap.ContainsKey(c.ContainerId) || !seenContainers.Add(c.ContainerId))
                continue;

            containerClasses.TryGetValue(c.ContainerId, out var classes);
            bool hasAudio = classes?.Contains("MEDIA") == true || classes?.Contains("AudioEndpoint") == true;
            bool hasMouse = classes?.Contains("Mouse") == true;
            bool hasKeyboard = classes?.Contains("Keyboard") == true;
            containerBattery.TryGetValue(c.ContainerId, out int batt);

            radioDevices.Add(new UsbRadioDeviceInfo
            {
                InstanceId = c.InstanceId,
                Name = c.Name,
                ContainerId = c.ContainerId,
                IsDisabled = c.IsDisabled,
                HasAudio = hasAudio,
                HasMouse = hasMouse,
                HasKeyboard = hasKeyboard,
                Battery = containerBattery.ContainsKey(c.ContainerId) ? batt : null
            });
        }

        return (btMap, radioDevices);
    }

    public static Dictionary<Guid, PnpBluetoothInfo> QueryBluetoothPnpInfoByContainer()
        => QueryAllPnpDevices().BluetoothByContainer;

    private static string ExtractVid(string instanceId)
    {
        int idx = instanceId.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && idx + 8 <= instanceId.Length)
            return instanceId.Substring(idx + 4, 4);
        return string.Empty;
    }

    public static bool TrySetPnpDeviceEnabled(string instanceId, bool enable)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return false;

        try
        {
            if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
            {
                uint cr = enable ? CM_Enable_DevNode(devInst, 0) : CM_Disable_DevNode(devInst, 0);
                if (cr == CR_SUCCESS)
                    return true;
            }
        }
        catch { }

        try
        {
            string action = enable ? "/enable-device" : "/disable-device";
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = $"{action} \"{instanceId}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (proc is null)
                return false;

            proc.WaitForExit(15000);
            return proc.ExitCode == 0 || proc.ExitCode == 3010;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadStringProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        var k = key;
        CM_Get_DevNode_PropertyW(devInst, ref k, out _, null, ref size, 0);
        if (size < 2 || size > 1024)
            return null;

        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref k, out _, buf, ref size, 0) != CR_SUCCESS)
            return null;

        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
    }

    private static bool? ReadBoolProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        var k = key;
        CM_Get_DevNode_PropertyW(devInst, ref k, out _, null, ref size, 0);
        if (size == 0 || size > 4)
            return null;

        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref k, out _, buf, ref size, 0) != CR_SUCCESS)
            return null;

        return buf[0] != 0;
    }

    private static int? ReadByteOrUint32Property(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        var k = key;
        CM_Get_DevNode_PropertyW(devInst, ref k, out _, null, ref size, 0);
        if (size == 0 || size > 16)
            return null;

        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref k, out _, buf, ref size, 0) != CR_SUCCESS)
            return null;

        if (size == 1)
            return buf[0];
        if (size >= 4)
            return BitConverter.ToInt32(buf, 0);

        return null;
    }

    private static Guid? ReadGuidProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 16;
        var buf = new byte[16];
        var k = key;
        if (CM_Get_DevNode_PropertyW(devInst, ref k, out _, buf, ref size, 0) != CR_SUCCESS || size != 16)
            return null;

        return new Guid(buf);
    }
}
