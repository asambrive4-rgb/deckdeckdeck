// 역할: 윈도우에 페어링된 블루투스 장치 목록 검색, 활성 오디오 엔드포인트 기반 실제 연결 판별 및 전역 장치 변경 감시를 수행합니다.
using System.Runtime.InteropServices;
using System.Text;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal interface IWindowsBluetoothDeviceCatalog : IDisposable
{
    event EventHandler? DevicesChanged;

    void StartGlobalMonitoring()
    {
    }

    WindowsBluetoothResolution Resolve(WindowsAudioEndpoint endpoint);

    WindowsBluetoothResolution ResolveBestConnectedDevice(
        WindowsAudioEndpoint? endpoint,
        string? preferredDeviceName = null);

    WindowsBluetoothResolution ResolveBestConnectedDevice(
        WindowsAudioEndpoint? endpoint,
        IReadOnlyList<WindowsAudioEndpoint>? activeEndpoints,
        string? preferredDeviceName = null) =>
        ResolveBestConnectedDevice(endpoint, preferredDeviceName);

    IReadOnlyList<BluetoothDeviceItem> EnumerateAllPairedDevices();

    IReadOnlyList<BluetoothDeviceItem> EnumerateAllPairedDevices(
        IReadOnlyList<WindowsAudioEndpoint>? activeEndpoints) =>
        EnumerateAllPairedDevices();

    void WatchMatchedDevices(IReadOnlyList<WindowsBluetoothDevice> devices);
}

internal sealed record WindowsBluetoothDevice(
    string InstanceId,
    string DeviceName,
    Guid? ContainerId,
    IReadOnlySet<string> AddressTokens,
    int? BatteryPercent,
    string? GattInterfacePath,
    bool IsPresent = false);

internal sealed record WindowsBluetoothResolution(
    bool IsBluetoothAudioConnected,
    string DeviceName,
    IReadOnlyList<WindowsBluetoothDevice> MatchedDevices,
    bool IsAudioEndpointActive = false)
{
    public int? CachedBatteryPercent => MatchedDevices
        .Select(device => device.BatteryPercent)
        .FirstOrDefault(level => level is >= 0 and <= 100);

    public WindowsGattTarget? GattTarget => MatchedDevices
        .Where(device => !string.IsNullOrWhiteSpace(device.GattInterfacePath))
        .Select(device => new WindowsGattTarget(device.InstanceId, device.GattInterfacePath!))
        .FirstOrDefault();
}

internal sealed class WindowsBluetoothDeviceCatalog : IWindowsBluetoothDeviceCatalog
{
    internal static readonly Guid ContainerIdPropertyFormatId = new(
        "8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C");
    internal const uint ContainerIdPropertyId = 2;

