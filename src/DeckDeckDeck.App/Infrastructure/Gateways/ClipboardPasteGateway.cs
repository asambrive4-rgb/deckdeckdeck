// 역할: 윈도우 클립보드에 텍스트나 파일을 안전하게 복사하고 대상 창 활성화 확인 후 붙여넣으며, 직렬화와 시퀀스 검증으로 클립보드 충돌을 방지합니다.
using System.IO;
using System.Windows;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class ClipboardPasteGateway : IClipboardPasteGateway, IFilePasteGateway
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

    public Task<bool> PasteSnippetAsync(Snippet snippet, IntPtr targetWindowHandle, AppSettings settings)
    {
        return PasteActionAsync(ExecutableAction.FromSnippet(snippet), targetWindowHandle, settings);
    }

    public async Task<bool> PasteActionAsync(ExecutableAction action, IntPtr targetWindowHandle, AppSettings settings)
    {
        var result = await PasteClipboardAsync(
            () => _clipboardAdapter.SetText(action.Content),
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
            () => _clipboardAdapter.SetFileDropList(filePath),
            targetWindowHandle,
            settings,
            PasteShortcutMode.CtrlV);

        return result.Succeeded
            ? FilePasteGatewayResult.Success()
            : FilePasteGatewayResult.Failure(result.Exception);
    }

    private async Task<ClipboardPasteAttempt> PasteClipboardAsync(
        Action setClipboard,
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

        try
        {
            backup = _clipboardAdapter.GetDataObject();
            setClipboard();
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
                    await Task.Delay(_restoreDelay);
                    // 복원 대기 중 사용자가 직접 다른 내용을 복사했다면 덮어쓰지 않는다.
                    if (_getClipboardSequenceNumber() == sequenceAfterSet)
                    {
                        TryRestoreClipboard(backup);
                    }
                }
            }
            finally
            {
                _pasteLock.Release();
            }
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

    private void TryRestoreClipboard(IDataObject backup)
    {
        try
        {
            _clipboardAdapter.SetDataObject(backup);
        }
        catch
        {
            // Clipboard restore is best-effort; failures must not close the app.
        }
    }

    private sealed record ClipboardPasteAttempt(bool Succeeded, Exception? Exception = null)
    {
        public static ClipboardPasteAttempt Success() => new(true);

        public static ClipboardPasteAttempt Failure(Exception? exception = null) => new(false, exception);
    }
}
