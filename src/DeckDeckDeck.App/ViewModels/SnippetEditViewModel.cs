// 역할: 텍스트 스니펫 및 동작(URL, 파일, 앱, 미디어, 블루투스, Android 원격설치, 폴더 등) 편집 화면의 입력 필드와 비동기 패키지 내보내기/가져오기·ADB 스캔 취소·웹 프로필 자동 불러오기를 관리하는 화면 모델입니다.
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

public sealed partial class SnippetEditViewModel : ObservableObject, IViewDeactivationHandler
{
    private readonly Action _afterDelete;
    private readonly Action<Snippet> _afterSave;
    private readonly Action _cancel;
    private readonly IClipboardImageReader? _clipboardImageReader;
    private readonly DeleteSnippetUseCase _deleteSnippetUseCase;
    private readonly IDialogAdapter _dialogService;
    private readonly ExecutableActionEditDraft _draft;
    private readonly ExportSnippetPackageUseCase? _exportSnippetPackageUseCase;
    private readonly ImportSnippetPackageUseCase? _importSnippetPackageUseCase;
    private readonly IAppLogger? _loggingService;
    private readonly IAndroidRemoteInstallGateway? _androidRemoteInstallGateway;
    private readonly IWebPageMetadataGateway? _webPageMetadataGateway;
    private readonly string? _defaultRemoteInstallProjectPath;
    private readonly bool _isSpotifyConnected;
    private bool _originalIsSlotEnabled;
    private readonly SnippetActionType _originalActionType;
    private readonly int _existingDescendantCount;
    private readonly Guid? _parentSnippetId;
    private readonly SaveSnippetUseCase _saveSnippetUseCase;
    private readonly Guid? _snippetId;
    private readonly Action<string> _showStatus;
    private readonly TransferSnippetUseCase _transferSnippetUseCase;
    private const string TurnOffDisplayDefaultDescription = "모니터 화면을 끕니다. 핫스팟과 백그라운드 작업은 유지됩니다.";
    private string _errorMessage = string.Empty;
    private bool _showAdvancedTerminalSettings;
    private bool _showAdvancedRemoteInstallSettings;
    private string _remoteInstallConnectedDevicesSummary = "연결 기기 새로고침을 눌러 ADB 분류 결과를 확인하세요.";
    private IReadOnlyList<AndroidAppModuleOption> _remoteInstallModuleOptions = [];
    private BluetoothAudioActionKind _bluetoothControlAction = BluetoothAudioActionKind.Connect;
    private string _bluetoothTarget = string.Empty;
    private bool _isBluetoothPresetSelected;
    private string _selectedDefaultBrowserKey = TerminalCommandParameterRules.DefaultBrowserPresets[0].Key;
    private bool _isDefaultBrowserPresetSelected;
    private bool _hasAutoFilledTitle;
    private bool _hasAutoFilledDescription;
    private bool _isSlotEnabled;
    private IReadOnlyList<SnippetMediaCommandOption> _mediaCommandOptions;
    private SnippetTransferTargetContainer? _selectedTransferContainer;
    private IReadOnlyList<SnippetTransferTargetSlot> _transferTargetSlots;
    private SnippetTransferTargetSlot? _selectedTransferTarget;
    private readonly bool _runOffUiThread;
    private readonly AsyncRelayCommand _saveCommand;
    private readonly AsyncRelayCommand _deleteCommand;
    private readonly AsyncRelayCommand _exportSnippetPackageCommand;
    private readonly AsyncRelayCommand _importSnippetPackageCommand;
    private readonly AsyncRelayCommand _testExecuteCommand;
    private readonly Func<ExecutableAction, Task>? _testExecuteAction;
    private CancellationTokenSource? _webMetadataCts;
    private CancellationTokenSource? _remoteInstallDeviceScanCts;
    private long _remoteInstallDeviceScanVersion;
    private bool _isPersistenceBusy;
    private bool _isPackageTransferBusy;
    private bool _isTestExecuting;
    private bool _isDeactivated;
    private bool _isFetchingWebMetadata;
    private string _webMetadataStatusMessage = string.Empty;
    private string? _lastFetchedWebUrl;
    private bool _hasAutoFetchedWebImage;
    private ActionEditorPanel _lastNonFolderPanel = ActionEditorPanel.Paste;

