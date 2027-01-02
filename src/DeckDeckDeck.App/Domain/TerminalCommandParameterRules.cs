// 역할: 터미널 명령어 내 동적 입력 변수({{변수명}}) 추출·치환·추가·제거 규칙과 화면 끄기 명령 판별을 담당합니다.
using System.Text.RegularExpressions;

namespace DeckDeckDeck.App.Domain;

/// <summary>
/// Terminal command placeholders use <c>{{Name}}</c> syntax.
/// Names are taken as written (trimmed). First occurrence order is preserved.
/// </summary>
public static partial class TerminalCommandParameterRules
{
    public const string EmptyParameterNameMessage = "값 이름을 입력해 주세요.";
    public const string InvalidParameterNameMessage = "값 이름에는 { 또는 }를 넣을 수 없습니다.";
    public const string DuplicateParameterNameMessage = "이미 추가된 값 이름입니다.";

    public const string TurnOffDisplayCommand =
        @"(Add-Type '[DllImport(\""user32.dll\"")]public static extern int PostMessage(int hWnd,int hMsg,int wParam,int lParam);' -Name a -Passthru)::PostMessage(-1,0x0112,0xF170,2)";

    public static bool IsTurnOffDisplayCommand(string? command) =>
        !string.IsNullOrWhiteSpace(command)
        && command.Contains("0xF170", StringComparison.OrdinalIgnoreCase)
        && command.Contains("user32", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ExtractParameterNames(string? command) =>
        string.IsNullOrWhiteSpace(command) || IsBluetoothAudioCommand(command) || IsDefaultBrowserCommand(command)
            ? []
            : PlaceholderRegex().Matches(command)
                .Select(m => m.Groups[1].Value.Trim())
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

    public static string ApplyParameters(
        string command,
        IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(values);

        return PlaceholderRegex().Replace(command, match =>
        {
            var name = match.Groups[1].Value.Trim();
            if (name.Length == 0)
            {
                return match.Value;
            }

            return values.TryGetValue(name, out var value)
                ? value
                : match.Value;
        });
    }

    public static string FormatParameterToken(string name) => "{{" + name + "}}";

    public static bool TryNormalizeParameterName(
        string? name,
        out string normalized,
        out string? errorMessage)
    {
        normalized = (name ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            errorMessage = EmptyParameterNameMessage;
            return false;
        }

        if (normalized.Contains('{', StringComparison.Ordinal)
            || normalized.Contains('}', StringComparison.Ordinal))
        {
            errorMessage = InvalidParameterNameMessage;
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static bool TryAddParameter(
        string? command,
        string? name,
        out string updatedCommand,
        out string? errorMessage)
    {
        if (!TryNormalizeParameterName(name, out var normalized, out errorMessage))
        {
            updatedCommand = command ?? string.Empty;
            return false;
        }

        var current = command ?? string.Empty;
        if (ExtractParameterNames(current).Contains(normalized, StringComparer.Ordinal))
        {
            updatedCommand = current;
            errorMessage = DuplicateParameterNameMessage;
            return false;
        }

        var token = FormatParameterToken(normalized);
        updatedCommand = string.IsNullOrWhiteSpace(current)
            ? token
            : current.TrimEnd() + " " + token;
        errorMessage = null;
        return true;
    }

    public static string RemoveParameter(string? command, string? name)
    {
        if (string.IsNullOrEmpty(command)
            || !TryNormalizeParameterName(name, out var normalized, out _))
        {
            return command ?? string.Empty;
        }

        var removed = PlaceholderRegex().Replace(command, match =>
        {
            var matchName = match.Groups[1].Value.Trim();
            return string.Equals(matchName, normalized, StringComparison.Ordinal)
                ? string.Empty
                : match.Value;
        });

        return CollapseExtraWhitespace(removed);
    }

    private static string CollapseExtraWhitespace(string value) =>
        WhitespaceRegex().Replace(value, " ").Trim();

    [GeneratedRegex(@"\{\{([^{}]+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