    private static readonly Guid BluetoothClassGuid = new("E0CBF06C-CD8B-4647-BB8A-263B43F0F974");
    private static readonly Guid BluetoothDeviceInterfaceGuid = new("00F40965-E89D-4487-9890-87C3ABB211F4");
    private static readonly Guid BluetoothLeDeviceInterfaceGuid = new("781AEE18-7733-4CE4-ADD0-91F41C67B592");
    private static readonly DEVPROPKEY BatteryLevelKey = new(
        new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
    private static readonly DEVPROPKEY FriendlyNameKey = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly DEVPROPKEY DeviceNameKey = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);
    private static readonly DEVPROPKEY IsConnectedKey = new(
        new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), 15);
    private static readonly DEVPROPKEY ContainerIdKey = new(
        ContainerIdPropertyFormatId, ContainerIdPropertyId);

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint CrSuccess = 0;
    private const uint CmLocateDevNodePhantom = 0x00000001;
    private const uint CmNotifyFilterTypeDeviceInterface = 0;
    private const uint CmNotifyFilterTypeDeviceInstance = 2;
    private const int MaxDeviceIdLength = 200;
    private const int MaxAncestryDepth = 12;

    private readonly object _sync = new();
    private readonly CmNotificationCallback _notificationCallback;
    private readonly List<IntPtr> _notificationHandles = [];
    private readonly List<IntPtr> _globalNotificationHandles = [];
    private readonly HashSet<string> _watchedInstanceIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _globalMonitoringStarted;
    private bool _disposed;

    public WindowsBluetoothDeviceCatalog()
    {
        _notificationCallback = OnDeviceNotification;
    }

    public event EventHandler? DevicesChanged;

    public void StartGlobalMonitoring()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_globalMonitoringStarted)
            {
                return;
            }

            RegisterInterfaceNotification(BluetoothDeviceInterfaceGuid);
            RegisterInterfaceNotification(BluetoothLeDeviceInterfaceGuid);
            _globalMonitoringStarted = true;
        }
    }

    public WindowsBluetoothResolution Resolve(WindowsAudioEndpoint endpoint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var devices = EnumerateBluetoothDevices();
        return ResolveCore(endpoint, devices);
    }

    public WindowsBluetoothResolution ResolveBestConnectedDevice(
        WindowsAudioEndpoint? endpoint,
        string? preferredDeviceName = null) =>
        ResolveBestConnectedDevice(endpoint, activeEndpoints: null, preferredDeviceName);

    public WindowsBluetoothResolution ResolveBestConnectedDevice(
        WindowsAudioEndpoint? endpoint,
        IReadOnlyList<WindowsAudioEndpoint>? activeEndpoints,
        string? preferredDeviceName = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var devices = EnumerateBluetoothDevices(presentOnly: true);
        var effectiveActiveEndpoints = activeEndpoints ?? (endpoint is not null ? [endpoint] : []);
        return ResolveBestConnectedDeviceCore(
            endpoint,
            effectiveActiveEndpoints,
            devices,
            preferredDeviceName,
            BuildEndpointContextTuple);
    }

    internal static WindowsBluetoothResolution ResolveBestConnectedDeviceCore(
        WindowsAudioEndpoint? defaultEndpoint,
        IReadOnlyList<WindowsAudioEndpoint> activeEndpoints,
        IReadOnlyList<WindowsBluetoothDevice> devices,
        string? preferredDeviceName,
        Func<WindowsAudioEndpoint, (BluetoothDeviceMatchContext Context, bool LooksBluetooth)>? contextBuilder = null)
    {
        var effectiveBuilder = contextBuilder ?? BuildEndpointContextTuple;
        var connectedDevices = devices.Where(d => d.IsPresent).ToList();

        // 기본 출력 + 기타 활성 오디오 엔드포인트 중 실제 블루투스로 판별되는 항목 수집
        var activeBluetoothResolutions = CollectActiveBluetoothAudioResolutions(
            defaultEndpoint,
            activeEndpoints,
            devices,
            effectiveBuilder);

        // 1. 수동 지정 기기가 있는 경우 (고정 모드)
        if (!string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            var cleanedPreferred = BluetoothAudioStatusRules.CleanDeviceName(preferredDeviceName);
            var normalizedPreferred = BluetoothAudioStatusRules.NormalizeDeviceName(preferredDeviceName);

            // 1-1. 활성 블루투스 오디오 엔드포인트 중 수동 지정 기기와 일치하는 항목 우선 (기본 출력 아니어도 감지)
            var matchedAudio = activeBluetoothResolutions.FirstOrDefault(r =>
                MatchesPreferredName(r.DeviceName, cleanedPreferred, normalizedPreferred));
            if (matchedAudio is not null)
            {
                return matchedAudio with { DeviceName = cleanedPreferred, IsAudioEndpointActive = true };
            }

            // 1-2. 실제 연결(IsPresent == true)된 블루투스 주변 기기 중 일치하는 기기 탐색
            var matchedPeripheral = connectedDevices
                .Where(IsUserPeripheralDevice)
                .FirstOrDefault(d => MatchesPreferredName(d.DeviceName, cleanedPreferred, normalizedPreferred));

            if (matchedPeripheral is not null)
            {
                var matchedDevices = ExpandMatchedDevices(matchedPeripheral, devices);
                return new WindowsBluetoothResolution(true, cleanedPreferred, matchedDevices, IsAudioEndpointActive: false);
            }

            // 1-3. 연결되지 않은 경우에도 상단바에 기기명을 항상 유지
            return new WindowsBluetoothResolution(false, cleanedPreferred, [], IsAudioEndpointActive: false);
        }

        // 2. 자동 감지 모드
        // 2-1. 기본 오디오 또는 기타 활성 블루투스 오디오 엔드포인트가 있으면 최우선 반환
        if (activeBluetoothResolutions.Count > 0)
        {
            return activeBluetoothResolutions[0];
        }

        // 2-2. 활성 블루투스 오디오가 없는 경우: 실제 연결(IsPresent == true)된 사용자 블루투스 기기 탐색
        var candidates = connectedDevices.Where(IsUserPeripheralDevice).ToList();
        if (candidates.Count == 0)
        {
            return new WindowsBluetoothResolution(false, string.Empty, [], IsAudioEndpointActive: false);
        }

        // 우선순위:
        // 1순위: 오디오 기기 (BluetoothDeviceCategory.Audio)
        // 2순위: 입력 기기 (BluetoothDeviceCategory.Input)
        // 3순위: 기타 기기 (BluetoothDeviceCategory.Other)
        // 카테고리 내에서 배터리가 유효한 기기(0~100%) 우선
        var best = candidates
            .OrderByDescending(d => BluetoothAudioStatusRules.GetCategoryPriority(BluetoothAudioStatusRules.DetermineDeviceCategory(d.DeviceName)))
            .ThenByDescending(d => d.BatteryPercent is >= 0 and <= 100)
            .First();

        var matchedList = ExpandMatchedDevices(best, devices);
        var displayName = BluetoothAudioStatusRules.CleanDeviceName(best.DeviceName);
        return new WindowsBluetoothResolution(true, displayName, matchedList, IsAudioEndpointActive: false);
    }

    public IReadOnlyList<BluetoothDeviceItem> EnumerateAllPairedDevices() =>
        EnumerateAllPairedDevices(activeEndpoints: null);

    public IReadOnlyList<BluetoothDeviceItem> EnumerateAllPairedDevices(
        IReadOnlyList<WindowsAudioEndpoint>? activeEndpoints)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var allDevices = EnumerateBluetoothDevices(presentOnly: false);
        var effectiveActiveEndpoints = activeEndpoints ?? WindowsCoreAudioEndpointMonitor.QueryActiveRenderEndpoints();
        return BuildPairedDeviceItems(allDevices, effectiveActiveEndpoints, BuildEndpointContextTuple);
    }

    internal static IReadOnlyList<BluetoothDeviceItem> BuildPairedDeviceItems(
        IReadOnlyList<WindowsBluetoothDevice> allDevices,
        IReadOnlyList<WindowsAudioEndpoint> activeEndpoints,
        Func<WindowsAudioEndpoint, (BluetoothDeviceMatchContext Context, bool LooksBluetooth)>? contextBuilder = null)
    {
        var effectiveBuilder = contextBuilder ?? BuildEndpointContextTuple;
        var activeAudioResolutions = CollectActiveBluetoothAudioResolutions(
            defaultEndpoint: null,
            activeEndpoints,
            allDevices,
            effectiveBuilder);

        var activeAudioNames = activeAudioResolutions
            .Select(r => BluetoothAudioStatusRules.NormalizeDeviceName(r.DeviceName))
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var activeAudioContainerIds = activeAudioResolutions
            .SelectMany(r => r.MatchedDevices)
            .Where(d => d.ContainerId is { } cid && cid != Guid.Empty)
            .Select(d => d.ContainerId!.Value)
            .ToHashSet();

        var peripheralDevices = allDevices.Where(IsUserPeripheralDevice).ToList();

        var grouped = peripheralDevices
            .GroupBy(d =>
            {
                var clean = BluetoothAudioStatusRules.CleanDeviceName(d.DeviceName);
                return string.IsNullOrWhiteSpace(clean) ? d.InstanceId : clean;
            }, StringComparer.OrdinalIgnoreCase);

        var result = new List<BluetoothDeviceItem>();
        foreach (var group in grouped)
        {
            var deviceName = group.Key;
            var normalizedName = BluetoothAudioStatusRules.NormalizeDeviceName(deviceName);
            var isAudioActive = (normalizedName.Length > 0 && activeAudioNames.Contains(normalizedName))
                || group.Any(d => d.ContainerId is { } cid && activeAudioContainerIds.Contains(cid));

            // 오디오 기기는 실제 활성 오디오 엔드포인트 또는 주 장치 노드 자체의 IsPresent로 판정한다.
            // (동일 Container 내 잔존 BLE GATT 자식 노드 때문에 미연결 오디오 기기가 연결됨으로 오표시되는 현상 방지)
            var isDevicePresent = group.Any(d => d.IsPresent);
            var isConnected = isAudioActive || isDevicePresent;

            var battery = group
                .Where(d => isConnected && d.IsPresent)
                .Select(d => d.BatteryPercent)
                .FirstOrDefault(b => b is >= 0 and <= 100)
                ?? (isConnected
                    ? group.Select(d => d.BatteryPercent).FirstOrDefault(b => b is >= 0 and <= 100)
                    : null);

            var category = BluetoothAudioStatusRules.DetermineDeviceCategory(deviceName);

            result.Add(new BluetoothDeviceItem(
                deviceName,
                category,
                isConnected,
                battery));
        }

        return result
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => BluetoothAudioStatusRules.GetCategoryPriority(d.Category))
            .ThenBy(d => d.DeviceName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    internal static IReadOnlyList<WindowsBluetoothDevice> EnumerateBluetoothDevicesSnapshot(bool presentOnly = true) =>
        EnumerateBluetoothDevices(presentOnly);

    internal static IReadOnlySet<Guid> GetContainerIdsForBluetoothAddress(ulong bluetoothAddress)
    {
        var addressHex = $"{bluetoothAddress:X12}";
        try
        {
            var devices = EnumerateBluetoothDevices(presentOnly: false);
            return devices
                .Where(d => d.ContainerId is { } cid
                    && cid != Guid.Empty
                    && d.AddressTokens.Contains(addressHex, StringComparer.OrdinalIgnoreCase))
                .Select(d => d.ContainerId!.Value)
                .ToHashSet();
        }
        catch
        {
            return new HashSet<Guid>();
        }
    }

    internal static BluetoothDeviceMatchContext BuildEndpointContextPublic(
        WindowsAudioEndpoint endpoint,
        out bool looksBluetooth) =>
        BuildEndpointContext(endpoint, out looksBluetooth);

    private static (BluetoothDeviceMatchContext Context, bool LooksBluetooth) BuildEndpointContextTuple(
        WindowsAudioEndpoint endpoint)
    {
        var context = BuildEndpointContext(endpoint, out var looksBluetooth);
        return (context, looksBluetooth);
    }

    private static List<WindowsBluetoothResolution> CollectActiveBluetoothAudioResolutions(
        WindowsAudioEndpoint? defaultEndpoint,
        IReadOnlyList<WindowsAudioEndpoint> activeEndpoints,
        IReadOnlyList<WindowsBluetoothDevice> devices,
        Func<WindowsAudioEndpoint, (BluetoothDeviceMatchContext Context, bool LooksBluetooth)> contextBuilder)
    {
        var orderedEndpoints = new List<WindowsAudioEndpoint>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (defaultEndpoint is { IsActive: true } && seenIds.Add(defaultEndpoint.MmDeviceId))
        {
            orderedEndpoints.Add(defaultEndpoint);
        }

        foreach (var ep in activeEndpoints)
        {
            if (ep.IsActive && seenIds.Add(ep.MmDeviceId))
            {
                orderedEndpoints.Add(ep);
            }
        }

        var resolutions = new List<WindowsBluetoothResolution>();
        foreach (var ep in orderedEndpoints)
        {
            var resolution = ResolveCore(ep, devices, contextBuilder);
            if (resolution.IsBluetoothAudioConnected)
            {
                resolutions.Add(resolution with { IsAudioEndpointActive = true });
            }
        }

        return resolutions;
    }

    private static bool MatchesPreferredName(string candidateName, string cleanedPreferred, string normalizedPreferred) =>
        string.Equals(BluetoothAudioStatusRules.CleanDeviceName(candidateName), cleanedPreferred, StringComparison.OrdinalIgnoreCase)
        || string.Equals(BluetoothAudioStatusRules.NormalizeDeviceName(candidateName), normalizedPreferred, StringComparison.OrdinalIgnoreCase);

    private static List<WindowsBluetoothDevice> ExpandMatchedDevices(
        WindowsBluetoothDevice anchor,
        IReadOnlyList<WindowsBluetoothDevice> allDevices) =>
        allDevices
            .Where(d => (anchor.ContainerId is { } cid && cid != Guid.Empty && d.ContainerId == cid)
                || string.Equals(d.InstanceId, anchor.InstanceId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    private static WindowsBluetoothResolution ResolveCore(
        WindowsAudioEndpoint endpoint,
        IReadOnlyList<WindowsBluetoothDevice> devices,
        Func<WindowsAudioEndpoint, (BluetoothDeviceMatchContext Context, bool LooksBluetooth)>? contextBuilder = null)
    {
        var (context, endpointLooksBluetooth) = (contextBuilder ?? BuildEndpointContextTuple)(endpoint);
        var matchCandidates = devices
            .Select(device => new BluetoothDeviceMatchCandidate(
                device.InstanceId,
                device.DeviceName,
                device.ContainerId,
                device.AddressTokens))
            .ToList();
        var matchedCandidates = BluetoothAudioStatusRules.SelectBestDeviceGroup(context, matchCandidates);
        var matchedIds = matchedCandidates
            .Select(candidate => candidate.InstanceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var validContainerIds = matchedCandidates
            .Where(candidate => candidate.ContainerId.HasValue)
            .Select(candidate => candidate.ContainerId!.Value)
            .ToHashSet();

        var matchedDevices = devices
            .Where(device => matchedIds.Contains(device.InstanceId)
                || (device.ContainerId.HasValue && validContainerIds.Contains(device.ContainerId.Value)))
            .ToList();

        var connected = endpointLooksBluetooth || matchedDevices.Count > 0;
        var displayName = BluetoothAudioStatusRules.CleanDeviceName(endpoint.DeviceName);
        if (displayName.Length == 0 && matchedDevices.Count > 0)
        {
            displayName = BluetoothAudioStatusRules.CleanDeviceName(matchedDevices[0].DeviceName);
        }

        return new WindowsBluetoothResolution(connected, displayName, matchedDevices, IsAudioEndpointActive: connected && endpoint.IsActive);
    }

    public void WatchMatchedDevices(IReadOnlyList<WindowsBluetoothDevice> devices)
    {
        var nextInstanceIds = devices
            .Select(device => device.InstanceId)
            .Where(instanceId => !string.IsNullOrWhiteSpace(instanceId) && instanceId.Length < MaxDeviceIdLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 감시 대상이 동일하면 불필요한 커널 CM_Register_Notification 해지·재등록을 생략한다.
            if (_watchedInstanceIds.SetEquals(nextInstanceIds))
            {
                return;
            }

            ClearNotifications();

            foreach (var instanceId in nextInstanceIds)
            {
                var filter = new CM_NOTIFY_FILTER
                {
                    Size = (uint)Marshal.SizeOf<CM_NOTIFY_FILTER>(),
                    Flags = 0,
                    FilterType = CmNotifyFilterTypeDeviceInstance,
                    Reserved = 0,
                    DeviceInstance = new CM_NOTIFY_FILTER_DEVICEINSTANCE
                    {
                        InstanceId = instanceId
                    }
                };

                if (CM_Register_Notification(
                        ref filter,
                        IntPtr.Zero,
                        _notificationCallback,
                        out var notificationHandle) == CrSuccess
                    && notificationHandle != IntPtr.Zero)
                {
                    _notificationHandles.Add(notificationHandle);
                    _watchedInstanceIds.Add(instanceId);
                }
            }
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
            ClearNotifications();
            ClearHandleList(_globalNotificationHandles);
            _globalMonitoringStarted = false;
        }
    }

    private void RegisterInterfaceNotification(Guid interfaceClassGuid)
    {
        var filter = new CM_NOTIFY_FILTER_INTERFACE
        {
            Size = (uint)Marshal.SizeOf<CM_NOTIFY_FILTER_INTERFACE>(),
            Flags = 0,
            FilterType = CmNotifyFilterTypeDeviceInterface,
            Reserved = 0,
            ClassGuid = interfaceClassGuid
        };

        if (CM_Register_Notification_Interface(
                ref filter,
                IntPtr.Zero,
                _notificationCallback,
                out var handle) == CrSuccess
            && handle != IntPtr.Zero)
        {
            _globalNotificationHandles.Add(handle);
        }
    }

    private uint OnDeviceNotification(
        IntPtr notificationHandle,
        IntPtr context,
        uint action,
        IntPtr eventData,
        uint eventDataSize)
    {
        DevicesChanged?.Invoke(this, EventArgs.Empty);
        return CrSuccess;
    }

    private void ClearNotifications()
    {
        ClearHandleList(_notificationHandles);
        _watchedInstanceIds.Clear();
    }

    private static void ClearHandleList(List<IntPtr> handles)
    {
        foreach (var notificationHandle in handles)
        {
            try
            {
                CM_Unregister_Notification(notificationHandle);
            }
            catch
            {
                // Best-effort native cleanup.
            }
        }

        handles.Clear();
    }

    private static BluetoothDeviceMatchContext BuildEndpointContext(
        WindowsAudioEndpoint endpoint,
        out bool looksBluetooth)
    {
        looksBluetooth = false;
        var containerIds = new List<Guid>();
        var addressTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var instanceId = endpoint.PnpInstanceId;
        if (!TryLocateDevNode(instanceId, out var devInst)
            && !instanceId.StartsWith(@"SWD\MMDEVAPI\", StringComparison.OrdinalIgnoreCase))
        {
            TryLocateDevNode(@"SWD\MMDEVAPI\" + endpoint.MmDeviceId, out devInst);
        }

        if (devInst != 0)
        {
            var current = devInst;
            for (var depth = 0; depth < MaxAncestryDepth; depth++)
            {
                if (TryGetDeviceId(current, out var currentId))
                {
                    looksBluetooth |= BluetoothAudioStatusRules.LooksLikeBluetoothPeripheralId(currentId);
                    addressTokens.UnionWith(BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(currentId));
                }

                if (TryGetDevNodeGuidProperty(current, ContainerIdKey, out var containerId)
                    && containerId != Guid.Empty
                    && !containerIds.Contains(containerId))
                {
                    containerIds.Add(containerId);
                }

                if (CM_Get_Parent(out var parent, current, 0) != CrSuccess
                    || parent == 0
                    || parent == current)
                {
                    break;
                }

                current = parent;
            }
        }

        looksBluetooth |= BluetoothAudioStatusRules.LooksLikeBluetoothPeripheralId(endpoint.PnpInstanceId);
        addressTokens.UnionWith(BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(endpoint.PnpInstanceId));

        return new BluetoothDeviceMatchContext(endpoint.DeviceName, containerIds, addressTokens);
    }

    private static IReadOnlyList<WindowsBluetoothDevice> EnumerateBluetoothDevices(bool presentOnly = true)
    {
        var devices = new Dictionary<string, WindowsBluetoothDevice>(StringComparer.OrdinalIgnoreCase);
        EnumerateBluetoothClassDevices(devices, presentOnly);
        EnumerateBluetoothLeInterfaces(devices, presentOnly);

        // 동일 ContainerId 간 배터리 레벨 전파 (실제 연결된 자식 노드/GATT -> 연결된 부모 메인 기기 노드)
        var containerBatteryMap = devices.Values
            .Where(d => d.IsPresent && d.ContainerId is not null && d.BatteryPercent is >= 0 and <= 100)
            .GroupBy(d => d.ContainerId!.Value)
            .ToDictionary(g => g.Key, g => g.First().BatteryPercent);

        foreach (var (instanceId, device) in devices.ToList())
        {
            if (device.IsPresent
                && device.BatteryPercent is null
                && device.ContainerId is { } containerId
                && containerBatteryMap.TryGetValue(containerId, out var containerBattery))
            {
                devices[instanceId] = device with { BatteryPercent = containerBattery };
            }
        }

        return devices.Values.ToList();
    }

    private static bool IsUserPeripheralDevice(WindowsBluetoothDevice device)
    {
        if (device.BatteryPercent is >= 0 and <= 100)
        {
            return true;
        }

        var instance = device.InstanceId;
        if (instance.StartsWith(@"BTH\MS_", StringComparison.OrdinalIgnoreCase)
            || instance.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
            || instance.StartsWith(@"BTHLEDEVICE\{000018", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = device.DeviceName;
        if (string.IsNullOrWhiteSpace(name) || name == device.InstanceId)
        {
            return false;
        }

        string[] excludedNames =
        [
            "Generic Attribute Profile",
            "Generic Access Profile",
            "Device Information Service",
            "Bluetooth LE Generic Attribute Service",
            "Personal Area Network",
            "Headset Audio Gateway Service",
            "Object Push Service",
            "Phonebook Access",
            "Microsoft Bluetooth",
            "Wireless Bluetooth",
            "Avrcp Transport",
            "Avrcp 전송"
        ];

        foreach (var excluded in excludedNames)
        {
            if (name.Contains(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void EnumerateBluetoothClassDevices(
        IDictionary<string, WindowsBluetoothDevice> devices,
        bool presentOnly = true)
    {
        var classGuid = BluetoothClassGuid;
        var flags = presentOnly ? DigcfPresent : 0;
        var deviceInfoSet = SetupDiGetClassDevs(ref classGuid, null, IntPtr.Zero, flags);
        if (IsInvalidHandle(deviceInfoSet))
        {
            return;
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var deviceInfo = CreateDeviceInfoData();
                if (!SetupDiEnumDeviceInfo(deviceInfoSet, index, ref deviceInfo))
                {
                    break;
                }

                AddOrMergeDevice(devices, ReadDevice(deviceInfoSet, ref deviceInfo, null, presentOnly));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    private static void EnumerateBluetoothLeInterfaces(
        IDictionary<string, WindowsBluetoothDevice> devices,
        bool presentOnly = true)
    {
        var interfaceGuid = BluetoothLeDeviceInterfaceGuid;
        var flags = presentOnly
            ? (DigcfPresent | DigcfDeviceInterface)
            : DigcfDeviceInterface;
        var deviceInfoSet = SetupDiGetClassDevs(
            ref interfaceGuid,
            null,
            IntPtr.Zero,
            flags);
        if (IsInvalidHandle(deviceInfoSet))
        {
            return;
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var interfaceData = new SP_DEVICE_INTERFACE_DATA
                {
                    Size = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };
                if (!SetupDiEnumDeviceInterfaces(
                        deviceInfoSet,
                        IntPtr.Zero,
                        ref interfaceGuid,
                        index,
                        ref interfaceData))
                {
                    break;
                }

                SetupDiGetDeviceInterfaceDetail(
                    deviceInfoSet,
                    ref interfaceData,
                    IntPtr.Zero,
                    0,
                    out var requiredSize,
                    IntPtr.Zero);
                if (requiredSize == 0)
                {
                    continue;
                }

                var detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuffer, IntPtr.Size == 8 ? 8 : 6);
                    var deviceInfo = CreateDeviceInfoData();
                    if (!SetupDiGetDeviceInterfaceDetail(
                            deviceInfoSet,
                            ref interfaceData,
                            detailBuffer,
                            requiredSize,
                            out _,
                            ref deviceInfo))
                    {
                        continue;
                    }

                    var path = Marshal.PtrToStringUni(IntPtr.Add(detailBuffer, 4));
                    AddOrMergeDevice(devices, ReadDevice(deviceInfoSet, ref deviceInfo, path, presentOnly));
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    private static WindowsBluetoothDevice? ReadDevice(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfo,
        string? gattInterfacePath,
        bool presentOnly)
    {
        if (!TryGetDeviceId(deviceInfo.DeviceInstance, out var instanceId)
            || string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        TryGetDeviceStringProperty(deviceInfoSet, ref deviceInfo, FriendlyNameKey, out var deviceName);
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            TryGetDeviceStringProperty(deviceInfoSet, ref deviceInfo, DeviceNameKey, out deviceName);
        }

        deviceName = string.IsNullOrWhiteSpace(deviceName) ? instanceId : deviceName;
        Guid? containerId = TryGetDeviceGuidProperty(
            deviceInfoSet,
            ref deviceInfo,
            ContainerIdKey,
            out var value)
            ? value
            : null;
        int? battery = TryGetDeviceByteProperty(
            deviceInfoSet,
            ref deviceInfo,
            BatteryLevelKey,
            out var level)
            ? level
            : null;

        // 페어링된 기기는 꺼져 있어도 장치 목록에 남아 있으므로, "존재"가 아니라 실제 연결 상태 속성으로 판단한다.
        var isPresent = TryGetDeviceBoolProperty(deviceInfoSet, ref deviceInfo, IsConnectedKey, out var connected)
            && connected;

        return new WindowsBluetoothDevice(
            instanceId,
            deviceName,
            containerId,
            BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(instanceId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            battery,
            gattInterfacePath,
            isPresent);
    }

    private static void AddOrMergeDevice(
        IDictionary<string, WindowsBluetoothDevice> devices,
        WindowsBluetoothDevice? device)
    {
        if (device is null)
        {
            return;
        }

        if (!devices.TryGetValue(device.InstanceId, out var existing))
        {
            devices[device.InstanceId] = device;
            return;
        }

        devices[device.InstanceId] = existing with
        {
            DeviceName = existing.DeviceName == existing.InstanceId ? device.DeviceName : existing.DeviceName,
            ContainerId = existing.ContainerId ?? device.ContainerId,
            BatteryPercent = existing.BatteryPercent ?? device.BatteryPercent,
            GattInterfacePath = existing.GattInterfacePath ?? device.GattInterfacePath,
            AddressTokens = existing.AddressTokens.Concat(device.AddressTokens)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            IsPresent = existing.IsPresent || device.IsPresent
        };
    }

    private static bool TryLocateDevNode(string instanceId, out uint devInst)
    {
        devInst = 0;
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return false;
        }

        if (CM_Locate_DevNodeW(out devInst, instanceId, 0) == CrSuccess && devInst != 0)
        {
            return true;
        }

        return CM_Locate_DevNodeW(out devInst, instanceId, CmLocateDevNodePhantom) == CrSuccess
            && devInst != 0;
    }

    private static bool TryGetDeviceId(uint devInst, out string instanceId)
    {
        instanceId = string.Empty;
        var buffer = new StringBuilder(512);
        if (CM_Get_Device_IDW(devInst, buffer, (uint)buffer.Capacity, 0) != CrSuccess)
        {
            return false;
        }

        instanceId = buffer.ToString();
        return instanceId.Length > 0;
    }

    private static bool TryGetDevNodeGuidProperty(uint devInst, DEVPROPKEY key, out Guid value)
    {
        value = Guid.Empty;
        var propertyKey = key;
        uint size = 16;
        var buffer = new byte[16];
        if (CM_Get_DevNode_PropertyW(
                devInst,
                ref propertyKey,
                out var propertyType,
                buffer,
                ref size,
                0) != CrSuccess
            || propertyType != 0x0D)
        {
            return false;
        }

        value = new Guid(buffer);
        return value != Guid.Empty;
    }

    private static bool TryGetDeviceStringProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfo,
        DEVPROPKEY key,
        out string value)
    {
        value = string.Empty;
        var propertyKey = key;
        SetupDiGetDeviceProperty(
            deviceInfoSet,
            ref deviceInfo,
            ref propertyKey,
            out var propertyType,
            null,
            0,
            out var requiredSize,
            0);
        if (requiredSize == 0 || propertyType != 0x12)
        {
            return false;
        }

        var buffer = new byte[requiredSize];
        if (!SetupDiGetDeviceProperty(
                deviceInfoSet,
                ref deviceInfo,
                ref propertyKey,
                out propertyType,
                buffer,
                requiredSize,
                out _,
                0)
            || propertyType != 0x12)
        {
            return false;
        }

        value = Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
        return value.Length > 0;
    }

    private static bool TryGetDeviceGuidProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfo,
        DEVPROPKEY key,
        out Guid value)
    {
        value = Guid.Empty;
        var propertyKey = key;
        var buffer = new byte[16];
        if (!SetupDiGetDeviceProperty(
                deviceInfoSet,
                ref deviceInfo,
                ref propertyKey,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out _,
                0)
            || propertyType != 0x0D)
        {
            return false;
        }

        value = new Guid(buffer);
        return value != Guid.Empty;
    }

    private static bool TryGetDeviceBoolProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfo,
        DEVPROPKEY key,
        out bool value)
    {
        value = false;
        var propertyKey = key;
        var buffer = new byte[4];
        if (!SetupDiGetDeviceProperty(
                deviceInfoSet,
                ref deviceInfo,
                ref propertyKey,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out _,
                0)
            || propertyType != 0x11)
        {
            return false;
        }

        value = buffer[0] != 0;
        return true;
    }

    private static bool TryGetDeviceByteProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfo,
        DEVPROPKEY key,
        out byte value)
    {
        value = 0;
        var propertyKey = key;
        var buffer = new byte[16];
        if (!SetupDiGetDeviceProperty(
                deviceInfoSet,
                ref deviceInfo,
                ref propertyKey,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out var requiredSize,
                0))
        {
            if (requiredSize == 0 || requiredSize > 64)
            {
                return false;
            }

            buffer = new byte[requiredSize];
            if (!SetupDiGetDeviceProperty(
                    deviceInfoSet,
                    ref deviceInfo,
                    ref propertyKey,
                    out propertyType,
                    buffer,
                    requiredSize,
                    out _,
                    0))
            {
                return false;
            }
        }

        uint number = propertyType switch
        {
            0x03 when buffer.Length >= 1 => buffer[0],
            0x05 when buffer.Length >= 2 => BitConverter.ToUInt16(buffer, 0),
            0x06 or 0x07 when buffer.Length >= 4 => BitConverter.ToUInt32(buffer, 0),
            _ => uint.MaxValue
        };
        if (number > 100)
        {
            return false;
        }

        value = (byte)number;
        return true;
    }

    private static SP_DEVINFO_DATA CreateDeviceInfoData()
    {
        return new SP_DEVINFO_DATA
        {
            Size = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
        };
    }

    private static bool IsInvalidHandle(IntPtr handle)
    {
        return handle == IntPtr.Zero || handle == new IntPtr(-1);
    }

    private delegate uint CmNotificationCallback(
        IntPtr notificationHandle,
        IntPtr context,
        uint action,
        IntPtr eventData,
        uint eventDataSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY(Guid formatId, uint propertyId)
    {
        public Guid FormatId = formatId;
        public uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DeviceInstance;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint Size;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CM_NOTIFY_FILTER
    {
        public uint Size;
        public uint Flags;
        public uint FilterType;
        public uint Reserved;
        public CM_NOTIFY_FILTER_DEVICEINSTANCE DeviceInstance;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CM_NOTIFY_FILTER_DEVICEINSTANCE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxDeviceIdLength)]
        public string InstanceId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 416)]
    private struct CM_NOTIFY_FILTER_INTERFACE
    {
        [FieldOffset(0)]
        public uint Size;
        [FieldOffset(4)]
        public uint Flags;
        [FieldOffset(8)]
        public uint FilterType;
        [FieldOffset(12)]
        public uint Reserved;
        [FieldOffset(16)]
        public Guid ClassGuid;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid,
        string? enumerator,
        IntPtr parentWindow,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SP_DEVINFO_DATA deviceInfo);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfo,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfo,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint deviceInstance, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(
        out uint status,
        out uint problemNumber,
        uint deviceInstance,
        uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Parent(out uint parentDeviceInstance, uint deviceInstance, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(
        uint deviceInstance,
        StringBuilder buffer,
        uint bufferLength,
        uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint deviceInstance,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Register_Notification(
        ref CM_NOTIFY_FILTER filter,
        IntPtr context,
        CmNotificationCallback callback,
        out IntPtr notificationHandle);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Register_Notification", CharSet = CharSet.Unicode)]
    private static extern uint CM_Register_Notification_Interface(
        ref CM_NOTIFY_FILTER_INTERFACE filter,
        IntPtr context,
        CmNotificationCallback callback,
        out IntPtr notificationHandle);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Unregister_Notification(IntPtr notificationHandle);
}
