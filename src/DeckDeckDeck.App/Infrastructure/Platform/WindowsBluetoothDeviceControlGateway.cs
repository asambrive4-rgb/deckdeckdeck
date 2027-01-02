// 역할: CoreAudio KSPROPSETID_BtAudio(1순위), 라디오 IOCTL·비파괴 서비스 복구 폴백, 기본 오디오 출력 전환(IPolicyConfig), 이벤트 기반 상태 검증 및 전역 직렬화를 결합해 블루투스 오디오 기기를 안정적으로 연결/해제합니다.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.UseCases.Ports;
using Windows.Devices.Bluetooth;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed record PairedBluetoothAudioDeviceEntry(
    string DisplayName,
    string MacAddress,
    ulong Address,
    bool IsConnected);

internal sealed record BluetoothDeviceLiveState(
    bool HasAudioEndpoint,
    bool IsAudioActive,
    bool IsTransportConnected,
    bool HasStereoEndpoint = false,
    bool IsStereoAudioActive = false,
    bool IsDefaultAudioEndpoint = true)
{
    public bool IsAudioReadyForPlayback =>
        HasStereoEndpoint ? IsStereoAudioActive : (HasAudioEndpoint ? IsAudioActive : IsTransportConnected);

    public bool IsEffectivelyConnected => HasAudioEndpoint ? IsAudioActive : IsTransportConnected;

    public bool IsFullyDisconnected => !IsAudioActive && !IsTransportConnected;
}

internal enum BluetoothControlOutcomeKind
{
    Succeeded,
    AlreadyInDesiredState,
    DeviceNotFound,
    VerificationTimedOut,
    Cancelled,
    Failed
}

internal sealed record BluetoothControlResult(
    bool Succeeded,
    BluetoothControlOutcomeKind Outcome,
    string DetailMessage);

public sealed class WindowsBluetoothDeviceControlGateway : IBluetoothDeviceControlGateway, IDisposable
{
    public static readonly Guid AudioSinkServiceClassGuid = new("0000110B-0000-1000-8000-00805F9B34FB");
    public static readonly Guid HandsfreeServiceClassGuid = new("0000111E-0000-1000-8000-00805F9B34FB");

    private const uint ErrorSuccess = 0;
    private const uint ErrorAlreadyExists = 183;
    private const uint IoctlBthDisconnectDevice = 0x0041000C;

    private static readonly TimeSpan ServiceResetSettleDelay = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan KsConnectVerifyTimeout = TimeSpan.FromSeconds(8.5);
    private static readonly TimeSpan FallbackConnectVerifyTimeout = TimeSpan.FromSeconds(6.0);
    private static readonly TimeSpan DisconnectStepVerifyTimeout = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan DefaultSwitchRetryDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan WinRtProbeTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly Func<ulong, IReadOnlySet<Guid>> _getInstalledServices;
    private readonly Func<ulong, Guid, bool, uint> _setServiceState;
    private readonly Func<string, ulong?> _findDeviceAddressByName;
    private readonly Func<ulong, bool, BluetoothKsControlAttemptResult> _tryKsControl;
    private readonly Func<ulong, bool> _tryRadioDisconnect;
    private readonly Func<ulong, bool> _trySetDefaultAudioEndpoint;
    private readonly Func<ulong, CancellationToken, Task<BluetoothDeviceLiveState>> _probeLiveStateAsync;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly bool _useEventDrivenWait;
    private readonly IAppLogger? _logger;
    private readonly IBluetoothActionFeedbackNotifier? _feedbackNotifier;
    private readonly Func<string, string?> _resolveDeviceDisplayName;
    // 서로 다른 기기(예: Buds3 Pro ↔ WH-1000XM5) 전환 시에도 라디오·AudioEndpointBuilder·공유 스낵바가 경합하지 않도록 전역 직렬화한다.
    private readonly DeviceOperationGate _globalAudioGate = new();
    internal readonly bool _waitForCompletion;
    private bool _disposed;

    internal event Action<bool>? ControlActivityChanged;

    public WindowsBluetoothDeviceControlGateway(IAppLogger? logger = null)
        : this(
            NativeGetInstalledServices,
            NativeSetServiceState,
            FindDeviceAddressByName,
            (address, connect) => NativeTryKsControl(address, connect, logger),
            NativeTryRadioDisconnect,
            NativeProbeLiveStateAsync,
            static (delay, ct) => Task.Delay(delay, ct),
            logger,
            waitForCompletion: false,
            feedbackNotifier: new WpfBluetoothActionSnackbarNotifier(),
            resolveDeviceDisplayName: DefaultResolveDeviceDisplayName,
            trySetDefaultAudioEndpoint: address => NativeTrySetDefaultAudioEndpoint(address, logger),
            useEventDrivenWait: true)
    {
    }

