// 역할: 기본 브라우저 전환 프리셋 목록, 명령어 생성 및 파싱 규칙을 담당합니다.
namespace DeckDeckDeck.App.Domain;

public sealed record DefaultBrowserPreset(
    string Key,
    string SearchName,
    string Label);

public static partial class TerminalCommandParameterRules
{
    public const string DefaultBrowserCommandPrefix = "default-browser";

    public static readonly IReadOnlyList<DefaultBrowserPreset> DefaultBrowserPresets =
    [
        new("chrome", "Google Chrome", "Google Chrome (크롬)"),
        new("edge", "Microsoft Edge", "Microsoft Edge (엣지)"),
        new("firefox", "Firefox", "Firefox (파이어폭스)"),
        new("brave", "Brave", "Brave (브레이브)"),
        new("whale", "Whale", "Whale (네이버 웨일)"),
        new("vivaldi", "Vivaldi", "Vivaldi (비발디)"),
        new("opera", "Opera", "Opera (오페라)")
    ];

    public static string BuildDefaultBrowserCommand(string? browserKey)
    {
        var preset = FindDefaultBrowserPreset(browserKey) ?? DefaultBrowserPresets[0];
        return $"{DefaultBrowserCommandPrefix} {preset.Key}";
    }

    public static DefaultBrowserPreset? FindDefaultBrowserPreset(string? keyOrName)
    {
        if (string.IsNullOrWhiteSpace(keyOrName))
        {
            return null;
        }

        var normalized = keyOrName.Trim();
        return DefaultBrowserPresets.FirstOrDefault(p =>
            string.Equals(p.Key, normalized, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.SearchName, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsDefaultBrowserCommand(string? command) =>
        TryParseDefaultBrowserCommand(command, out _, allowEmptyTarget: true);

    public static bool TryParseDefaultBrowserCommand(
        string? command,
        out DefaultBrowserPreset preset,
        bool allowEmptyTarget = false)
    {
        preset = DefaultBrowserPresets[0];
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var trimmed = command.Trim();
        if (!trimmed.StartsWith(DefaultBrowserCommandPrefix, StringComparison.OrdinalIgnoreCase)
            || (trimmed.Length > DefaultBrowserCommandPrefix.Length && !char.IsWhiteSpace(trimmed[DefaultBrowserCommandPrefix.Length])))
        {
            return false;
        }

        var rest = trimmed[DefaultBrowserCommandPrefix.Length..].Trim();
        if (rest.Length == 0)
        {
            return allowEmptyTarget;
        }

        var matched = FindDefaultBrowserPreset(rest);
        if (matched is null)
        {
            return false;
        }

        preset = matched;
        return true;
    }
}
