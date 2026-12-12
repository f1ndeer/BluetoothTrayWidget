using System.Runtime.InteropServices;

namespace BluetoothTrayWidget.Services;

/// <summary>
/// Native Windows 10/11 Bluetooth Audio Connect/Disconnect controller using Core Audio
/// KSPROPSETID_BtAudio (KSPROPERTY_ONESHOT_RECONNECT / KSPROPERTY_ONESHOT_DISCONNECT) —
/// the exact user-mode API used by Windows Quick Settings (no Administrator privileges required).
/// </summary>
internal static class BluetoothAudioController
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IDeviceTopology = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
    private static readonly Guid IID_IKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    private static readonly Guid KSPROPSETID_BtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");

    private const uint KSPROPERTY_ONESHOT_RECONNECT = 0;
    private const uint KSPROPERTY_ONESHOT_DISCONNECT = 1;
    private const uint KSPROPERTY_TYPE_GET = 0x00000001;

    private const int eAll = 2;
    private const uint DEVICE_STATE_ACTIVE_OR_UNPLUGGED = 0x00000009; // ACTIVE (1) | UNPLUGGED (8)
    private const uint CLSCTX_ALL = 23;

    private static readonly PROPERTYKEY PKEY_Device_ContainerId = new()
    {
        fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"),
        pid = 2
    };

    public static bool TrySetAudioConnection(Guid containerId, bool connect)
    {
        if (containerId == Guid.Empty)
            return false;

        bool anySent = false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;

        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type is null) return false;
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (enumerator is null) return false;

            if (enumerator.EnumAudioEndpoints(eAll, DEVICE_STATE_ACTIVE_OR_UNPLUGGED, out collection) != 0 || collection is null)
                return false;

            collection.GetCount(out uint count);

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? endpoint = null;
                IPropertyStore? store = null;
                try
                {
                    if (collection.Item(i, out endpoint) != 0 || endpoint is null)
                        continue;

                    if (endpoint.OpenPropertyStore(0, out store) != 0 || store is null)
                        continue;

                    var key = PKEY_Device_ContainerId;
                    if (store.GetValue(ref key, out var pv) != 0)
                        continue;

                    Guid epContainer = pv.AsGuid();
                    PropVariantClear(ref pv);

                    if (epContainer != containerId)
                        continue;

                    if (SendBtAudioKsProperty(enumerator, endpoint, connect))
                        anySent = true;
                }
                catch { }
                finally
                {
                    if (store is not null) Marshal.ReleaseComObject(store);
                    if (endpoint is not null) Marshal.ReleaseComObject(endpoint);
                }
            }
        }
        catch { }
        finally
        {
            if (collection is not null) Marshal.ReleaseComObject(collection);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }

        return anySent;
    }

    private static bool SendBtAudioKsProperty(IMMDeviceEnumerator enumerator, IMMDevice endpoint, bool connect)
    {
        object? topoObj = null;
        IConnector? conn = null;
        IConnector? peerConn = null;
        IDeviceTopology? hwTopo = null;
        IMMDevice? hwDev = null;
        object? ksObj = null;

        try
        {
            Guid iidTopo = IID_IDeviceTopology;
            if (endpoint.Activate(ref iidTopo, CLSCTX_ALL, IntPtr.Zero, out topoObj) != 0 || topoObj is not IDeviceTopology topo)
                return false;

            if (topo.GetConnector(0, out conn) != 0 || conn is null)
                return false;

            if (conn.GetConnectedTo(out peerConn) != 0 || peerConn is null)
                return false;

            if (peerConn is not IPart part)
                return false;

            if (part.GetTopologyObject(out hwTopo) != 0 || hwTopo is null)
                return false;

            if (hwTopo.GetDeviceId(out string hwId) != 0 || string.IsNullOrEmpty(hwId))
                return false;

            if (enumerator.GetDevice(hwId, out hwDev) != 0 || hwDev is null)
                return false;

            Guid iidKs = IID_IKsControl;
            if (hwDev.Activate(ref iidKs, CLSCTX_ALL, IntPtr.Zero, out ksObj) != 0 || ksObj is not IKsControl ks)
                return false;

            var prop = new KSIDENTIFIER
            {
                Set = KSPROPSETID_BtAudio,
                Id = connect ? KSPROPERTY_ONESHOT_RECONNECT : KSPROPERTY_ONESHOT_DISCONNECT,
                Flags = KSPROPERTY_TYPE_GET
            };

            int hr = ks.KsProperty(ref prop, (uint)Marshal.SizeOf<KSIDENTIFIER>(), IntPtr.Zero, 0, out _);
            return hr == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (ksObj is not null) Marshal.ReleaseComObject(ksObj);
            if (hwDev is not null) Marshal.ReleaseComObject(hwDev);
            if (hwTopo is not null) Marshal.ReleaseComObject(hwTopo);
            if (peerConn is not null) Marshal.ReleaseComObject(peerConn);
            if (conn is not null) Marshal.ReleaseComObject(conn);
            if (topoObj is not null) Marshal.ReleaseComObject(topoObj);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint pCount);
        [PreserveSig] int GetConnector(uint nIndex, out IConnector ppConnector);
        [PreserveSig] int GetSubunitCount(out uint pCount);
        [PreserveSig] int GetSubunit(uint nIndex, out IntPtr ppSubunit);
        [PreserveSig] int GetPartById(uint nId, out IPart ppPart);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string ppwstrDeviceId);
    }

    [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        [PreserveSig] int GetType(out int pType);
        [PreserveSig] int GetDataFlow(out int pFlow);
        [PreserveSig] int ConnectTo(IConnector pConnectTo);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected(out bool pbConnected);
        [PreserveSig] int GetConnectedTo(out IConnector ppConTo);
    }

    [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPart
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string ppwstrName);
        [PreserveSig] int GetLocalId(out uint pnId);
        [PreserveSig] int GetGlobalId([MarshalAs(UnmanagedType.LPWStr)] out string ppwstrGlobalId);
        [PreserveSig] int GetPartType(out int pPartType);
        [PreserveSig] int GetSubType(out Guid pSubType);
        [PreserveSig] int GetControlInterfaceCount(out uint pCount);
        [PreserveSig] int GetControlInterface(uint nIndex, out IntPtr ppInterfaceDesc);
        [PreserveSig] int EnumPartsIncoming(out IntPtr ppParts);
        [PreserveSig] int EnumPartsOutgoing(out IntPtr ppParts);
        [PreserveSig] int GetTopologyObject(out IDeviceTopology ppTopology);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSIDENTIFIER Property, uint PropertyLength, IntPtr PropertyData, uint DataLength, out uint BytesReturned);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KSIDENTIFIER
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;

        public string? AsString() => vt == 31 && ptr != IntPtr.Zero ? Marshal.PtrToStringUni(ptr) : null;

        public Guid AsGuid()
        {
            if (vt == 72 && ptr != IntPtr.Zero) // VT_CLSID
                return Marshal.PtrToStructure<Guid>(ptr);
            if (vt == 31 && ptr != IntPtr.Zero && Guid.TryParse(Marshal.PtrToStringUni(ptr), out var g))
                return g;
            return Guid.Empty;
        }
    }
}
