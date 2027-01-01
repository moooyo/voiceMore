using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Audio;

/// <summary>
/// Clean WASAPI / Core Audio COM interfaces, activation structures, property keys, and helper utilities.
/// Interface GUIDs and vtable layouts match Windows SDK 10.0.26100.0 (<c>mmdeviceapi.h</c>,
/// <c>audioclient.h</c>, <c>audioclientactivationparams.h</c>, <c>audiopolicy.h</c>, <c>propsys.h</c>).
/// </summary>
public static unsafe class WasapiComInterop
{
    #region Constants & GUIDs

    public const uint DEVICE_STATE_ACTIVE = 0x00000001u;
    public const uint DEVICE_STATE_DISABLED = 0x00000002u;
    public const uint DEVICE_STATE_NOTPRESENT = 0x00000004u;
    public const uint DEVICE_STATE_UNPLUGGED = 0x00000008u;
    public const uint DEVICE_STATEMASK_ALL = 0x0000000Fu;

    public const uint STGM_READ = 0x00000000u;

    public const ushort VT_EMPTY = 0;
    public const ushort VT_UI4 = 19;
    public const ushort VT_LPWSTR = 31;
    public const ushort VT_BLOB = 65;

    public const uint AUDCLNT_STREAMFLAGS_CROSSPROCESS = 0x00010000u;
    public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000u;
    public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000u;
    public const uint AUDCLNT_STREAMFLAGS_NOPERSIST = 0x00080000u;
    public const uint AUDCLNT_STREAMFLAGS_RATEADJUST = 0x00100000u;
    public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000u;
    public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000u;

    public const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1u;
    public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2u;
    public const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4u;

    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    public const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;
    public const int E_NOTFOUND = unchecked((int)0x80070490);

    public const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = @"VAD\Process_Loopback";

    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static readonly PROPERTYKEY PKEY_AudioEndpoint_FormFactor =
        new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    public static readonly PROPERTYKEY PKEY_Device_FriendlyName =
        new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    public static readonly PROPERTYKEY DEVPKEY_Device_EnumeratorName =
        new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    public static readonly PROPERTYKEY PKEY_Device_DeviceDesc =
        new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);

    public static readonly PROPERTYKEY PKEY_DeviceInterface_FriendlyName =
        new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);

    public static readonly PROPERTYKEY DEVPKEY_Device_InstanceId =
        new(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);

    #endregion

    #region P/Invoke

    [DllImport("mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        in Guid riid,
        nint activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation? activationOperation);

    #endregion

    #region Helper Utilities

    /// <summary>
    /// Creates an <see cref="IMMDeviceEnumerator"/> instance via <c>CoCreateInstance</c>.
    /// </summary>
    public static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        int hr = Win32Native.CoCreateInstance(
            CLSID_MMDeviceEnumerator,
            nint.Zero,
            Win32Native.CLSCTX_ALL,
            IID_IMMDeviceEnumerator,
            out nint rawPtr);
        if (hr < 0 || rawPtr == nint.Zero)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        return WrapAndRelease<IMMDeviceEnumerator>(rawPtr);
    }

    /// <summary>
    /// Wraps a raw COM interface pointer into a managed RCW and immediately releases the
    /// caller's raw AddRef count so the RCW owns the sole remaining reference.
    /// </summary>
    public static T WrapAndRelease<T>(nint comPtr)
        where T : class
    {
        try
        {
            return (T)Marshal.GetObjectForIUnknown(comPtr);
        }
        finally
        {
            Marshal.Release(comPtr);
        }
    }

    /// <summary>Releases a COM RCW safely if non-null.</summary>
    public static void SafeReleaseComObject(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch
            {
                // Ignore teardown failures on already-disconnected COM proxies.
            }
        }
    }

    /// <summary>Reads a string property from an <see cref="IPropertyStore"/> and clears the PROPVARIANT.</summary>
    public static string? ReadStringProperty(IPropertyStore store, in PROPERTYKEY key)
    {
        PROPVARIANT pv = default;
        int hr = store.GetValue(key, out pv);
        if (hr < 0)
        {
            return null;
        }

        try
        {
            if (pv.Vt == VT_LPWSTR && pv.Data1 != nint.Zero)
            {
                return Marshal.PtrToStringUni(pv.Data1);
            }

            return null;
        }
        finally
        {
            Win32Native.PropVariantClear((nint)(&pv));
        }
    }

    /// <summary>Reads a <see cref="uint"/> (<c>VT_UI4</c>) property from an <see cref="IPropertyStore"/>.</summary>
    public static uint? ReadUInt32Property(IPropertyStore store, in PROPERTYKEY key)
    {
        PROPVARIANT pv = default;
        int hr = store.GetValue(key, out pv);
        if (hr < 0)
        {
            return null;
        }

        try
        {
            if (pv.Vt == VT_UI4)
            {
                return unchecked((uint)pv.Data1);
            }

            return null;
        }
        finally
        {
            Win32Native.PropVariantClear((nint)(&pv));
        }
    }

    /// <summary>Reads a device's endpoint ID string and frees the native CoTaskMem allocation.</summary>
    public static string? GetDeviceIdSafe(IMMDevice device)
    {
        int hr = device.GetId(out nint idPtr);
        if (hr < 0 || idPtr == nint.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(idPtr);
        }
        finally
        {
            Win32Native.CoTaskMemFree(idPtr);
        }
    }

    #endregion
}

