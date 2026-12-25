// 역할: 선택한 브라우저 이름을 클립보드에 복사하고 Windows 기본 앱 설정 창을 열어 기본 브라우저를 빠르게 전환하도록 돕습니다.
using System.Diagnostics;
using System.Windows;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class DefaultBrowserGatewayAdapter : IDefaultBrowserGateway
{
    private const string DefaultAppsSettingsUri = "ms-settings:defaultapps";
    private readonly Action<string> _copyToClipboard;
    private readonly Func<ProcessStartInfo, Process?> _startProcess;

    public DefaultBrowserGatewayAdapter()
        : this(CopyTextToClipboard, Process.Start)
    {
    }

    internal DefaultBrowserGatewayAdapter(
        Action<string> copyToClipboard,
        Func<ProcessStartInfo, Process?> startProcess)
    {
        _copyToClipboard = copyToClipboard;
        _startProcess = startProcess;
    }

    public bool TryOpenDefaultBrowserSettings(DefaultBrowserPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        try
        {
            _copyToClipboard(preset.SearchName);
        }
        catch
        {
            // Clipboard failure should not block opening the Windows Default Apps settings page.
        }

        try
        {
            using var process = _startProcess(new ProcessStartInfo
            {
                FileName = DefaultAppsSettingsUri,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void CopyTextToClipboard(string text)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => Clipboard.SetText(text));
            return;
        }

        Clipboard.SetText(text);
    }
}
