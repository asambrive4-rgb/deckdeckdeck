// 역할: 매핑된 단축키를 눌렀을 때 지정된 실행 동작이 예외 없이 수행되는지 검증하는 단위 테스트 모음입니다.
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;

public sealed class DirectHotkeyExecutionTests
{
    [Fact]
    public async Task DirectHotkeyExecutesStoredActionWithoutNavigating()
    {
        var services = CreateServices();
        var hotkey = services.HotkeyActionRepository.Create(CreatePasteAction(
            "Direct Paste",
            new HotkeyGesture(0x67, HotkeyModifiers.None),
            isEnabled: true,
            content: "Paste from hotkey"));
        var pasteService = new RecordingClipboardPasteGateway();
        var hidden = false;
        var viewModel = CreateMainViewModel(
            services,
            pasteService,
            () => new IntPtr(456),
            () => hidden = true);

        var registrations = viewModel.LoadActiveDirectHotkeys();
        await viewModel.ExecuteDirectHotkeyAsync(hotkey.Id);

        var registration = Assert.Single(registrations);
        Assert.Equal(hotkey.Id, registration.HotkeyActionId);
        Assert.Equal(0x67u, registration.Gesture.VirtualKey);
        var call = Assert.Single(pasteService.Calls);
        Assert.Equal("Paste from hotkey", call.Action.Content);
        Assert.Equal(new IntPtr(456), call.TargetWindowHandle);
        Assert.True(hidden);
        Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
    }

    [Fact]
    public async Task DisabledDirectHotkeyDoesNotRegisterOrExecute()
    {
        var services = CreateServices();
        var hotkey = services.HotkeyActionRepository.Create(CreatePasteAction(
            "Disabled Paste",
            new HotkeyGesture(0x67, HotkeyModifiers.None),
            isEnabled: false,
            content: "Do not paste"));
        var pasteService = new RecordingClipboardPasteGateway();
        var viewModel = CreateMainViewModel(
            services,
            pasteService,
            () => new IntPtr(456),
            () => { });

        var registrations = viewModel.LoadActiveDirectHotkeys();
        await viewModel.ExecuteDirectHotkeyAsync(hotkey.Id);

        Assert.Empty(registrations);
        Assert.Empty(pasteService.Calls);
    }

    [Fact]
    public async Task DirectHotkeyExecutesFilePasteAgainstCapturedWindow()
    {
        var services = CreateServices();
        var hotkey = services.HotkeyActionRepository.Create(new HotkeyActionSaveData(
            "Paste notes",
            new HotkeyGesture(0x67, HotkeyModifiers.None),
            IsEnabled: true,
            Content: string.Empty,
            Description: null,
            ImagePath: null,
            ThumbnailPath: null,
            SnippetActionType.LaunchFile,
            LaunchPath: @"C:\notes\memo.md",
            SlotImageMode.Auto,
            AutoIcon: null,
            LaunchUrl: null,
            SnippetMediaProvider.System,
            SnippetMediaCommand.PlayPause,
            FileActionMode: FileActionMode.Paste));
        var filePasteService = new RecordingFilePasteGateway();
        var viewModel = CreateMainViewModel(
            services,
            getPasteTargetWindowHandle: () => new IntPtr(456),
            hideWindowAfterPaste: () => { },
            filePasteService: filePasteService);

        await viewModel.ExecuteDirectHotkeyAsync(hotkey.Id);

        var call = Assert.Single(filePasteService.Calls);
        Assert.Equal(@"C:\notes\memo.md", call.FilePath);
        Assert.Equal(new IntPtr(456), call.TargetWindowHandle);
        Assert.Contains("파일 붙여넣기 요청됨", viewModel.StatusMessage);
    }

    [Fact]
    public async Task DirectHotkeyIgnoresSecondActionWhileFirstActionIsRunning()
    {
        var services = CreateServices();
        var firstHotkey = services.HotkeyActionRepository.Create(CreatePasteAction(
            "First Direct Paste",
            new HotkeyGesture(0x67, HotkeyModifiers.None),
            isEnabled: true,
            content: "First paste"));
        var secondHotkey = services.HotkeyActionRepository.Create(CreatePasteAction(
            "Second Direct Paste",
            new HotkeyGesture(0x68, HotkeyModifiers.None),
            isEnabled: true,
            content: "Second paste"));
        var pasteService = new BlockingClipboardPasteGateway();
        var viewModel = CreateMainViewModel(
            services,
            pasteService,
            () => new IntPtr(456),
            () => { });

        var firstTask = viewModel.ExecuteDirectHotkeyAsync(firstHotkey.Id);
        await pasteService.Started;

        await viewModel.ExecuteDirectHotkeyAsync(secondHotkey.Id);

        var call = Assert.Single(pasteService.Calls);
        Assert.Equal("First paste", call.Action.Content);
        Assert.Equal("이미 실행 중인 작업이 있습니다.", viewModel.StatusMessage);

        pasteService.Complete();
        await firstTask;
    }

    [Fact]
    public async Task DirectHotkeyAllowsIndependentMediaActionWhilePasteIsRunning()
    {
        var services = CreateServices();
        var pasteHotkey = services.HotkeyActionRepository.Create(CreatePasteAction(
            "Blocking Paste",
            new HotkeyGesture(0x67, HotkeyModifiers.None),
            isEnabled: true,
            content: "First paste"));
        var mediaHotkey = services.HotkeyActionRepository.Create(new HotkeyActionSaveData(
            "Media Next",
            new HotkeyGesture(0x68, HotkeyModifiers.None),
            IsEnabled: true,
            Content: string.Empty,
            Description: null,
            ImagePath: null,
            ThumbnailPath: null,
            SnippetActionType.MediaAction,
            LaunchPath: string.Empty,
            SlotImageMode.Auto,
            AutoIcon: null,
            LaunchUrl: null,
            SnippetMediaProvider.System,
            SnippetMediaCommand.NextTrack));
        var pasteService = new BlockingClipboardPasteGateway();
        var mediaGateway = new RecordingSystemMediaActionGatewayAdapter();
        var viewModel = CreateMainViewModel(
            services,
            pasteService,
            () => new IntPtr(456),
            () => { },
            mediaActionService: mediaGateway);

        var firstTask = viewModel.ExecuteDirectHotkeyAsync(pasteHotkey.Id);
        await pasteService.Started;

        await viewModel.ExecuteDirectHotkeyAsync(mediaHotkey.Id);

        Assert.Single(mediaGateway.Commands, SnippetMediaCommand.NextTrack);

        pasteService.Complete();
        await firstTask;
    }

    private static HotkeyActionSaveData CreatePasteAction(
        string title,
        HotkeyGesture gesture,
        bool isEnabled,
        string content)
    {
        return new HotkeyActionSaveData(
            title,
            gesture,
            isEnabled,
            content,
            Description: null,
            ImagePath: null,
            ThumbnailPath: null,
            SnippetActionType.PasteText,
            LaunchPath: string.Empty,
            SlotImageMode.Auto,
            AutoIcon: null,
            LaunchUrl: null,
            SnippetMediaProvider.System,
            SnippetMediaCommand.PlayPause,
            PasteShortcutMode.CtrlV,
            TerminalCommand: string.Empty,
            SnippetTerminalShell.Cmd,
            RunAsAdministrator: false);
    }
}
