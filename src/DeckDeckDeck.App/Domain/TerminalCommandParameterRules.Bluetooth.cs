// 역할: 블루투스 오디오 연결/해제 명령어와 레거시 btcom 스크립트 파싱·MAC 주소 정규화 규칙을 담당합니다.
using System.Text.RegularExpressions;

namespace DeckDeckDeck.App.Domain;

public enum BluetoothAudioActionKind
{
    Connect,
    Disconnect
}

public sealed record BluetoothAudioCommand(
    BluetoothAudioActionKind Action,
    string Target);

public static partial class TerminalCommandParameterRules
{
    public const string BluetoothAudioCommandPrefix = "bt-audio";

    public static string BuildBluetoothAudioCommand(BluetoothAudioActionKind action, string? target)
    {
        var verb = action == BluetoothAudioActionKind.Disconnect ? "disconnect" : "connect";
        var normalizedTarget = NormalizeBluetoothTarget(target);
        return string.IsNullOrWhiteSpace(normalizedTarget)
            ? $"{BluetoothAudioCommandPrefix} {verb}"
            : $"{BluetoothAudioCommandPrefix} {verb} {normalizedTarget}";
    }

    public static string NormalizeBluetoothTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return string.Empty;
        }

        var trimmed = target.Trim().Trim('"').Trim();
        return TryParseBluetoothMacAddress(trimmed, out var mac)
            ? FormatBluetoothMacAddress(mac)
            : trimmed;
    }

    public static bool TryParseBluetoothMacAddress(string? text, out ulong address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var clean = text.Trim().Trim('"')
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        if (clean.Length != 12)
        {
            return false;
        }

        return ulong.TryParse(
            clean,
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,
            out address);
    }

    public static string FormatBluetoothMacAddress(ulong address) =>
        $"{(address >> 40) & 0xFF:X2}:{(address >> 32) & 0xFF:X2}:{(address >> 24) & 0xFF:X2}:{(address >> 16) & 0xFF:X2}:{(address >> 8) & 0xFF:X2}:{address & 0xFF:X2}";

    public static bool IsBluetoothAudioCommand(string? command) =>
        TryParseBluetoothAudioCommand(command, out _);

    public static bool TryParseBluetoothAudioCommand(string? command, out BluetoothAudioCommand parsed) =>
        TryParseBluetoothAudioCommand(command, out parsed, allowEmptyTarget: false);

    public static bool TryParseBluetoothAudioCommand(
        string? command,
        out BluetoothAudioCommand parsed,
        bool allowEmptyTarget)
    {
        parsed = new BluetoothAudioCommand(BluetoothAudioActionKind.Connect, string.Empty);
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var trimmed = command.Trim();

        // 1) 신규 표준 명령 (bt-audio [connect|on|disconnect|off] [target])
        if (trimmed.StartsWith(BluetoothAudioCommandPrefix, StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length == BluetoothAudioCommandPrefix.Length || char.IsWhiteSpace(trimmed[BluetoothAudioCommandPrefix.Length])))
        {
            var rest = trimmed[BluetoothAudioCommandPrefix.Length..].TrimStart();
            if (rest.Length == 0)
            {
                return false;
            }

            var firstSpace = rest.IndexOfAny([' ', '\t']);
            var actionToken = firstSpace < 0 ? rest : rest[..firstSpace].Trim();
            var targetPart = firstSpace < 0 ? string.Empty : rest[firstSpace..].Trim();

            BluetoothAudioActionKind action;
            if (string.Equals(actionToken, "connect", StringComparison.OrdinalIgnoreCase)
                || string.Equals(actionToken, "on", StringComparison.OrdinalIgnoreCase))
            {
                action = BluetoothAudioActionKind.Connect;
            }
            else if (string.Equals(actionToken, "disconnect", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(actionToken, "off", StringComparison.OrdinalIgnoreCase))
            {
                action = BluetoothAudioActionKind.Disconnect;
            }
            else
            {
                return false;
            }

            var normalizedTarget = NormalizeBluetoothTarget(targetPart);
            if (!allowEmptyTarget && string.IsNullOrWhiteSpace(normalizedTarget))
            {
                return false;
            }

            parsed = new BluetoothAudioCommand(action, normalizedTarget);
            return true;
        }

        // 2) 레거시 btcom 스크립트 파싱
        if (trimmed.Contains("btcom", StringComparison.OrdinalIgnoreCase)
            && trimmed.Contains("110b", StringComparison.OrdinalIgnoreCase))
        {
            var macMatch = BluetoothMacAddressRegex().Match(trimmed);
            if (!macMatch.Success || !TryParseBluetoothMacAddress(macMatch.Value, out var macAddress))
            {
                return false;
            }

            var lines = trimmed.Split(['\r', '\n', '&'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            BluetoothAudioActionKind? detectedAction = null;

            foreach (var line in lines)
            {
                if (!line.Contains("110b", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (BtcomConnectFlagRegex().IsMatch(line))
                {
                    detectedAction = BluetoothAudioActionKind.Connect;
                }
                else if (BtcomDisconnectFlagRegex().IsMatch(line))
                {
                    detectedAction = BluetoothAudioActionKind.Disconnect;
                }
            }

            if (detectedAction is null)
            {
                return false;
            }

            parsed = new BluetoothAudioCommand(detectedAction.Value, FormatBluetoothMacAddress(macAddress));
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"\b[0-9A-Fa-f]{2}(?:[:-][0-9A-Fa-f]{2}){5}\b|\b[0-9A-Fa-f]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex BluetoothMacAddressRegex();

    [GeneratedRegex(@"(?i)(?:^|\s)-c(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BtcomConnectFlagRegex();

    [GeneratedRegex(@"(?i)(?:^|\s)-r(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BtcomDisconnectFlagRegex();
}