    public SnippetEditViewModel(
        Category category,
        SlotKey slotKey,
        Snippet? snippet,
        SnippetEditorState editorState,
        SaveSnippetUseCase saveSnippetUseCase,
        DeleteSnippetUseCase deleteSnippetUseCase,
        TransferSnippetUseCase transferSnippetUseCase,
        IDialogAdapter dialogService,
        Action cancel,
        Action<Snippet> afterSave,
        Action afterDelete,
        Action<string> showStatus,
        IImageFileRepository? thumbnailService = null,
        IAppLogger? loggingService = null,
        ISnippetImageResolver? snippetImageService = null,
        IStoredImagePathResolver? storedImagePathResolver = null,
        IAndroidRemoteInstallGateway? androidRemoteInstallGateway = null,
        Guid? parentSnippetId = null,
        IWebPageMetadataGateway? webPageMetadataGateway = null,
        IClipboardImageReader? clipboardImageReader = null,
        ExportSnippetPackageUseCase? exportSnippetPackageUseCase = null,
        ImportSnippetPackageUseCase? importSnippetPackageUseCase = null,
        Func<ExecutableAction, Task>? testExecuteAction = null)
    {
        CategoryId = category.Id;
        CategoryName = category.Name;
        SlotKey = slotKey;
        KeyText = slotKey.GetDisplayText();
        _snippetId = snippet?.Id;
        _parentSnippetId = parentSnippetId ?? snippet?.ParentSnippetId;
        _originalActionType = snippet?.ActionType ?? SnippetActionType.PasteText;
        _existingDescendantCount = editorState.ExistingDescendantCount;
        _saveSnippetUseCase = saveSnippetUseCase;
        _deleteSnippetUseCase = deleteSnippetUseCase;
        _transferSnippetUseCase = transferSnippetUseCase;
        _dialogService = dialogService;
        _loggingService = loggingService;
        _androidRemoteInstallGateway = androidRemoteInstallGateway;
        _webPageMetadataGateway = webPageMetadataGateway;
        _clipboardImageReader = clipboardImageReader;
        _exportSnippetPackageUseCase = exportSnippetPackageUseCase;
        _importSnippetPackageUseCase = importSnippetPackageUseCase;
        _testExecuteAction = testExecuteAction;
        _defaultRemoteInstallProjectPath = editorState.DefaultRemoteInstallProjectPath;
        _runOffUiThread = string.Equals(
            SynchronizationContext.Current?.GetType().Name,
            "DispatcherSynchronizationContext",
            StringComparison.Ordinal);
        CategoryAdbIpHints = editorState.AdbSlotIpHints ?? [];
        _cancel = cancel;
        _afterSave = afterSave;
        _afterDelete = afterDelete;
        _showStatus = showStatus;
        _draft = ExecutableActionEditDraft.FromSnippet(
            snippet,
            thumbnailService,
            snippetImageService,
            storedImagePathResolver);
        if (snippet is null)
        {
            _draft.RemoteInstallDeviceKind = RemoteInstallRules.GetDefaultDeviceKindForSlot(slotKey);
        }
        else if (snippet.ActionType == SnippetActionType.LaunchUrl
            && UrlRules.TryNormalize(snippet.LaunchUrl, out var existingNormalizedUrl))
        {
            _lastFetchedWebUrl = existingNormalizedUrl;
        }
        if (EditorPanel != ActionEditorPanel.Folder)
        {
            _lastNonFolderPanel = EditorPanel;
        }
        _isSpotifyConnected = editorState.SpotifyConnection.IsConnected;

        _mediaCommandOptions = SnippetMediaCommandOption.ForProvider(_draft.MediaProvider);
        TransferTargetContainers = BuildTransferContainers(category.Id, category.Name, _parentSnippetId, editorState);
        _selectedTransferContainer = TransferTargetContainers
            .FirstOrDefault(container => container.CategoryId == CategoryId && container.ParentSnippetId == _parentSnippetId)
            ?? TransferTargetContainers.FirstOrDefault();
        _transferTargetSlots = _selectedTransferContainer?.Slots ?? [];
        _selectedTransferTarget = _transferTargetSlots.FirstOrDefault();
        _originalIsSlotEnabled = editorState.IsSlotEnabled;
        _isSlotEnabled = _originalIsSlotEnabled;

        _saveCommand = new AsyncRelayCommand(SaveAsync, () => !_isPersistenceBusy);
        _deleteCommand = new AsyncRelayCommand(DeleteAsync, () => !_isPersistenceBusy);
        SaveCommand = _saveCommand;
        CancelCommand = new RelayCommand(Cancel);
        DeleteCommand = _deleteCommand;
        _testExecuteCommand = new AsyncRelayCommand(TestExecuteAsync, () => CanTestExecute);
        TestExecuteCommand = _testExecuteCommand;
        CopySnippetCommand = new RelayCommand(CopySnippet);
        MoveSnippetCommand = new RelayCommand(MoveSnippet);
        _exportSnippetPackageCommand = new AsyncRelayCommand(ExportSnippetPackageAsync, () => CanExportPackage && !_isPackageTransferBusy);
        _importSnippetPackageCommand = new AsyncRelayCommand(ImportSnippetPackageAsync, () => CanImportPackage && !_isPackageTransferBusy);
        ExportSnippetPackageCommand = _exportSnippetPackageCommand;
        ImportSnippetPackageCommand = _importSnippetPackageCommand;
        ChooseImageCommand = new RelayCommand(ChooseImage);
        RemoveImageCommand = new RelayCommand(RemoveImage);
        PasteImageFromClipboardCommand = new RelayCommand(PasteImageFromClipboard);
        FetchWebPageMetadataCommand = new RelayCommand(
            () => _ = FetchWebPageMetadataAsync(isManual: true),
            () => !IsFetchingWebMetadata);
        ChooseLaunchFileCommand = new RelayCommand(ChooseLaunchFile);
        ChooseLaunchFolderCommand = new RelayCommand(ChooseLaunchFolder);
        ChooseInstalledAppCommand = new RelayCommand(ChooseInstalledApp);
        ChooseTerminalWorkingDirectoryCommand = new RelayCommand(ChooseTerminalWorkingDirectory);
        ChooseBluetoothDeviceCommand = new RelayCommand(ChooseBluetoothDevice);
        ToggleAdvancedTerminalSettingsCommand = new RelayCommand(ToggleAdvancedTerminalSettings);
        SelectRemoteInstallTabletCommand = new RelayCommand(() => ToggleRemoteInstallDeviceKind(RemoteInstallDeviceKind.Tablet));
        SelectRemoteInstallPhoneCommand = new RelayCommand(() => ToggleRemoteInstallDeviceKind(RemoteInstallDeviceKind.Phone));
        SelectRemoteInstallWatchCommand = new RelayCommand(() => ToggleRemoteInstallDeviceKind(RemoteInstallDeviceKind.Watch));
        SelectRemoteInstallTabletPhoneComboCommand = new RelayCommand(() => SetRemoteInstallDeviceKind(RemoteInstallDeviceKind.Tablet | RemoteInstallDeviceKind.Phone));
        SelectRemoteInstallAllKindsCommand = new RelayCommand(() => SetRemoteInstallDeviceKind(RemoteInstallDeviceKind.Tablet | RemoteInstallDeviceKind.Phone | RemoteInstallDeviceKind.Watch));
        SelectFixedRemoteInstallProjectModeCommand = new RelayCommand(() => RemoteInstallPromptProject = false);
        SelectPromptRemoteInstallProjectModeCommand = new RelayCommand(() => RemoteInstallPromptProject = true);
        ChooseRemoteInstallProjectFolderCommand = new RelayCommand(ChooseRemoteInstallProjectFolder);
        RescanRemoteInstallModulesCommand = new RelayCommand(() => RefreshRemoteInstallModules(autoRecommendModule: false));
        RefreshRemoteInstallDevicesCommand = new RelayCommand(() => _ = RefreshRemoteInstallDevicesAsync());
        ToggleAdvancedRemoteInstallSettingsCommand = new RelayCommand(ToggleAdvancedRemoteInstallSettings);
        ApplyAdbIpHintCommand = new RelayCommand<string?>(ApplyAdbIpHint);
        ApplyBatch456RemoteInstallSlotsCommand = new RelayCommand(ApplyBatch456RemoteInstallSlots);
        if (TerminalCommandParameterRules.TryParseBluetoothAudioCommand(_draft.TerminalCommand, out var parsedBt, allowEmptyTarget: true))
        {
            _isBluetoothPresetSelected = true;
            _bluetoothControlAction = parsedBt.Action;
            _bluetoothTarget = parsedBt.Target;
        }
        else if (TerminalCommandParameterRules.TryParseDefaultBrowserCommand(_draft.TerminalCommand, out var parsedBrowser, allowEmptyTarget: true))
        {
            _isDefaultBrowserPresetSelected = true;
            _selectedDefaultBrowserKey = parsedBrowser.Key;
        }

        if (IsRemoteInstallMode)
        {
            if (!RemoteInstallPromptProject)
            {
                RefreshRemoteInstallModules(autoRecommendModule: string.IsNullOrWhiteSpace(_draft.RemoteInstallModule));
            }
            _ = RefreshRemoteInstallDevicesAsync();
        }
    }

