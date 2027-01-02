// 역할: 활성 모니터 모서리에 키보드 포커스를 빼앗지 않는(WS_EX_NOACTIVATE) Bibata 스타일 알림 토스트 팝업을 표시합니다.
using System.Media;
using System.Windows;
using System.Windows.Threading;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class WpfToastNotificationGateway : IToastNotificationPort
{
    private readonly Dispatcher _dispatcher;

    public WpfToastNotificationGateway(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public void ShowToast(string title, string message)
    {
        if (_dispatcher.HasShutdownStarted)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                var window = new FloatingSnackbarWindow();
                window.ShowContent(
                    badgeText: "알림",
                    tone: SnackbarTone.Info,
                    title: title,
                    subtitle: message,
                    anchor: SnackbarAnchor.BottomRight,
                    dismissOnClick: true,
                    autoHideAfter: TimeSpan.FromSeconds(2.5),
                    closeOnHide: true);
            }
            catch
            {
            }
        });
    }

    public void PlayCompletionSound()
    {
        try
        {
            SystemSounds.Asterisk.Play();
        }
        catch
        {
        }
    }
}