/// <summary>
/// RAII guard for COM initialization on worker threads that safely tolerates threads
/// already initialized in an incompatible apartment (<c>RPC_E_CHANGED_MODE</c>).
/// </summary>
internal readonly struct ComApartmentScope : IDisposable
{
    private readonly bool _shouldUninitialize;

    public ComApartmentScope(uint coInit = Win32Native.COINIT_MULTITHREADED)
    {
        int hr = Win32Native.CoInitializeEx(nint.Zero, coInit);
        _shouldUninitialize = hr is Win32Native.S_OK or Win32Native.S_FALSE;
    }

    public void Dispose()
    {
        if (_shouldUninitialize)
        {
            Win32Native.CoUninitialize();
        }
    }
}

#region Enumerations & Native Structures

public enum EDataFlow : uint
{
    Render = 0,
    Capture = 1,
    All = 2,
}

public enum ERole : uint
{
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}

public enum EndpointFormFactor : uint
{
    RemoteNetworkDevice = 0,
    Speakers = 1,
    LineLevel = 2,
    Headphones = 3,
    Microphone = 4,
    Headset = 5,
    Handset = 6,
    UnknownDigitalPassthrough = 7,
    SPDIF = 8,
    DigitalAudioDisplayDevice = 9,
    UnknownFormFactor = 10,
}

public enum AUDCLNT_SHAREMODE : uint
{
    Shared = 0,
    Exclusive = 1,
}

public enum AudioSessionState : uint
{
    Inactive = 0,
    Active = 1,
    Expired = 2,
}

public enum AUDIOCLIENT_ACTIVATION_TYPE : uint
{
    Default = 0,
    ProcessLoopback = 1,
}

public enum PROCESS_LOOPBACK_MODE : uint
{
    IncludeTargetProcessTree = 0,
    ExcludeTargetProcessTree = 1,
}

[StructLayout(LayoutKind.Sequential)]
public struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
{
    public uint TargetProcessId;
    public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Sequential)]
public struct AUDIOCLIENT_ACTIVATION_PARAMS
{
    public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
    public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
}

[StructLayout(LayoutKind.Sequential)]
public struct PROPERTYKEY
{
    public Guid FmtId;
    public uint Pid;

    public PROPERTYKEY(Guid fmtId, uint pid)
    {
        FmtId = fmtId;
        Pid = pid;
    }
}

/// <summary>
/// Architecture-accurate Win32 <c>PROPVARIANT</c> (24 bytes on 64-bit, 16 bytes on 32-bit).
/// Do NOT call <c>PropVariantClear</c> on caller-constructed stack <c>VT_BLOB</c> instances.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PROPVARIANT
{
    public ushort Vt;
    public ushort WReserved1;
    public ushort WReserved2;
    public ushort WReserved3;
    public nint Data1;
    public nint Data2;
}

#endregion

#region COM Interfaces

[ComImport]
[Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAgileObject
{
}

[ComImport]
[Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint cProps);

    [PreserveSig]
    int GetAt(uint iProp, out PROPERTYKEY pkey);

    [PreserveSig]
    int GetValue(in PROPERTYKEY key, out PROPVARIANT pv);

    [PreserveSig]
    int SetValue(in PROPERTYKEY key, in PROPVARIANT propvar);

    [PreserveSig]
    int Commit();
}

[ComImport]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMNotificationClient
{
    [PreserveSig]
    int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

    [PreserveSig]
    int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

    [PreserveSig]
    int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

    [PreserveSig]
    int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

    [PreserveSig]
    int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDevice
{
    [PreserveSig]
    int Activate(in Guid iid, uint dwClsCtx, nint pActivationParams, out nint ppInterface);

    [PreserveSig]
    int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);

    [PreserveSig]
    int GetId(out nint ppstrId);

    [PreserveSig]
    int GetState(out uint pdwState);
}