    public string Title => IsExisting ? "실행 항목 편집" : "새 실행 항목";
    public Guid CategoryId { get; }
    public string CategoryName { get; }
    public SlotKey SlotKey { get; }
    public string KeyText { get; }
    public bool IsExisting => _snippetId.HasValue;
    public bool CanDelete => IsExisting;
    public bool CanTransfer => IsExisting;
    public bool CanExportPackage => IsExisting && _exportSnippetPackageUseCase is not null;
    public bool CanImportPackage => _importSnippetPackageUseCase is not null;
    public bool ShowTestExecuteButton => _testExecuteAction is not null && !IsFolderAction;
    public bool CanTestExecute => ShowTestExecuteButton && !_isTestExecuting;

    public ICommand TestExecuteCommand { get; }
    public ICommand ExportSnippetPackageCommand { get; }
    public ICommand ImportSnippetPackageCommand { get; }

    public IReadOnlyList<SnippetTransferTargetContainer> TransferTargetContainers { get; }

    public bool HasMultipleTransferContainers => TransferTargetContainers.Count > 1;

    public SnippetTransferTargetContainer? SelectedTransferContainer
    {
        get => _selectedTransferContainer;
        set
        {
            if (!SetProperty(ref _selectedTransferContainer, value))
            {
                return;
            }

            TransferTargetSlots = value?.Slots ?? [];
            SelectedTransferTarget = TransferTargetSlots.FirstOrDefault();
        }
    }

    public IReadOnlyList<SnippetTransferTargetSlot> TransferTargetSlots
    {
        get => _transferTargetSlots;
        private set => SetProperty(ref _transferTargetSlots, value);
    }

    public IReadOnlyList<SnippetMediaProviderOption> MediaProviderOptions => SnippetMediaProviderOption.All;
    public IReadOnlyList<PasteShortcutModeOption> PasteShortcutModeOptions => PasteShortcutModeOption.All;
    public IReadOnlyList<TerminalShellOption> TerminalShellOptions => TerminalShellOption.All;

    public IReadOnlyList<SnippetMediaCommandOption> MediaCommandOptions
    {
        get => _mediaCommandOptions;
        private set => SetProperty(ref _mediaCommandOptions, value);
    }

    public SnippetTransferTargetSlot? SelectedTransferTarget
    {
        get => _selectedTransferTarget;
        set => SetProperty(ref _selectedTransferTarget, value);
    }

    public string SnippetTitle
    {
        get => _draft.Title;
        set
        {
            if (SetDraftValue(_draft.Title, value, static (draft, v) => draft.Title = v))
            {
                _hasAutoFilledTitle = false;
                NotifyDetectedAudioIconChanged();
            }
        }
    }

    public string Content
    {
        get => _draft.Content;
        set => SetDraftValue(_draft.Content, value, static (draft, v) => draft.Content = v);
    }

    public PasteShortcutMode PasteShortcutMode
    {
        get => _draft.PasteShortcutMode;
        set => SetDraftValue(_draft.PasteShortcutMode, value, static (draft, v) => draft.PasteShortcutMode = v);
    }

    public SnippetActionType ActionType
    {
        get => _draft.ActionType;
        private set
        {
            if (_draft.ActionType == value) return;

            _draft.SetActionType(value);
            OnPropertyChanged();
            NotifyActionModeTransition();
        }
    }