    internal WindowsBluetoothDeviceControlGateway(
        Func<ulong, IReadOnlySet<Guid>> getInstalledServices,
        Func<ulong, Guid, bool, uint> setServiceState,
        Func<string, ulong?> findDeviceAddressByName,
        IAppLogger? logger = null,
        bool waitForCompletion = true,
        IBluetoothActionFeedbackNotifier? feedbackNotifier = null,
        Func<string, string?>? resolveDeviceDisplayName = null,
        Func<ulong, bool>? trySetDefaultAudioEndpoint = null)
        : this(
            getInstalledServices,
            CreateTrackedServiceStateDelegate(getInstalledServices, setServiceState, out var simulatedStateProbe),
            findDeviceAddressByName,
            static (_, _) => BluetoothKsControlAttemptResult.NoEndpoint,
            static _ => false,
            simulatedStateProbe,
            static (_, _) => Task.CompletedTask,
            logger,
            waitForCompletion,
            feedbackNotifier,
            resolveDeviceDisplayName,
            trySetDefaultAudioEndpoint)
    {
    }

    internal WindowsBluetoothDeviceControlGateway(
        Func<ulong, IReadOnlySet<Guid>> getInstalledServices,
        Func<ulong, Guid, bool, uint> setServiceState,
        Func<string, ulong?> findDeviceAddressByName,
        Func<ulong, bool, BluetoothKsControlAttemptResult> tryKsControl,
        Func<ulong, bool> tryRadioDisconnect,
        Func<ulong, CancellationToken, Task<BluetoothDeviceLiveState>> probeLiveStateAsync,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        IAppLogger? logger = null,
        bool waitForCompletion = true,
        IBluetoothActionFeedbackNotifier? feedbackNotifier = null,
        Func<string, string?>? resolveDeviceDisplayName = null,
        Func<ulong, bool>? trySetDefaultAudioEndpoint = null,
        bool useEventDrivenWait = false)
    {
        _getInstalledServices = getInstalledServices;
        _setServiceState = setServiceState;
        _findDeviceAddressByName = findDeviceAddressByName;
        _tryKsControl = tryKsControl;
        _tryRadioDisconnect = tryRadioDisconnect;
        _trySetDefaultAudioEndpoint = trySetDefaultAudioEndpoint ?? (static _ => true);
        _probeLiveStateAsync = probeLiveStateAsync;
        _delayAsync = delayAsync ?? (static (_, _) => Task.CompletedTask);
        _useEventDrivenWait = useEventDrivenWait;
        _logger = logger;
        _waitForCompletion = waitForCompletion;
        _feedbackNotifier = feedbackNotifier;
        _resolveDeviceDisplayName = resolveDeviceDisplayName ?? DefaultResolveDeviceDisplayName;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _globalAudioGate.Dispose();
    }

    public async Task<bool> TryControlAsync(BluetoothAudioCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(command.Target))
        {
            _logger?.Log("Bluetooth control failed: target is empty.");
            return false;
        }

        if (_waitForCompletion)
        {
            var result = await Task.Run(
                () => ExecuteCommandWithFeedbackAsync(command, cancellationToken),
                cancellationToken);
            return result.Succeeded;
        }

