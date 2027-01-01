using System.Runtime.InteropServices;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Audio;

/// <summary>
/// Rich passive WASAPI audio endpoint descriptor including Bluetooth and form-factor metadata.
/// </summary>
public sealed record AudioDeviceInfo(
    string UID,
    string FriendlyName,
    bool IsDefault,
    bool IsBluetooth,
    EndpointFormFactor FormFactor = EndpointFormFactor.UnknownFormFactor,
    string EnumeratorName = "")
{
    public AudioInputDevice ToAudioInputDevice() => new(UID, FriendlyName, IsDefault);
}

/// <summary>
/// WASAPI audio endpoint enumerator, passive Bluetooth/headphone detector, active session
/// inspector, and device-change observer implementing <see cref="IAudioDeviceManager"/>.
/// Never activates capture endpoints while idle so Bluetooth headsets stay in A2DP mode.
/// </summary>
public sealed class WasapiDeviceManager : IAudioDeviceManager
{
    private static readonly string[] HeadphoneNameKeywords =
    [
        "headphone",
        "headset",
        "airpods",
        "earpods",
        "earbuds",
        "耳机",
    ];

    private static readonly string[] BluetoothEnumeratorMarkers =
    [
        "BTHENUM",
        "BTHHFENUM",
        "BTHLE",
    ];

    private readonly object _observerLock = new();
    private IMMDeviceEnumerator? _observerEnumerator;
    private DeviceNotificationBridge? _notificationBridge;
    private nint _observerMtaCookie;
    private bool _disposed;

    public event Action? DevicesChanged;

    /// <summary>
    /// Enumerates all currently active capture endpoints using passive property store inspection only.
    /// </summary>
    public IReadOnlyList<AudioDeviceInfo> GetInputDeviceInfos()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using ComApartmentScope _ = new();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        IMMDevice? defaultDevice = null;