    public ActionEditorPanel EditorPanel => _draft.EditorPanel;

    public bool IsPasteAction
    {
        get => EditorPanel == ActionEditorPanel.Paste;
        set { if (value && !IsPasteAction) ActivatePasteTextMode(); }
    }

    public bool IsOpenLaunchAction
    {
        get => EditorPanel == ActionEditorPanel.OpenLaunch;
        set { if (value && !IsOpenLaunchAction) ActivateOpenFileMode(); }
    }

    public bool IsMediaAction
    {
        get => EditorPanel == ActionEditorPanel.Media;
        set { if (value && !IsMediaAction) ActivateMediaMode(); }
    }

    public bool IsSystemUtilityAction
    {
        get => EditorPanel == ActionEditorPanel.SystemUtility;
        set { if (value && !IsSystemUtilityAction) ActivateTurnOffDisplayMode(); }
    }

    public bool IsTerminalAction
    {
        get => EditorPanel == ActionEditorPanel.Terminal;
        set { if (value && !IsTerminalAction) ActivateCustomTerminalMode(); }
    }

    public bool IsAndroidAction
    {
        get => EditorPanel == ActionEditorPanel.Android;
        set { if (value && !IsAndroidAction) ActivateAdbConnectMode(); }
    }

    public bool IsActionSlotMode
    {
        get => !IsFolderAction;
        set
        {
            if (value && IsFolderAction)
            {
                RestoreLastNonFolderActionMode();
            }
        }
    }

    public bool IsFolderAction
    {
        get => EditorPanel == ActionEditorPanel.Folder;
        set { if (value && !IsFolderAction) ActivateFolderMode(); }
    }

    public int ExistingDescendantCount => _existingDescendantCount;
    public bool HasExistingChildren => _existingDescendantCount > 0;
    public string FolderChildrenSummaryText => $"현재 하위 항목 {_existingDescendantCount}개가 들어 있습니다.";

    public string LaunchPath
    {
        get => _draft.LaunchPath;
        set
        {
            if (_draft.LaunchPath == value) return;
            _draft.SetLaunchPath(value);
            OnPropertyChanged();
            NotifyImageChanged();
        }
    }

    public FileActionMode SelectedFileActionMode
    {
        get => _draft.FileActionMode;
        set
        {
            if (_draft.FileActionMode == value) return;
            _draft.SetFileActionMode(value);
            OnPropertyChanged();
            NotifyActionModeTransition();
        }
    }

    public bool IsPasteTextMode
    {
        get => ActionType == SnippetActionType.PasteText;
        set { if (value) ActivatePasteTextMode(); }
    }

    public bool IsFilePasteMode
    {
        get => ActionType == SnippetActionType.LaunchFile && SelectedFileActionMode == FileActionMode.Paste;
        set { if (value) ActivatePasteFileMode(); }
    }

    public bool IsFileLaunchMode
    {
        get => ActionType == SnippetActionType.LaunchFile && SelectedFileActionMode == FileActionMode.Launch;
        set { if (value) ActivateOpenFileMode(); }
    }

    public bool IsLaunchUrlMode
    {
        get => ActionType == SnippetActionType.LaunchUrl;
        set { if (value) ActivateOpenUrlMode(); }
    }

    public bool IsTimerMode
    {
        get => ActionType == SnippetActionType.Timer;
        set { if (value) ActivateTimerMode(); }
    }

    public bool IsRemoteInstallMode
    {
        get => ActionType == SnippetActionType.RemoteInstall;
        set { if (value) ActivateRemoteInstallAction(); }
    }

    public string FilePathLabel => IsFilePasteMode ? "붙여넣을 파일" : "실행할 파일, 폴더 또는 바로 가기";
    public string FilePickerButtonText => IsFilePasteMode ? "파일 선택" : "파일/바로 가기 선택";

    public string LaunchUrl
    {
        get => _draft.LaunchUrl;
        set
        {
            if (SetDraftValue(_draft.LaunchUrl, value, static (draft, v) => draft.SetLaunchUrl(v)))
            {
                ScheduleAutoFetchWebMetadata(value);
            }
        }
    }

