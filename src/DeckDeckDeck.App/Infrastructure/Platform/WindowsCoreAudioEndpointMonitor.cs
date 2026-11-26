// 역할: 윈도우 기본·활성 오디오 출력 장치 조회, 실시간 상태 감시 및 CoreAudio 커널 스트리밍(KSPROPSETID_BtAudio) 기반 블루투스 오디오 연결/해제 제어를 제공합니다.
using System.Runtime.InteropServices;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal interface IWindowsCoreAudioEndpointMonitor : IDisposable
{
    event EventHandler? DefaultEndpointChanged;

    void StartMonitoring();

    WindowsAudioEndpoint? GetDefaultRenderEndpoint();

    IReadOnlyList<WindowsAudioEndpoint> GetActiveRenderEndpoints() =>
        GetDefaultRenderEndpoint() is { } endpoint ? [endpoint] : [];
}

internal sealed record WindowsAudioEndpoint(
    string DeviceName,
    string MmDeviceId,
    string PnpInstanceId,
    bool IsActive = true);

internal sealed record BluetoothKsControlAttemptResult(
    bool MatchedAnyEndpoint,
    bool Succeeded,
    int LastHResult,
    int EndpointsTargeted)
{
    public static BluetoothKsControlAttemptResult NoEndpoint { get; } = new(false, false, 0, 0);
}

