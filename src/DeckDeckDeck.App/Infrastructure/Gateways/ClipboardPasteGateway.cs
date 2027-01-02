// 역할: 윈도우 클립보드에 텍스트나 파일을 안전하게 복사하고 대상 창 활성화 확인 후 붙여넣으며, 비차단 지연 복원과 시퀀스 검증으로 연속 입력과 클립보드 충돌을 방지합니다.
using System.IO;
using System.Windows;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class ClipboardPasteGateway : IClipboardPasteGateway, IFilePasteGateway, IDisposable
{
    private static readonly TimeSpan DefaultPasteDelay = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan DefaultRestoreDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FocusPollInterval = TimeSpan.FromMilliseconds(15);

    private readonly IClipboardAdapter _clipboardAdapter;
    private readonly IWin32KeyboardInputAdapter _keyboardInputAdapter;
    private readonly IWin32WindowFocusAdapter _windowFocusAdapter;
    private readonly Func<uint> _getClipboardSequenceNumber;
    private readonly TimeSpan _pasteDelay;
    private readonly TimeSpan _restoreDelay;
    private readonly SemaphoreSlim _pasteLock = new(1, 1);
    private PendingClipboardRestore? _pendingRestore;
    private bool _disposed;

    public ClipboardPasteGateway()
        : this(
            new WpfClipboardAdapter(),
            new Win32KeyboardInputAdapter(),
            new Win32WindowFocusAdapter(),
            DefaultRestoreDelay,
            DefaultPasteDelay,
            User32.GetClipboardSequenceNumber)
    {
    }

    public ClipboardPasteGateway(
        IClipboardAdapter clipboardAdapter,
        IWin32KeyboardInputAdapter keyboardInputAdapter,
        IWin32WindowFocusAdapter windowFocusAdapter,
        TimeSpan? restoreDelay = null,
        TimeSpan? pasteDelay = null,
        Func<uint>? getClipboardSequenceNumber = null)
    {
        _clipboardAdapter = clipboardAdapter;
        _keyboardInputAdapter = keyboardInputAdapter;
        _windowFocusAdapter = windowFocusAdapter;
        _pasteDelay = pasteDelay ?? DefaultPasteDelay;
        _restoreDelay = restoreDelay ?? DefaultRestoreDelay;
        _getClipboardSequenceNumber = getClipboardSequenceNumber ?? (static () => 0u);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FlushPendingRestoreOnExit();
        _pasteLock.Dispose();
    }

    internal void FlushPendingRestoreOnExit()
    {
        PendingClipboardRestore? pending;
        if (!_pasteLock.Wait(TimeSpan.FromMilliseconds(200)))
        {
            return;
        }

        try
        {
            pending = TakePendingRestoreLocked();
            if (pending is not null
                && _getClipboardSequenceNumber() == pending.SequenceAfterSet)
            {
                try
                {
                    _clipboardAdapter.SetDataObject(pending.Backup);
                }
                catch
                {
                    // Best-effort clipboard restore on shutdown.
                }
            }
        }
        finally
        {
            _pasteLock.Release();
        }
    }

    public Task<bool> PasteSnippetAsync(Snippet snippet, IntPtr targetWindowHandle, AppSettings settings)
    {
        return PasteActionAsync(ExecutableAction.FromSnippet(snippet), targetWindowHandle, settings);
    }

    public async Task<bool> PasteActionAsync(ExecutableAction action, IntPtr targetWindowHandle, AppSettings settings)
    {
        var result = await PasteClipboardAsync(
            () => _clipboardAdapter.SetTextAsync(action.Content),
            targetWindowHandle,
            settings,
            action.PasteShortcutMode);

        return result.Succeeded;
    }

    public async Task<FilePasteGatewayResult> PasteFileAsync(
        string filePath,
        IntPtr targetWindowHandle,
        AppSettings settings)
    {
        if (!File.Exists(filePath))
        {
            return FilePasteGatewayResult.FileNotFound();
        }

        var result = await PasteClipboardAsync(
            () => _clipboardAdapter.SetFileDropListAsync(filePath),
            targetWindowHandle,
            settings,
            PasteShortcutMode.CtrlV);

        return result.Succeeded
            ? FilePasteGatewayResult.Success()
            : FilePasteGatewayResult.Failure(result.Exception);
    }

    private async Task<ClipboardPasteAttempt> PasteClipboardAsync(
        Func<Task> setClipboardAsync,
        IntPtr targetWindowHandle,
        AppSettings settings,
        PasteShortcutMode pasteShortcutMode)
    {
        if (targetWindowHandle == IntPtr.Zero)
        {
            return ClipboardPasteAttempt.Failure();
        }

        await _pasteLock.WaitAsync();
        IDataObject? backup = null;
        var shouldRestore = false;
        uint sequenceAfterSet = 0;
        PendingClipboardRestore? deferredRestoreToStart = null;

        try
        {
            // 이전 지연 복원이 대기 중이면 취소하고, 사용자가 새 내용을 복사하지 않았다면 최초 원본 백업을 이어받는다.
            var previousPending = TakePendingRestoreLocked();
            if (previousPending is not null
                && _getClipboardSequenceNumber() == previousPending.SequenceAfterSet)
            {
                backup = previousPending.Backup;
            }
            else
            {
                backup = await _clipboardAdapter.GetDataObjectAsync();
            }

            await setClipboardAsync();
            sequenceAfterSet = _getClipboardSequenceNumber();
            shouldRestore = settings.RestoreClipboardAfterPaste && backup is not null;

            _windowFocusAdapter.TryActivate(targetWindowHandle);
            await WaitForWindowActivationAsync(targetWindowHandle);

            var pasted = pasteShortcutMode == PasteShortcutMode.CtrlShiftV
                ? _keyboardInputAdapter.SendCtrlShiftV()
                : _keyboardInputAdapter.SendCtrlV();

            return pasted
                ? ClipboardPasteAttempt.Success()
                : ClipboardPasteAttempt.Failure();
        }
        catch (Exception ex)
        {
            return ClipboardPasteAttempt.Failure(ex);
        }
        finally
        {
            try
            {
                if (shouldRestore && backup is not null)
                {
                    if (_restoreDelay <= TimeSpan.Zero)
                    {
                        if (_getClipboardSequenceNumber() == sequenceAfterSet)
                        {
                            await TryRestoreClipboardAsync(backup);
                        }
                    }
                    else
                    {
                        var restoreCts = new CancellationTokenSource();
                        deferredRestoreToStart = new PendingClipboardRestore(backup, sequenceAfterSet, restoreCts);
                        _pendingRestore = deferredRestoreToStart;
                    }
                }
            }
            finally
            {
                _pasteLock.Release();
            }

            if (deferredRestoreToStart is not null)
            {
                _ = RestoreClipboardLaterAsync(deferredRestoreToStart);
            }
        }
    }

    private PendingClipboardRestore? TakePendingRestoreLocked()
    {
        var pending = _pendingRestore;
        _pendingRestore = null;
        if (pending is not null)
        {
            SafeCancel(pending.Cts);
        }

        return pending;
    }

    private async Task RestoreClipboardLaterAsync(PendingClipboardRestore pending)
    {
        var lockAcquired = false;
        try
        {
            await Task.Delay(_restoreDelay, pending.Cts.Token);
            await _pasteLock.WaitAsync(pending.Cts.Token);
            lockAcquired = true;

            if (!ReferenceEquals(_pendingRestore, pending))
            {
                return;
            }

            _pendingRestore = null;

            // 복원 대기 중 사용자가 직접 다른 내용을 복사했다면 덮어쓰지 않는다.
            if (!pending.Cts.IsCancellationRequested
                && _getClipboardSequenceNumber() == pending.SequenceAfterSet)
            {
                await TryRestoreClipboardAsync(pending.Backup);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Deferred clipboard restore is best-effort and must never surface unobserved exceptions.
        }
        finally
        {
            if (lockAcquired)
            {
                _pasteLock.Release();
            }

            pending.Cts.Dispose();
        }
    }

    private static void SafeCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WaitForWindowActivationAsync(IntPtr targetWindowHandle)
    {
        if (_pasteDelay <= TimeSpan.Zero)
        {
            return;
        }

        var remaining = _pasteDelay;
        while (remaining > TimeSpan.Zero)
        {
            if (_windowFocusAdapter.GetForegroundWindow() == targetWindowHandle)
            {
                // 대상 창이 이미 전면 활성 상태면 짧은 안정화 대기(최대 20ms)만 수행한다.
                var settle = remaining < TimeSpan.FromMilliseconds(20)
                    ? remaining
                    : TimeSpan.FromMilliseconds(20);
                await Task.Delay(settle);
                return;
            }

            var step = remaining < FocusPollInterval ? remaining : FocusPollInterval;
            await Task.Delay(step);
            remaining -= step;
        }
    }

    private async Task TryRestoreClipboardAsync(IDataObject backup)
    {
        try
        {
            await _clipboardAdapter.SetDataObjectAsync(backup);
        }
        catch
        {
            // Clipboard restore is best-effort; failures must not close the app.
        }
    }

    private sealed record PendingClipboardRestore(
        IDataObject Backup,
        uint SequenceAfterSet,
        CancellationTokenSource Cts);

    private sealed record ClipboardPasteAttempt(bool Succeeded, Exception? Exception = null)
    {
        public static ClipboardPasteAttempt Success() => new(true);

        public static ClipboardPasteAttempt Failure(Exception? exception = null) => new(false, exception);
    }
}