[ComImport]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out uint pcDevices);

    [PreserveSig]
    int Item(uint nDevice, out IMMDevice ppDevice);
}

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
}

[ComImport]
[Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig]
    int GetActivateResult(out int activateResult, out nint activatedInterface);
}

[ComImport]
[Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig]
    int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient
{
    [PreserveSig]
    int Initialize(
        AUDCLNT_SHAREMODE shareMode,
        uint streamFlags,
        long hnsBufferDuration,
        long hnsPeriodicity,
        nint pFormat,
        nint audioSessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint pNumBufferFrames);

    [PreserveSig]
    int GetStreamLatency(out long phnsLatency);

    [PreserveSig]
    int GetCurrentPadding(out uint pNumPaddingFrames);

    [PreserveSig]
    int IsFormatSupported(AUDCLNT_SHAREMODE shareMode, nint pFormat, out nint ppClosestMatch);

    [PreserveSig]
    int GetMixFormat(out nint ppDeviceFormat);

    [PreserveSig]
    int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(nint eventHandle);

    [PreserveSig]
    int GetService(in Guid riid, out nint ppv);
}

[ComImport]
[Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(
        out nint ppData,
        out uint pNumFramesToRead,
        out uint pdwFlags,
        out ulong pu64DevicePosition,
        out ulong pu64QPCPosition);

    [PreserveSig]
    int ReleaseBuffer(uint numFramesRead);

    [PreserveSig]
    int GetNextPacketSize(out uint pNumFramesInNextPacket);
}

[ComImport]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioRenderClient
{
    [PreserveSig]
    int GetBuffer(uint numFramesRequested, out nint ppData);

    [PreserveSig]
    int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
}

[ComImport]
[Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionControl
{
    [PreserveSig]
    int GetState(out AudioSessionState pRetVal);

    [PreserveSig]
    int GetDisplayName(out nint pRetVal);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, nint eventContext);

    [PreserveSig]
    int GetIconPath(out nint pRetVal);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, nint eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid pRetVal);

    [PreserveSig]
    int SetGroupingParam(in Guid @override, nint eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(nint newNotifications);

    [PreserveSig]
    int UnregisterAudioSessionNotification(nint newNotifications);
}

[ComImport]
[Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionControl2
{
    // Inherited IAudioSessionControl vtable slots (must remain in exact order)
    [PreserveSig]
    int GetState(out AudioSessionState pRetVal);

    [PreserveSig]
    int GetDisplayName(out nint pRetVal);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, nint eventContext);

    [PreserveSig]
    int GetIconPath(out nint pRetVal);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, nint eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid pRetVal);

    [PreserveSig]
    int SetGroupingParam(in Guid @override, nint eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(nint newNotifications);

    [PreserveSig]
    int UnregisterAudioSessionNotification(nint newNotifications);

    // IAudioSessionControl2 methods
    [PreserveSig]
    int GetSessionIdentifier(out nint pRetVal);

    [PreserveSig]
    int GetSessionInstanceIdentifier(out nint pRetVal);

    [PreserveSig]
    int GetProcessId(out uint pRetVal);

    [PreserveSig]
    int IsSystemSoundsSession();

    [PreserveSig]
    int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}

[ComImport]
[Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionEnumerator
{
    [PreserveSig]
    int GetCount(out int sessionCount);

    [PreserveSig]
    int GetSession(int sessionIndex, out IAudioSessionControl session);
}

[ComImport]
[Guid("BFA971F1-4D5E-40BB-935E-967039BFBEE4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionManager
{
    [PreserveSig]
    int GetAudioSessionControl(nint audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);

    [PreserveSig]
    int GetSimpleAudioVolume(nint audioSessionGuid, uint streamFlags, out nint audioVolume);
}

[ComImport]
[Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionManager2
{
    // Inherited IAudioSessionManager vtable slots (must remain in exact order)
    [PreserveSig]
    int GetAudioSessionControl(nint audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);

    [PreserveSig]
    int GetSimpleAudioVolume(nint audioSessionGuid, uint streamFlags, out nint audioVolume);

    // IAudioSessionManager2 methods
    [PreserveSig]
    int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);

    [PreserveSig]
    int RegisterSessionNotification(nint sessionNotification);

    [PreserveSig]
    int UnregisterSessionNotification(nint sessionNotification);

    [PreserveSig]
    int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionID, nint duckNotification);

    [PreserveSig]
    int UnregisterDuckNotification(nint duckNotification);
}

#endregion
