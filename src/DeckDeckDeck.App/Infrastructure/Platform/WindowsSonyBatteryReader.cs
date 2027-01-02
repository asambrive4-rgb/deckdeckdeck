// 역할: 소니 헤드폰(WH-1000XM5 등)에 전용 블루투스 통신(MDR V1/V2)으로 배터리 잔량을 조회하고 단일 실행·캐시·실패 캐시 초기화를 지원합니다.
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal interface IWindowsSonyBatteryReader
{
    Task<int?> ReadBatteryAsync(ulong bluetoothAddress, CancellationToken cancellationToken);

    void InvalidateFailureCache()
    {
    }
}

internal sealed class WindowsSonyBatteryReader : IWindowsSonyBatteryReader
{
    internal static readonly TimeSpan SuccessCacheDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(5);

    private static readonly Guid SonyServiceUuidV1 = new("956C7B26-D49A-4BA8-B03F-B17D393CB6E2");
    private static readonly Guid SonyServiceUuidV2 = new("96CC203E-5068-46AD-B32D-E316F5E069BA");
    private static readonly Guid[] SonyServiceUuids = [SonyServiceUuidV1, SonyServiceUuidV2];
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(4);

    private readonly Func<ulong, CancellationToken, Task<int?>> _queryRunner;
    private readonly Func<DateTime> _utcNowProvider;
    private readonly object _sync = new();
    private readonly Dictionary<ulong, (int? Battery, DateTime At)> _cache = [];
    private readonly Dictionary<ulong, Task<int?>> _inFlight = [];

    public WindowsSonyBatteryReader()
        : this(QueryAsync, () => DateTime.UtcNow)
    {
    }

    internal WindowsSonyBatteryReader(
        Func<ulong, CancellationToken, Task<int?>> queryRunner,
        Func<DateTime>? utcNowProvider = null)
    {
        _queryRunner = queryRunner;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public void InvalidateFailureCache()
    {
        lock (_sync)
        {
            var failedKeys = _cache
                .Where(pair => pair.Value.Battery is null)
                .Select(pair => pair.Key)
                .ToList();
            foreach (var key in failedKeys)
            {
                _cache.Remove(key);
            }
        }
    }

    public async Task<int?> ReadBatteryAsync(ulong bluetoothAddress, CancellationToken cancellationToken)
    {
        Task<int?> sharedTask;
        TaskCompletionSource<int?>? ownerTcs = null;

        lock (_sync)
        {
            var now = _utcNowProvider();
            if (_cache.TryGetValue(bluetoothAddress, out var cached))
            {
                var duration = cached.Battery is not null ? SuccessCacheDuration : FailureCacheDuration;
                if (now - cached.At < duration)
                {
                    return cached.Battery;
                }
            }

            // 동일 주소에 대한 동시 RFCOMM 소켓 경합을 막기 위해 단일 실행(single-flight)으로 합친다.
            // 동기 완료되는 쿼리에서도 _inFlight 항목이 남지 않도록 TaskCompletionSource를 lock 안에서 등록한다.
            if (_inFlight.TryGetValue(bluetoothAddress, out var existing))
            {
                sharedTask = existing;
            }
            else
            {
                ownerTcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
                sharedTask = ownerTcs.Task;
                _inFlight[bluetoothAddress] = sharedTask;
            }
        }

        if (ownerTcs is not null)
        {
            _ = RunAndCacheAsync(bluetoothAddress, ownerTcs);
        }

        return await sharedTask.WaitAsync(cancellationToken);
    }

    private async Task RunAndCacheAsync(ulong bluetoothAddress, TaskCompletionSource<int?> ownerTcs)
    {
        try
        {
            var battery = await _queryRunner(bluetoothAddress, CancellationToken.None);
            lock (_sync)
            {
                _cache[bluetoothAddress] = (battery, _utcNowProvider());
                _inFlight.Remove(bluetoothAddress);
            }

            ownerTcs.TrySetResult(battery);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _inFlight.Remove(bluetoothAddress);
            }

            ownerTcs.TrySetException(ex);
        }
    }

    private static async Task<int?> QueryAsync(ulong bluetoothAddress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(QueryTimeout);

        try
        {
            using var device = await BluetoothDevice.FromBluetoothAddressAsync(bluetoothAddress)
                .AsTask(timeout.Token);
            if (device is null)
            {
                return null;
            }

            var service = await FindSonyRfcommServiceAsync(device, timeout.Token);
            if (service is null)
            {
                return null;
            }

            using (service)
            using (var socket = new StreamSocket())
            {
                await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName)
                    .AsTask(timeout.Token);

                using var writer = new DataWriter(socket.OutputStream);
                using var reader = new DataReader(socket.InputStream)
                {
                    InputStreamOptions = InputStreamOptions.Partial
                };

                writer.WriteBytes(SonyMdrProtocol.BuildFrame(
                    SonyMdrProtocol.DataTypeMdr,
                    0,
                    SonyMdrProtocol.BatteryRequestPayload));
                await writer.StoreAsync().AsTask(timeout.Token);

                var accumulator = new SonyMdrProtocol.FrameAccumulator();
                while (true)
                {
                    var received = await reader.LoadAsync(256).AsTask(timeout.Token);
                    if (received == 0)
                    {
                        // 원격 기기가 RFCOMM 스트림을 닫았을 때 CPU 100% 무한 루프를 방지한다.
                        return null;
                    }

                    var bytes = new byte[received];
                    reader.ReadBytes(bytes);

                    foreach (var frame in accumulator.Feed(bytes))
                    {
                        if (frame.DataType != SonyMdrProtocol.DataTypeMdr)
                        {
                            continue;
                        }

                        writer.WriteBytes(SonyMdrProtocol.BuildAck(frame.Sequence));
                        await writer.StoreAsync().AsTask(timeout.Token);
                        if (SonyMdrProtocol.TryParseBattery(frame.Payload, out var battery))
                        {
                            return battery;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<RfcommDeviceService?> FindSonyRfcommServiceAsync(
        BluetoothDevice device,
        CancellationToken token)
    {
        // 비-Sony 기기의 4~8초 SDP 지연을 줄이기 위해 Cached 우선 조회 후 필요 시에만 Uncached 폴백한다.
        foreach (var cacheMode in new[] { BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached })
        {
            foreach (var uuid in SonyServiceUuids)
            {
                var result = await device.GetRfcommServicesForIdAsync(
                        RfcommServiceId.FromUuid(uuid),
                        cacheMode)
                    .AsTask(token);
                if (result.Services.Count == 0)
                {
                    continue;
                }

                var selected = result.Services[0];
                for (var i = 1; i < result.Services.Count; i++)
                {
                    result.Services[i].Dispose();
                }

                return selected;
            }
        }

        return null;
    }
}
