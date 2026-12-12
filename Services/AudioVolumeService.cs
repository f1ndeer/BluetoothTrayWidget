using System.Runtime.InteropServices;

namespace BluetoothTrayWidget.Services;

public sealed class AudioOutputDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsDefault { get; set; }
}

public sealed class VolumeSnapshot
{
    public int Percent { get; init; }
    public bool IsMuted { get; init; }
    public string DefaultDeviceName { get; init; } = "Звук";
    public List<AudioOutputDevice> Outputs { get; init; } = [];

    public bool HasMicrophone { get; init; }
    public int MicPercent { get; init; }
    public bool IsMicMuted { get; init; }
    public string DefaultMicName { get; init; } = "Микрофон";
    public List<AudioOutputDevice> Inputs { get; init; } = [];
}

public sealed class AudioVolumeService
{
    private const int FlowRender = 0;  // Output (speakers/headphones)
    private const int FlowCapture = 1; // Input (microphones)

    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid ClsidPolicyConfig = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");

    private static readonly PropKey KeyFriendlyName = new()
    {
        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        PropId = 14
    };

    public VolumeSnapshot GetSnapshot()
    {
        IMmEnumerator? enumerator = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator is null)
                return new VolumeSnapshot();

            var (outPct, outMuted, outName, outputs, _) = ReadFlowSnapshot(enumerator, FlowRender, "Звук");
            var (micPct, micMuted, micName, inputs, hasMic) = ReadFlowSnapshot(enumerator, FlowCapture, "Микрофон");

