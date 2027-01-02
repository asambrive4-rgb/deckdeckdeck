// 역할: 환경설정 화면의 Spotify OAuth 연결·해제·복사 안내 마법사 상태와 비동기 취소 처리를 담당하는 하위 화면 모델입니다.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

public sealed partial class SpotifyConnectionSettingsViewModel : ObservableObject, IViewDeactivationHandler
{
    private enum SpotifyCopyTarget
    {
        AppName,
        AppDescription,
        RedirectUri
    }

    private readonly ISpotifyConnectionUseCase _spotifyConnectionUseCase;
    private readonly IClipboardTextWriter _clipboardService;
    private readonly Action<string> _showStatus;
    private readonly Action<string> _setErrorMessage;
    private readonly IAppLogger? _loggingService;
    private CancellationTokenSource? _spotifyConnectionCts;
    private bool _isDeactivated;

    [ObservableProperty]
    private string _spotifyConnectionStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpotifyDisconnected))]
    [NotifyPropertyChangedFor(nameof(ShowSpotifyConnectButton))]
    [NotifyPropertyChangedFor(nameof(ShowSpotifyConnectedActions))]
    private bool _isSpotifyConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSpotifyConnectButton))]
    private bool _showSpotifyConnectionFields;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotSpotifyConnectionBusy))]
    [NotifyCanExecuteChangedFor(nameof(StartSpotifyConnectionCommand))]
    private bool _isSpotifyConnectionBusy;

    [ObservableProperty]
    private string _spotifyClientIdInput = string.Empty;

    public SpotifyConnectionSettingsViewModel(
        ISpotifyConnectionUseCase spotifyConnectionUseCase,
        IClipboardTextWriter clipboardService,
        Action<string> showStatus,
        Action<string> setErrorMessage,
        IAppLogger? loggingService = null)
    {
        _spotifyConnectionUseCase = spotifyConnectionUseCase;
        _clipboardService = clipboardService;
        _showStatus = showStatus;
        _setErrorMessage = setErrorMessage;
        _loggingService = loggingService;

        RefreshConnectionState();
    }

    public bool IsSpotifyDisconnected => !IsSpotifyConnected;

    public bool ShowSpotifyConnectButton => IsSpotifyDisconnected && !ShowSpotifyConnectionFields;

    public bool ShowSpotifyConnectedActions => IsSpotifyConnected;

    public bool IsNotSpotifyConnectionBusy => !IsSpotifyConnectionBusy;

    public string SpotifyRedirectUri => _spotifyConnectionUseCase.RedirectUri;

    public string SpotifyClientIdHelp =>
        "Client Secret은 입력하지 않습니다. Spotify Developer Dashboard에서 Client ID만 복사해 주세요.";

    public string SpotifySetupIntro =>
        "Spotify 비밀번호나 Client Secret은 입력하지 않습니다. Dashboard에서 앱을 만들고 Client ID만 복사해 연결합니다.";

    public string SpotifyAppNameExample => "DeckDeckDeck Local";

    public string SpotifyAppDescriptionExample => "Local Spotify control app for personal playback";

    public string SpotifyRedirectUriHelp =>
        "Redirect URI는 Spotify 로그인이 끝난 뒤 DeckDeckDeck으로 돌아오기 위한 주소입니다. 아래 값을 그대로 등록해 주세요.";

    public string SpotifyTroubleshootingText =>
        "연결이 안 되면 Redirect URI가 한 글자도 틀리지 않았는지, Client ID를 제대로 복사했는지, Spotify 앱에서 음악을 한 번 재생했는지 확인해 주세요. 재생 제어는 Spotify Premium 계정이 필요할 수 있습니다.";

    public void OnDeactivated()
    {
        _isDeactivated = true;
        SettingsViewModel.CancelAndDispose(ref _spotifyConnectionCts);
    }

    [RelayCommand]
    private void ShowSpotifyConnectionFieldsAction()
    {
        SpotifyClientIdInput = _spotifyConnectionUseCase.GetSavedClientId();
        ShowSpotifyConnectionFields = true;
        _setErrorMessage(string.Empty);
    }

    [RelayCommand]
    private void OpenSpotifyDeveloperDashboard()
    {
        try
        {
            if (!_spotifyConnectionUseCase.OpenDashboard())
            {
                _setErrorMessage("Spotify Developer Dashboard를 열지 못했습니다.");
            }
        }
        catch (Exception ex)
        {
            _setErrorMessage("Spotify Developer Dashboard를 열지 못했습니다.");
            _loggingService?.Log("Spotify Developer Dashboard launch failed.", ex);
        }
    }

    [RelayCommand]
    private void CopySpotifyAppNameExample() => CopySpotifyProperty(SpotifyCopyTarget.AppName);

    [RelayCommand]
    private void CopySpotifyAppDescriptionExample() => CopySpotifyProperty(SpotifyCopyTarget.AppDescription);

    [RelayCommand]
    private void CopySpotifyRedirectUri() => CopySpotifyProperty(SpotifyCopyTarget.RedirectUri);

    [RelayCommand(CanExecute = nameof(IsNotSpotifyConnectionBusy))]
    private async Task StartSpotifyConnectionAsync()
    {
        if (IsSpotifyConnectionBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SpotifyClientIdInput))
        {
            _setErrorMessage("Spotify Client ID를 입력해 주세요.");
            return;
        }

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _spotifyConnectionCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            IsSpotifyConnectionBusy = true;
            _setErrorMessage(string.Empty);
            var result = await _spotifyConnectionUseCase.ConnectAsync(SpotifyClientIdInput, cts.Token);
            if (_isDeactivated || cts.IsCancellationRequested)
            {
                return;
            }

            if (!result.Succeeded)
            {
                _setErrorMessage(result.ErrorMessage ?? "Spotify 연결에 실패했습니다.");
                _showStatus(result.ErrorMessage ?? "Spotify 연결에 실패했습니다.");
                return;
            }

            RefreshConnectionState();
            ShowSpotifyConnectionFields = false;
            _showStatus("Spotify 연결됨.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _setErrorMessage("Spotify 연결에 실패했습니다.");
            _loggingService?.Log("Spotify connection failed.", ex);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _spotifyConnectionCts, null, cts), cts))
            {
                cts.Dispose();
            }

            IsSpotifyConnectionBusy = false;
        }
    }

    [RelayCommand]
    private void DisconnectSpotify()
    {
        try
        {
            _spotifyConnectionUseCase.Disconnect();
            SpotifyClientIdInput = string.Empty;
            ShowSpotifyConnectionFields = false;
            RefreshConnectionState();
            _setErrorMessage(string.Empty);
            _showStatus("Spotify 연결을 해제했습니다.");
        }
        catch (Exception ex)
        {
            _setErrorMessage("Spotify 연결 해제에 실패했습니다.");
            _loggingService?.Log("Spotify disconnect failed.", ex);
        }
    }

    private void CopySpotifyProperty(SpotifyCopyTarget target)
    {
        var (value, successMessage, failureMessage, logMessage) = target switch
        {
            SpotifyCopyTarget.AppName => (
                SpotifyAppNameExample,
                "Spotify App name 예시를 복사했습니다.",
                "Spotify App name 예시를 복사하지 못했습니다. 예시를 직접 선택해서 복사해 주세요.",
                "Spotify app name example copy failed."),
            SpotifyCopyTarget.AppDescription => (
                SpotifyAppDescriptionExample,
                "Spotify App description 예시를 복사했습니다.",
                "Spotify App description 예시를 복사하지 못했습니다. 예시를 직접 선택해서 복사해 주세요.",
                "Spotify app description example copy failed."),
            _ => (
                SpotifyRedirectUri,
                "Spotify Redirect URI를 복사했습니다.",
                "Redirect URI를 복사하지 못했습니다. 주소를 직접 선택해서 복사해 주세요.",
                "Spotify redirect URI copy failed.")
        };

        try
        {
            _clipboardService.SetText(value);
            _setErrorMessage(string.Empty);
            _showStatus(successMessage);
        }
        catch (Exception ex)
        {
            _setErrorMessage(failureMessage);
            _loggingService?.Log(logMessage, ex);
        }
    }

    private void RefreshConnectionState()
    {
        var state = _spotifyConnectionUseCase.GetState();
        IsSpotifyConnected = state.IsConnected;
        SpotifyConnectionStatusText = state switch
        {
            { IsConnected: true, DisplayName: { } name } when !string.IsNullOrWhiteSpace(name) =>
                $"Spotify 연결되어 있음 ({name})",
            { IsConnected: true } =>
                "Spotify 연결되어 있음",
            { NeedsReconnection: true } =>
                "Spotify 인증 정보를 복원하지 못했습니다. 다시 연결해 주세요.",
            _ =>
                "Spotify 연결되어 있지 않음"
        };
    }
}