        // MAC 주소는 즉시 파싱하고, 기기명 조회만 백그라운드로 실행해 UI 스레드 프리징을 방지한다.
        ulong resolvedAddress;
        if (!TerminalCommandParameterRules.TryParseBluetoothMacAddress(command.Target, out resolvedAddress))
        {
            var found = await Task.Run(() => _findDeviceAddressByName(command.Target), cancellationToken);
            if (found is null)
            {
                var displayName = ResolveDisplayName(command.Target);
                _logger?.Log($"Bluetooth control failed: device '{command.Target}' not found.");
                _feedbackNotifier?.NotifyStarting(command.Action, displayName);
                _feedbackNotifier?.NotifyCompleted(command.Action, displayName, succeeded: false, "페어링된 블루투스 기기를 찾을 수 없습니다");
                return false;
            }

            resolvedAddress = found.Value;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteResolvedCommandWithFeedbackAsync(command, resolvedAddress, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger?.Log("Bluetooth device control failed in background.", ex);
            }
        }, CancellationToken.None);

        return true;
    }

    private async Task<BluetoothControlResult> ExecuteCommandWithFeedbackAsync(
        BluetoothAudioCommand command,
        CancellationToken externalCancellationToken)
    {
        if (!TryResolveTargetAddress(command.Target, out var address))
        {
            var displayName = ResolveDisplayName(command.Target);
            _logger?.Log($"Bluetooth control failed: device '{command.Target}' not found.");
            _feedbackNotifier?.NotifyStarting(command.Action, displayName);
            const string notFoundDetail = "페어링된 블루투스 기기를 찾을 수 없습니다";
            _feedbackNotifier?.NotifyCompleted(command.Action, displayName, succeeded: false, notFoundDetail);
            return new BluetoothControlResult(false, BluetoothControlOutcomeKind.DeviceNotFound, notFoundDetail);
        }

        return await ExecuteResolvedCommandWithFeedbackAsync(command, address, externalCancellationToken);
    }

    private async Task<BluetoothControlResult> ExecuteResolvedCommandWithFeedbackAsync(
        BluetoothAudioCommand command,
        ulong address,
        CancellationToken externalCancellationToken)
    {
        var displayName = ResolveDisplayName(command.Target);
        var gate = _globalAudioGate;
        using var operationCts = gate.BeginLatestOperation(externalCancellationToken);
        var ct = operationCts.Token;

        var lockAcquired = false;
        var activityStarted = false;
        BluetoothControlResult result = new(false, BluetoothControlOutcomeKind.Failed, "블루투스 기기 제어에 실패했습니다");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await gate.Lock.WaitAsync(ct);
            lockAcquired = true;

            if (ct.IsCancellationRequested)
            {
                return new BluetoothControlResult(false, BluetoothControlOutcomeKind.Cancelled, "새 요청으로 취소됨");
            }

            activityStarted = true;
            ControlActivityChanged?.Invoke(true);
            _feedbackNotifier?.NotifyStarting(command.Action, displayName);

            result = command.Action == BluetoothAudioActionKind.Connect
                ? await ConnectDeviceCoreAsync(address, displayName, ct)
                : await DisconnectDeviceCoreAsync(address, displayName, ct);

            _logger?.Log(
                $"Bluetooth {command.Action} [{displayName} / {TerminalCommandParameterRules.FormatBluetoothMacAddress(address)}] "
                + $"outcome={result.Outcome} succeeded={result.Succeeded} elapsed={stopwatch.ElapsedMilliseconds}ms detail={result.DetailMessage}");

            return result;
        }
        catch (OperationCanceledException)
        {
            result = new BluetoothControlResult(false, BluetoothControlOutcomeKind.Cancelled, "새 요청으로 취소됨");
            _logger?.Log($"Bluetooth {command.Action} [{displayName}] cancelled after {stopwatch.ElapsedMilliseconds}ms.");
            return result;
        }
        catch (Exception ex)
        {
            _logger?.Log($"Bluetooth {command.Action} [{displayName}] failed with exception.", ex);
            result = new BluetoothControlResult(false, BluetoothControlOutcomeKind.Failed, "블루투스 제어 중 오류가 발생했습니다");
            return result;
        }
        finally
        {
            if (activityStarted)
            {
                if (result.Outcome != BluetoothControlOutcomeKind.Cancelled)
                {
                    _feedbackNotifier?.NotifyCompleted(command.Action, displayName, result.Succeeded, result.DetailMessage);
                }

                ControlActivityChanged?.Invoke(false);
            }

            if (lockAcquired)
            {
                gate.Lock.Release();
            }

            gate.ClearIfCurrent(operationCts);
        }
    }

    private async Task<BluetoothControlResult> ConnectDeviceCoreAsync(
        ulong address,
        string displayName,
        CancellationToken ct)
    {
        // 0단계: 이미 실제 A2DP 오디오가 활성화되어 있으면 재연결 없이 기본 오디오 출력 전환 여부만 확인·적용한다.
        var initialState = await SafeProbeLiveStateAsync(address, ct);
        if (initialState.IsAudioReadyForPlayback)
        {
            if (initialState.IsDefaultAudioEndpoint)
            {
                return new BluetoothControlResult(
                    true,
                    BluetoothControlOutcomeKind.AlreadyInDesiredState,
                    "이미 오디오 기기가 연결되어 있습니다");
            }

            var switched = await EnsureDefaultAudioOutputAsync(address, ct);
            return new BluetoothControlResult(
                true,
                BluetoothControlOutcomeKind.Succeeded,
                switched
                    ? "기본 오디오 출력으로 전환했습니다"
                    : "오디오 기기가 연결되어 있습니다 (기본 출력 전환을 확인해 주세요)");
        }

        // 1단계 (메인): CoreAudio KSPROPSETID_BtAudio Oneshot Reconnect
        var ksAttempt = _tryKsControl(address, true);
        if (ksAttempt.Succeeded)
        {
            _feedbackNotifier?.NotifyVerifying(BluetoothAudioActionKind.Connect, displayName);
            if (await WaitForStateAsync(address, static s => s.IsAudioReadyForPlayback, KsConnectVerifyTimeout, ct))
            {
                var switched = await EnsureDefaultAudioOutputAsync(address, ct);
                return new BluetoothControlResult(
                    true,
                    BluetoothControlOutcomeKind.Succeeded,
                    switched
                        ? "오디오 연결 및 기본 출력 전환이 완료되었습니다"
                        : "오디오 연결 완료 (기본 출력 전환을 확인해 주세요)");
            }

            // KS 요청이 수락됐는데 시간 초과된 경우, 정상 A2DP 드라이버를 파괴하지 않고 즉시 타임아웃을 보고한다.
            return new BluetoothControlResult(
                false,
                BluetoothControlOutcomeKind.VerificationTimedOut,
                "연결 시간 초과 — 전원·거리 또는 다른 기기 연결을 확인해 주세요");
        }

        // 2단계 (폴백): KS 미지원/미응답 또는 엔드포인트 부재 시에만 비파괴 우선 BluetoothSetServiceState 수행
        var serviceResult = await TryEnableAudioServicesWithFallbackAsync(address, ksAttempt.MatchedAnyEndpoint, ct);
        var serviceAccepted = serviceResult is ErrorSuccess or ErrorAlreadyExists;
        if (!serviceAccepted)
        {
            _logger?.Log($"Bluetooth SetServiceState connect fallback returned code {serviceResult}.");
        }

        // 3단계 (실제 연결 검증): API 반환값만 믿지 않고 실제 A2DP 오디오 활성/링크 도달을 검증한다.
        _feedbackNotifier?.NotifyVerifying(BluetoothAudioActionKind.Connect, displayName);
        if (await WaitForStateAsync(address, static s => s.IsAudioReadyForPlayback, FallbackConnectVerifyTimeout, ct))
        {
            var switched = await EnsureDefaultAudioOutputAsync(address, ct);
            return new BluetoothControlResult(
                true,
                BluetoothControlOutcomeKind.Succeeded,
                switched
                    ? "오디오 연결 및 기본 출력 전환이 완료되었습니다"
                    : "오디오 연결 완료 (기본 출력 전환을 확인해 주세요)");
        }

        if (!ksAttempt.Succeeded && !serviceAccepted)
        {
            return new BluetoothControlResult(
                false,
                BluetoothControlOutcomeKind.Failed,
                $"연결 요청이 거부되었습니다 (오류 코드 {serviceResult})");
        }

        return new BluetoothControlResult(
            false,
            BluetoothControlOutcomeKind.VerificationTimedOut,
            "연결 시간 초과 — 전원·거리 또는 다른 기기 연결을 확인해 주세요");
    }

    private async Task<bool> EnsureDefaultAudioOutputAsync(ulong address, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (_trySetDefaultAudioEndpoint(address))
            {
                var verification = await SafeProbeLiveStateAsync(address, ct);
                if (verification.IsDefaultAudioEndpoint)
                {
                    return true;
                }
            }

            if (attempt < 2)
            {
                await _delayAsync(DefaultSwitchRetryDelay, ct);
            }
        }

        _logger?.Log($"Bluetooth default audio switch could not be verified for [{TerminalCommandParameterRules.FormatBluetoothMacAddress(address)}].");
        return false;
    }

    private async Task<BluetoothControlResult> DisconnectDeviceCoreAsync(
        ulong address,
        string displayName,
        CancellationToken ct)
    {
        // 0단계: 이미 완전히 해제된 상태면 즉시 완료
        var initialState = await SafeProbeLiveStateAsync(address, ct);
        if (initialState.IsFullyDisconnected)
        {
            return new BluetoothControlResult(
                true,
                BluetoothControlOutcomeKind.AlreadyInDesiredState,
                "이미 연결이 해제된 상태입니다");
        }

        // 1단계 (메인): CoreAudio KSPROPSETID_BtAudio Oneshot Disconnect (드라이버 제거 없이 오디오만 해제)
        var ksAttempt = _tryKsControl(address, false);
        if (ksAttempt.Succeeded)
        {
            _feedbackNotifier?.NotifyVerifying(BluetoothAudioActionKind.Disconnect, displayName);
            if (await WaitForStateAsync(address, static s => !s.IsEffectivelyConnected, DisconnectStepVerifyTimeout, ct))
            {
                return new BluetoothControlResult(
                    true,
                    BluetoothControlOutcomeKind.Succeeded,
                    "오디오 기기 연결이 해제되었습니다");
            }
        }

        // 2단계 (폴백 1): 라디오 레벨 IOCTL_BTH_DISCONNECT_DEVICE (프로필 삭제 없이 무선 링크만 종료)
        var stateAfterKs = await SafeProbeLiveStateAsync(address, ct);
        if (stateAfterKs.IsEffectivelyConnected && _tryRadioDisconnect(address))
        {
            _feedbackNotifier?.NotifyVerifying(BluetoothAudioActionKind.Disconnect, displayName);
            if (await WaitForStateAsync(address, static s => !s.IsEffectivelyConnected, DisconnectStepVerifyTimeout, ct))
            {
                return new BluetoothControlResult(
                    true,
                    BluetoothControlOutcomeKind.Succeeded,
                    "오디오 기기 연결이 해제되었습니다");
            }
        }

        // 3단계 (폴백 2 — 최후 수단): 실제 오디오가 여전히 활성일 때만 AudioSink/Handsfree 서비스 비활성화
        var stateBeforeServiceDisable = await SafeProbeLiveStateAsync(address, ct);
        if (stateBeforeServiceDisable.IsEffectivelyConnected)
        {
            var audioDisableCode = _setServiceState(address, AudioSinkServiceClassGuid, false);
            var hfpDisableCode = _setServiceState(address, HandsfreeServiceClassGuid, false);
            if (audioDisableCode != ErrorSuccess && hfpDisableCode != ErrorSuccess)
            {
                _logger?.Log($"Bluetooth SetServiceState disconnect fallback codes: audio={audioDisableCode}, hfp={hfpDisableCode}.");
            }

            _feedbackNotifier?.NotifyVerifying(BluetoothAudioActionKind.Disconnect, displayName);
            await WaitForStateAsync(address, static s => !s.IsEffectivelyConnected, DisconnectStepVerifyTimeout, ct);
        }

        // 4단계 (최종 검증): 실제로 오디오가 비활성화되었는지 확인
        var finalState = await SafeProbeLiveStateAsync(address, ct);
        if (!finalState.IsEffectivelyConnected)
        {
            return new BluetoothControlResult(
                true,
                BluetoothControlOutcomeKind.Succeeded,
                "오디오 기기 연결이 해제되었습니다");
        }

        return new BluetoothControlResult(
            false,
            BluetoothControlOutcomeKind.VerificationTimedOut,
            "연결 해제를 확인하지 못했습니다 — 기기가 여전히 연결 상태입니다");
    }

    private async Task<uint> TryEnableAudioServicesWithFallbackAsync(
        ulong address,
        bool matchedAnyEndpoint,
        CancellationToken ct)
    {
        var installedServices = _getInstalledServices(address);
        var wasAudioSinkInstalled = installedServices.Contains(AudioSinkServiceClassGuid);

        if (!wasAudioSinkInstalled)
        {
            var enableResult = _setServiceState(address, AudioSinkServiceClassGuid, true);
            if (!installedServices.Contains(HandsfreeServiceClassGuid))
            {
                _setServiceState(address, HandsfreeServiceClassGuid, true);
            }

            return enableResult;
        }

        // 이미 설치된 정상 엔드포인트가 있으면 파괴적 DISABLE 대신 비파괴 ENABLE을 먼저 시도한다.
        if (matchedAnyEndpoint)
        {
            var directEnable = _setServiceState(address, AudioSinkServiceClassGuid, true);
            if (directEnable is ErrorSuccess or ErrorAlreadyExists)
            {
                if (!installedServices.Contains(HandsfreeServiceClassGuid))
                {
                    _setServiceState(address, HandsfreeServiceClassGuid, true);
                }

                return directEnable;
            }
        }

        // 엔드포인트가 사라졌거나 비파괴 ENABLE이 실패한 경우에만 가드된 0 -> 1 리셋을 수행한다.
        _setServiceState(address, AudioSinkServiceClassGuid, false);
        try
        {
            await _delayAsync(ServiceResetSettleDelay, ct);
        }
        catch (OperationCanceledException)
        {
            // 대기 중 취소 시 AudioSink가 영구 비활성화되지 않도록 즉시 복구한다.
            _setServiceState(address, AudioSinkServiceClassGuid, true);
            throw;
        }

        var result = _setServiceState(address, AudioSinkServiceClassGuid, true);
        if (!installedServices.Contains(HandsfreeServiceClassGuid))
        {
            _setServiceState(address, HandsfreeServiceClassGuid, true);
        }

        return result;
    }

    private async Task<bool> WaitForStateAsync(
        ulong address,
        Func<BluetoothDeviceLiveState, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        var maxPolls = Math.Max(1, (int)Math.Ceiling(timeout.TotalMilliseconds / PollInterval.TotalMilliseconds));

        for (var attempt = 0; attempt <= maxPolls; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var state = await SafeProbeLiveStateAsync(address, ct);
            if (predicate(state))
            {
                return true;
            }

            if (attempt == maxPolls || deadline.Elapsed >= timeout)
            {
                return false;
            }

            var remaining = timeout - deadline.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            var waitStep = remaining < PollInterval ? remaining : PollInterval;
            if (_useEventDrivenWait)
            {
                await WaitForEndpointSignalOrDelayAsync(waitStep, ct);
            }
            else
            {
                await _delayAsync(waitStep, ct);
            }
        }

        return false;
    }

    private async Task WaitForEndpointSignalOrDelayAsync(TimeSpan waitStep, CancellationToken ct)
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEndpointChanged(object? sender, EventArgs e) => signal.TrySetResult(true);

        WindowsCoreAudioEndpointMonitor.GlobalEndpointStateChanged += OnEndpointChanged;
        try
        {
            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = _delayAsync(waitStep, stepCts.Token);
            var completed = await Task.WhenAny(signal.Task, delayTask);
            if (completed == signal.Task)
            {
                stepCts.Cancel();
            }
            else
            {
                await delayTask;
            }
        }
        finally
        {
            WindowsCoreAudioEndpointMonitor.GlobalEndpointStateChanged -= OnEndpointChanged;
        }
    }

    private async Task<BluetoothDeviceLiveState> SafeProbeLiveStateAsync(ulong address, CancellationToken ct)
    {
        try
        {
            return await _probeLiveStateAsync(address, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Log("Bluetooth live state probe failed.", ex);
            return new BluetoothDeviceLiveState(HasAudioEndpoint: false, IsAudioActive: false, IsTransportConnected: false);
        }
    }

    private bool TryResolveTargetAddress(string target, out ulong address)
    {
        if (TerminalCommandParameterRules.TryParseBluetoothMacAddress(target, out address))
        {
            return true;
        }

        var found = _findDeviceAddressByName(target);
        if (found is null)
        {
            address = 0;
            return false;
        }

        address = found.Value;
        return true;
    }

    private string ResolveDisplayName(string target)
    {
        try
        {
            var resolved = _resolveDeviceDisplayName(target);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }
        catch (Exception ex)
        {
            _logger?.Log($"Failed to resolve Bluetooth device display name for '{target}'.", ex);
        }

        return target;
    }

    private static Func<ulong, Guid, bool, uint> CreateTrackedServiceStateDelegate(
        Func<ulong, IReadOnlySet<Guid>> getInstalledServices,
        Func<ulong, Guid, bool, uint> setServiceState,
        out Func<ulong, CancellationToken, Task<BluetoothDeviceLiveState>> simulatedStateProbe)
    {
        var simulatedConnected = new ConcurrentDictionary<ulong, bool>();
        var touched = new ConcurrentDictionary<ulong, bool>();

        simulatedStateProbe = (address, _) =>
        {
            bool connected;
            if (touched.ContainsKey(address))
            {
                connected = simulatedConnected.GetValueOrDefault(address, false);
            }
            else
            {
                // 서비스 제어 테스트에서는 초기 설치 서비스가 있을 때 Disconnect 경로가 실행되도록 연결됨으로 간주하되,
                // AudioSink만 설치된 경우에도 Connect 테스트가 0 -> 1 토글을 수행할 수 있도록 미연결로 시작한다.
                var installed = getInstalledServices(address);
                connected = installed.Contains(AudioSinkServiceClassGuid)
                    && installed.Contains(HandsfreeServiceClassGuid);
            }

            return Task.FromResult(new BluetoothDeviceLiveState(
                HasAudioEndpoint: true,
                IsAudioActive: connected,
                IsTransportConnected: connected));
        };

        return (address, guid, enable) =>
        {
            var code = setServiceState(address, guid, enable);
            if (guid == AudioSinkServiceClassGuid)
            {
                touched[address] = true;
                if (enable && code is ErrorSuccess or ErrorAlreadyExists)
                {
                    simulatedConnected[address] = true;
                }
                else if (!enable && code == ErrorSuccess)
                {
                    simulatedConnected[address] = false;
                }
            }

            return code;
        };
    }

    private static string? DefaultResolveDeviceDisplayName(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        try
        {
            var paired = GetPairedDevices();
            if (TerminalCommandParameterRules.TryParseBluetoothMacAddress(target, out var targetAddress))
            {
                var matchByAddress = paired.FirstOrDefault(d => d.Address == targetAddress);
                if (matchByAddress is not null && !string.IsNullOrWhiteSpace(matchByAddress.DisplayName))
                {
                    return matchByAddress.DisplayName;
                }
            }

            var exactMatch = paired.FirstOrDefault(d => string.Equals(d.DisplayName, target, StringComparison.OrdinalIgnoreCase));
            if (exactMatch is not null && !string.IsNullOrWhiteSpace(exactMatch.DisplayName))
            {
                return exactMatch.DisplayName;
            }

            var partialMatch = paired.FirstOrDefault(d => d.DisplayName.Contains(target, StringComparison.OrdinalIgnoreCase));
            if (partialMatch is not null && !string.IsNullOrWhiteSpace(partialMatch.DisplayName))
            {
                return partialMatch.DisplayName;
            }
        }
        catch
        {
            // Ignore pairing enumeration errors in fallback display name resolution
        }

        return null;
    }

    public static ulong? FindDeviceAddressByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var paired = GetPairedDevices();
        var exact = paired.FirstOrDefault(d => string.Equals(d.DisplayName, name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact.Address;
        }

        var partial = paired.FirstOrDefault(d => d.DisplayName.Contains(name, StringComparison.OrdinalIgnoreCase));
        return partial?.Address;
    }

    public static IReadOnlyList<PairedBluetoothAudioDeviceEntry> GetPairedDevices()
    {
        var results = new List<PairedBluetoothAudioDeviceEntry>();

        var searchParams = new BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnRemembered = true,
            fReturnAuthenticated = true,
            fReturnConnected = true,
            fReturnUnknown = false,
            fIssueInquiry = false,
            cTimeoutMultiplier = 0,
            hRadio = IntPtr.Zero
        };

        var deviceInfo = new BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
        };

        var hFind = BluetoothFindFirstDevice(ref searchParams, ref deviceInfo);
        if (hFind == IntPtr.Zero)
        {
            return results;
        }

        // SetupDi/CoreAudio 전체 스캔을 기기 수(N)만큼 반복하지 않고 루프 밖에서 딱 1회 일괄 조회한다.
        var btSnapshot = WindowsBluetoothDeviceCatalog.EnumerateBluetoothDevicesSnapshot(presentOnly: false);
        var renderSnapshot = WindowsCoreAudioEndpointMonitor.QueryRenderEndpointsSnapshot();
        var endpointContexts = renderSnapshot
            .Select(item =>
            {
                var context = WindowsBluetoothDeviceCatalog.BuildEndpointContextPublic(item.Endpoint, out _);
                return (item.Endpoint, item.ContainerId, context.AddressTokens, context.ContainerIds);
            })
            .ToList();

        try
        {
            do
            {
                var name = deviceInfo.szName;
                var mac = TerminalCommandParameterRules.FormatBluetoothMacAddress(deviceInfo.Address);
                var addressHex = $"{deviceInfo.Address:X12}";
                var containerIds = btSnapshot
                    .Where(d => d.ContainerId is { } cid
                        && cid != Guid.Empty
                        && d.AddressTokens.Contains(addressHex, StringComparer.OrdinalIgnoreCase))
                    .Select(d => d.ContainerId!.Value)
                    .ToHashSet();

                var hasAudioEndpoint = false;
                var hasActiveAudio = false;
                foreach (var ep in endpointContexts)
                {
                    var matched = (ep.ContainerId is { } epCid && epCid != Guid.Empty && containerIds.Contains(epCid))
                        || ep.AddressTokens.Contains(addressHex)
                        || BluetoothAudioStatusRules.ExtractBluetoothAddressTokens(ep.Endpoint.PnpInstanceId)
                            .Contains(addressHex, StringComparer.OrdinalIgnoreCase)
                        || ep.ContainerIds.Any(id => containerIds.Contains(id));
                    if (!matched)
                    {
                        continue;
                    }

                    hasAudioEndpoint = true;
                    if (ep.Endpoint.IsActive)
                    {
                        hasActiveAudio = true;
                        break;
                    }
                }

                var isConnected = hasAudioEndpoint ? hasActiveAudio : deviceInfo.fConnected;

                results.Add(new PairedBluetoothAudioDeviceEntry(
                    name,
                    mac,
                    deviceInfo.Address,
                    isConnected));

                deviceInfo = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
                };
            }
            while (BluetoothFindNextDevice(hFind, ref deviceInfo));
        }
        finally
        {
            BluetoothFindDeviceClose(hFind);
        }

        return results
            .OrderByDescending(d => d.IsConnected)
            .ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static BluetoothKsControlAttemptResult NativeTryKsControl(ulong address, bool connect, IAppLogger? logger)
    {
        var containerIds = WindowsBluetoothDeviceCatalog.GetContainerIdsForBluetoothAddress(address);
        return WindowsCoreAudioEndpointMonitor.TryInvokeBluetoothAudioOneshot(address, connect, containerIds, logger);
    }

    private static bool NativeTrySetDefaultAudioEndpoint(ulong address, IAppLogger? logger)
    {
        var containerIds = WindowsBluetoothDeviceCatalog.GetContainerIdsForBluetoothAddress(address);
        return WindowsCoreAudioEndpointMonitor.TrySwitchDefaultRenderEndpointForBluetooth(address, containerIds, logger);
    }

    private static async Task<BluetoothDeviceLiveState> NativeProbeLiveStateAsync(ulong address, CancellationToken ct)
    {
        var containerIds = WindowsBluetoothDeviceCatalog.GetContainerIdsForBluetoothAddress(address);
        var probe = WindowsCoreAudioEndpointMonitor.ProbeBluetoothAudioEndpointStateDetailed(
            address,
            containerIds);

        var isTransportConnected = await QueryTransportConnectedAsync(address, ct);
        return new BluetoothDeviceLiveState(
            probe.HasAnyEndpoint,
            probe.HasActiveEndpoint,
            isTransportConnected,
            probe.HasAnyStereoEndpoint,
            probe.HasActiveStereoEndpoint,
            probe.IsDefaultRenderEndpoint);
    }

    private static async Task<bool> QueryTransportConnectedAsync(ulong address, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(WinRtProbeTimeout);

            using var device = await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(timeoutCts.Token);
            if (device is not null)
            {
                return device.ConnectionStatus == BluetoothConnectionStatus.Connected;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // WinRT 조회 실패 시 Win32 BluetoothGetDeviceInfo 폴백
        }

        var info = new BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
            Address = address
        };
        return BluetoothGetDeviceInfo(IntPtr.Zero, ref info) == ErrorSuccess && info.fConnected;
    }

    private static bool NativeTryRadioDisconnect(ulong address)
    {
        var findParams = new BLUETOOTH_FIND_RADIO_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
        };

        var hFind = BluetoothFindFirstRadio(ref findParams, out var hRadio);
        if (hFind == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var anySucceeded = false;
            do
            {
                if (hRadio == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    var btAddr = address;
                    if (DeviceIoControl(
                            hRadio,
                            IoctlBthDisconnectDevice,
                            ref btAddr,
                            sizeof(ulong),
                            IntPtr.Zero,
                            0,
                            out _,
                            IntPtr.Zero))
                    {
                        anySucceeded = true;
                    }
                }
                finally
                {
                    CloseHandle(hRadio);
                    hRadio = IntPtr.Zero;
                }
            }
            while (BluetoothFindNextRadio(hFind, out hRadio));

            return anySucceeded;
        }
        finally
        {
            if (hRadio != IntPtr.Zero)
            {
                CloseHandle(hRadio);
            }

            BluetoothFindRadioClose(hFind);
        }
    }

    private static IReadOnlySet<Guid> NativeGetInstalledServices(ulong address)
    {
        var deviceInfo = CreatePopulatedDeviceInfo(address);

        uint numServices = 0;
        _ = BluetoothEnumerateInstalledServices(IntPtr.Zero, ref deviceInfo, ref numServices, null);
        if (numServices == 0)
        {
            return new HashSet<Guid>();
        }

        var guids = new Guid[numServices];
        var ret = BluetoothEnumerateInstalledServices(IntPtr.Zero, ref deviceInfo, ref numServices, guids);
        return ret == ErrorSuccess ? new HashSet<Guid>(guids) : new HashSet<Guid>();
    }

    private static uint NativeSetServiceState(ulong address, Guid serviceGuid, bool enable)
    {
        var deviceInfo = CreatePopulatedDeviceInfo(address);
        const uint BluetoothServiceDisable = 0x00;
        const uint BluetoothServiceEnable = 0x01;
        var flags = enable ? BluetoothServiceEnable : BluetoothServiceDisable;

        var findParams = new BLUETOOTH_FIND_RADIO_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
        };
        var hFind = BluetoothFindFirstRadio(ref findParams, out var hRadio);
        if (hFind == IntPtr.Zero)
        {
            return BluetoothSetServiceState(IntPtr.Zero, ref deviceInfo, ref serviceGuid, flags);
        }

        try
        {
            uint lastResult = ErrorSuccess;
            var attempted = false;
            do
            {
                if (hRadio == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    attempted = true;
                    lastResult = BluetoothSetServiceState(hRadio, ref deviceInfo, ref serviceGuid, flags);
                    if (lastResult is ErrorSuccess or ErrorAlreadyExists)
                    {
                        return lastResult;
                    }
                }
                finally
                {
                    CloseHandle(hRadio);
                    hRadio = IntPtr.Zero;
                }
            }
            while (BluetoothFindNextRadio(hFind, out hRadio));

            return attempted
                ? lastResult
                : BluetoothSetServiceState(IntPtr.Zero, ref deviceInfo, ref serviceGuid, flags);
        }
        finally
        {
            if (hRadio != IntPtr.Zero)
            {
                CloseHandle(hRadio);
            }

            BluetoothFindRadioClose(hFind);
        }
    }

    private static BLUETOOTH_DEVICE_INFO CreatePopulatedDeviceInfo(ulong address)
    {
        var deviceInfo = new BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
            Address = address
        };
        _ = BluetoothGetDeviceInfo(IntPtr.Zero, ref deviceInfo);
        deviceInfo.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
        deviceInfo.Address = address;
        return deviceInfo;
    }

    private sealed class DeviceOperationGate : IDisposable
    {
        private readonly object _sync = new();
        private CancellationTokenSource? _activeCts;

        public SemaphoreSlim Lock { get; } = new(1, 1);

        public CancellationTokenSource BeginLatestOperation(CancellationToken externalToken)
        {
            var nextCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            CancellationTokenSource? previous;
            lock (_sync)
            {
                previous = _activeCts;
                _activeCts = nextCts;
            }

            try
            {
                previous?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Previous operation already completed and disposed its token source.
            }

            return nextCts;
        }

        public void ClearIfCurrent(CancellationTokenSource cts)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                try
                {
                    _activeCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed by owning operation.
                }

                _activeCts = null;
            }

            Lock.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public uint dwSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint dwSize;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear;
        public ushort wMonth;
        public ushort wDayOfWeek;
        public ushort wDay;
        public ushort wHour;
        public ushort wMinute;
        public ushort wSecond;
        public ushort wMilliseconds;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(
        ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp,
        out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextRadio(
        IntPtr hFind,
        out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr BluetoothFindFirstDevice(
        ref BLUETOOTH_DEVICE_SEARCH_PARAMS pSearchParams,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(
        IntPtr hFind,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint BluetoothGetDeviceInfo(
        IntPtr hRadio,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(
        IntPtr hRadio,
        ref BLUETOOTH_DEVICE_INFO pbtdi,
        ref Guid pGuidService,
        uint dwServiceFlags);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothEnumerateInstalledServices(
        IntPtr hRadio,
        ref BLUETOOTH_DEVICE_INFO pbtdi,
        ref uint pcServiceInout,
        [Out] Guid[]? pGuidServices);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