internal sealed class WindowsCoreAudioEndpointMonitor : IWindowsCoreAudioEndpointMonitor
{
    private static readonly PROPERTYKEY DeviceFriendlyNameKey = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        14);
    private static readonly PROPERTYKEY DeviceInstanceIdKey = new(
        new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57"),
        256);
    private static readonly PROPERTYKEY ContainerIdKey = new(
        WindowsBluetoothDeviceCatalog.ContainerIdPropertyFormatId,
        WindowsBluetoothDeviceCatalog.ContainerIdPropertyId);
    private static readonly PROPERTYKEY DeviceInterfaceEnabledKey = new(
        new Guid("026E516E-B814-414B-83CD-856D6FEF4822"),
        2);

    private static readonly Guid IidDeviceTopology = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
    private static readonly Guid IidKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    private static readonly Guid KsPropSetIdBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");

    private const uint DeviceStateActive = 0x00000001;
    private const uint DeviceStateUnplugged = 0x00000008;
    private const uint DeviceStateActiveOrUnplugged = DeviceStateActive | DeviceStateUnplugged;
    private const int ClsCtxAll = 23;
    private const uint KsPropertyTypeGet = 0x00000001;
    private const uint KsPropertyTypeSet = 0x00000002;
    private const uint KsPropertyOneshotReconnect = 0;
    private const uint KsPropertyOneshotDisconnect = 1;
    private const int StgmRead = 0;
    private const ushort VtLpWStr = 31;
    private const ushort VtClsid = 72;

    private readonly object _sync = new();
    private IMMDeviceEnumerator? _enumerator;
    private EndpointNotificationClient? _notificationClient;
    private bool _monitoring;
    private bool _disposed;

    public event EventHandler? DefaultEndpointChanged;

    public void StartMonitoring()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_monitoring)
            {
                return;
            }

            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _notificationClient = new EndpointNotificationClient(this);
            var hr = _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
            if (hr != 0)
            {
                Marshal.ReleaseComObject(_enumerator);
                _enumerator = null;
                _notificationClient = null;
                Marshal.ThrowExceptionForHR(hr);
            }

            _monitoring = true;
        }
    }

    public WindowsAudioEndpoint? GetDefaultRenderEndpoint()
    {
        IMMDeviceEnumerator? temporaryEnumerator = null;
        IMMDevice? device = null;

        try
        {
            var enumerator = GetOrCreateEnumerator(out temporaryEnumerator);
            var hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out device);
            if (hr != 0 || device is null)
            {
                return null;
            }

            return TryReadEndpointInfo(device, out var endpoint, out _)
                ? endpoint
                : null;
        }
        finally
        {
            ReleaseCom(device);
            ReleaseCom(temporaryEnumerator);
        }
    }

    public IReadOnlyList<WindowsAudioEndpoint> GetActiveRenderEndpoints()
    {
        IMMDeviceEnumerator? temporaryEnumerator = null;
        try
        {
            var enumerator = GetOrCreateEnumerator(out temporaryEnumerator);
            return EnumerateEndpointsCore(enumerator, EDataFlow.Render, DeviceStateActive);
        }
        catch
        {
            return [];
        }
        finally
        {
            ReleaseCom(temporaryEnumerator);
        }
    }

    internal static IReadOnlyList<WindowsAudioEndpoint> QueryActiveRenderEndpoints()
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            return EnumerateEndpointsCore(enumerator, EDataFlow.Render, DeviceStateActive);
        }
        catch
        {
            return [];
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    internal static (bool HasAnyEndpoint, bool HasActiveEndpoint) ProbeBluetoothAudioEndpointState(
        ulong bluetoothAddress,
        IReadOnlySet<Guid>? targetContainerIds = null)
    {
        var addressHex = FormatCompactMac(bluetoothAddress);
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            var matched = FindMatchingBluetoothEndpoints(
                enumerator,
                EDataFlow.Render,
                DeviceStateActiveOrUnplugged,
                addressHex,
                targetContainerIds);

            return (matched.Count > 0, matched.Any(item => item.Endpoint.IsActive));
        }
        catch
        {
            return (false, false);
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    internal static BluetoothKsControlAttemptResult TryInvokeBluetoothAudioOneshot(
        ulong bluetoothAddress,
        bool connect,
        IReadOnlySet<Guid>? targetContainerIds = null,
        IAppLogger? logger = null)
    {
        var addressHex = FormatCompactMac(bluetoothAddress);
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            var flow = connect ? EDataFlow.Render : EDataFlow.All;
            var candidates = FindMatchingBluetoothEndpoints(
                enumerator,
                flow,
                DeviceStateActiveOrUnplugged,
                addressHex,
                targetContainerIds);

            if (candidates.Count == 0)
            {
                return BluetoothKsControlAttemptResult.NoEndpoint;
            }

            // 연결 시에는 A2DP(스테레오) 엔드포인트를 Hands-Free보다 우선 시도한다.
            var ordered = connect
                ? candidates
                    .OrderBy(c => IsHandsFreeEndpoint(c.Endpoint.DeviceName) ? 1 : 0)
                    .ThenByDescending(c => c.Endpoint.IsActive)
                    .ToList()
                : candidates;

            var anySucceeded = false;
            var lastHr = 0;
            var targeted = 0;

            foreach (var candidate in ordered)
            {
                targeted++;
                var hr = InvokeKsPropertyOnEndpoint(enumerator, candidate.Endpoint.MmDeviceId, connect);
                lastHr = hr;
                if (hr >= 0)
                {
                    anySucceeded = true;
                    logger?.Log(
                        $"Bluetooth KS {(connect ? "reconnect" : "disconnect")} accepted by [{candidate.Endpoint.DeviceName}] (hr=0x{hr:X8}).");

                    // 연결은 주 A2DP 엔드포인트에서 수락되면 즉시 종료; 해제는 모든 프로필(A2DP+HFP)에 전송.
                    if (connect)
                    {
                        break;
                    }
                }
                else
                {
                    logger?.Log(
                        $"Bluetooth KS {(connect ? "reconnect" : "disconnect")} rejected by [{candidate.Endpoint.DeviceName}] (hr=0x{hr:X8}).");
                }
            }

            return new BluetoothKsControlAttemptResult(true, anySucceeded, lastHr, targeted);
        }
        catch (Exception ex)
        {
            logger?.Log("Bluetooth KS oneshot control threw an exception.", ex);
            return new BluetoothKsControlAttemptResult(false, false, ex.HResult, 0);
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    private IMMDeviceEnumerator GetOrCreateEnumerator(out IMMDeviceEnumerator? temporaryEnumerator)
    {
        temporaryEnumerator = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _enumerator ?? (temporaryEnumerator =
                (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject());
        }
    }

    private static IReadOnlyList<WindowsAudioEndpoint> EnumerateEndpointsCore(
        IMMDeviceEnumerator enumerator,
        EDataFlow flow,
        uint stateMask)
    {
        var results = new List<WindowsAudioEndpoint>();
        IMMDeviceCollection? collection = null;
        try
        {
            var hr = enumerator.EnumAudioEndpoints(flow, stateMask, out collection);
            if (hr != 0 || collection is null)
            {
                return results;
            }

            if (collection.GetCount(out var count) != 0)
            {
                return results;
            }

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) == 0
                        && device is not null
                        && TryReadEndpointInfo(device, out var endpoint, out _))
                    {
                        results.Add(endpoint);
                    }
                }
                finally
                {
                    ReleaseCom(device);
                }
            }
        }
        finally
        {
            ReleaseCom(collection);
        }

        return results;
    }

    private static List<(WindowsAudioEndpoint Endpoint, Guid? ContainerId)> FindMatchingBluetoothEndpoints(
        IMMDeviceEnumerator enumerator,
        EDataFlow flow,
        uint stateMask,
        string addressHex,
        IReadOnlySet<Guid>? targetContainerIds)
    {
        var matches = new List<(WindowsAudioEndpoint Endpoint, Guid? ContainerId)>();
        IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(flow, stateMask, out collection) != 0 || collection is null)
            {
                return matches;
            }

            if (collection.GetCount(out var count) != 0)
            {
                return matches;
            }

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) != 0 || device is null)
                    {
                        continue;
                    }

                    if (!TryReadEndpointInfo(device, out var endpoint, out var containerId))
                    {
                        continue;
                    }

                    if (MatchesBluetoothAddress(endpoint, containerId, addressHex, targetContainerIds))
                    {
                        matches.Add((endpoint, containerId));
                    }
                }
                finally
                {
                    ReleaseCom(device);
                }
            }
        }
        finally
        {
            ReleaseCom(collection);
        }

        return matches;
    }

    private static bool MatchesBluetoothAddress(
        WindowsAudioEndpoint endpoint,
        Guid? endpointContainerId,
        string addressHex,
        IReadOnlySet<Guid>? targetContainerIds)
    {
        if (endpointContainerId is { } cid
            && cid != Guid.Empty
            && targetContainerIds is not null
            && targetContainerIds.Contains(cid))
        {
            return true;
        }

        var directTokens = BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(endpoint.PnpInstanceId);
        if (directTokens.Contains(addressHex, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var context = WindowsBluetoothDeviceCatalog.BuildEndpointContextPublic(endpoint, out _);
        if (context.AddressTokens.Contains(addressHex, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return targetContainerIds is not null
            && context.ContainerIds.Any(id => targetContainerIds.Contains(id));
    }

    private static int InvokeKsPropertyOnEndpoint(
        IMMDeviceEnumerator enumerator,
        string mmDeviceId,
        bool connect)
    {
        IMMDevice? endpointDevice = null;
        IDeviceTopology? endpointTopology = null;
        IConnector? connector = null;
        IMMDevice? hardwareDevice = null;
        IKsControl? ksControl = null;

        try
        {
            var hr = enumerator.GetDevice(mmDeviceId, out endpointDevice);
            if (hr != 0 || endpointDevice is null)
            {
                return hr != 0 ? hr : unchecked((int)0x80004005);
            }

            var topoIid = IidDeviceTopology;
            hr = endpointDevice.Activate(ref topoIid, ClsCtxAll, IntPtr.Zero, out var topoPtr);
            if (hr != 0 || topoPtr == IntPtr.Zero)
            {
                return hr != 0 ? hr : unchecked((int)0x80004005);
            }

            endpointTopology = (IDeviceTopology)Marshal.GetObjectForIUnknown(topoPtr);
            Marshal.Release(topoPtr);

            hr = endpointTopology.GetConnector(0, out connector);
            if (hr != 0 || connector is null)
            {
                return hr != 0 ? hr : unchecked((int)0x80004005);
            }

            hr = connector.GetDeviceIdConnectedTo(out var hardwareDeviceId);
            if (hr != 0 || string.IsNullOrWhiteSpace(hardwareDeviceId))
            {
                return hr != 0 ? hr : unchecked((int)0x80004005);
            }

            hr = enumerator.GetDevice(hardwareDeviceId, out hardwareDevice);
            if (hr != 0 || hardwareDevice is null)
            {
                return hr != 0 ? hr : unchecked((int)0x80004005);
            }

            var ksIid = IidKsControl;
            hr = hardwareDevice.Activate(ref ksIid, ClsCtxAll, IntPtr.Zero, out var ksPtr);
            if (hr != 0 || ksPtr == IntPtr.Zero)
            {
                return hr != 0 ? hr : unchecked((int)0x80004005);
            }

            ksControl = (IKsControl)Marshal.GetObjectForIUnknown(ksPtr);
            Marshal.Release(ksPtr);

            var property = new KSPROPERTY
            {
                Set = KsPropSetIdBtAudio,
                Id = connect ? KsPropertyOneshotReconnect : KsPropertyOneshotDisconnect,
                Flags = KsPropertyTypeGet
            };

            hr = ksControl.KsProperty(
                ref property,
                (uint)Marshal.SizeOf<KSPROPERTY>(),
                IntPtr.Zero,
                0,
                out _);

            if (hr < 0)
            {
                // 일부 드라이버 변종은 SET 플래그로만 수락한다.
                property.Flags = KsPropertyTypeSet;
                var setHr = ksControl.KsProperty(
                    ref property,
                    (uint)Marshal.SizeOf<KSPROPERTY>(),
                    IntPtr.Zero,
                    0,
                    out _);
                if (setHr >= 0)
                {
                    return setHr;
                }
            }

            return hr;
        }
        finally
        {
            ReleaseCom(ksControl);
            ReleaseCom(hardwareDevice);
            ReleaseCom(connector);
            ReleaseCom(endpointTopology);
            ReleaseCom(endpointDevice);
        }
    }

    private static bool TryReadEndpointInfo(
        IMMDevice device,
        out WindowsAudioEndpoint endpoint,
        out Guid? containerId)
    {
        endpoint = null!;
        containerId = null;
        IPropertyStore? propertyStore = null;

        try
        {
            var hr = device.OpenPropertyStore(StgmRead, out propertyStore);
            if (hr != 0 || propertyStore is null
                || !TryReadString(propertyStore, DeviceFriendlyNameKey, out var deviceName)
                || string.IsNullOrWhiteSpace(deviceName))
            {
                return false;
            }

            hr = device.GetId(out var mmDeviceId);
            if (hr != 0 || string.IsNullOrWhiteSpace(mmDeviceId))
            {
                return false;
            }

            TryReadString(propertyStore, DeviceInstanceIdKey, out var pnpInstanceId);
            if (string.IsNullOrWhiteSpace(pnpInstanceId))
            {
                pnpInstanceId = mmDeviceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)
                    ? mmDeviceId
                    : @"SWD\MMDEVAPI\" + mmDeviceId;
            }

            if (TryReadGuid(propertyStore, ContainerIdKey, out var parsedContainerId))
            {
                containerId = parsedContainerId;
            }

            var isActive = device.GetState(out var state) == 0 && state == DeviceStateActive;
            endpoint = new WindowsAudioEndpoint(deviceName, mmDeviceId, pnpInstanceId, isActive);
            return true;
        }
        finally
        {
            ReleaseCom(propertyStore);
        }
    }

    private static bool IsHandsFreeEndpoint(string name) =>
        name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
        || name.Contains("AG Audio", StringComparison.OrdinalIgnoreCase)
        || name.Contains("HF Audio", StringComparison.OrdinalIgnoreCase);

    private static string FormatCompactMac(ulong address) => $"{address:X12}";

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_enumerator is not null && _notificationClient is not null && _monitoring)
            {
                try
                {
                    _enumerator.UnregisterEndpointNotificationCallback(_notificationClient);
                }
                catch
                {
                    // Native notification cleanup must not block application shutdown.
                }
            }

            if (_enumerator is not null)
            {
                Marshal.ReleaseComObject(_enumerator);
            }

            _enumerator = null;
            _notificationClient = null;
            _monitoring = false;
        }
    }

    private void NotifyDefaultEndpointChanged()
    {
        DefaultEndpointChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool TryReadString(
        IPropertyStore propertyStore,
        PROPERTYKEY propertyKey,
        out string value)
    {
        value = string.Empty;
        var key = propertyKey;
        var hr = propertyStore.GetValue(ref key, out var variant);
        if (hr != 0)
        {
            return false;
        }

        try
        {
            if (variant.VariantType != VtLpWStr || variant.PointerValue == IntPtr.Zero)
            {
                return false;
            }

            value = Marshal.PtrToStringUni(variant.PointerValue)?.Trim() ?? string.Empty;
            return value.Length > 0;
        }
        finally
        {
            PropVariantClear(ref variant);
        }
    }

    private static bool TryReadGuid(
        IPropertyStore propertyStore,
        PROPERTYKEY propertyKey,
        out Guid value)
    {
        value = Guid.Empty;
        var key = propertyKey;
        var hr = propertyStore.GetValue(ref key, out var variant);
        if (hr != 0)
        {
            return false;
        }

        try
        {
            if (variant.VariantType != VtClsid || variant.PointerValue == IntPtr.Zero)
            {
                return false;
            }

            value = Marshal.PtrToStructure<Guid>(variant.PointerValue);
            return value != Guid.Empty;
        }
        finally
        {
            PropVariantClear(ref variant);
        }
    }

    private static bool IsRelevantPropertyKey(PROPERTYKEY key) =>
        (key.FormatId == DeviceFriendlyNameKey.FormatId && key.PropertyId == DeviceFriendlyNameKey.PropertyId)
        || (key.FormatId == DeviceInstanceIdKey.FormatId && key.PropertyId == DeviceInstanceIdKey.PropertyId)
        || (key.FormatId == ContainerIdKey.FormatId && key.PropertyId == ContainerIdKey.PropertyId)
        || (key.FormatId == DeviceInterfaceEnabledKey.FormatId && key.PropertyId == DeviceInterfaceEnabledKey.PropertyId);

    private sealed class EndpointNotificationClient(WindowsCoreAudioEndpointMonitor owner)
        : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string deviceId, uint newState)
        {
            owner.NotifyDefaultEndpointChanged();
            return 0;
        }

        public int OnDeviceAdded(string deviceId)
        {
            owner.NotifyDefaultEndpointChanged();
            return 0;
        }

        public int OnDeviceRemoved(string deviceId)
        {
            owner.NotifyDefaultEndpointChanged();
            return 0;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
        {
            if (flow == EDataFlow.Render && role is ERole.Console or ERole.Multimedia)
            {
                owner.NotifyDefaultEndpointChanged();
            }

            return 0;
        }

        public int OnPropertyValueChanged(string deviceId, PROPERTYKEY key)
        {
            // 볼륨/오디오 세션 등 무관한 속성 폭주를 막고 장치 식별/활성 관련 속성만 통과시킨다.
            if (IsRelevantPropertyKey(key))
            {
                owner.NotifyDefaultEndpointChanged();
            }

            return 0;
        }
    }

    private enum EDataFlow
    {
        Render = 0,
        Capture = 1,
        All = 2
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IMMDevice device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int Item(uint index, out IMMDevice device);
    }

    [Guid("2A07407E-6497-4A18-9787-32F79BD0D98F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        [PreserveSig]
        int GetConnectorCount(out uint count);

        [PreserveSig]
        int GetConnector(uint index, out IConnector connector);

        [PreserveSig]
        int GetSubunitCount(out uint count);

        [PreserveSig]
        int GetSubunit(uint index, out IntPtr subunit);

        [PreserveSig]
        int GetPartById(uint id, out IntPtr part);

        [PreserveSig]
        int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string deviceId);

        [PreserveSig]
        int GetSignalPath(IntPtr from, IntPtr to, [MarshalAs(UnmanagedType.Bool)] bool rejectMixedPaths, out IntPtr parts);
    }

    [Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        [PreserveSig]
        int GetType(out int connectorType);

        [PreserveSig]
        int GetDataFlow(out int dataFlow);

        [PreserveSig]
        int ConnectTo(IConnector connectTo);

        [PreserveSig]
        int Disconnect();

        [PreserveSig]
        int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);

        [PreserveSig]
        int GetConnectedTo(out IConnector connectedTo);

        [PreserveSig]
        int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string connectorId);

        [PreserveSig]
        int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string deviceId);
    }

    [Guid("28F54685-06FD-11D2-B27A-00A0C9223196")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig]
        int KsProperty(
            [In] ref KSPROPERTY property,
            [In] uint propertyLength,
            [In, Out] IntPtr propertyData,
            [In] uint dataLength,
            out uint bytesReturned);

        [PreserveSig]
        int KsMethod(
            [In] ref KSPROPERTY method,
            [In] uint methodLength,
            [In, Out] IntPtr methodData,
            [In] uint dataLength,
            out uint bytesReturned);

        [PreserveSig]
        int KsEvent(
            [In] IntPtr eventData,
            [In] uint eventLength,
            [In, Out] IntPtr outputData,
            [In] uint outputLength,
            out uint bytesReturned);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KSPROPERTY
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid interfaceId, int classContext, IntPtr activationParameters, out IntPtr interfacePointer);

        [PreserveSig]
        int OpenPropertyStore(int accessMode, out IPropertyStore properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        [PreserveSig]
        int GetState(out uint state);
    }

    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(
            EDataFlow flow,
            ERole role,
            [MarshalAs(UnmanagedType.LPWStr)] string? defaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
            PROPERTYKEY key);
    }

    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint propertyCount);

        [PreserveSig]
        int GetAt(uint propertyIndex, out PROPERTYKEY key);

        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);

        [PreserveSig]
        int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);

        [PreserveSig]
        int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY(Guid formatId, uint propertyId)
    {
        public Guid FormatId = formatId;
        public uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)]
        public ushort VariantType;

        [FieldOffset(8)]
        public IntPtr PointerValue;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT variant);
}
