// 역할: 훅 중지 복구, 클립보드 시퀀스 보호, PowerShell UTF-8 BOM 및 예외 정리, 타이머 해제 안전성, 로거 스택트레이스 기록 등 안정성 개선 사항을 검증합니다.
using System.ComponentModel;
using System.IO;
using System.Windows;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Tests;

public sealed class StabilityAndModernApiUpgradesTests
{
    [Fact]
    public async Task ClipboardPasteGateway_SkipsRestoreWhenUserCopiedNewContentDuringDelay()
    {
        var sequence = 10u;
        var restored = false;
        var clipboard = new FakeClipboardAdapter(
            onSetText: _ => sequence++,
            onSetDataObject: _ => restored = true);
        var keyboard = new FakeKeyboardAdapter();
        var focus = new FakeFocusAdapter();

        var gateway = new ClipboardPasteGateway(
            clipboard,
            keyboard,
            focus,
            restoreDelay: TimeSpan.FromMilliseconds(30),
            pasteDelay: TimeSpan.Zero,
            getClipboardSequenceNumber: () => sequence);

        var settings = new AppSettings { RestoreClipboardAfterPaste = true };
        var action = ExecutableAction.FromSnippet(new Snippet
        {
            Id = Guid.NewGuid(),
            Title = "Test",
            Content = "Hello"
        });

        var pasteTask = gateway.PasteActionAsync(action, new IntPtr(1234), settings);
        await Task.Delay(10);
        sequence++; // 사용자가 복원 대기 중 새 내용을 복사함
        var succeeded = await pasteTask;

        Assert.True(succeeded);
        Assert.False(restored);
    }

    [Fact]
    public void DirectHotkeyRegistrar_SuspendingMidPress_ClearsPressedStateSoResumeStillFires()
    {
        var actionId = Guid.NewGuid();
        var raisedCount = 0;
        var registrar = new DirectHotkeyRegistrar(isKeyDown: vk => vk == Win32Constants.VkControl);
        registrar.DirectHotkeyPressed += (_, _) => raisedCount++;
        registrar.Refresh([new DirectHotkeyRegistration(actionId, new HotkeyGesture((uint)'K', HotkeyModifiers.Control))]);

        Assert.True(registrar.HandleKeyboardEventForTest(Win32Constants.WmKeydown, (uint)'K'));
        Assert.Equal(1, raisedCount);

        // 키를 누른 채로 일시 정지 후 해제 (KeyUp을 놓친 상황)
        registrar.IsSuspended = true;
        registrar.IsSuspended = false;

        // 재개 후 다시 누르면 정상적으로 발동되어야 한다.
        Assert.True(registrar.HandleKeyboardEventForTest(Win32Constants.WmKeydown, (uint)'K'));
        Assert.Equal(2, raisedCount);
    }

    [Fact]
    public void TerminalCommandGatewayAdapter_PowerShellWritesUtf8BomAndCleansUpOnLaunchFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"deck-test-{Guid.NewGuid():N}");
        try
        {
            byte[]? writtenBytes = null;
            string? capturedScriptPath = null;

            var gateway = new TerminalCommandGatewayAdapter(
                tempDir,
                psi =>
                {
                    var arg = psi.Arguments;
                    var startQuote = arg.IndexOf('"');
                    var endQuote = arg.LastIndexOf('"');
                    capturedScriptPath = arg[(startQuote + 1)..endQuote];
                    writtenBytes = File.ReadAllBytes(capturedScriptPath);
                    throw new Win32Exception(1223, "User cancelled UAC");
                });

            var result = gateway.TryExecute("Write-Host '한글 테스트'", SnippetTerminalShell.PowerShell, runAsAdministrator: true);

            Assert.False(result);
            Assert.NotNull(writtenBytes);
            Assert.True(writtenBytes!.Length >= 3);
            Assert.Equal(0xEF, writtenBytes[0]);
            Assert.Equal(0xBB, writtenBytes[1]);
            Assert.Equal(0xBF, writtenBytes[2]);
            Assert.NotNull(capturedScriptPath);
            Assert.False(File.Exists(capturedScriptPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SlotTimerUseCases_DisposeAndStopDoNotThrowObjectDisposedException()
    {
        var useCases = new SlotTimerUseCases(new NoopToastPort());
        useCases.StartTimer(SlotKey.Numpad1, TimeSpan.FromSeconds(10));
        useCases.Dispose();

        // 해제 후 호출해도 안전해야 한다.
        useCases.StopTimer(SlotKey.Numpad1);
        useCases.Dispose();
    }

    [Fact]
    public void FileLogger_LogsFullExceptionDetailsSafelyUnderConcurrency()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-log-test-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppStoragePaths(tempRoot);
            var logger = new FileLogger(paths);

            Parallel.For(0, 12, i =>
            {
                try
                {
                    throw new InvalidOperationException($"boom-{i}", new ArgumentException("inner-cause"));
                }
                catch (Exception ex)
                {
                    logger.Log($"concurrent-{i}", ex);
                }
            });

            var logPath = Path.Combine(paths.LogsPath, "app.log");
            Assert.True(File.Exists(logPath));
            var content = File.ReadAllText(logPath);
            Assert.Contains("inner-cause", content);
            Assert.Contains(nameof(FileLogger_LogsFullExceptionDetailsSafelyUnderConcurrency), content);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class FakeClipboardAdapter(Action<string> onSetText, Action<IDataObject> onSetDataObject)
        : IClipboardAdapter
    {
        private readonly IDataObject _backup = new DataObject("original");

        public IDataObject? GetDataObject() => _backup;

        public void SetText(string text) => onSetText(text);

        public void SetDataObject(IDataObject dataObject) => onSetDataObject(dataObject);

        public void SetFileDropList(string filePath) => onSetText(filePath);
    }

    private sealed class FakeKeyboardAdapter : IWin32KeyboardInputAdapter
    {
        public bool SendCtrlV() => true;

        public bool SendCtrlShiftV() => true;
    }

    private sealed class FakeFocusAdapter : IWin32WindowFocusAdapter
    {
        public IntPtr GetForegroundWindow() => new(1234);

        public bool TryActivate(IntPtr windowHandle) => true;
    }

    private sealed class NoopToastPort : IToastNotificationPort
    {
        public void ShowToast(string title, string message)
        {
        }

        public void PlayCompletionSound()
        {
        }
    }
}
