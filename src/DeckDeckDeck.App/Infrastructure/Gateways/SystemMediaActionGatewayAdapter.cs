// 역할: WinRT SMTC(미디어 세션)와 CoreAudio 볼륨 API를 우선 사용하고, 미지원 시 SendInput으로 폴백해 관리자 창 위에서도 안정적으로 미디어·볼륨을 제어합니다.
using System.Runtime.InteropServices;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases.Ports;
using Windows.Media.Control;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class SystemMediaActionGatewayAdapter : IMediaActionGateway
{
    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private const int ClsCtxAll = 23;
    private static readonly TimeSpan SmtcTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly SemaphoreSlim SmtcManagerLock = new(1, 1);
    private static GlobalSystemMediaTransportControlsSessionManager? _cachedSmtcManager;

    private readonly Func<SnippetMediaCommand, bool> _executeCommand;
    private readonly Func<SnippetMediaCommand, CancellationToken, Task<bool>> _executeCommandAsync;

    public SystemMediaActionGatewayAdapter()
    {
        _executeCommand = ExecuteModernWithFallback;
        _executeCommandAsync = ExecuteModernWithFallbackAsync;
    }

    internal SystemMediaActionGatewayAdapter(Func<ushort, bool> sendVirtualKey)
        : this(command => sendVirtualKey(GetVirtualKey(command)))
    {
    }

    internal SystemMediaActionGatewayAdapter(Func<SnippetMediaCommand, bool> executeCommand)
    {
        _executeCommand = executeCommand;
        _executeCommandAsync = (command, _) => Task.FromResult(executeCommand(command));
    }

    public bool TryExecute(SnippetMediaCommand command) => _executeCommand(command);

    public Task<bool> TryExecuteAsync(
        SnippetMediaCommand command,
        CancellationToken cancellationToken = default) =>
        _executeCommandAsync(command, cancellationToken);

    internal static ushort GetVirtualKey(SnippetMediaCommand command) => command switch
    {
        SnippetMediaCommand.PlayPause => Win32Constants.VkMediaPlayPause,
        SnippetMediaCommand.PreviousTrack => Win32Constants.VkMediaPreviousTrack,
        SnippetMediaCommand.NextTrack => Win32Constants.VkMediaNextTrack,
        SnippetMediaCommand.Stop => Win32Constants.VkMediaStop,
        SnippetMediaCommand.Mute => Win32Constants.VkVolumeMute,
        SnippetMediaCommand.VolumeUp => Win32Constants.VkVolumeUp,
        SnippetMediaCommand.VolumeDown => Win32Constants.VkVolumeDown,
        _ => Win32Constants.VkMediaPlayPause
    };

    private static bool ExecuteModernWithFallback(SnippetMediaCommand command)
    {
        // 볼륨 제어는 동기 CoreAudio 호출로 즉시 처리해 불필요한 스레드풀 왕복을 제거한다.
        if (command is SnippetMediaCommand.Mute or SnippetMediaCommand.VolumeUp or SnippetMediaCommand.VolumeDown)
        {
            return TryExecuteCoreAudioVolume(command) || SendVirtualKey(GetVirtualKey(command));
        }

        return Task.Run(() => ExecuteModernWithFallbackAsync(command, CancellationToken.None)).GetAwaiter().GetResult();
    }

    private static async Task<bool> ExecuteModernWithFallbackAsync(
        SnippetMediaCommand command,
        CancellationToken cancellationToken)
    {
        // 1순위: 볼륨 제어는 CoreAudio IAudioEndpointVolume 직접 제어 (UIPI/포커스 무관)
        if (command is SnippetMediaCommand.Mute or SnippetMediaCommand.VolumeUp or SnippetMediaCommand.VolumeDown
            && TryExecuteCoreAudioVolume(command))
        {
            return true;
        }

        // 1순위: 재생 제어는 WinRT GlobalSystemMediaTransportControlsSessionManager (UIPI/포커스 무관)
        if (command is SnippetMediaCommand.PlayPause or SnippetMediaCommand.NextTrack or SnippetMediaCommand.PreviousTrack or SnippetMediaCommand.Stop
            && await TryExecuteSmtcAsync(command, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // 2순위: 활성 SMTC 세션이 없거나 드라이버 제어 불가 시 확장키 SendInput 폴백
        return SendVirtualKey(GetVirtualKey(command));
    }

    private static async Task<bool> TryExecuteSmtcAsync(
        SnippetMediaCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            var manager = await GetOrRequestSmtcManagerAsync(cancellationToken).ConfigureAwait(false);
            var session = manager?.GetCurrentSession();
            if (session is null)
            {
                return false;
            }

            return command switch
            {
                SnippetMediaCommand.PlayPause => await session.TryTogglePlayPauseAsync().AsTask().WaitAsync(SmtcTimeout, cancellationToken).ConfigureAwait(false),
                SnippetMediaCommand.NextTrack => await session.TrySkipNextAsync().AsTask().WaitAsync(SmtcTimeout, cancellationToken).ConfigureAwait(false),
                SnippetMediaCommand.PreviousTrack => await session.TrySkipPreviousAsync().AsTask().WaitAsync(SmtcTimeout, cancellationToken).ConfigureAwait(false),
                SnippetMediaCommand.Stop => await session.TryStopAsync().AsTask().WaitAsync(SmtcTimeout, cancellationToken).ConfigureAwait(false),
                _ => false
            };
        }
        catch
        {
            // WinRT 세션 매니저가 무효화된 경우 캐시를 비워 다음 호출에서 재요청하도록 복구
            Volatile.Write(ref _cachedSmtcManager, null);
            return false;
        }
    }

    private static async Task<GlobalSystemMediaTransportControlsSessionManager?> GetOrRequestSmtcManagerAsync(
        CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _cachedSmtcManager);
        if (cached is not null)
        {
            return cached;
        }

        await SmtcManagerLock.WaitAsync(SmtcTimeout, cancellationToken).ConfigureAwait(false);
        try
        {
            cached = Volatile.Read(ref _cachedSmtcManager);
            if (cached is not null)
            {
                return cached;
            }

            var requested = await GlobalSystemMediaTransportControlsSessionManager
                .RequestAsync()
                .AsTask()
                .WaitAsync(SmtcTimeout, cancellationToken)
                .ConfigureAwait(false);
            Volatile.Write(ref _cachedSmtcManager, requested);
            return requested;
        }
        finally
        {
            SmtcManagerLock.Release();
        }
    }

    private static bool TryExecuteCoreAudioVolume(SnippetMediaCommand command)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioEndpointVolume? volume = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null)
            {
                return false;
            }

            var iid = IidAudioEndpointVolume;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var volumePtr) != 0 || volumePtr == IntPtr.Zero)
            {
                return false;
            }

            volume = (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(volumePtr);
            Marshal.Release(volumePtr);

            var context = Guid.Empty;
            int hr = command switch
            {
                SnippetMediaCommand.Mute => volume.GetMute(out var muted) == 0
                    ? volume.SetMute(!muted, ref context)
                    : -1,
                SnippetMediaCommand.VolumeUp => volume.VolumeStepUp(ref context),
                SnippetMediaCommand.VolumeDown => volume.VolumeStepDown(ref context),
                _ => -1
            };

            return hr == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volume is not null && Marshal.IsComObject(volume)) Marshal.ReleaseComObject(volume);
            if (device is not null && Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
            if (enumerator is not null && Marshal.IsComObject(enumerator)) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static bool SendVirtualKey(ushort virtualKey)
    {
        var inputs = new[]
        {
            CreateKeyInput(virtualKey, keyUp: false),
            CreateKeyInput(virtualKey, keyUp: true)
        };

        var sent = User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.Input>());
        return sent == inputs.Length;
    }

    private static User32.Input CreateKeyInput(ushort virtualKey, bool keyUp)
    {
        var scanCode = (ushort)(User32.MapVirtualKey(virtualKey, 0) & 0xFF);
        var flags = Win32Constants.KeyeventfExtendedkey | (keyUp ? Win32Constants.KeyeventfKeyup : 0);
        return new User32.Input
        {
            Type = Win32Constants.InputKeyboard,
            Data = new User32.InputUnion
            {
                Keyboard = new User32.KeyboardInput
                {
                    VirtualKey = virtualKey,
                    ScanCode = scanCode,
                    Flags = flags
                }
            }
        };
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
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr interfacePtr);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channelNumber, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channelNumber, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channelNumber, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channelNumber, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid eventContext);
        [PreserveSig] int VolumeStepDown(ref Guid eventContext);
    }
}