        try
        {
            enumerator = WasapiComInterop.CreateDeviceEnumerator();

            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out defaultDevice) == Win32Native.S_OK
                && defaultDevice is not null)
            {
                defaultId = WasapiComInterop.GetDeviceIdSafe(defaultDevice);
            }

            if (enumerator.EnumAudioEndpoints(EDataFlow.Capture, WasapiComInterop.DEVICE_STATE_ACTIVE, out collection) < 0
                || collection is null)
            {
                return [];
            }

            if (collection.GetCount(out uint count) < 0 || count == 0)
            {
                return [];
            }

            List<AudioDeviceInfo> result = new((int)count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) < 0 || device is null)
                    {
                        continue;
                    }

                    AudioDeviceInfo? info = InspectDevicePassively(device, defaultId);
                    if (info is not null)
                    {
                        result.Add(info);
                    }
                }
                finally
                {
                    WasapiComInterop.SafeReleaseComObject(device);
                }
            }

            // Sort default input first, then alphabetically for deterministic Settings UI ordering.
            result.Sort(static (a, b) =>
            {
                int defCmp = b.IsDefault.CompareTo(a.IsDefault);
                return defCmp != 0
                    ? defCmp
                    : StringComparer.CurrentCultureIgnoreCase.Compare(a.FriendlyName, b.FriendlyName);
            });

            return result;
        }
        catch
        {
            return [];
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(defaultDevice);
            WasapiComInterop.SafeReleaseComObject(collection);
            WasapiComInterop.SafeReleaseComObject(enumerator);
        }
    }

    public IReadOnlyList<AudioInputDevice> GetInputDevices() =>
        GetInputDeviceInfos().Select(static d => d.ToAudioInputDevice()).ToArray();

    /// <summary>Alias for <see cref="GetInputDevices"/>.</summary>
    public IReadOnlyList<AudioInputDevice> ListInputDevices() => GetInputDevices();

    public AudioDeviceInfo? GetDefaultInputDeviceInfo()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using ComApartmentScope _ = new();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? defaultDevice = null;

        try
        {
            enumerator = WasapiComInterop.CreateDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out defaultDevice) < 0
                || defaultDevice is null)
            {
                return null;
            }

            string? id = WasapiComInterop.GetDeviceIdSafe(defaultDevice);
            return InspectDevicePassively(defaultDevice, id);
        }
        catch
        {
            return null;
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(defaultDevice);
            WasapiComInterop.SafeReleaseComObject(enumerator);
        }
    }

    public AudioInputDevice? GetDefaultInputDevice() =>
        GetDefaultInputDeviceInfo()?.ToAudioInputDevice();

    /// <summary>
    /// Passively checks whether the specified (or default) capture device is a Bluetooth endpoint
    /// without opening or activating any capture stream.
    /// </summary>
    public bool IsBluetoothInputDevice(string? deviceUid)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using ComApartmentScope _ = new();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;

        try
        {
            enumerator = WasapiComInterop.CreateDeviceEnumerator();
            int hr = string.IsNullOrWhiteSpace(deviceUid)
                ? enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out device)
                : enumerator.GetDevice(deviceUid, out device);
            if (hr < 0 || device is null)
            {
                return false;
            }

            AudioDeviceInfo? info = InspectDevicePassively(device, defaultId: null);
            return info?.IsBluetooth ?? false;
        }
        catch
        {
            return false;
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(device);
            WasapiComInterop.SafeReleaseComObject(enumerator);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the default render endpoint is speaker-like (not headphones,
    /// headset, or Bluetooth) and therefore can acoustically bleed into the microphone.
    /// </summary>
    public bool IsDefaultOutputSpeaker()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using ComApartmentScope _ = new();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? renderDevice = null;
        IPropertyStore? props = null;

        try
        {
            enumerator = WasapiComInterop.CreateDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out renderDevice) < 0
                || renderDevice is null)
            {
                return false;
            }

            if (renderDevice.OpenPropertyStore(WasapiComInterop.STGM_READ, out props) < 0 || props is null)
            {
                return true;
            }

            uint? rawFormFactor = WasapiComInterop.ReadUInt32Property(props, WasapiComInterop.PKEY_AudioEndpoint_FormFactor);
            EndpointFormFactor formFactor = rawFormFactor.HasValue
                ? (EndpointFormFactor)rawFormFactor.Value
                : EndpointFormFactor.UnknownFormFactor;

            string? enumeratorName = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.DEVPKEY_Device_EnumeratorName);
            string? friendlyName = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.PKEY_Device_FriendlyName);
            string? instanceId = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.DEVPKEY_Device_InstanceId);
            string? interfaceName = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.PKEY_DeviceInterface_FriendlyName);

            return IsSpeakerOutput(formFactor, enumeratorName, friendlyName, instanceId, interfaceName);
        }
        catch
        {
            return false;
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(props);
            WasapiComInterop.SafeReleaseComObject(renderDevice);
            WasapiComInterop.SafeReleaseComObject(enumerator);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when an active non-VoiceMore audio session is currently
    /// playing on the default render endpoint.
    /// </summary>
    public bool IsSystemAudioPlaying()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        uint currentPid = Win32Native.GetCurrentProcessId();

        using ComApartmentScope _ = new();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? renderDevice = null;
        IAudioSessionManager2? sessionManager = null;
        IAudioSessionEnumerator? sessionEnumerator = null;

        try
        {
            enumerator = WasapiComInterop.CreateDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out renderDevice) < 0
                || renderDevice is null)
            {
                return false;
            }

            int hr = renderDevice.Activate(
                WasapiComInterop.IID_IAudioSessionManager2,
                Win32Native.CLSCTX_ALL,
                nint.Zero,
                out nint managerPtr);
            if (hr < 0 || managerPtr == nint.Zero)
            {
                return false;
            }

            sessionManager = WasapiComInterop.WrapAndRelease<IAudioSessionManager2>(managerPtr);
            if (sessionManager.GetSessionEnumerator(out sessionEnumerator) < 0 || sessionEnumerator is null)
            {
                return false;
            }

            if (sessionEnumerator.GetCount(out int count) < 0 || count <= 0)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    if (sessionEnumerator.GetSession(i, out control) < 0 || control is null)
                    {
                        continue;
                    }

                    if (control.GetState(out AudioSessionState state) < 0 || state != AudioSessionState.Active)
                    {
                        continue;
                    }

                    // Exclude VoiceMore's own sound cues and History playback sessions.
                    if (control is IAudioSessionControl2 control2
                        && control2.GetProcessId(out uint sessionPid) == Win32Native.S_OK
                        && sessionPid == currentPid)
                    {
                        continue;
                    }

                    return true;
                }
                finally
                {
                    WasapiComInterop.SafeReleaseComObject(control);
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(sessionEnumerator);
            WasapiComInterop.SafeReleaseComObject(sessionManager);
            WasapiComInterop.SafeReleaseComObject(renderDevice);
            WasapiComInterop.SafeReleaseComObject(enumerator);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when speaker echo cancellation should be engaged:
    /// default output is speaker-like AND another application currently has an active audio session.
    /// </summary>
    public bool ShouldEngageSpeakerEchoCancellation() =>
        IsDefaultOutputSpeaker() && IsSystemAudioPlaying();

    public void StartObserving()
    {
        lock (_observerLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_observerEnumerator is not null)
            {
                return;
            }

            nint mtaCookie = nint.Zero;
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                // Ensure process MTA is initialized even if StartObserving() is invoked from
                // an uninitialized ThreadPool thread (avoids CO_E_NOTINITIALIZED without tearing
                // down the apartment when StartObserving returns).
                if (Win32Native.CoIncrementMTAUsage(out nint cookie) >= 0)
                {
                    mtaCookie = cookie;
                }

                enumerator = WasapiComInterop.CreateDeviceEnumerator();
                DeviceNotificationBridge bridge = new(NotifyDevicesChangedAsync);
                int hr = enumerator.RegisterEndpointNotificationCallback(bridge);
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                _observerEnumerator = enumerator;
                _notificationBridge = bridge;
                _observerMtaCookie = mtaCookie;
                enumerator = null;
                mtaCookie = nint.Zero;
            }
            catch
            {
                WasapiComInterop.SafeReleaseComObject(enumerator);
                if (mtaCookie != nint.Zero)
                {
                    _ = Win32Native.CoDecrementMTAUsage(mtaCookie);
                }
            }
        }
    }

    public void StopObserving()
    {
        IMMDeviceEnumerator? enumerator;
        DeviceNotificationBridge? bridge;
        nint mtaCookie;

        lock (_observerLock)
        {
            enumerator = _observerEnumerator;
            bridge = _notificationBridge;
            mtaCookie = _observerMtaCookie;
            _observerEnumerator = null;
            _notificationBridge = null;
            _observerMtaCookie = nint.Zero;
        }

        if (enumerator is not null)
        {
            try
            {
                if (bridge is not null)
                {
                    enumerator.UnregisterEndpointNotificationCallback(bridge);
                }
            }
            catch
            {
                // Ignore unregister failures during shutdown or audio service restart.
            }
            finally
            {
                WasapiComInterop.SafeReleaseComObject(enumerator);
            }
        }

        if (mtaCookie != nint.Zero)
        {
            _ = Win32Native.CoDecrementMTAUsage(mtaCookie);
        }
    }

    public void Dispose()
    {
        lock (_observerLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        StopObserving();
    }

    #region Pure Classification Helpers (Testable Without Hardware)

    /// <summary>
    /// Pure classification rule matching the cross-platform speaker vs. headphone/Bluetooth policy.
    /// </summary>
    public static bool IsSpeakerOutput(
        EndpointFormFactor formFactor,
        string? enumeratorName,
        string? friendlyName,
        string? instanceId = null,
        string? interfaceName = null)
    {
        if (formFactor is EndpointFormFactor.Headphones or EndpointFormFactor.Headset)
        {
            return false;
        }

        if (IsBluetoothEndpoint(enumeratorName, friendlyName, instanceId, interfaceName))
        {
            return false;
        }

        if (MatchesHeadphoneNameHeuristic(friendlyName))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Passively identifies Bluetooth endpoints from PnP enumerator/instance metadata or device naming.
    /// </summary>
    public static bool IsBluetoothEndpoint(
        string? enumeratorName,
        string? friendlyName,
        string? instanceId = null,
        string? interfaceName = null)
    {
        if (ContainsBluetoothMarker(enumeratorName)
            || ContainsBluetoothMarker(instanceId)
            || ContainsBluetoothMarker(interfaceName))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            string lower = friendlyName.ToLowerInvariant();
            if (lower.Contains("bluetooth", StringComparison.Ordinal)
                || lower.Contains("hands-free", StringComparison.Ordinal)
                || lower.Contains("airpods", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Name heuristic matching headphone/earbud strings across English and Chinese Windows locales.
    /// </summary>
    public static bool MatchesHeadphoneNameHeuristic(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return false;
        }

        string lower = friendlyName.ToLowerInvariant();
        foreach (string keyword in HeadphoneNameKeywords)
        {
            if (lower.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    #endregion

    #region Private Helpers

    private static AudioDeviceInfo? InspectDevicePassively(IMMDevice device, string? defaultId)
    {
        string? uid = WasapiComInterop.GetDeviceIdSafe(device);
        if (string.IsNullOrWhiteSpace(uid))
        {
            return null;
        }

        string friendlyName = uid;
        string enumeratorName = string.Empty;
        string? instanceId = null;
        string? interfaceName = null;
        EndpointFormFactor formFactor = EndpointFormFactor.UnknownFormFactor;

        IPropertyStore? props = null;
        try
        {
            if (device.OpenPropertyStore(WasapiComInterop.STGM_READ, out props) == Win32Native.S_OK && props is not null)
            {
                string? name = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.PKEY_Device_FriendlyName);
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.PKEY_Device_DeviceDesc);
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    friendlyName = name;
                }

                enumeratorName = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.DEVPKEY_Device_EnumeratorName)
                    ?? string.Empty;
                instanceId = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.DEVPKEY_Device_InstanceId);
                interfaceName = WasapiComInterop.ReadStringProperty(props, WasapiComInterop.PKEY_DeviceInterface_FriendlyName);

                uint? rawFormFactor = WasapiComInterop.ReadUInt32Property(props, WasapiComInterop.PKEY_AudioEndpoint_FormFactor);
                if (rawFormFactor.HasValue)
                {
                    formFactor = (EndpointFormFactor)rawFormFactor.Value;
                }
            }
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(props);
        }

        bool isDefault = !string.IsNullOrEmpty(defaultId)
            && string.Equals(uid, defaultId, StringComparison.OrdinalIgnoreCase);
        bool isBluetooth = IsBluetoothEndpoint(enumeratorName, friendlyName, instanceId, interfaceName);

        return new AudioDeviceInfo(
            UID: uid,
            FriendlyName: friendlyName,
            IsDefault: isDefault,
            IsBluetooth: isBluetooth,
            FormFactor: formFactor,
            EnumeratorName: enumeratorName);
    }

    private static bool ContainsBluetoothMarker(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (string marker in BluetoothEnumeratorMarkers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void NotifyDevicesChangedAsync()
    {
        if (_disposed)
        {
            return;
        }

        // Dispatch asynchronously off WASAPI's internal notification lock to prevent deadlocks.
        ThreadPool.QueueUserWorkItem(static state =>
        {
            WasapiDeviceManager self = (WasapiDeviceManager)state!;
            if (!self._disposed)
            {
                self.DevicesChanged?.Invoke();
            }
        }, this);
    }

    private sealed class DeviceNotificationBridge(Action onChanged) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            onChanged();
            return Win32Native.S_OK;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            onChanged();
            return Win32Native.S_OK;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            onChanged();
            return Win32Native.S_OK;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            if (role == ERole.Console)
            {
                onChanged();
            }

            return Win32Native.S_OK;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key)
        {
            if (key.FmtId == WasapiComInterop.PKEY_Device_FriendlyName.FmtId
                && key.Pid == WasapiComInterop.PKEY_Device_FriendlyName.Pid)
            {
                onChanged();
            }
            else if (key.FmtId == WasapiComInterop.PKEY_AudioEndpoint_FormFactor.FmtId
                && key.Pid == WasapiComInterop.PKEY_AudioEndpoint_FormFactor.Pid)
            {
                onChanged();
            }

            return Win32Native.S_OK;
        }
    }

    #endregion
}