    public bool IsFetchingWebMetadata
    {
        get => _isFetchingWebMetadata;
        private set
        {
            if (SetProperty(ref _isFetchingWebMetadata, value))
            {
                OnPropertyChanged(nameof(FetchWebMetadataButtonText));
                OnPropertyChanged(nameof(CanFetchWebMetadata));
                FetchWebPageMetadataCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanFetchWebMetadata => !IsFetchingWebMetadata;

    public string FetchWebMetadataButtonText =>
        IsFetchingWebMetadata ? "불러오는 중..." : "프로필 사진·이름 가져오기";

    public string WebMetadataStatusMessage
    {
        get => _webMetadataStatusMessage;
        private set
        {
            if (SetProperty(ref _webMetadataStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasWebMetadataStatusMessage));
            }
        }
    }

    public bool HasWebMetadataStatusMessage => !string.IsNullOrWhiteSpace(WebMetadataStatusMessage);

    public bool CanPasteClipboardImage => _clipboardImageReader is not null && _draft.CanStoreImages;

    public IRelayCommand FetchWebPageMetadataCommand { get; }

    public ICommand PasteImageFromClipboardCommand { get; }

    public SnippetMediaProvider SelectedMediaProvider
    {
        get => _draft.MediaProvider;
        set
        {
            if (_draft.MediaProvider == value) return;
            _draft.SetMediaProvider(value);
            OnPropertyChanged();
            MediaCommandOptions = SnippetMediaCommandOption.ForProvider(value);
            OnPropertyChanged(nameof(SelectedMediaCommand));
            OnPropertyChanged(nameof(IsSpotifyMediaProvider));
            OnPropertyChanged(nameof(ShowSpotifyMediaConnectionNotice));
            NotifyImageChanged();
        }
    }

    public SnippetMediaCommand SelectedMediaCommand
    {
        get => _draft.MediaCommand;
        set
        {
            if (_draft.MediaCommand == value) return;
            _draft.SetMediaCommand(value);
            OnPropertyChanged();
            NotifyImageChanged();
        }
    }

    public bool IsSpotifyMediaProvider => SelectedMediaProvider == SnippetMediaProvider.Spotify;
    public bool ShowSpotifyMediaConnectionNotice => IsMediaAction && IsSpotifyMediaProvider && !_isSpotifyConnected;
    public string SpotifyMediaConnectionNotice => "Spotify 연결 전에도 저장할 수 있습니다. 실행하려면 설정에서 Spotify를 연결해 주세요.";

    public string TerminalCommand
    {
        get => _draft.TerminalCommand;
        set
        {
            if (!SetDraftValue(_draft.TerminalCommand, value, static (draft, v) => draft.TerminalCommand = v))
            {
                return;
            }

            if (TerminalCommandParameterRules.TryParseBluetoothAudioCommand(value, out var btCmd, allowEmptyTarget: true))
            {
                _isBluetoothPresetSelected = true;
                _isDefaultBrowserPresetSelected = false;
                _bluetoothControlAction = btCmd.Action;
                _bluetoothTarget = btCmd.Target;
                OnPropertyChanged(nameof(IsBluetoothConnectAction));
                OnPropertyChanged(nameof(IsBluetoothDisconnectAction));
                OnPropertyChanged(nameof(BluetoothTarget));
            }
            else if (TerminalCommandParameterRules.TryParseDefaultBrowserCommand(value, out var browserPreset, allowEmptyTarget: true))
            {
                _isBluetoothPresetSelected = false;
                _isDefaultBrowserPresetSelected = true;
                _selectedDefaultBrowserKey = browserPreset.Key;
                OnPropertyChanged(nameof(SelectedDefaultBrowserKey));
            }
            else
            {
                _isBluetoothPresetSelected = false;
                _isDefaultBrowserPresetSelected = false;
            }

            NotifyActionModeTransition();
        }
    }

    public bool ShowAdvancedTerminalSettings
    {
        get => _showAdvancedTerminalSettings || IsCustomTerminalCommandActive;
        set
        {
            if (_showAdvancedTerminalSettings == value) return;
            _showAdvancedTerminalSettings = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowTerminalCommandEditor));
        }
    }

    public bool IsTurnOffDisplayPresetActive
    {
        get => ActionType == SnippetActionType.TerminalCommand
            && TerminalCommandParameterRules.IsTurnOffDisplayCommand(TerminalCommand);
        set { if (value) ActivateTurnOffDisplayMode(); }
    }

    public bool IsAdbPairingPresetActive
    {
        get => ActionType == SnippetActionType.TerminalCommand
            && TerminalCommandParameterRules.IsAdbWirelessConnectCommand(TerminalCommand);
        set { if (value) ActivateAdbConnectMode(); }
    }

    public bool IsBluetoothPresetActive
    {
        get => ActionType == SnippetActionType.TerminalCommand
            && (_isBluetoothPresetSelected
                || TerminalCommandParameterRules.TryParseBluetoothAudioCommand(TerminalCommand, out _, allowEmptyTarget: true));
        set { if (value) ActivateBluetoothMode(); }
    }

    public bool IsDefaultBrowserPresetActive
    {
        get => ActionType == SnippetActionType.TerminalCommand
            && (_isDefaultBrowserPresetSelected
                || TerminalCommandParameterRules.IsDefaultBrowserCommand(TerminalCommand));
        set { if (value) ActivateDefaultBrowserMode(); }
    }

    public IReadOnlyList<DefaultBrowserPreset> DefaultBrowserOptions =>
        TerminalCommandParameterRules.DefaultBrowserPresets;

    public string SelectedDefaultBrowserKey
    {
        get => _selectedDefaultBrowserKey;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(_selectedDefaultBrowserKey, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _selectedDefaultBrowserKey = value;
            OnPropertyChanged();
            if (IsDefaultBrowserPresetActive)
            {
                SyncDefaultBrowserTerminalCommand();
            }
        }
    }

    public bool IsCustomTerminalCommandActive =>
        ActionType == SnippetActionType.TerminalCommand
        && !IsTurnOffDisplayPresetActive
        && !IsAdbPairingPresetActive
        && !IsBluetoothPresetActive
        && !IsDefaultBrowserPresetActive;

    public bool ShowTerminalCommandEditor =>
        ActionType == SnippetActionType.TerminalCommand && ShowAdvancedTerminalSettings;

