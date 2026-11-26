// 역할: 페어링된 블루투스 장치 목록에서 실제 연결(IsPresent) 필터링, 활성 오디오 엔드포인트 우선 매칭 및 미연결 오판 방지를 검증하는 단위 테스트 모음입니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Infrastructure.Platform;

namespace DeckDeckDeck.App.Tests;

public sealed class WindowsBluetoothDeviceCatalogTests
{
    [Fact]
    public void ContainerIdPropertyKey_MatchesWindowsStandardKey()
    {
        Assert.Equal(
            new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"),
            WindowsBluetoothDeviceCatalog.ContainerIdPropertyFormatId);
        Assert.Equal(2U, WindowsBluetoothDeviceCatalog.ContainerIdPropertyId);
    }

    [Fact]
    public void ResolveBestConnectedDeviceCore_PoweredOffPairedDevice_IsNotReportedAsConnected()
    {
        var containerId = Guid.NewGuid();
        var poweredOffBuds = new WindowsBluetoothDevice(
            InstanceId: @"BTHENUM\DEV_E4928282D59B\7&1234",
            DeviceName: "Buds3 Pro",
            ContainerId: containerId,
            AddressTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "E4928282D59B" },
            BatteryPercent: 80,
            GattInterfacePath: null,
            IsPresent: false);

        var speakerEndpoint = new WindowsAudioEndpoint(
            "Speakers (Realtek Audio)",
            "mm-realtek",
            @"HDAUDIO\FUNC_01",
            IsActive: true);

        var autoResolution = WindowsBluetoothDeviceCatalog.ResolveBestConnectedDeviceCore(
            defaultEndpoint: speakerEndpoint,
            activeEndpoints: [speakerEndpoint],
            devices: [poweredOffBuds],
            preferredDeviceName: null,
            contextBuilder: StubContextBuilder);

        Assert.False(autoResolution.IsBluetoothAudioConnected);

        var pinnedResolution = WindowsBluetoothDeviceCatalog.ResolveBestConnectedDeviceCore(
            defaultEndpoint: speakerEndpoint,
            activeEndpoints: [speakerEndpoint],
            devices: [poweredOffBuds],
            preferredDeviceName: "Buds3 Pro",
            contextBuilder: StubContextBuilder);

        Assert.False(pinnedResolution.IsBluetoothAudioConnected);
        Assert.Equal("Buds3 Pro", pinnedResolution.DeviceName);
    }

    [Fact]
    public void ResolveBestConnectedDeviceCore_ActiveNonDefaultBluetoothAudioEndpoint_IsDetected()
    {
        var containerId = Guid.NewGuid();
        var budsDevice = new WindowsBluetoothDevice(
            InstanceId: @"BTHENUM\DEV_E4928282D59B\7&1234",
            DeviceName: "Buds3 Pro",
            ContainerId: containerId,
            AddressTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "E4928282D59B" },
            BatteryPercent: 92,
            GattInterfacePath: null,
            IsPresent: true);

        var monitorSpeaker = new WindowsAudioEndpoint(
            "Speakers (Monitor Audio)",
            "mm-monitor",
            @"HDAUDIO\FUNC_01",
            IsActive: true);

        var activeBudsEndpoint = new WindowsAudioEndpoint(
            "Headphones (Buds3 Pro Stereo)",
            "mm-buds",
            @"BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_LOCALMFG&E4928282D59B",
            IsActive: true);

        var resolution = WindowsBluetoothDeviceCatalog.ResolveBestConnectedDeviceCore(
            defaultEndpoint: monitorSpeaker,
            activeEndpoints: [monitorSpeaker, activeBudsEndpoint],
            devices: [budsDevice],
            preferredDeviceName: null,
            contextBuilder: StubContextBuilder);

        Assert.True(resolution.IsBluetoothAudioConnected);
        Assert.True(resolution.IsAudioEndpointActive);
        Assert.Equal("Buds3 Pro", resolution.DeviceName);
        Assert.Equal(92, resolution.CachedBatteryPercent);
    }

    [Fact]
    public void BuildPairedDeviceItems_LingeringChildNodeDoesNotMarkDisconnectedHeadsetAsConnected()
    {
        var sharedContainer = Guid.NewGuid();
        var disconnectedHeadset = new WindowsBluetoothDevice(
            InstanceId: @"BTHENUM\DEV_AC800A20CBAF\1",
            DeviceName: "WH-1000XM5",
            ContainerId: sharedContainer,
            AddressTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AC800A20CBAF" },
            BatteryPercent: 70,
            GattInterfacePath: null,
            IsPresent: false);

        var lingeringServiceNode = new WindowsBluetoothDevice(
            InstanceId: @"BTHLEDEVICE\{0000180F-0000-1000-8000-00805F9B34FB}\1",
            DeviceName: "Generic Attribute Profile",
            ContainerId: sharedContainer,
            AddressTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AC800A20CBAF" },
            BatteryPercent: null,
            GattInterfacePath: null,
            IsPresent: true);

        var items = WindowsBluetoothDeviceCatalog.BuildPairedDeviceItems(
            allDevices: [disconnectedHeadset, lingeringServiceNode],
            activeEndpoints: [],
            contextBuilder: StubContextBuilder);

        var item = Assert.Single(items);
        Assert.Equal("WH-1000XM5", item.DeviceName);
        Assert.False(item.IsConnected);
        Assert.Null(item.BatteryPercent);
    }

    private static (BluetoothDeviceMatchContext Context, bool LooksBluetooth) StubContextBuilder(WindowsAudioEndpoint endpoint)
    {
        var looksBt = BluetoothAudioStatusRules.LooksLikeBluetoothPeripheralId(endpoint.PnpInstanceId);
        var tokens = BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(endpoint.PnpInstanceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (new BluetoothDeviceMatchContext(endpoint.DeviceName, [], tokens), looksBt);
    }
}
