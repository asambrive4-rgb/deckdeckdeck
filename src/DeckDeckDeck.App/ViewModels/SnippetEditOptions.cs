// 역할: 스니펫 편집 화면의 콤보박스·선택 항목(전송 대상, Android 모듈, 미디어 명령, 붙여넣기 방식, 터미널 셸) 옵션 레코드를 정의합니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;

namespace DeckDeckDeck.App.ViewModels;

public sealed record SnippetTransferTargetContainer(
    Guid CategoryId,
    Guid? ParentSnippetId,
    string Label,
    IReadOnlyList<SnippetTransferTargetSlot> Slots);

public sealed record SnippetTransferTargetSlot(SlotKey SlotKey, string Label);

public sealed record AndroidAppModuleOption(string ModuleName, string DisplayLabel);

public sealed record SnippetMediaCommandOption(SnippetMediaCommand Command, string Label)
{
    public static IReadOnlyList<SnippetMediaCommandOption> SystemCommands { get; } =
    [
        new(SnippetMediaCommand.PlayPause, "재생/일시정지"),
        new(SnippetMediaCommand.PreviousTrack, "이전 곡"),
        new(SnippetMediaCommand.NextTrack, "다음 곡"),
        new(SnippetMediaCommand.Stop, "정지"),
        new(SnippetMediaCommand.Mute, "음소거"),
        new(SnippetMediaCommand.VolumeUp, "볼륨 증가"),
        new(SnippetMediaCommand.VolumeDown, "볼륨 감소")
    ];

    public static IReadOnlyList<SnippetMediaCommandOption> SpotifyCommands { get; } =
    [
        new(SnippetMediaCommand.PlayPause, "재생/일시정지"),
        new(SnippetMediaCommand.PreviousTrack, "이전 곡"),
        new(SnippetMediaCommand.NextTrack, "다음 곡"),
        new(SnippetMediaCommand.ToggleShuffle, "셔플 켜기/끄기"),
        new(SnippetMediaCommand.CycleRepeat, "반복 모드 변경"),
        new(SnippetMediaCommand.OpenSpotifyAndResume, "Spotify 앱 열고 재생 시도")
    ];

    public static IReadOnlyList<SnippetMediaCommandOption> All { get; } =
        SystemCommands.Concat(SpotifyCommands).DistinctBy(option => option.Command).ToList();

    public static IReadOnlyList<SnippetMediaCommandOption> ForProvider(SnippetMediaProvider provider) =>
        provider == SnippetMediaProvider.Spotify ? SpotifyCommands : SystemCommands;

    public static SnippetMediaCommand GetValidCommandForProvider(
        SnippetMediaProvider provider,
        SnippetMediaCommand command) =>
        MediaCommandRules.GetValidCommandForProvider(provider, command);
}

public sealed record PasteShortcutModeOption(PasteShortcutMode Mode, string Label)
{
    public static IReadOnlyList<PasteShortcutModeOption> All { get; } =
    [
        new(PasteShortcutMode.CtrlV, "기본 붙여넣기 (Ctrl+V)"),
        new(PasteShortcutMode.CtrlShiftV, "터미널 붙여넣기 (Ctrl+Shift+V)")
    ];
}

public sealed record TerminalShellOption(SnippetTerminalShell Shell, string Label)
{
    public static IReadOnlyList<TerminalShellOption> All { get; } =
    [
        new(SnippetTerminalShell.Cmd, "cmd"),
        new(SnippetTerminalShell.PowerShell, "PowerShell")
    ];
}

public sealed record SnippetMediaProviderOption(SnippetMediaProvider Provider, string Label)
{
    public static IReadOnlyList<SnippetMediaProviderOption> All { get; } =
    [
        new(SnippetMediaProvider.System, "Windows 기본 미디어 제어"),
        new(SnippetMediaProvider.Spotify, "Spotify")
    ];
}
