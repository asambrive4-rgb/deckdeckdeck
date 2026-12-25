// 역할: 환경설정 화면의 옵션(자동 시작, 백업/복원, Spotify 연동 등)을 비동기 처리와 중복 실행·화면 이탈 취소 방어와 함께 관리하는 화면 모델입니다.
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject, IViewDeactivationHandler
{
    private enum SpotifyCopyTarget
    {
        AppName,
        AppDescription,
        RedirectUri
    }

    private readonly Action _cancel;
    private readonly Action _afterSave;
    private readonly ICreateManualBackupUseCase _createManualBackupUseCase;
    private readonly IDialogAdapter _dialogService;
    private readonly ILoadSettingsUseCase _loadSettingsUseCase;
    private readonly IAppLogger? _loggingService;
    private readonly IRestoreBackupUseCase _restoreBackupUseCase;
    private readonly Action<string> _showStatus;
    private readonly IClipboardTextWriter _clipboardService;
    private readonly IStartupRegistrationUseCase _startupRegistrationUseCase;
    private readonly ISpotifyConnectionUseCase _spotifyConnectionUseCase;
    private readonly ISaveAppPreferencesUseCase _saveAppPreferencesUseCase;
    private readonly AppSettings _settings;
    private readonly bool _runOffUiThread;
    private readonly bool _autoSaveOnChange;
    private readonly AsyncRelayCommand _saveCommand;
    private readonly AsyncRelayCommand _createManualBackupCommand;
    private readonly AsyncRelayCommand _restoreBackupCommand;
    private readonly AsyncRelayCommand _startSpotifyConnectionCommand;
    private CancellationTokenSource? _spotifyConnectionCts;
    private CancellationTokenSource? _startupLoadCts;
    private bool _autoHideAfterPaste;
    private bool _autoBackupEnabled;
    private string _backupFolderPath = string.Empty;
    private bool _bringWindowToFrontOnHotkey;
    private string _errorMessage = string.Empty;
    private bool _isBusy;
    private bool _isSpotifyConnected;
    private bool _isSpotifyConnectionBusy;
    private bool _launchAtStartup;
    private bool _restoreClipboardAfterPaste;
    private bool _runAsAdministratorAtStartup;
    private bool _showSpotifyConnectionFields;
    private string _spotifyClientIdInput = string.Empty;
    private string _spotifyConnectionStatusText = string.Empty;
    private bool _startupSettingEditedByUser;
    private bool _hasAutoSavedChanges;
    private bool _suppressAutoSave;
    private bool _pendingAutoSave;
    private bool _isDeactivated;

    public SettingsViewModel(
        ILoadSettingsUseCase loadSettingsUseCase,
        ISaveAppPreferencesUseCase saveAppPreferencesUseCase,
        ICreateManualBackupUseCase createManualBackupUseCase,
        IRestoreBackupUseCase restoreBackupUseCase,
        IStartupRegistrationUseCase startupRegistrationUseCase,
        ISpotifyConnectionUseCase spotifyConnectionUseCase,
        IClipboardTextWriter clipboardService,
        IDialogAdapter dialogService,
        Action cancel,
        Action afterSave,
        Action<string> showStatus,
        IAppLogger? loggingService = null,
        bool? runOffUiThread = null,
        bool autoSaveOnChange = false)
    {
        _loadSettingsUseCase = loadSettingsUseCase;
        _cancel = cancel;
        _afterSave = afterSave;
        _showStatus = showStatus;
        _loggingService = loggingService;
        _saveAppPreferencesUseCase = saveAppPreferencesUseCase;
        _createManualBackupUseCase = createManualBackupUseCase;
        _restoreBackupUseCase = restoreBackupUseCase;
        _startupRegistrationUseCase = startupRegistrationUseCase;
        _dialogService = dialogService;
        _clipboardService = clipboardService;
        _spotifyConnectionUseCase = spotifyConnectionUseCase;
        _autoSaveOnChange = autoSaveOnChange;
        _runOffUiThread = runOffUiThread
            ?? string.Equals(
                SynchronizationContext.Current?.GetType().Name,
                "DispatcherSynchronizationContext",
                StringComparison.Ordinal);
        _settings = loadSettingsUseCase.Execute();

        _bringWindowToFrontOnHotkey = _settings.BringWindowToFrontOnHotkey;
        _autoHideAfterPaste = _settings.AutoHideAfterPaste;
        _restoreClipboardAfterPaste = _settings.RestoreClipboardAfterPaste;
        _autoBackupEnabled = _settings.AutoBackupEnabled;
        _backupFolderPath = _settings.BackupFolderPath;

        if (_runOffUiThread)
        {
            _ = LoadStartupRegistrationStateAsync();
        }
        else
        {
            ApplyStartupRegistrationState(_startupRegistrationUseCase.GetState());
        }

        RefreshSpotifyConnectionState();

        _saveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy);
        _createManualBackupCommand = new AsyncRelayCommand(CreateManualBackupAsync, () => !IsBusy);
        _restoreBackupCommand = new AsyncRelayCommand(RestoreBackupAsync, () => !IsBusy);
        _startSpotifyConnectionCommand = new AsyncRelayCommand(StartSpotifyConnectionAsync, () => !IsSpotifyConnectionBusy);

        SaveCommand = _saveCommand;
        BackCommand = new RelayCommand(CancelAndReturn);
        ChooseBackupFolderCommand = new RelayCommand(ChooseBackupFolder, () => !IsBusy);
        CreateManualBackupCommand = _createManualBackupCommand;
        RestoreBackupCommand = _restoreBackupCommand;
        ShowSpotifyConnectionFieldsCommand = new RelayCommand(RevealSpotifyConnectionFields);
        OpenSpotifyDeveloperDashboardCommand = new RelayCommand(OpenSpotifyDeveloperDashboard);
        CopySpotifyAppNameExampleCommand = new RelayCommand(() => CopySpotifyProperty(SpotifyCopyTarget.AppName));
        CopySpotifyAppDescriptionExampleCommand = new RelayCommand(() => CopySpotifyProperty(SpotifyCopyTarget.AppDescription));
        CopySpotifyRedirectUriCommand = new RelayCommand(() => CopySpotifyProperty(SpotifyCopyTarget.RedirectUri));
        StartSpotifyConnectionCommand = _startSpotifyConnectionCommand;
        DisconnectSpotifyCommand = new RelayCommand(DisconnectSpotify);
    }

    public string Title => "설정";

    public string HomeHotkey => _settings.HomeHotkey;

    public string DirectCategoryHotkeys => _settings.DirectCategoryHotkeys;

    public string HomeHotkeyText => $"홈: {HomeHotkey}";

    public string MinimizeHotkeyText => "최소화: Ctrl + Numpad0 길게 누르기";

    public string DirectCategoryHotkeysText => $"카테고리 바로 열기: {DirectCategoryHotkeys}";

    public string AdminPermissionNotice =>
        "관리자 권한 앱, 보호된 입력창, 보안 프로그램, 일부 게임에서는 DeckDeckDeck도 같은 권한으로 실행해야 붙여넣기가 동작할 수 있습니다.";

    public string StartupPermissionNotice =>
        "관리자 권한으로 시작을 켜면 Windows 확인창이 표시될 수 있습니다. 변경 내용은 다음 Windows 로그인부터 적용됩니다.";

    public bool BringWindowToFrontOnHotkey
    {
        get => _bringWindowToFrontOnHotkey;
        set
        {
            if (SetProperty(ref _bringWindowToFrontOnHotkey, value))
            {
                TriggerAutoSave();
            }
        }
    }

    public bool AutoHideAfterPaste
    {
        get => _autoHideAfterPaste;
        set
        {
            if (SetProperty(ref _autoHideAfterPaste, value))
            {
                TriggerAutoSave();
            }
        }
    }

    public bool RestoreClipboardAfterPaste
    {
        get => _restoreClipboardAfterPaste;
        set
        {
            if (SetProperty(ref _restoreClipboardAfterPaste, value))
            {
                TriggerAutoSave();
            }
        }
    }

    public bool AutoBackupEnabled
    {
        get => _autoBackupEnabled;
        set
        {
            if (SetProperty(ref _autoBackupEnabled, value))
            {
                TriggerAutoSave();
            }
        }
    }

    public bool LaunchAtStartup
    {
        get => _launchAtStartup;
        set
        {
            if (!SetProperty(ref _launchAtStartup, value))
            {
                return;
            }

            _startupSettingEditedByUser = true;
            OnPropertyChanged(nameof(CanRunAsAdministratorAtStartup));
            if (!StartupRegistrationRules.CanRunAsAdministrator(value))
            {
                _suppressAutoSave = true;
                try
                {
                    RunAsAdministratorAtStartup = false;
                }
                finally
                {
                    _suppressAutoSave = false;
                }
            }

            TriggerAutoSave();
        }
    }

    public bool RunAsAdministratorAtStartup
    {
        get => _runAsAdministratorAtStartup;
        set
        {
            var normalized = StartupRegistrationRules.Normalize(LaunchAtStartup, value).RunAsAdministrator;
            if (SetProperty(ref _runAsAdministratorAtStartup, normalized))
            {
                _startupSettingEditedByUser = true;
                TriggerAutoSave();
            }
        }
    }

    public bool CanRunAsAdministratorAtStartup =>
        StartupRegistrationRules.CanRunAsAdministrator(LaunchAtStartup);

    public string BackupFolderPath
    {
        get => _backupFolderPath;
        set
        {
            if (!SetProperty(ref _backupFolderPath, value))
            {
                return;
            }

            OnPropertyChanged(nameof(BackupFolderDisplay));
        }
    }

    public string BackupFolderDisplay => string.IsNullOrWhiteSpace(BackupFolderPath)
        ? "백업 폴더가 선택되지 않았습니다."
        : BackupFolderPath;

    public string SpotifyConnectionStatusText
    {
        get => _spotifyConnectionStatusText;
        private set => SetProperty(ref _spotifyConnectionStatusText, value);
    }

    public bool IsSpotifyConnected
    {
        get => _isSpotifyConnected;
        private set
        {
            if (!SetProperty(ref _isSpotifyConnected, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsSpotifyDisconnected));
            OnPropertyChanged(nameof(ShowSpotifyConnectButton));
            OnPropertyChanged(nameof(ShowSpotifyConnectedActions));
        }
    }

    public bool IsSpotifyDisconnected => !IsSpotifyConnected;

    public bool ShowSpotifyConnectionFields
    {
        get => _showSpotifyConnectionFields;
        private set
        {
            if (!SetProperty(ref _showSpotifyConnectionFields, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowSpotifyConnectButton));
        }
    }

    public bool ShowSpotifyConnectButton => IsSpotifyDisconnected && !ShowSpotifyConnectionFields;

    public bool ShowSpotifyConnectedActions => IsSpotifyConnected;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsNotBusy));
            _saveCommand.NotifyCanExecuteChanged();
            _createManualBackupCommand.NotifyCanExecuteChanged();
            _restoreBackupCommand.NotifyCanExecuteChanged();
            (ChooseBackupFolderCommand as RelayCommand)?.NotifyCanExecuteChanged();
        }
    }

    public bool IsNotBusy => !IsBusy;

    public bool IsSpotifyConnectionBusy
    {
        get => _isSpotifyConnectionBusy;
        private set
        {
            if (!SetProperty(ref _isSpotifyConnectionBusy, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsNotSpotifyConnectionBusy));
            _startSpotifyConnectionCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsNotSpotifyConnectionBusy => !IsSpotifyConnectionBusy;

    public string SpotifyClientIdInput
    {
        get => _spotifyClientIdInput;
        set => SetProperty(ref _spotifyClientIdInput, value);
    }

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

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public ICommand SaveCommand { get; }

    public ICommand BackCommand { get; }

    public ICommand ChooseBackupFolderCommand { get; }

    public ICommand CreateManualBackupCommand { get; }

    public ICommand RestoreBackupCommand { get; }

    public ICommand ShowSpotifyConnectionFieldsCommand { get; }

    public ICommand OpenSpotifyDeveloperDashboardCommand { get; }

    public ICommand CopySpotifyAppNameExampleCommand { get; }

    public ICommand CopySpotifyAppDescriptionExampleCommand { get; }

    public ICommand CopySpotifyRedirectUriCommand { get; }

    public ICommand StartSpotifyConnectionCommand { get; }

    public ICommand DisconnectSpotifyCommand { get; }

    public void OnDeactivated()
    {
        _isDeactivated = true;
        CancelAndDispose(ref _startupLoadCts);
        CancelAndDispose(ref _spotifyConnectionCts);
    }

    private void CancelAndReturn()
    {
        OnDeactivated();
        if (_hasAutoSavedChanges)
        {
            _afterSave();
            return;
        }

        _cancel();
    }

    private async Task LoadStartupRegistrationStateAsync()
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _startupLoadCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            var state = await Task.Run(() => _startupRegistrationUseCase.GetState(), cts.Token);
            if (_isDeactivated || cts.IsCancellationRequested || _startupSettingEditedByUser)
            {
                return;
            }

            ApplyStartupRegistrationState(state);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _loggingService?.Log("Startup registration state load failed.", ex);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _startupLoadCts, null, cts), cts))
            {
                cts.Dispose();
            }
        }
    }

    private void ApplyStartupRegistrationState(StartupRegistrationState startupState)
    {
        var normalizedStartup = StartupRegistrationRules.Normalize(
            startupState.IsEnabled,
            startupState.RunAsAdministrator);
        _launchAtStartup = normalizedStartup.LaunchAtStartup;
        _runAsAdministratorAtStartup = normalizedStartup.RunAsAdministrator;
        OnPropertyChanged(nameof(LaunchAtStartup));
        OnPropertyChanged(nameof(RunAsAdministratorAtStartup));
        OnPropertyChanged(nameof(CanRunAsAdministratorAtStartup));
    }

    private Task<T> RunWorkAsync<T>(Func<T> work) =>
        _runOffUiThread ? Task.Run(work) : Task.FromResult(work());

    private void TriggerAutoSave()
    {
        if (!_autoSaveOnChange || _suppressAutoSave || _isDeactivated)
        {
            return;
        }

        if (IsBusy)
        {
            _pendingAutoSave = true;
            return;
        }

        _ = SavePreferencesCoreAsync(closeAfterSave: false);
    }

    private Task SaveAsync() => SavePreferencesCoreAsync(closeAfterSave: true);

    private async Task SavePreferencesCoreAsync(bool closeAfterSave)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var request = new SaveAppPreferencesRequest(
                new SaveSettingsRequest(
                    BringWindowToFrontOnHotkey,
                    AutoHideAfterPaste,
                    RestoreClipboardAfterPaste,
                    AutoBackupEnabled,
                    BackupFolderPath),
                new StartupRegistrationSettings(
                    LaunchAtStartup,
                    RunAsAdministratorAtStartup));

            if (_runOffUiThread && closeAfterSave)
            {
                _showStatus("설정을 저장하는 중...");
            }

            var result = await RunWorkAsync(() => _saveAppPreferencesUseCase.Execute(request));

            if (result is { Succeeded: false, FailureKind: SaveAppPreferencesFailureKind.StartupRegistration })
            {
                ErrorMessage = result.ErrorMessage ?? string.Empty;
                _showStatus(ErrorMessage);
                return;
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? string.Empty;
                _showStatus(ErrorMessage);
                return;
            }

            ErrorMessage = string.Empty;
            _showStatus("설정을 저장했습니다.");
            if (closeAfterSave)
            {
                OnDeactivated();
                _afterSave();
            }
            else
            {
                _hasAutoSavedChanges = true;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "설정을 저장하지 못했습니다.";
            _showStatus(ErrorMessage);
            _loggingService?.Log("Settings save failed.", ex);
        }
        finally
        {
            IsBusy = false;
        }

        if (_pendingAutoSave && !_isDeactivated)
        {
            _pendingAutoSave = false;
            await SavePreferencesCoreAsync(closeAfterSave: false);
        }
    }

    private void ChooseBackupFolder()
    {
        if (IsBusy)
        {
            return;
        }

        if (_dialogService.SelectBackupFolder() is not { } selectedPath)
        {
            return;
        }

        BackupFolderPath = selectedPath;
        ErrorMessage = string.Empty;
        TriggerAutoSave();
    }

    private async Task CreateManualBackupAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var targetFolder = BackupFolderPath;
            if (_runOffUiThread)
            {
                _showStatus("백업을 만드는 중...");
            }

            var result = await RunWorkAsync(() => _createManualBackupUseCase.Execute(targetFolder));
            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "백업을 만들지 못했습니다.";
                _showStatus(ErrorMessage);
                return;
            }

            _settings.LastBackupCreatedAt = _loadSettingsUseCase.Execute().LastBackupCreatedAt;
            ErrorMessage = string.Empty;
            _showStatus($"백업을 만들었습니다: {Path.GetFileName(result.BackupPath)}");
        }
        catch (Exception ex)
        {
            ErrorMessage = "백업을 만들지 못했습니다.";
            _showStatus(ErrorMessage);
            _loggingService?.Log("Manual backup failed.", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreBackupAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (_dialogService.SelectBackupZipFile() is not { } selectedPath)
        {
            return;
        }

        if (!_dialogService.Confirm(
            "백업 ZIP 복원",
            "현재 설정과 키 슬롯이 백업 내용으로 바뀌며, 복원 전 안전 백업을 만듭니다. 계속할까요?"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (_runOffUiThread)
            {
                _showStatus("백업을 복원하는 중...");
            }

            var result = await RunWorkAsync(() => _restoreBackupUseCase.Execute(selectedPath));
            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "백업 ZIP을 복원하지 못했습니다.";
                _showStatus(ErrorMessage);
                return;
            }

            ErrorMessage = string.Empty;
            _showStatus($"백업 ZIP 복원이 완료되었습니다. 앱을 다시 시작해 주세요. 안전 백업: {Path.GetFileName(result.SafetyBackupPath)}");
            _dialogService.ShowInformation(
                "백업 ZIP 복원 완료",
                "백업 ZIP 복원이 완료되었습니다.\n앱을 닫았다가 다시 열면 복원된 설정과 키 슬롯이 표시됩니다.");
        }
        catch (Exception ex)
        {
            ErrorMessage = "백업 ZIP을 복원하지 못했습니다.";
            _showStatus(ErrorMessage);
            _loggingService?.Log("Backup restore failed.", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RevealSpotifyConnectionFields()
    {
        SpotifyClientIdInput = _spotifyConnectionUseCase.GetSavedClientId();
        ShowSpotifyConnectionFields = true;
        ErrorMessage = string.Empty;
    }

    private void OpenSpotifyDeveloperDashboard()
    {
        try
        {
            if (!_spotifyConnectionUseCase.OpenDashboard())
            {
                ErrorMessage = "Spotify Developer Dashboard를 열지 못했습니다.";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "Spotify Developer Dashboard를 열지 못했습니다.";
            _loggingService?.Log("Spotify Developer Dashboard launch failed.", ex);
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
            ErrorMessage = string.Empty;
            _showStatus(successMessage);
        }
        catch (Exception ex)
        {
            ErrorMessage = failureMessage;
            _loggingService?.Log(logMessage, ex);
        }
    }

    private async Task StartSpotifyConnectionAsync()
    {
        if (IsSpotifyConnectionBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SpotifyClientIdInput))
        {
            ErrorMessage = "Spotify Client ID를 입력해 주세요.";
            return;
        }

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _spotifyConnectionCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            IsSpotifyConnectionBusy = true;
            ErrorMessage = string.Empty;
            var result = await _spotifyConnectionUseCase.ConnectAsync(SpotifyClientIdInput, cts.Token);
            if (_isDeactivated || cts.IsCancellationRequested)
            {
                return;
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "Spotify 연결에 실패했습니다.";
                _showStatus(ErrorMessage);
                return;
            }

            RefreshSpotifyConnectionState();
            ShowSpotifyConnectionFields = false;
            _showStatus("Spotify 연결됨.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = "Spotify 연결에 실패했습니다.";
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

    private static void CancelAndDispose(ref CancellationTokenSource? slot)
    {
        var cts = Interlocked.Exchange(ref slot, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void DisconnectSpotify()
    {
        try
        {
            _spotifyConnectionUseCase.Disconnect();
            SpotifyClientIdInput = string.Empty;
            ShowSpotifyConnectionFields = false;
            RefreshSpotifyConnectionState();
            ErrorMessage = string.Empty;
            _showStatus("Spotify 연결을 해제했습니다.");
        }
        catch (Exception ex)
        {
            ErrorMessage = "Spotify 연결 해제에 실패했습니다.";
            _loggingService?.Log("Spotify disconnect failed.", ex);
        }
    }

    private void RefreshSpotifyConnectionState()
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