            return new VolumeSnapshot
            {
                Percent = outPct,
                IsMuted = outMuted,
                DefaultDeviceName = outName,
                Outputs = outputs,
                HasMicrophone = hasMic || inputs.Count > 0,
                MicPercent = micPct,
                IsMicMuted = micMuted,
                DefaultMicName = micName,
                Inputs = inputs
            };
        }
        catch
        {
            return new VolumeSnapshot();
        }
        finally
        {
            if (enumerator is not null)
                Marshal.ReleaseComObject(enumerator);
        }
    }

    private static (int Percent, bool IsMuted, string DefaultName, List<AudioOutputDevice> Devices, bool HasDefault)
        ReadFlowSnapshot(IMmEnumerator enumerator, int dataFlow, string fallbackName)
    {
        int percent = 0;
        bool muted = false;
        string defaultName = fallbackName;
        string? defaultId = null;
        bool hasDefault = false;
        var devices = new List<AudioOutputDevice>();

        if (enumerator.GetDefaultAudioEndpoint(dataFlow, 0, out var defDev) == 0 && defDev is not null)
        {
            hasDefault = true;
            try
            {
                defDev.GetId(out defaultId);
                defaultName = ReadFriendlyName(defDev) ?? fallbackName;

                Guid iidVol = IidEndpointVolume;
                if (defDev.Activate(ref iidVol, 23, IntPtr.Zero, out var volObj) == 0 && volObj is IEndpointVol vol)
                {
                    try
                    {
                        if (vol.GetMasterVolumeLevelScalar(out float scalar) == 0)
                            percent = (int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f);
                        vol.GetMute(out muted);
                    }
                    finally { Marshal.ReleaseComObject(volObj); }
                }
            }
            finally { Marshal.ReleaseComObject(defDev); }
        }

        if (enumerator.EnumAudioEndpoints(dataFlow, 1, out var collection) == 0 && collection is not null)
        {
            try
            {
                collection.GetCount(out uint count);
                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var dev) != 0 || dev is null)
                        continue;
                    try
                    {
                        dev.GetId(out string id);
                        string? name = ReadFriendlyName(dev);
                        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                        {
                            devices.Add(new AudioOutputDevice
                            {
                                Id = id,
                                Name = name,
                                IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)
                            });
                        }
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            finally { Marshal.ReleaseComObject(collection); }
        }

        return (percent, muted, defaultName, devices, hasDefault);
    }

    // --- Output Volume Controls ---
    public bool SetVolumePercent(int percent) => SetFlowVolumePercent(FlowRender, percent);
    public int StepVolume(int deltaPercent) => StepFlowVolume(FlowRender, deltaPercent);
    public bool ToggleMute() => ToggleFlowMute(FlowRender);

    // --- Microphone Volume Controls ---
    public bool SetMicVolumePercent(int percent) => SetFlowVolumePercent(FlowCapture, percent);
    public int StepMicVolume(int deltaPercent) => StepFlowVolume(FlowCapture, deltaPercent);
    public bool ToggleMicMute() => ToggleFlowMute(FlowCapture);

    public bool SetDefaultEndpoint(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        object? policyObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidPolicyConfig);
            if (type is null) return false;
            policyObj = Activator.CreateInstance(type);
            if (policyObj is not IAudioPolicyConfig cfg)
                return false;

            cfg.SetDefaultEndpoint(deviceId, 0);
            cfg.SetDefaultEndpoint(deviceId, 1);
            cfg.SetDefaultEndpoint(deviceId, 2);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (policyObj is not null)
                Marshal.ReleaseComObject(policyObj);
        }
    }

    public bool SetDefaultOutputDevice(string deviceId) => SetDefaultEndpoint(deviceId);
    public bool SetDefaultInputDevice(string deviceId) => SetDefaultEndpoint(deviceId);

    private static bool SetFlowVolumePercent(int dataFlow, int percent)
    {
        float scalar = Math.Clamp(percent, 0, 100) / 100f;
        return WithDefaultVolume(dataFlow, vol =>
        {
            Guid ctx = Guid.Empty;
            if (scalar > 0f && vol.GetMute(out bool muted) == 0 && muted)
                vol.SetMute(false, ref ctx);
            return vol.SetMasterVolumeLevelScalar(scalar, ref ctx) == 0;
        });
    }

    private static int StepFlowVolume(int dataFlow, int deltaPercent)
    {
        int result = 0;
        WithDefaultVolume(dataFlow, vol =>
        {
            Guid ctx = Guid.Empty;
            vol.GetMasterVolumeLevelScalar(out float cur);
            int next = Math.Clamp((int)Math.Round(cur * 100f) + deltaPercent, 0, 100);
            if (deltaPercent > 0 && vol.GetMute(out bool muted) == 0 && muted)
                vol.SetMute(false, ref ctx);
            vol.SetMasterVolumeLevelScalar(next / 100f, ref ctx);
            result = next;
            return true;
        });
        return result;
    }

    private static bool ToggleFlowMute(int dataFlow)
    {
        bool nextMuted = false;
        WithDefaultVolume(dataFlow, vol =>
        {
            Guid ctx = Guid.Empty;
            vol.GetMute(out bool cur);
            nextMuted = !cur;
            return vol.SetMute(nextMuted, ref ctx) == 0;
        });
        return nextMuted;
    }

    private static bool WithDefaultVolume(int dataFlow, Func<IEndpointVol, bool> action)
    {
        IMmEnumerator? enumerator = null;
        IMmDevice? defDev = null;
        object? volObj = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator is null) return false;
            if (enumerator.GetDefaultAudioEndpoint(dataFlow, 0, out defDev) != 0 || defDev is null)
                return false;

            Guid iid = IidEndpointVolume;
            if (defDev.Activate(ref iid, 23, IntPtr.Zero, out volObj) != 0 || volObj is not IEndpointVol vol)
                return false;

            return action(vol);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj is not null) Marshal.ReleaseComObject(volObj);
            if (defDev is not null) Marshal.ReleaseComObject(defDev);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static IMmEnumerator? CreateEnumerator()
    {
        var t = Type.GetTypeFromCLSID(ClsidEnumerator);
        return t is null ? null : (IMmEnumerator?)Activator.CreateInstance(t);
    }

    private static string? ReadFriendlyName(IMmDevice dev)
    {
        if (dev.OpenPropertyStore(0, out var store) != 0 || store is null)
            return null;
        try
        {
            var k = KeyFriendlyName;
            if (store.GetValue(ref k, out var pv) != 0)
                return null;
            string? val = pv.ReadString();
            PropVariantClear(ref pv);
            return val;
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVal pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMmEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out IMmCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMmDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMmDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMmCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMmDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMmDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr actParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropKey key);
        [PreserveSig] int GetValue(ref PropKey key, out PropVal value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEndpointVol
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float scalar, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float scalar);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string id, IntPtr fmt);
        [PreserveSig] int GetDeviceFormat(string id, int def, IntPtr fmt);
        [PreserveSig] int ResetDeviceFormat(string id);
        [PreserveSig] int SetDeviceFormat(string id, IntPtr epFmt, IntPtr mixFmt);
        [PreserveSig] int GetProcessingPeriod(string id, int def, IntPtr defPer, IntPtr minPer);
        [PreserveSig] int SetProcessingPeriod(string id, IntPtr per);
        [PreserveSig] int GetShareMode(string id, IntPtr mode);
        [PreserveSig] int SetShareMode(string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string id, bool fx, IntPtr key, IntPtr val);
        [PreserveSig] int SetPropertyValue(string id, bool fx, IntPtr key, IntPtr val);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility(string id, int visible);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropKey
    {
        public Guid FormatId;
        public uint PropId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVal
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Ptr;
        public string? ReadString() => Vt == 31 && Ptr != IntPtr.Zero ? Marshal.PtrToStringUni(Ptr) : null;
    }
}
