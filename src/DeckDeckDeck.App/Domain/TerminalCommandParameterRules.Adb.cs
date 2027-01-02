// 역할: 무선 ADB 연결·페어링 명령어 판별, IP/포트/페어링 코드 검증 및 명령 조합 규칙을 담당합니다.
using System.Text.RegularExpressions;

namespace DeckDeckDeck.App.Domain;

public static partial class TerminalCommandParameterRules
{
    public const string AdbIpParameterName = "IP";
    public const string AdbPortParameterName = "Port";
    public const string AdbPairCodeParameterName = "PairCode";

    public const string AdbWirelessPowerShellExample =
        @"& ""$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"" connect {{IP}}:{{Port}}";

    public const string AdbPairPowerShellExample =
        @"& ""$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"" pair {{IP}}:{{Port}} {{PairCode}}";

    public const string EmptyAdbIpMessage = "ADB IP 주소를 입력해 주세요.";
    public const string InvalidAdbIpMessage = "IP는 숫자와 점(.)만 입력해 주세요. 예: 10.42.17.83";
    public const string EmptyAdbPortMessage = "포트를 입력해 주세요.";
    public const string InvalidAdbPortMessage = "포트는 1~65535 사이 숫자만 입력해 주세요.";
    public const string EmptyAdbPairCodeMessage = "6자리 페어링 코드를 입력해 주세요.";
    public const string InvalidAdbPairCodeMessage = "페어링 코드는 6자리 숫자여야 합니다.";

    public static bool IsAdbWirelessConnectCommand(string? command) =>
        !string.IsNullOrWhiteSpace(command)
        && ExtractParameterNames(command).Contains(AdbPortParameterName, StringComparer.Ordinal)
        && command.Contains("adb", StringComparison.OrdinalIgnoreCase)
        && command.Contains("connect", StringComparison.OrdinalIgnoreCase);

    public static bool IsAdbWirelessPairCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var parameters = ExtractParameterNames(command);
        var hasAdbParameter = parameters.Contains(AdbPortParameterName, StringComparer.Ordinal)
            || parameters.Contains(AdbPairCodeParameterName, StringComparer.Ordinal);

        return hasAdbParameter
            && command.Contains("adb", StringComparison.OrdinalIgnoreCase)
            && command.Contains("pair", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAdbWirelessCommand(string? command) =>
        IsAdbWirelessConnectCommand(command) || IsAdbWirelessPairCommand(command);

    public static bool TryNormalizeAdbIp(
        string? ip,
        out string normalizedIp,
        out string? errorMessage)
    {
        normalizedIp = (ip ?? string.Empty).Trim();
        if (normalizedIp.Length == 0)
        {
            errorMessage = EmptyAdbIpMessage;
            return false;
        }

        if (!Ipv4LikeRegex().IsMatch(normalizedIp))
        {
            errorMessage = InvalidAdbIpMessage;
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static bool TryNormalizeAdbPort(
        string? port,
        out string normalizedPort,
        out string? errorMessage)
    {
        normalizedPort = (port ?? string.Empty).Trim();
        if (normalizedPort.Length == 0)
        {
            errorMessage = EmptyAdbPortMessage;
            return false;
        }

        if (!int.TryParse(normalizedPort, out var portNumber)
            || portNumber is < 1 or > 65535)
        {
            errorMessage = InvalidAdbPortMessage;
            return false;
        }

        normalizedPort = portNumber.ToString();
        errorMessage = null;
        return true;
    }

    public static bool TryNormalizeAdbEndpoint(
        string? ip,
        string? port,
        out string normalizedIp,
        out string normalizedPort,
        out string? errorMessage)
    {
        if (!TryNormalizeAdbIp(ip, out normalizedIp, out errorMessage))
        {
            normalizedPort = string.Empty;
            return false;
        }

        return TryNormalizeAdbPort(port, out normalizedPort, out errorMessage);
    }

    public static bool TryNormalizeAdbPairCode(
        string? pairCode,
        out string normalizedCode,
        out string? errorMessage)
    {
        var cleaned = (pairCode ?? string.Empty)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (cleaned.Length == 0)
        {
            normalizedCode = string.Empty;
            errorMessage = EmptyAdbPairCodeMessage;
            return false;
        }

        if (cleaned.Length != 6 || !cleaned.All(c => c is >= '0' and <= '9'))
        {
            normalizedCode = string.Empty;
            errorMessage = InvalidAdbPairCodeMessage;
            return false;
        }

        normalizedCode = cleaned;
        errorMessage = null;
        return true;
    }

    public static string BuildAdbPairCommand(
        string commandTemplate,
        string ip,
        string port,
        string pairCode)
    {
        if (string.IsNullOrWhiteSpace(commandTemplate))
        {
            return string.Empty;
        }

        var result = ConnectWordRegex().Replace(commandTemplate, "pair");
        var paramNames = ExtractParameterNames(result);

        if (paramNames.Contains(AdbPairCodeParameterName, StringComparer.OrdinalIgnoreCase))
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [AdbIpParameterName] = ip,
                [AdbPortParameterName] = port,
                [AdbPairCodeParameterName] = pairCode
            };
            return ApplyParameters(result, values);
        }

        if (AdbEndpointPlaceholderRegex().IsMatch(result))
        {
            result = AdbEndpointPlaceholderRegex().Replace(result, $"{ip}:{port} {pairCode}");
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [AdbIpParameterName] = ip,
                [AdbPortParameterName] = port
            };
            return ApplyParameters(result, values);
        }

        if (paramNames.Contains(AdbIpParameterName, StringComparer.OrdinalIgnoreCase)
            || paramNames.Contains(AdbPortParameterName, StringComparer.OrdinalIgnoreCase))
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [AdbIpParameterName] = ip,
                [AdbPortParameterName] = port
            };
            result = ApplyParameters(result, values);
        }

        if (!string.IsNullOrWhiteSpace(pairCode) && !result.Contains(pairCode, StringComparison.Ordinal))
        {
            result = $"{result} {pairCode}";
        }

        return result;
    }

    // Digits and dots only, at least one digit. Keeps input simple for wireless debugging.
    [GeneratedRegex(@"^\d+(?:\.\d+){0,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4LikeRegex();

    [GeneratedRegex(@"\bconnect\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectWordRegex();

    [GeneratedRegex(@"\{\{\s*IP\s*\}\}\s*:\s*\{\{\s*Port\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdbEndpointPlaceholderRegex();
}