    public BluetoothAudioActionKind BluetoothControlAction
    {
        get => _bluetoothControlAction;
        set
        {
            if (_bluetoothControlAction == value) return;
            _bluetoothControlAction = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsBluetoothConnectAction));
            OnPropertyChanged(nameof(IsBluetoothDisconnectAction));
            if (IsBluetoothPresetActive) SyncBluetoothTerminalCommand();
            NotifyDetectedAudioIconChanged();
        }
    }

    public bool IsBluetoothConnectAction
    {
        get => BluetoothControlAction == BluetoothAudioActionKind.Connect;
        set { if (value) BluetoothControlAction = BluetoothAudioActionKind.Connect; }
    }

    public bool IsBluetoothDisconnectAction
    {
        get => BluetoothControlAction == BluetoothAudioActionKind.Disconnect;
        set { if (value) BluetoothControlAction = BluetoothAudioActionKind.Disconnect; }
    }

    public string BluetoothTarget
    {
        get => _bluetoothTarget;
        set
        {
            if (_bluetoothTarget == value) return;
            _bluetoothTarget = value;
            OnPropertyChanged();
            if (IsBluetoothPresetActive) SyncBluetoothTerminalCommand();
            NotifyDetectedAudioIconChanged();
        }
    }

    public string DetectedAudioDeviceIconResourcePath =>
        AudioPresetIconResolver.GetAutoIconResourcePath(
            TerminalCommandParameterRules.BuildBluetoothAudioCommand(BluetoothControlAction, BluetoothTarget),
            SnippetTitle) ?? string.Empty;

    public bool HasDetectedAudioDeviceIcon => !string.IsNullOrWhiteSpace(DetectedAudioDeviceIconResourcePath);

    private void NotifyDetectedAudioIconChanged()
    {
        OnPropertyChanged(nameof(DetectedAudioDeviceIconResourcePath));
        OnPropertyChanged(nameof(HasDetectedAudioDeviceIcon));
    }

    public IRelayCommand ChooseBluetoothDeviceCommand { get; }
    public IRelayCommand ToggleAdvancedTerminalSettingsCommand { get; }
    public IRelayCommand SelectRemoteInstallTabletCommand { get; }
    public IRelayCommand SelectRemoteInstallPhoneCommand { get; }
    public IRelayCommand SelectRemoteInstallWatchCommand { get; }
    public IRelayCommand SelectRemoteInstallTabletPhoneComboCommand { get; }
    public IRelayCommand SelectRemoteInstallAllKindsCommand { get; }
    public IRelayCommand SelectFixedRemoteInstallProjectModeCommand { get; }
    public IRelayCommand SelectPromptRemoteInstallProjectModeCommand { get; }
    public IRelayCommand ChooseRemoteInstallProjectFolderCommand { get; }
    public IRelayCommand RescanRemoteInstallModulesCommand { get; }
    public IRelayCommand RefreshRemoteInstallDevicesCommand { get; }
    public IRelayCommand ToggleAdvancedRemoteInstallSettingsCommand { get; }
    public IRelayCommand<string?> ApplyAdbIpHintCommand { get; }
    public IRelayCommand ApplyBatch456RemoteInstallSlotsCommand { get; }

    public IReadOnlyList<AdbSlotIpHint> CategoryAdbIpHints { get; }
    public bool HasCategoryAdbIpHints => CategoryAdbIpHints.Count > 0;

    public IReadOnlyList<AndroidAppModuleOption> RemoteInstallModuleOptions
    {
        get => _remoteInstallModuleOptions;
        private set
        {
            if (SetProperty(ref _remoteInstallModuleOptions, value))
            {
                OnPropertyChanged(nameof(HasRemoteInstallModuleOptions));
            }
        }
    }

    public bool HasRemoteInstallModuleOptions => _remoteInstallModuleOptions.Count > 0;

    public RemoteInstallDeviceKind RemoteInstallDeviceKind
    {
        get => _draft.RemoteInstallDeviceKind;
        set
        {
            if (!SetDraftValue(_draft.RemoteInstallDeviceKind, value, static (draft, v) => draft.RemoteInstallDeviceKind = v))
            {
                return;
            }

            OnPropertyChanged(nameof(IsRemoteInstallTabletSelected));
            OnPropertyChanged(nameof(IsRemoteInstallPhoneSelected));
            OnPropertyChanged(nameof(IsRemoteInstallWatchSelected));
            OnPropertyChanged(nameof(IsRemoteInstallTabletPhoneComboSelected));
            OnPropertyChanged(nameof(IsRemoteInstallAllKindsSelected));
            OnPropertyChanged(nameof(RemoteInstallDeviceKindSelectionSummary));
        }
    }

    public bool IsRemoteInstallTabletSelected => RemoteInstallDeviceKind.HasFlag(RemoteInstallDeviceKind.Tablet);
    public bool IsRemoteInstallPhoneSelected => RemoteInstallDeviceKind.HasFlag(RemoteInstallDeviceKind.Phone);
    public bool IsRemoteInstallWatchSelected => RemoteInstallDeviceKind.HasFlag(RemoteInstallDeviceKind.Watch);
    public bool IsRemoteInstallTabletPhoneComboSelected =>
        RemoteInstallDeviceKind == (RemoteInstallDeviceKind.Tablet | RemoteInstallDeviceKind.Phone);
    public bool IsRemoteInstallAllKindsSelected =>
        RemoteInstallDeviceKind == (RemoteInstallDeviceKind.Tablet | RemoteInstallDeviceKind.Phone | RemoteInstallDeviceKind.Watch);

    public string RemoteInstallDeviceKindSelectionSummary
    {
        get
        {
            var count = RemoteInstallRules.SplitSelectedDeviceKinds(RemoteInstallDeviceKind).Count;
            var label = RemoteInstallRules.GetDeviceKindKoreanLabel(RemoteInstallDeviceKind);
            return count <= 1
                ? $"선택됨: {label} (다른 기기 버튼을 추가로 눌러 동시 설치 가능)"
                : $"선택됨: {label} ({count}종 동시 설치 · 1회 빌드 후 연결된 기기에 병렬 설치)";
        }
    }

    public string RemoteInstallProjectPath
    {
        get => _draft.RemoteInstallProjectPath;
        set
        {
            if (SetDraftValue(_draft.RemoteInstallProjectPath, value, static (draft, v) => draft.RemoteInstallProjectPath = v))
            {
                RefreshRemoteInstallModules(autoRecommendModule: true);
            }
        }
    }

    public string RemoteInstallModule
    {
        get => _draft.RemoteInstallModule;
        set => SetDraftValue(_draft.RemoteInstallModule, value, static (draft, v) => draft.RemoteInstallModule = v);
    }

    public string RemoteInstallTargetDevice
    {
        get => _draft.RemoteInstallTargetDevice;
        set => SetDraftValue(_draft.RemoteInstallTargetDevice, value, static (draft, v) => draft.RemoteInstallTargetDevice = v);
    }

    public bool RemoteInstallLaunchAfterInstall
    {
        get => _draft.RemoteInstallLaunchAfterInstall;
        set => SetDraftValue(_draft.RemoteInstallLaunchAfterInstall, value, static (draft, v) => draft.RemoteInstallLaunchAfterInstall = v);
    }

    public bool RemoteInstallPromptProject
    {
        get => _draft.RemoteInstallPromptProject;
        set
        {
            if (!SetDraftValue(_draft.RemoteInstallPromptProject, value, static (draft, v) => draft.RemoteInstallPromptProject = v))
            {
                return;
            }

            OnPropertyChanged(nameof(IsFixedRemoteInstallProjectMode));
            OnPropertyChanged(nameof(Batch456ButtonText));
            OnPropertyChanged(nameof(Batch456ButtonToolTip));

            if (!value)
            {
                if (string.IsNullOrWhiteSpace(RemoteInstallProjectPath))
                {
                    var candidatePath = ResolveInitialRemoteInstallProjectPath();
                    if (!string.IsNullOrWhiteSpace(candidatePath))
                    {
                        RemoteInstallProjectPath = candidatePath;
                    }
                }
                else
                {
                    RefreshRemoteInstallModules(autoRecommendModule: string.IsNullOrWhiteSpace(RemoteInstallModule));
                }
            }

            if (RemoteInstallRules.IsAutoGeneratedSlotTitle(SnippetTitle))
            {
                SnippetTitle = RemoteInstallRules.RecommendDefaultSlotTitle(
                    RemoteInstallProjectPath,
                    RemoteInstallDeviceKind,
                    value);
            }

            ErrorMessage = string.Empty;
        }
    }

    public bool IsFixedRemoteInstallProjectMode => !RemoteInstallPromptProject;

    public string Batch456ButtonText => RemoteInstallPromptProject
        ? "슬롯 4·5·6 일괄 배치 (실행 시 선택) ⚡"
        : "슬롯 4·5·6 한 번에 배치 ⚡";

    public string Batch456ButtonToolTip => RemoteInstallPromptProject
        ? "실행 시 프로젝트 선택 모드로 이 카테고리의 슬롯 4(태블릿)·5(폰)·6(워치)을 한 번에 저장합니다."
        : "현재 프로젝트 기준으로 이 카테고리의 슬롯 4(태블릿)·5(폰)·6(워치)을 한 번에 저장합니다.";

    public bool ShowAdvancedRemoteInstallSettings
    {
        get => _showAdvancedRemoteInstallSettings || !string.IsNullOrWhiteSpace(RemoteInstallTargetDevice);
        set => SetProperty(ref _showAdvancedRemoteInstallSettings, value);
    }

    public string RemoteInstallConnectedDevicesSummary
    {
        get => _remoteInstallConnectedDevicesSummary;
        private set => SetProperty(ref _remoteInstallConnectedDevicesSummary, value);
    }

    public SnippetTerminalShell SelectedTerminalShell
    {
        get => _draft.TerminalShell;
        set => SetDraftValue(_draft.TerminalShell, value, static (draft, v) => draft.TerminalShell = v);
    }

    public bool RunAsAdministrator
    {
        get => _draft.RunAsAdministrator;
        set => SetDraftValue(_draft.RunAsAdministrator, value, static (draft, v) => draft.RunAsAdministrator = v);
    }

    public bool OpenTerminalWindow
    {
        get => _draft.OpenTerminalWindow;
        set => SetDraftValue(_draft.OpenTerminalWindow, value, static (draft, v) => draft.OpenTerminalWindow = v);
    }

    public string TerminalWorkingDirectory
    {
        get => _draft.TerminalWorkingDirectory;
        set => SetDraftValue(_draft.TerminalWorkingDirectory, value, static (draft, v) => draft.TerminalWorkingDirectory = v);
    }

    public string AdbDeviceIp
    {
        get => _draft.AdbDeviceIp;
        set => SetDraftValue(_draft.AdbDeviceIp, value, static (draft, v) => draft.AdbDeviceIp = v);
    }

    public string Description
    {
        get => _draft.Description;
        set
        {
            if (SetDraftValue(_draft.Description, value, static (draft, v) => draft.Description = v))
            {
                _hasAutoFilledDescription = false;
            }
        }
    }

    public bool IsSlotEnabled
    {
        get => _isSlotEnabled;
        set => SetProperty(ref _isSlotEnabled, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string? ThumbnailPath => _draft.GetPreviewThumbnailPath();
    public bool HasImage => _draft.HasImage;
    public SlotImageMode SlotImageMode => _draft.SlotImageMode;

    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CopySnippetCommand { get; }
    public ICommand MoveSnippetCommand { get; }
    public ICommand ChooseImageCommand { get; }
    public ICommand RemoveImageCommand { get; }
    public ICommand ChooseLaunchFileCommand { get; }
    public ICommand ChooseLaunchFolderCommand { get; }
    public ICommand ChooseInstalledAppCommand { get; }
    public ICommand ChooseTerminalWorkingDirectoryCommand { get; }

    private async Task SaveAsync()
    {
        if (_isPersistenceBusy)
        {
            return;
        }

        CancelWebMetadataFetch();

        var confirmDeleteChildren = false;
        if (_originalActionType == SnippetActionType.Folder
            && ActionType != SnippetActionType.Folder
            && HasExistingChildren)
        {
            if (!_dialogService.Confirm(
                "폴더 유형 변경",
                $"폴더를 다른 실행 타입으로 변경하면 폴더 안의 하위 항목 {ExistingDescendantCount}개가 모두 삭제됩니다.\n계속 저장할까요?"))
            {
                return;
            }

            confirmDeleteChildren = true;
        }

        SetPersistenceBusy(true);
        try
        {
            var autoIcon = _runOffUiThread
                ? await Task.Run(() => _draft.PrepareAutoIconForSave())
                : _draft.PrepareAutoIconForSave();
            if (_isDeactivated)
            {
                return;
            }

            NotifyImageChanged();
            var request = BuildSaveRequest(autoIcon, confirmDeleteChildren);
            var result = _runOffUiThread
                ? await Task.Run(() => _saveSnippetUseCase.Execute(request))
                : _saveSnippetUseCase.Execute(request);
            if (_isDeactivated)
            {
                return;
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? string.Empty;
                return;
            }

            if (result.SavedSlotOnly)
            {
                _originalIsSlotEnabled = IsSlotEnabled;
                _draft.DeleteCurrentUnsavedImage();
                _showStatus($"슬롯 {KeyText} 설정을 저장했습니다.");
                _afterDelete();
                return;
            }

            if (ActionType == SnippetActionType.LaunchUrl && !string.IsNullOrWhiteSpace(result.NormalizedLaunchUrl))
            {
                ApplyNormalizedLaunchUrl(result.NormalizedLaunchUrl);
            }

            var snippet = result.Snippet!;
            _draft.MarkSaved();
            _originalIsSlotEnabled = IsSlotEnabled;
            ErrorMessage = string.Empty;
            _showStatus($"{snippet.Title} 저장됨.");
            _afterSave(snippet);
        }
        catch (Exception ex)
        {
            ErrorMessage = "저장 중 오류가 발생했습니다.";
            _loggingService?.Log($"Failed to save snippet for slot {SlotKey}.", ex);
        }
        finally
        {
            SetPersistenceBusy(false);
        }
    }

    private SaveSnippetRequest BuildSaveRequest(AutoIconCacheEntry? autoIcon, bool confirmDeleteChildren = false) =>
        new(
            CategoryId,
            SlotKey,
            _snippetId,
            IsSlotEnabled,
            _originalIsSlotEnabled,
            _draft.ToSnippetSaveData(autoIcon),
            _parentSnippetId,
            confirmDeleteChildren);

    private void Cancel()
    {
        CancelWebMetadataFetch();
        _draft.DeleteCurrentUnsavedImage();
        _cancel();
    }

    private async Task DeleteAsync()
    {
        if (!_snippetId.HasValue || _isPersistenceBusy) return;
        var confirmMessage = HasExistingChildren
            ? $"이 폴더와 안의 하위 항목 {ExistingDescendantCount}개가 모두 삭제됩니다.\n정말 삭제할까요?"
            : "이 실행 항목을 삭제할까요?";
        if (!_dialogService.Confirm("실행 항목 삭제", confirmMessage)) return;

        SetPersistenceBusy(true);
        try
        {
            CancelWebMetadataFetch();
            _draft.DeleteCurrentUnsavedImage();
            var snippetId = _snippetId.Value;
            if (_runOffUiThread)
            {
                await Task.Run(() => _deleteSnippetUseCase.Execute(snippetId));
            }
            else
            {
                _deleteSnippetUseCase.Execute(snippetId);
            }

            if (_isDeactivated)
            {
                return;
            }

            _showStatus("실행 항목을 삭제했습니다.");
            _afterDelete();
        }
        catch (Exception ex)
        {
            ErrorMessage = "삭제 중 오류가 발생했습니다.";
            _loggingService?.Log($"Failed to delete snippet for slot {SlotKey}.", ex);
        }
        finally
        {
            SetPersistenceBusy(false);
        }
    }

    private void SetPersistenceBusy(bool busy)
    {
        _isPersistenceBusy = busy;
        _saveCommand.NotifyCanExecuteChanged();
        _deleteCommand.NotifyCanExecuteChanged();
    }

    private async Task TestExecuteAsync()
    {
        if (_testExecuteAction is null || _isTestExecuting || IsFolderAction)
        {
            return;
        }

        if (!_draft.TryBuildPreviewExecutableAction(
            _snippetId ?? Guid.Empty,
            SlotKey,
            CategoryId,
            out var action,
            out var errorMessage) || action is null)
        {
            ErrorMessage = errorMessage ?? "테스트 실행할 내용을 입력해 주세요.";
            _showStatus(ErrorMessage);
            return;
        }

        ErrorMessage = string.Empty;
        _isTestExecuting = true;
        OnPropertyChanged(nameof(CanTestExecute));
        _testExecuteCommand.NotifyCanExecuteChanged();
        try
        {
            await _testExecuteAction(action);
        }
        finally
        {
            _isTestExecuting = false;
            OnPropertyChanged(nameof(CanTestExecute));
            _testExecuteCommand.NotifyCanExecuteChanged();
        }
    }

    private bool SetDraftValue<T>(
        T currentValue,
        T newValue,
        Action<ExecutableActionEditDraft, T> apply,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(currentValue, newValue))
        {
            return false;
        }

        apply(_draft, newValue);
        OnPropertyChanged(propertyName);
        return true;
    }

    public void OnDeactivated()
    {
        _isDeactivated = true;
        CancelWebMetadataFetch();
        CancelRemoteInstallDeviceScan();
    }
}
