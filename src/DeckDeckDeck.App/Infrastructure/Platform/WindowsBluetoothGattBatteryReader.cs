// 역할: 내장 WinRT BLE GATT API(BluetoothLEDevice·GattDeviceService)로 배터리 잔량(0x180F/0x2A19)을 읽고 CCCD 알림을 구독합니다.
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using DeckDeckDeck.App.Domain;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal interface IWindowsGattBatteryReader : IDisposable
{
    event EventHandler? BatteryChanged;

    Task<int?> ReadBatteryAsync(
        WindowsGattTarget target,
        CancellationToken cancellationToken);

    void StopMonitoring();
}

internal sealed record WindowsGattTarget(string InstanceId, string InterfacePath);

internal sealed class WindowsBluetoothGattBatteryReader : IWindowsGattBatteryReader
{
    private static readonly TimeSpan DirectReadTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CachedSubscriptionMaxAge = TimeSpan.FromSeconds(30);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private GattSubscription? _subscription;
    private bool _disposed;

    public event EventHandler? BatteryChanged;

    public async Task<int?> ReadBatteryAsync(
        WindowsGattTarget target,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 동일 인터페이스에 활성 구독과 최신 캐시가 있으면 불필요한 BLE 재연결·재등록을 생략한다.
        if (TryGetFreshCachedBattery(target.InterfacePath, out var cachedBattery))
        {
            return cachedBattery;
        }

        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (TryGetFreshCachedBattery(target.InterfacePath, out cachedBattery))
            {
                return cachedBattery;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DirectReadTimeout);

            var result = await ProbeAsync(target, timeoutCts.Token).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                result.Subscription?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (result.Subscription is not null)
            {
                result.Subscription.UpdateCachedBattery(result.BatteryPercent);
            }

            ReplaceSubscription(result.Subscription);
            return result.BatteryPercent;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (!_disposed)
            {
                _probeGate.Release();
            }
        }
    }

    public void StopMonitoring() => ReplaceSubscription(null);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _subscription?.Dispose();
            _subscription = null;
        }

        _probeGate.Dispose();
    }

    private bool TryGetFreshCachedBattery(string interfacePath, out int? batteryPercent)
    {
        lock (_sync)
        {
            if (_subscription is { } sub
                && string.Equals(sub.InterfacePath, interfacePath, StringComparison.OrdinalIgnoreCase)
                && sub.CachedBatteryPercent is { } cached
                && DateTime.UtcNow - sub.LastUpdatedUtc < CachedSubscriptionMaxAge)
            {
                batteryPercent = cached;
                return true;
            }
        }

        batteryPercent = null;
        return false;
    }

    private async Task<GattProbeResult> ProbeAsync(WindowsGattTarget target, CancellationToken token)
    {
        var device = await OpenBluetoothLeDeviceAsync(target, token).ConfigureAwait(false);
        if (device is null)
        {
            return GattProbeResult.Empty;
        }

        GattDeviceService? batteryService = null;
        try
        {
            var servicesResult = await device
                .GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Cached)
                .AsTask(token)
                .ConfigureAwait(false);
            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                servicesResult = await device
                    .GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached)
                    .AsTask(token)
                    .ConfigureAwait(false);
            }

            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                device.Dispose();
                return GattProbeResult.Empty;
            }

            batteryService = servicesResult.Services[0];
            for (var i = 1; i < servicesResult.Services.Count; i++)
            {
                servicesResult.Services[i].Dispose();
            }

            var characteristicsResult = await batteryService
                .GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Cached)
                .AsTask(token)
                .ConfigureAwait(false);
            if (characteristicsResult.Status != GattCommunicationStatus.Success
                || characteristicsResult.Characteristics.Count == 0)
            {
                batteryService.Dispose();
                device.Dispose();
                return GattProbeResult.Empty;
            }

            var characteristic = characteristicsResult.Characteristics[0];
            var valueResult = await characteristic
                .ReadValueAsync(BluetoothCacheMode.Cached)
                .AsTask(token)
                .ConfigureAwait(false);
            if (valueResult.Status != GattCommunicationStatus.Success || valueResult.Value.Length < 1)
            {
                valueResult = await characteristic
                    .ReadValueAsync(BluetoothCacheMode.Uncached)
                    .AsTask(token)
                    .ConfigureAwait(false);
            }

            if (valueResult.Status != GattCommunicationStatus.Success || valueResult.Value.Length < 1)
            {
                batteryService.Dispose();
                device.Dispose();
                return GattProbeResult.Empty;
            }

            var batteryPercent = valueResult.Value.ToArray()[0];
            if (batteryPercent > 100)
            {
                batteryService.Dispose();
                device.Dispose();
                return GattProbeResult.Empty;
            }

            GattSubscription? subscription = null;
            if (characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
            {
                subscription = new GattSubscription(target.InterfacePath, device, batteryService, characteristic, OnValueChanged);
                try
                {
                    _ = await characteristic
                        .WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify)
                        .AsTask(token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // CCCD 쓰기 실패는 읽기 결과 자체를 막지 않는다.
                }
            }
            else
            {
                batteryService.Dispose();
                device.Dispose();
            }

            return new GattProbeResult(batteryPercent, subscription);
        }
        catch
        {
            batteryService?.Dispose();
            device.Dispose();
            return GattProbeResult.Empty;
        }
    }

    private static async Task<BluetoothLEDevice?> OpenBluetoothLeDeviceAsync(
        WindowsGattTarget target,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(target.InterfacePath))
        {
            try
            {
                var byId = await BluetoothLEDevice.FromIdAsync(target.InterfacePath)
                    .AsTask(token)
                    .ConfigureAwait(false);
                if (byId is not null)
                {
                    return byId;
                }
            }
            catch (ArgumentException)
            {
                // 일부 SetupDi 인터페이스 경로 형식은 FromBluetoothAddressAsync로 폴백한다.
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
            }
        }

        foreach (var addrToken in BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(target.InstanceId)
                     .Concat(BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(target.InterfacePath))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(addrToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address)
                && address != 0)
            {
                try
                {
                    var byAddr = await BluetoothLEDevice.FromBluetoothAddressAsync(address)
                        .AsTask(token)
                        .ConfigureAwait(false);
                    if (byAddr is not null)
                    {
                        return byAddr;
                    }
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                }
            }
        }

        return null;
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            var value = args.CharacteristicValue;
            if (value is { Length: >= 1 })
            {
                var percent = value.ToArray()[0];
                if (percent <= 100)
                {
                    lock (_sync)
                    {
                        _subscription?.UpdateCachedBattery(percent);
                    }
                }
            }
        }
        catch
        {
            // 알림 페이로드 파싱 오류는 기존 상태를 유지한다.
        }

        BatteryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReplaceSubscription(GattSubscription? subscription)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                subscription?.Dispose();
                return;
            }

            var previous = _subscription;
            _subscription = subscription;
            previous?.Dispose();
        }
    }

    private sealed record GattProbeResult(int? BatteryPercent, GattSubscription? Subscription)
    {
        public static GattProbeResult Empty { get; } = new(null, null);
    }

    private sealed class GattSubscription : IDisposable
    {
        private readonly BluetoothLEDevice _device;
        private readonly GattDeviceService _service;
        private readonly GattCharacteristic _characteristic;
        private readonly Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> _handler;
        private int _disposed;
        private int _cachedBatteryPercent = -1;
        private long _lastUpdatedUtcTicks;

        public GattSubscription(
            string interfacePath,
            BluetoothLEDevice device,
            GattDeviceService service,
            GattCharacteristic characteristic,
            Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> handler)
        {
            InterfacePath = interfacePath;
            _device = device;
            _service = service;
            _characteristic = characteristic;
            _handler = handler;
            _characteristic.ValueChanged += _handler;
        }

        public string InterfacePath { get; }

        public int? CachedBatteryPercent
        {
            get
            {
                var value = Volatile.Read(ref _cachedBatteryPercent);
                return value is >= 0 and <= 100 ? value : null;
            }
        }

        public DateTime LastUpdatedUtc => new(Volatile.Read(ref _lastUpdatedUtcTicks), DateTimeKind.Utc);

        public void UpdateCachedBattery(int? batteryPercent)
        {
            if (batteryPercent is >= 0 and <= 100)
            {
                Volatile.Write(ref _cachedBatteryPercent, batteryPercent.Value);
                Volatile.Write(ref _lastUpdatedUtcTicks, DateTime.UtcNow.Ticks);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _characteristic.ValueChanged -= _handler;
            }
            catch
            {
            }

            _service.Dispose();
            _device.Dispose();
        }
    }
}
