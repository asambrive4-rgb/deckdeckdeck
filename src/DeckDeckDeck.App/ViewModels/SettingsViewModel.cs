// 역할: 환경설정 화면의 옵션(자동 시작, 백업/복원 등)과 Spotify 하위 화면 모델을 CommunityToolkit.Mvvm 기반으로 관리하는 화면 모델입니다.
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IViewDeactivationHandler
{
    private readonly Action _cancel;
    private readonly Action _afterSave;
    private readonly ICreateManualBackupUseCase _createManualBackupUseCase;
    private readonly IDialogAdapter _dialogService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAppLogger? _loggingService;
    private readonly IRestoreBackupUseCase _restoreBackupUseCase;
    private readonly Action<string> _showStatus;
    private readonly IStartupRegistrationUseCase _startupRegistrationUseCase;
    private readonly ISaveAppPreferencesUseCase _saveAppPreferencesUseCase;
    private readonly AppSettings _settings;
    private readonly bool _runOffUiThread;
    private readonly bool _autoSaveOnChange;
    private CancellationTokenSource? _startupLoadCts;
    private bool _launchAtStartup;
    private bool _runAsAdministratorAtStartup;
    private bool _startupSettingEditedByUser;
    private bool _hasAutoSavedChanges;
    private bool _suppressAutoSave;
    private bool _pendingAutoSave;
    private bool _isDeactivated;

    [ObservableProperty]
    private bool _bringWindowToFrontOnHotkey;

    [ObservableProperty]
    private bool _autoHideAfterPaste;

    [ObservableProperty]
    private bool _restoreClipboardAfterPaste;

    [ObservableProperty]
    private bool _autoBackupEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackupFolderDisplay))]
    private string _backupFolderPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateManualBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(ChooseBackupFolderCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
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
        _settingsRepository = settingsRepository;
        _cancel = cancel;
        _afterSave = afterSave;
        _showStatus = showStatus;
        _loggingService = loggingService;
        _saveAppPreferencesUseCase = saveAppPreferencesUseCase;
        _createManualBackupUseCase = createManualBackupUseCase;
        _restoreBackupUseCase = restoreBackupUseCase;
        _startupRegistrationUseCase = startupRegistrationUseCase;
        _dialogService = dialogService;
        _autoSaveOnChange = autoSaveOnChange;
        _runOffUiThread = runOffUiThread
            ?? string.Equals(
                SynchronizationContext.Current?.GetType().Name,
                "DispatcherSynchronizationContext",
                StringComparison.Ordinal);
        _settings = settingsRepository.Load();

        _bringWindowToFrontOnHotkey = _settings.BringWindowToFrontOnHotkey;
        _autoHideAfterPaste = _settings.AutoHideAfterPaste;
        _restoreClipboardAfterPaste = _settings.RestoreClipboardAfterPaste;
        _autoBackupEnabled = _settings.AutoBackupEnabled;
        _backupFolderPath = _settings.BackupFolderPath;

        Spotify = new SpotifyConnectionSettingsViewModel(
            spotifyConnectionUseCase,
            clipboardService,
            showStatus,
            message => ErrorMessage = message,
            loggingService);

        if (_runOffUiThread)
        {
            _ = LoadStartupRegistrationStateAsync();
        }
        else
        {
            ApplyStartupRegistrationState(_startupRegistrationUseCase.GetState());
        }
    }

    public SpotifyConnectionSettingsViewModel Spotify { get; }

    public string Title => "설정";

    public string HomeHotkey => _settings.HomeHotkey;

    public string DirectCategoryHotkeys => _settings.DirectCategoryHotkeys;

    public string AdminPermissionNotice =>
        "관리자 권한 앱, 보호된 입력창, 보안 프로그램, 일부 게임에서는 DeckDeckDeck도 같은 권한으로 실행해야 붙여넣기가 동작할 수 있습니다.";

    public string StartupPermissionNotice =>
        "관리자 권한으로 시작을 켜면 Windows 확인창이 표시될 수 있습니다. 변경 내용은 다음 Windows 로그인부터 적용됩니다.";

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

    public string BackupFolderDisplay => string.IsNullOrWhiteSpace(BackupFolderPath)
        ? "백업 폴더가 선택되지 않았습니다."
        : BackupFolderPath;

    public bool IsNotBusy => !IsBusy;

    public void OnDeactivated()
    {
        _isDeactivated = true;
        CancelAndDispose(ref _startupLoadCts);
        Spotify.OnDeactivated();
    }

    internal static void CancelAndDispose(ref CancellationTokenSource? slot)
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

    partial void OnBringWindowToFrontOnHotkeyChanged(bool value) => TriggerAutoSave();

    partial void OnAutoHideAfterPasteChanged(bool value) => TriggerAutoSave();

    partial void OnRestoreClipboardAfterPasteChanged(bool value) => TriggerAutoSave();

    partial void OnAutoBackupEnabledChanged(bool value) => TriggerAutoSave();

    [RelayCommand]
    private void Back()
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

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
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

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private void ChooseBackupFolder()
    {
        if (IsBusy || _dialogService.SelectBackupFolder() is not { } selectedPath)
        {
            return;
        }

        BackupFolderPath = selectedPath;
        ErrorMessage = string.Empty;
        TriggerAutoSave();
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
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

            _settings.LastBackupCreatedAt = _settingsRepository.Load().LastBackupCreatedAt;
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

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task RestoreBackupAsync()
    {
        if (IsBusy || _dialogService.SelectBackupZipFile() is not { } selectedPath)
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
}
