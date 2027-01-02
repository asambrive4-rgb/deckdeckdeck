// 역할: 블루투스 기기 연결 및 해제 진행 상태와 완료 결과를 공용 FloatingSnackbarWindow로 화면에 표시합니다.
using System.Windows;
using System.Windows.Threading;
using DeckDeckDeck.App.Domain;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal interface IBluetoothActionFeedbackNotifier
{
    void NotifyStarting(BluetoothAudioActionKind action, string deviceDisplayName);

    void NotifyVerifying(BluetoothAudioActionKind action, string deviceDisplayName)
    {
    }

    void NotifyCompleted(BluetoothAudioActionKind action, string deviceDisplayName, bool succeeded);

    void NotifyCompleted(
        BluetoothAudioActionKind action,
        string deviceDisplayName,
        bool succeeded,
        string? detailMessage) =>
        NotifyCompleted(action, deviceDisplayName, succeeded);
}

internal sealed class WpfBluetoothActionSnackbarNotifier : IBluetoothActionFeedbackNotifier
{
    private readonly Dispatcher? _dispatcher;
    private FloatingSnackbarWindow? _window;

    public WpfBluetoothActionSnackbarNotifier(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher;
    }

    public void NotifyStarting(BluetoothAudioActionKind action, string deviceDisplayName)
    {
        var actionText = action == BluetoothAudioActionKind.Connect ? "연결 중..." : "연결 해제 중...";
        var subtitle = action == BluetoothAudioActionKind.Connect
            ? "블루투스 오디오 연결 요청 중"
            : "블루투스 오디오 연결 해제 요청 중";

        ShowSnackbar(
            badgeText: "BT •••",
            tone: SnackbarTone.Info,
            title: $"{deviceDisplayName} {actionText}",
            subtitle: subtitle,
            autoHideAfter: TimeSpan.FromSeconds(18));
    }

    public void NotifyVerifying(BluetoothAudioActionKind action, string deviceDisplayName)
    {
        var actionText = action == BluetoothAudioActionKind.Connect ? "연결 확인 중..." : "해제 확인 중...";
        var subtitle = action == BluetoothAudioActionKind.Connect
            ? "실제 오디오 활성 상태를 확인하고 있습니다"
            : "실제 연결 해제 상태를 확인하고 있습니다";

        ShowSnackbar(
            badgeText: "BT •••",
            tone: SnackbarTone.Info,
            title: $"{deviceDisplayName} {actionText}",
            subtitle: subtitle,
            autoHideAfter: TimeSpan.FromSeconds(18));
    }

    public void NotifyCompleted(BluetoothAudioActionKind action, string deviceDisplayName, bool succeeded) =>
        NotifyCompleted(action, deviceDisplayName, succeeded, detailMessage: null);

    public void NotifyCompleted(
        BluetoothAudioActionKind action,
        string deviceDisplayName,
        bool succeeded,
        string? detailMessage)
    {
        if (succeeded)
        {
            var actionText = action == BluetoothAudioActionKind.Connect ? "연결됨" : "연결 해제됨";
            var subtitle = !string.IsNullOrWhiteSpace(detailMessage)
                ? detailMessage
                : action == BluetoothAudioActionKind.Connect
                    ? "오디오 기기가 연결되었습니다"
                    : "오디오 기기 연결이 해제되었습니다";

            ShowSnackbar(
                badgeText: "BT ✓",
                tone: SnackbarTone.Success,
                title: $"{deviceDisplayName} {actionText}",
                subtitle: subtitle,
                autoHideAfter: TimeSpan.FromMilliseconds(1800));
            return;
        }

        var failedActionText = action == BluetoothAudioActionKind.Connect ? "연결 실패" : "연결 해제 실패";
        var failedSubtitle = !string.IsNullOrWhiteSpace(detailMessage)
            ? detailMessage
            : "기기 전원 및 페어링 상태를 확인해 주세요";

        ShowSnackbar(
            badgeText: "BT !",
            tone: SnackbarTone.Alert,
            title: $"{deviceDisplayName} {failedActionText}",
            subtitle: failedSubtitle,
            autoHideAfter: TimeSpan.FromMilliseconds(3200));
    }

    private void ShowSnackbar(
        string badgeText,
        SnackbarTone tone,
        string title,
        string subtitle,
        TimeSpan autoHideAfter)
    {
        if (_dispatcher is null || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                EnsureWindow().ShowContent(
                    badgeText: badgeText,
                    tone: tone,
                    title: title,
                    subtitle: subtitle,
                    anchor: SnackbarAnchor.BottomCenter,
                    dismissOnClick: true,
                    autoHideAfter: autoHideAfter);
            }
            catch
            {
                // Suppress UI exceptions during unexpected WPF teardown
            }
        });
    }

    private FloatingSnackbarWindow EnsureWindow()
    {
        if (_window is not null)
        {
            return _window;
        }

        _window = new FloatingSnackbarWindow();
        _window.Closed += (_, _) => _window = null;
        return _window;
    }
}
