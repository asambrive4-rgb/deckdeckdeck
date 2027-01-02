// 역할: 윈도우 기본·활성 오디오 출력 장치 조회, 기본 출력 전환(IPolicyConfig::SetDefaultEndpoint), 실시간 상태 감시 및 CoreAudio 커널 스트리밍(KSPROPSETID_BtAudio) 기반 블루투스 오디오 연결/해제 제어를 제공합니다.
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

internal readonly record struct BluetoothAudioEndpointProbe(
    bool HasAnyEndpoint,
    bool HasActiveEndpoint,
    bool HasAnyStereoEndpoint,
    bool HasActiveStereoEndpoint,
    string? ActiveStereoMmDeviceId,
    string? ActiveFallbackMmDeviceId,
    bool IsDefaultRenderEndpoint);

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

    internal static event EventHandler? GlobalEndpointStateChanged;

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
        // STA에서 생성된 _enumerator를 MTA 스레드에서 공유하지 않고 호출 스레드별 로컬 COM 인스턴스를 사용한다.
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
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
            ReleaseCom(enumerator);
        }
    }

    public IReadOnlyList<WindowsAudioEndpoint> GetActiveRenderEndpoints() =>
        QueryActiveRenderEndpoints();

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

    internal static IReadOnlyList<(WindowsAudioEndpoint Endpoint, Guid? ContainerId)> QueryRenderEndpointsSnapshot()
    {
        var results = new List<(WindowsAudioEndpoint Endpoint, Guid? ContainerId)>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceStateActiveOrUnplugged, out collection) != 0
                || collection is null
                || collection.GetCount(out var count) != 0)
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
                        && TryReadEndpointInfo(device, out var endpoint, out var containerId))
                    {
                        results.Add((endpoint, containerId));
                    }
                }
                finally
                {
                    ReleaseCom(device);
                }
            }
        }
        catch
        {
            return results;
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }

        return results;
    }

    internal static (bool HasAnyEndpoint, bool HasActiveEndpoint) ProbeBluetoothAudioEndpointState(
        ulong bluetoothAddress,
        IReadOnlySet<Guid>? targetContainerIds = null)
    {
        var detailed = ProbeBluetoothAudioEndpointStateDetailed(bluetoothAddress, targetContainerIds);
        return (detailed.HasAnyEndpoint, detailed.HasActiveEndpoint);
    }

    internal static BluetoothAudioEndpointProbe ProbeBluetoothAudioEndpointStateDetailed(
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

            if (matched.Count == 0)
            {
                return default;
            }

            var hasAnyStereo = false;
            string? activeStereoId = null;
            string? activeFallbackId = null;

            foreach (var item in matched)
            {
                var isHandsFree = IsHandsFreeEndpoint(item.Endpoint);
                if (!isHandsFree)
                {
                    hasAnyStereo = true;
                }

                if (!item.Endpoint.IsActive)
                {
                    continue;
                }

                if (!isHandsFree)
                {
                    activeStereoId ??= item.Endpoint.MmDeviceId;
                }
                else
                {
                    activeFallbackId ??= item.Endpoint.MmDeviceId;
                }
            }

            var hasActive = activeStereoId is not null || activeFallbackId is not null;
            var targetMmId = activeStereoId ?? activeFallbackId;
            var isDefault = false;
            if (!string.IsNullOrWhiteSpace(targetMmId))
            {
                var multimediaDefaultId = TryGetDefaultRenderEndpointId(enumerator, ERole.Multimedia);
                var consoleDefaultId = TryGetDefaultRenderEndpointId(enumerator, ERole.Console);
                isDefault = string.Equals(multimediaDefaultId, targetMmId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(consoleDefaultId, targetMmId, StringComparison.OrdinalIgnoreCase);
            }

            return new BluetoothAudioEndpointProbe(
                HasAnyEndpoint: true,
                HasActiveEndpoint: hasActive,
                HasAnyStereoEndpoint: hasAnyStereo,
                HasActiveStereoEndpoint: activeStereoId is not null,
                ActiveStereoMmDeviceId: activeStereoId,
                ActiveFallbackMmDeviceId: activeFallbackId,
                IsDefaultRenderEndpoint: isDefault);
        }
        catch
        {
            return default;
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    internal static bool TrySetDefaultRenderEndpoint(string mmDeviceId, IAppLogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(mmDeviceId))
        {
            return false;
        }

        IPolicyConfig? policyConfig = null;
        try
        {
            policyConfig = (IPolicyConfig)new CPolicyConfigClient();
            var hrConsole = policyConfig.SetDefaultEndpoint(mmDeviceId, ERole.Console);
            var hrMultimedia = policyConfig.SetDefaultEndpoint(mmDeviceId, ERole.Multimedia);
            if (hrConsole >= 0 && hrMultimedia >= 0)
            {
                logger?.Log($"Bluetooth default audio switched to [{mmDeviceId}].");
                return true;
            }

            logger?.Log(
                $"Bluetooth default audio switch failed for [{mmDeviceId}] (console=0x{hrConsole:X8}, multimedia=0x{hrMultimedia:X8}).");
            return false;
        }
        catch (Exception ex)
        {
            logger?.Log($"Bluetooth default audio switch threw an exception for [{mmDeviceId}].", ex);
            return false;
        }
        finally
        {
            ReleaseCom(policyConfig);
        }
    }

    internal static bool TrySwitchDefaultRenderEndpointForBluetooth(
        ulong bluetoothAddress,
        IReadOnlySet<Guid>? targetContainerIds = null,
        IAppLogger? logger = null)
    {
        var probe = ProbeBluetoothAudioEndpointStateDetailed(bluetoothAddress, targetContainerIds);
        var targetMmId = probe.ActiveStereoMmDeviceId ?? probe.ActiveFallbackMmDeviceId;
        if (string.IsNullOrWhiteSpace(targetMmId))
        {
            return false;
        }

        if (probe.IsDefaultRenderEndpoint)
        {
            return true;
        }

        return TrySetDefaultRenderEndpoint(targetMmId, logger);
    }

    private static string? TryGetDefaultRenderEndpointId(IMMDeviceEnumerator enumerator, ERole role)
    {
        IMMDevice? device = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, role, out device) != 0 || device is null)
            {
                return null;
            }

            return device.GetId(out var id) == 0 ? id : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(device);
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

            // 연결 시에는 A2DP(스테레오) 엔드포인트를 Hands-Free/헤드셋보다 우선 시도한다.
            var ordered = connect
                ? candidates
                    .OrderBy(c => IsHandsFreeEndpoint(c.Endpoint) ? 1 : 0)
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

            try
            {
                endpointTopology = (IDeviceTopology)Marshal.GetObjectForIUnknown(topoPtr);
            }
            finally
            {
                Marshal.Release(topoPtr);
            }

            if (endpointTopology.GetConnectorCount(out var connectorCount) != 0 || connectorCount == 0)
            {
                return unchecked((int)0x80004005);
            }

            var lastHr = unchecked((int)0x80004005);
            for (uint i = 0; i < connectorCount; i++)
            {
                IConnector? connector = null;
                IMMDevice? hardwareDevice = null;
                IKsControl? ksControl = null;

                try
                {
                    hr = endpointTopology.GetConnector(i, out connector);
                    if (hr != 0 || connector is null)
                    {
                        lastHr = hr != 0 ? hr : lastHr;
                        continue;
                    }

                    hr = connector.GetDeviceIdConnectedTo(out var hardwareDeviceId);
                    if (hr != 0 || string.IsNullOrWhiteSpace(hardwareDeviceId))
                    {
                        lastHr = hr != 0 ? hr : lastHr;
                        continue;
                    }

                    hr = enumerator.GetDevice(hardwareDeviceId, out hardwareDevice);
                    if (hr != 0 || hardwareDevice is null)
                    {
                        lastHr = hr != 0 ? hr : lastHr;
                        continue;
                    }

                    var ksIid = IidKsControl;
                    hr = hardwareDevice.Activate(ref ksIid, ClsCtxAll, IntPtr.Zero, out var ksPtr);
                    if (hr != 0 || ksPtr == IntPtr.Zero)
                    {
                        lastHr = hr != 0 ? hr : lastHr;
                        continue;
                    }

                    try
                    {
                        ksControl = (IKsControl)Marshal.GetObjectForIUnknown(ksPtr);
                    }
                    finally
                    {
                        Marshal.Release(ksPtr);
                    }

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

                    if (hr >= 0)
                    {
                        return hr;
                    }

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

                    lastHr = hr;
                }
                finally
                {
                    ReleaseCom(ksControl);
                    ReleaseCom(hardwareDevice);
                    ReleaseCom(connector);
                }
            }

            return lastHr;
        }
        finally
        {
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

    internal static bool IsHandsFreeEndpoint(WindowsAudioEndpoint endpoint)
    {
        var pnpId = endpoint.PnpInstanceId;
        if (!string.IsNullOrWhiteSpace(pnpId))
        {
            if (pnpId.Contains(@"BTHHFENUM\", StringComparison.OrdinalIgnoreCase)
                || pnpId.Contains("{0000111E-", StringComparison.OrdinalIgnoreCase)
                || pnpId.Contains("{00001108-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (pnpId.Contains("{0000110B-", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var name = endpoint.DeviceName;
        if (name.Contains("Headphones", StringComparison.OrdinalIgnoreCase)
            || name.Contains("헤드폰", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Stereo", StringComparison.OrdinalIgnoreCase)
            || name.Contains("스테레오", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AG Audio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("HF Audio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("핸즈프리", StringComparison.OrdinalIgnoreCase)
            || name.Contains("헤드셋", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Headset", StringComparison.OrdinalIgnoreCase);
    }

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
        GlobalEndpointStateChanged?.Invoke(this, EventArgs.Empty);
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
            if (flow == EDataFlow.Render && role is ERole.Console or ERole.Multimedia or ERole.Communications)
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
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class CPolicyConfigClient
    {
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();

        [PreserveSig]
        int SetDefaultEndpoint(
            [In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            [In, MarshalAs(UnmanagedType.U4)] ERole role);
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
