// 역할: 기본 브라우저 설정 전환 프리셋의 명령 파싱·생성, 분류, 게이트웨이 및 실행 유스케이스 동작을 검증합니다.
using System.Diagnostics;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Tests;

public sealed class DefaultBrowserFeatureTests
{
    [Theory]
    [InlineData("chrome", "default-browser chrome", "Google Chrome")]
    [InlineData("edge", "default-browser edge", "Microsoft Edge")]
    [InlineData("firefox", "default-browser firefox", "Firefox")]
    [InlineData("whale", "default-browser whale", "Whale")]
    public void BuildAndParseDefaultBrowserCommand_RoundTripsKnownBrowsers(
        string key,
        string expectedCommand,
        string expectedSearchName)
    {
        var built = TerminalCommandParameterRules.BuildDefaultBrowserCommand(key);
        Assert.Equal(expectedCommand, built);

        var parsed = TerminalCommandParameterRules.TryParseDefaultBrowserCommand(built, out var preset);
        Assert.True(parsed);
        Assert.Equal(key, preset.Key);
        Assert.Equal(expectedSearchName, preset.SearchName);
        Assert.True(TerminalCommandParameterRules.IsDefaultBrowserCommand(built));
        Assert.Empty(TerminalCommandParameterRules.ExtractParameterNames(built));
    }

    [Fact]
    public void TryParseDefaultBrowserCommand_RejectsUnknownBrowser()
    {
        Assert.False(TerminalCommandParameterRules.TryParseDefaultBrowserCommand("default-browser netscape", out _));
        Assert.False(TerminalCommandParameterRules.TryParseDefaultBrowserCommand("echo hello", out _));
    }

    [Fact]
    public void ExecutableActionTypeCatalog_ClassifiesDefaultBrowserAsSystemUtility()
    {
        var command = TerminalCommandParameterRules.BuildDefaultBrowserCommand("chrome");
        var panel = ExecutableActionTypeCatalog.GetEditorPanel(SnippetActionType.TerminalCommand, terminalCommand: command);
        var label = ExecutableActionTypeCatalog.GetDisplayLabel(SnippetActionType.TerminalCommand, terminalCommand: command);

        Assert.Equal(ActionEditorPanel.SystemUtility, panel);
        Assert.Equal("시스템·편의 · 기본 브라우저", label);
        Assert.True(ExecutableActionTypeCatalog.IsPresetTerminalCommand(command));
    }

    [Fact]
    public void DefaultBrowserGatewayAdapter_CopiesSearchNameAndOpensDefaultApps()
    {
        string? copied = null;
        ProcessStartInfo? startedInfo = null;

        var adapter = new DefaultBrowserGatewayAdapter(
            copyToClipboard: text => copied = text,
            startProcess: info =>
            {
                startedInfo = info;
                return null;
            });

        var preset = TerminalCommandParameterRules.FindDefaultBrowserPreset("firefox")!;
        var ok = adapter.TryOpenDefaultBrowserSettings(preset);

        Assert.True(ok);
        Assert.Equal("Firefox", copied);
        Assert.NotNull(startedInfo);
        Assert.Equal("ms-settings:defaultapps", startedInfo!.FileName);
        Assert.True(startedInfo.UseShellExecute);
    }

    [Fact]
    public async Task ExecuteSnippetActionUseCase_ExecutesDefaultBrowserGateway()
    {
        DefaultBrowserPreset? receivedPreset = null;
        var useCase = new ExecuteSnippetActionUseCase(
            new NoopClipboardPasteGateway(),
            new NoopFileLaunchGateway(),
            new NoopUrlLaunchGateway(),
            new NoopMediaActionGateway(),
            new NoopSpotifyMediaActionGateway(),
            new NoopTerminalCommandGateway(),
            new NoopFilePasteGateway(),
            new NoopDialogAdapter(),
            defaultBrowserGateway: new FakeDefaultBrowserGateway(p =>
            {
                receivedPreset = p;
                return true;
            }));

        var action = ExecutableAction.FromSnippet(new Snippet
        {
            Title = "기본 브라우저 · Chrome",
            ActionType = SnippetActionType.TerminalCommand,
            TerminalCommand = TerminalCommandParameterRules.BuildDefaultBrowserCommand("chrome"),
            TerminalShell = SnippetTerminalShell.Cmd
        });

        var result = await useCase.ExecuteAsync(new ExecuteSnippetActionRequest(action, new AppSettings(), IntPtr.Zero));

        Assert.True(result.Succeeded);
        Assert.NotNull(receivedPreset);
        Assert.Equal("chrome", receivedPreset!.Key);
        Assert.Contains("Google Chrome", result.StatusMessage);
    }

    private sealed class FakeDefaultBrowserGateway(Func<DefaultBrowserPreset, bool> handler) : IDefaultBrowserGateway
    {
        public bool TryOpenDefaultBrowserSettings(DefaultBrowserPreset preset) => handler(preset);
    }

    private sealed class NoopClipboardPasteGateway : IClipboardPasteGateway
    {
        public Task<bool> PasteActionAsync(ExecutableAction action, IntPtr targetWindowHandle, AppSettings settings) => Task.FromResult(false);
    }

    private sealed class NoopFileLaunchGateway : IFileLaunchGateway
    {
        public bool TryLaunch(string path) => false;
    }

    private sealed class NoopUrlLaunchGateway : IUrlLaunchGateway
    {
        public bool TryLaunch(string url) => false;
    }

    private sealed class NoopMediaActionGateway : IMediaActionGateway
    {
        public bool TryExecute(SnippetMediaCommand command) => false;
    }

    private sealed class NoopSpotifyMediaActionGateway : ISpotifyMediaActionGateway
    {
        public Task<SpotifyMediaActionGatewayResult> TryExecuteAsync(SnippetMediaCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SpotifyMediaActionGatewayResult(false));
    }

    private sealed class NoopTerminalCommandGateway : ITerminalCommandGateway
    {
        public bool TryExecute(string command, SnippetTerminalShell shell, bool runAsAdministrator, bool openTerminalWindow = false, string? workingDirectory = null) => false;
    }

    private sealed class NoopFilePasteGateway : IFilePasteGateway
    {
        public Task<FilePasteGatewayResult> PasteFileAsync(string filePath, IntPtr targetWindowHandle, AppSettings settings) =>
            Task.FromResult(new FilePasteGatewayResult(FilePasteGatewayStatus.Failed));
    }

    private sealed class NoopDialogAdapter : IDialogAdapter
    {
        public bool Confirm(string title, string message) => false;
        public void ShowInformation(string title, string message) { }
        public string? SelectImageFile() => null;
        public string? SelectLaunchFile() => null;
        public string? SelectPasteFile() => null;
        public string? SelectLaunchFolder() => null;
        public string? SelectBackupFolder() => null;
        public string? SelectBackupZipFile() => null;
        public bool TryPromptTextInputs(string title, string message, IReadOnlyList<string> fieldNames, out IReadOnlyDictionary<string, string> values)
        {
            values = new Dictionary<string, string>();
            return false;
        }
        public bool TryPromptAdbPort(string title, string fixedIp, out string port)
        {
            port = string.Empty;
            return false;
        }
    }
}
