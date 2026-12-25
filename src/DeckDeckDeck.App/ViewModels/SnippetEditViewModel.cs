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

public sealed class SnippetEditViewModel : ObservableObject, IViewDeactivationHandler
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
    private readonly AsyncRelayCommand _exportSnippetPackageCommand;
    private readonly AsyncRelayCommand _importSnippetPackageCommand;
    private readonly AsyncRelayCommand _testExecuteCommand;
    private readonly Func<ExecutableAction, Task>? _testExecuteAction;
    private CancellationTokenSource? _webMetadataCts;
    private CancellationTokenSource? _remoteInstallDeviceScanCts;
    private long _remoteInstallDeviceScanVersion;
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

        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(Cancel);
        DeleteCommand = new RelayCommand(Delete);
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

    public void DropImageFiles(IReadOnlyList<string> sourcePaths)
    {
        if (SlotEditCommon.TryDropSingleImage(sourcePaths, ReplaceImageFromPath, out var error)) return;

        ErrorMessage = error ?? string.Empty;
    }

    private void Save()
    {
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

        var autoIcon = _draft.PrepareAutoIconForSave();
        NotifyImageChanged();

        var result = _saveSnippetUseCase.Execute(BuildSaveRequest(autoIcon, confirmDeleteChildren));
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

    private void Delete()
    {
        if (!_snippetId.HasValue) return;
        var confirmMessage = HasExistingChildren
            ? $"이 폴더와 안의 하위 항목 {ExistingDescendantCount}개가 모두 삭제됩니다.\n정말 삭제할까요?"
            : "이 실행 항목을 삭제할까요?";
        if (!_dialogService.Confirm("실행 항목 삭제", confirmMessage)) return;

        CancelWebMetadataFetch();
        _draft.DeleteCurrentUnsavedImage();
        _deleteSnippetUseCase.Execute(_snippetId.Value);
        _showStatus("실행 항목을 삭제했습니다.");
        _afterDelete();
    }

    private void CopySnippet() => TransferSnippet(SnippetTransferOperation.Copy);

    private void MoveSnippet() => TransferSnippet(SnippetTransferOperation.Move);

    private void TransferSnippet(SnippetTransferOperation operation)
    {
        if (!_snippetId.HasValue)
        {
            ErrorMessage = "저장된 실행 항목만 복사하거나 이동할 수 있습니다.";
            return;
        }

        if (SelectedTransferTarget is null)
        {
            ErrorMessage = "대상 슬롯을 선택해 주세요.";
            return;
        }

        var isCopy = operation == SnippetTransferOperation.Copy;
        var (actionText, particle) = SlotEditCommon.GetTransferText(isCopy);
        var targetSlotKey = SelectedTransferTarget.SlotKey;
        var targetCategoryId = SelectedTransferContainer?.CategoryId ?? CategoryId;
        var targetParentSnippetId = SelectedTransferContainer is not null
            ? SelectedTransferContainer.ParentSnippetId
            : _parentSnippetId;
        var hasExplicitContainer = SelectedTransferContainer is not null;
        var autoIcon = _draft.PrepareAutoIconForSave();
        NotifyImageChanged();

        var existingDescendantCount = 0;
        SlotEditCommon.ExecuteTransferWithConfirmation(
            _dialogService,
            _loggingService,
            SlotKey,
            "실행 항목",
            isCopy,
            overwriteConfirmed =>
            {
                var transferResult = ExecuteTransferSnippet(
                    operation,
                    targetCategoryId,
                    targetParentSnippetId,
                    hasExplicitContainer,
                    targetSlotKey,
                    autoIcon,
                    overwriteConfirmed);
                existingDescendantCount = transferResult.ExistingTargetDescendantCount;
                return transferResult;
            },
            r => (r.NeedsOverwriteConfirmation, r.ExistingTargetTitle, r.Succeeded, r.ErrorMessage),
            existing => existingDescendantCount > 0
                ? $"슬롯 {targetSlotKey.GetDisplayText()}에 이미 '{existing}' 폴더가 있습니다.\n기존 폴더와 하위 항목 {existingDescendantCount}개를 덮어쓸까요?"
                : $"슬롯 {targetSlotKey.GetDisplayText()}에 이미 '{existing}' 실행 항목이 있습니다.\n기존 실행 항목을 덮어쓸까요?",
            result =>
            {
                if (ActionType == SnippetActionType.LaunchUrl && !string.IsNullOrWhiteSpace(result.NormalizedLaunchUrl))
                {
                    ApplyNormalizedLaunchUrl(result.NormalizedLaunchUrl);
                }

                _draft.MarkSaved();
                _originalIsSlotEnabled = IsSlotEnabled;
                _afterSave(result.Snippet!);
                _showStatus($"슬롯 {targetSlotKey.GetDisplayText()}{particle} 실행 항목을 {actionText}했습니다.");
            },
            msg => ErrorMessage = msg);
    }

    private TransferSnippetResult ExecuteTransferSnippet(
        SnippetTransferOperation operation,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        bool hasExplicitContainer,
        SlotKey targetSlotKey,
        AutoIconCacheEntry? autoIcon,
        bool overwriteConfirmed) =>
        _transferSnippetUseCase.Execute(new TransferSnippetRequest(
            CategoryId,
            _snippetId,
            SlotKey,
            targetSlotKey,
            IsSlotEnabled,
            operation,
            BuildSaveRequest(autoIcon),
            overwriteConfirmed,
            _parentSnippetId,
            targetCategoryId,
            targetParentSnippetId,
            hasExplicitContainer));

    private void ChooseImage()
    {
        if (SlotEditCommon.TryChooseImage(_draft.CanStoreImages, _dialogService, ReplaceImageFromPath, out var error)) return;
        if (error is not null) ErrorMessage = error;
    }

    private void ReplaceImageFromPath(string sourcePath)
    {
        ReplaceImageFromPath(sourcePath, isAutoFetched: false);
    }

    private void ReplaceImageFromPath(string sourcePath, bool isAutoFetched)
    {
        try
        {
            _draft.ReplaceImageFromPath(sourcePath);
            _hasAutoFetchedWebImage = isAutoFetched;
            NotifyImageChanged();
            ErrorMessage = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _loggingService?.Log($"Image processing failed for snippet slot {SlotKey}.", ex);
        }
    }

    private void RemoveImage()
    {
        _hasAutoFetchedWebImage = false;
        _draft.RemoveImage();
        NotifyImageChanged();
    }

    private void PasteImageFromClipboard()
    {
        if (!_draft.CanStoreImages)
        {
            ErrorMessage = "이미지 저장소가 준비되지 않았습니다.";
            return;
        }

        if (_clipboardImageReader is null)
        {
            ErrorMessage = "클립보드 이미지 읽기가 준비되지 않았습니다.";
            return;
        }

        string? tempPath = null;
        try
        {
            tempPath = _clipboardImageReader.TryReadImageToTempFile();
            if (string.IsNullOrWhiteSpace(tempPath))
            {
                WebMetadataStatusMessage = "클립보드에 붙여넣을 이미지가 없습니다.";
                return;
            }

            ReplaceImageFromPath(tempPath, isAutoFetched: false);
            if (string.IsNullOrEmpty(ErrorMessage))
            {
                WebMetadataStatusMessage = "클립보드 이미지를 적용했습니다.";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "클립보드 이미지를 처리하지 못했습니다.";
            _loggingService?.Log($"Clipboard image paste failed for snippet slot {SlotKey}.", ex);
        }
        finally
        {
            TryDeleteTempFile(tempPath);
        }
    }

    private async Task ExportSnippetPackageAsync()
    {
        if (!_snippetId.HasValue || _exportSnippetPackageUseCase is null || _isPackageTransferBusy)
        {
            return;
        }

        var defaultFileName = $"{SanitizeFileName(SnippetTitle)}.zip";
        var destinationPath = _dialogService.SelectSnippetExportZipPath(defaultFileName);
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return;
        }

        var snippetId = _snippetId.Value;
        SetPackageTransferBusy(true);
        try
        {
            var result = await RunOffUiThreadAsync(() => _exportSnippetPackageUseCase.Execute(
                new ExportSnippetPackageRequest(snippetId, destinationPath)));
            if (_isDeactivated)
            {
                return;
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "내보내기에 실패했습니다.";
                return;
            }

            ErrorMessage = string.Empty;
            var summary = $"{SnippetTitle} (총 {result.ItemCount}개 항목)을(를) 내보냈습니다.";
            _showStatus(summary);
            _dialogService.ShowInformation("내보내기 완료", $"{summary}\n다른 PC의 DeckDeckDeck에서 원하는 슬롯을 열어 '파일에서 가져오기 (.zip)'를 눌러 주세요.");
        }
        catch (Exception ex)
        {
            _loggingService?.Log($"Snippet package export failed for slot {SlotKey}.", ex);
            if (!_isDeactivated)
            {
                ErrorMessage = "내보내기 중 오류가 발생했습니다.";
            }
        }
        finally
        {
            SetPackageTransferBusy(false);
        }
    }

    private async Task ImportSnippetPackageAsync()
    {
        if (_importSnippetPackageUseCase is null || _isPackageTransferBusy)
        {
            return;
        }

        var sourcePath = _dialogService.SelectSnippetImportZipFile();
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        SetPackageTransferBusy(true);
        try
        {
            var result = await RunOffUiThreadAsync(() => _importSnippetPackageUseCase.Execute(new ImportSnippetPackageRequest(
                CategoryId,
                _parentSnippetId,
                SlotKey,
                sourcePath,
                OverwriteConfirmed: false)));
            if (_isDeactivated)
            {
                return;
            }

            if (result.NeedsOverwriteConfirmation)
            {
                var childNotice = result.ExistingTargetDescendantCount > 0
                    ? $"\n폴더 안의 하위 항목 {result.ExistingTargetDescendantCount}개도 함께 삭제됩니다."
                    : string.Empty;
                if (!_dialogService.Confirm(
                    "스니펫/폴더 가져오기",
                    $"슬롯 {KeyText}에 이미 '{result.ExistingTargetTitle}' 항목이 있습니다.\n기존 항목을 덮어쓰고 가져올까요?{childNotice}"))
                {
                    return;
                }

                result = await RunOffUiThreadAsync(() => _importSnippetPackageUseCase.Execute(new ImportSnippetPackageRequest(
                    CategoryId,
                    _parentSnippetId,
                    SlotKey,
                    sourcePath,
                    OverwriteConfirmed: true)));
                if (_isDeactivated)
                {
                    return;
                }
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "가져오기에 실패했습니다.";
                return;
            }

            CancelWebMetadataFetch();
            CancelRemoteInstallDeviceScan();
            _draft.DeleteCurrentUnsavedImage();
            ErrorMessage = string.Empty;
            _showStatus($"{result.ImportedRoot!.Title} (총 {result.ImportedItemCount}개 항목)을(를) 가져왔습니다.");
            _afterSave(result.ImportedRoot);
        }
        catch (Exception ex)
        {
            _loggingService?.Log($"Snippet package import failed for slot {SlotKey}.", ex);
            if (!_isDeactivated)
            {
                ErrorMessage = "가져오기 중 오류가 발생했습니다.";
            }
        }
        finally
        {
            SetPackageTransferBusy(false);
        }
    }

    private void SetPackageTransferBusy(bool isBusy)
    {
        if (_isPackageTransferBusy == isBusy)
        {
            return;
        }

        _isPackageTransferBusy = isBusy;
        _exportSnippetPackageCommand.NotifyCanExecuteChanged();
        _importSnippetPackageCommand.NotifyCanExecuteChanged();
    }

    private Task<T> RunOffUiThreadAsync<T>(Func<T> work) =>
        _runOffUiThread ? Task.Run(work) : Task.FromResult(work());

    private static string SanitizeFileName(string? rawName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = string.IsNullOrWhiteSpace(rawName)
            ? "snippet"
            : new string(rawName.Trim().Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "snippet" : cleaned;
    }

    private void ChooseLaunchFile()
    {
        var selectedPath = IsFilePasteMode ? _dialogService.SelectPasteFile() : _dialogService.SelectLaunchFile();
        if (selectedPath is null) return;

        LaunchPath = selectedPath;
        ErrorMessage = string.Empty;
    }

    private void ChooseInstalledApp()
    {
        var selected = _dialogService.SelectInstalledApp();
        if (selected is null) return;

        LaunchPath = selected.LaunchPath;
        if (string.IsNullOrWhiteSpace(SnippetTitle) || SnippetTitle == "새 실행 항목")
        {
            SnippetTitle = selected.DisplayName;
        }

        ErrorMessage = string.Empty;
    }

    private void ChooseLaunchFolder()
    {
        var selectedPath = _dialogService.SelectLaunchFolder();
        if (selectedPath is null) return;

        _draft.SetLaunchFolderPath(selectedPath);
        OnPropertyChanged(nameof(LaunchPath));
        ErrorMessage = string.Empty;
        NotifyImageChanged();
    }

    private void ChooseTerminalWorkingDirectory()
    {
        var selectedPath = _dialogService.SelectLaunchFolder();
        if (selectedPath is null) return;

        TerminalWorkingDirectory = selectedPath;
        ErrorMessage = string.Empty;
    }

    private void ActivatePasteTextMode() => SwitchActionMode(_draft.ActivatePasteText);

    private void ActivatePasteFileMode() => SwitchActionMode(_draft.ActivatePasteFile);

    private void ActivateOpenFileMode() => SwitchActionMode(_draft.ActivateOpenFile);

    private void ActivateOpenUrlMode() => SwitchActionMode(_draft.ActivateOpenUrl);

    private void ActivateMediaMode() => SwitchActionMode(_draft.ActivateMedia);

    private void ActivateTurnOffDisplayMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateTurnOffDisplay();
            if (CanApplyAutoTitle())
            {
                ApplyAutoTitle("화면 끄기");
            }

            if (CanApplyAutoDescription())
            {
                ApplyAutoDescription(TurnOffDisplayDefaultDescription);
            }
        });
    }

    private void ActivateBluetoothMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = true;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateBluetoothControl(_bluetoothControlAction, _bluetoothTarget);
        });
    }

    private void ActivateDefaultBrowserMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = true;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateDefaultBrowser(_selectedDefaultBrowserKey);
            ApplyDefaultBrowserAutoCopy();
        });
    }

    private void SyncDefaultBrowserTerminalCommand()
    {
        _draft.ApplyDefaultBrowserDefaults(_selectedDefaultBrowserKey);
        ApplyDefaultBrowserAutoCopy();
        OnPropertyChanged(nameof(TerminalCommand));
        OnPropertyChanged(nameof(ActionType));
        NotifyActionTypePresentationChanged();
    }

    private void ApplyDefaultBrowserAutoCopy()
    {
        var preset = TerminalCommandParameterRules.FindDefaultBrowserPreset(_selectedDefaultBrowserKey)
            ?? TerminalCommandParameterRules.DefaultBrowserPresets[0];
        if (CanApplyAutoTitle())
        {
            ApplyAutoTitle($"기본 브라우저 · {preset.SearchName}");
        }

        if (CanApplyAutoDescription())
        {
            ApplyAutoDescription($"{preset.SearchName} 이름을 클립보드에 복사하고 Windows 기본 앱 설정 창을 엽니다.");
        }
    }

    private void ActivateTimerMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _draft.ActivateTimer();
            if (CanApplyAutoTitle())
            {
                ApplyAutoTitle("타이머");
            }
        });
    }

    private void ActivateCustomTerminalMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = true;
            _draft.ActivateCustomTerminalCommand();
        });
    }

    private void ActivateAdbConnectMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateAdbConnect();
        });
    }

    private void ActivateRemoteInstallAction()
    {
        ClearUntouchedAutoFilledPresetCopy();
        _isBluetoothPresetSelected = false;
        _isDefaultBrowserPresetSelected = false;
        _draft.ActivateRemoteInstall();

        if (!RemoteInstallPromptProject && string.IsNullOrWhiteSpace(RemoteInstallProjectPath))
        {
            var candidatePath = ResolveInitialRemoteInstallProjectPath();
            if (!string.IsNullOrWhiteSpace(candidatePath))
            {
                RemoteInstallProjectPath = candidatePath;
            }
        }
        else if (!RemoteInstallPromptProject)
        {
            RefreshRemoteInstallModules(autoRecommendModule: string.IsNullOrWhiteSpace(RemoteInstallModule));
        }

        if (RemoteInstallRules.IsAutoGeneratedSlotTitle(SnippetTitle))
        {
            SnippetTitle = RemoteInstallRules.RecommendDefaultSlotTitle(
                RemoteInstallProjectPath,
                RemoteInstallDeviceKind,
                RemoteInstallPromptProject);
        }

        NotifyActionModeTransition();
        _ = RefreshRemoteInstallDevicesAsync();
    }

    private void ActivateFolderMode() => SwitchActionMode(_draft.ActivateFolder);

    private void SwitchActionMode(Action apply)
    {
        ClearUntouchedAutoFilledPresetCopy();
        apply();
        NotifyActionModeTransition();
    }

    private bool CanApplyAutoTitle() =>
        string.IsNullOrWhiteSpace(SnippetTitle) || SnippetTitle == "새 실행 항목" || _hasAutoFilledTitle;

    private bool CanApplyAutoDescription() =>
        string.IsNullOrWhiteSpace(Description) || _hasAutoFilledDescription;

    private void ApplyAutoTitle(string title)
    {
        _draft.Title = title;
        _hasAutoFilledTitle = true;
        OnPropertyChanged(nameof(SnippetTitle));
        NotifyDetectedAudioIconChanged();
    }

    private void ApplyAutoDescription(string description)
    {
        _draft.Description = description;
        _hasAutoFilledDescription = true;
        OnPropertyChanged(nameof(Description));
    }

    private void ClearUntouchedAutoFilledPresetCopy()
    {
        if (_hasAutoFilledTitle)
        {
            _draft.Title = string.Empty;
            _hasAutoFilledTitle = false;
            OnPropertyChanged(nameof(SnippetTitle));
            NotifyDetectedAudioIconChanged();
        }

        if (_hasAutoFilledDescription)
        {
            _draft.Description = string.Empty;
            _hasAutoFilledDescription = false;
            OnPropertyChanged(nameof(Description));
        }
    }

    private void SyncBluetoothTerminalCommand()
    {
        _draft.ApplyBluetoothControlDefaults(_bluetoothControlAction, _bluetoothTarget);
        NotifyTerminalPropertiesChanged();
    }

    private void ChooseBluetoothDevice()
    {
        var selected = _dialogService.SelectPairedBluetoothDevice();
        if (selected is null) return;

        BluetoothTarget = selected.MacAddress;
        if (CanApplyAutoTitle())
        {
            var suffix = IsBluetoothDisconnectAction ? "off" : "on";
            SnippetTitle = $"{selected.DisplayName} {suffix}";
        }

        ErrorMessage = string.Empty;
    }

    private void ToggleAdvancedTerminalSettings() =>
        ShowAdvancedTerminalSettings = !_showAdvancedTerminalSettings;

    private void ToggleAdvancedRemoteInstallSettings() =>
        ShowAdvancedRemoteInstallSettings = !_showAdvancedRemoteInstallSettings;

    private void ToggleRemoteInstallDeviceKind(RemoteInstallDeviceKind kind)
    {
        var updated = RemoteInstallDeviceKind.HasFlag(kind)
            ? RemoteInstallDeviceKind & ~kind
            : RemoteInstallDeviceKind | kind;

        // Keep at least one device kind selected so the user cannot accidentally clear all targets.
        if (updated == RemoteInstallDeviceKind.None)
        {
            return;
        }

        SetRemoteInstallDeviceKind(updated);
    }

    private void SetRemoteInstallDeviceKind(RemoteInstallDeviceKind kind)
    {
        RemoteInstallDeviceKind = kind;

        if (_remoteInstallModuleOptions.Count > 0)
        {
            var moduleNames = _remoteInstallModuleOptions.Select(static o => o.ModuleName).ToList();
            var recommended = RemoteInstallRules.RecommendModuleForDeviceKind(moduleNames, kind);
            if (!string.IsNullOrWhiteSpace(recommended))
            {
                RemoteInstallModule = recommended;
            }
        }

        if (RemoteInstallRules.IsAutoGeneratedSlotTitle(SnippetTitle))
        {
            SnippetTitle = RemoteInstallRules.RecommendDefaultSlotTitle(
                RemoteInstallProjectPath,
                kind,
                RemoteInstallPromptProject);
        }

        ErrorMessage = string.Empty;
    }

    private void ChooseRemoteInstallProjectFolder()
    {
        var selectedPath = _dialogService.SelectLaunchFolder();
        if (selectedPath is null) return;

        RemoteInstallProjectPath = selectedPath;
        if (RemoteInstallRules.IsAutoGeneratedSlotTitle(SnippetTitle))
        {
            SnippetTitle = RemoteInstallRules.RecommendDefaultSlotTitle(selectedPath, RemoteInstallDeviceKind);
        }

        ErrorMessage = string.Empty;
    }

    private void RefreshRemoteInstallModules(bool autoRecommendModule)
    {
        if (_androidRemoteInstallGateway is null || string.IsNullOrWhiteSpace(RemoteInstallProjectPath))
        {
            RemoteInstallModuleOptions = [];
            return;
        }

        var modules = _androidRemoteInstallGateway.ScanProjectModules(RemoteInstallProjectPath);
        RemoteInstallModuleOptions = modules
            .Select(static m => new AndroidAppModuleOption(
                m.ModuleName,
                string.IsNullOrWhiteSpace(m.ApplicationId)
                    ? m.ModuleName
                    : $"{m.ModuleName} ({m.ApplicationId})"))
            .ToList();

        if (modules.Count == 0)
        {
            return;
        }

        var moduleNames = modules.Select(static m => m.ModuleName).ToList();
        var currentNormalized = RemoteInstallRules.NormalizeModuleName(RemoteInstallModule);
        if (autoRecommendModule
            || string.IsNullOrWhiteSpace(currentNormalized)
            || !moduleNames.Contains(currentNormalized, StringComparer.OrdinalIgnoreCase))
        {
            var recommended = RemoteInstallRules.RecommendModuleForDeviceKind(moduleNames, RemoteInstallDeviceKind);
            if (!string.IsNullOrWhiteSpace(recommended))
            {
                RemoteInstallModule = recommended;
            }
        }
    }

    private async Task RefreshRemoteInstallDevicesAsync()
    {
        if (_isDeactivated)
        {
            return;
        }

        if (_androidRemoteInstallGateway is null)
        {
            RemoteInstallConnectedDevicesSummary = "ADB 실행기가 준비되지 않았습니다.";
            return;
        }

        var cts = ResetRemoteInstallDeviceScanCts();
        var version = Interlocked.Increment(ref _remoteInstallDeviceScanVersion);

        try
        {
            RemoteInstallConnectedDevicesSummary = "ADB 기기 스캔 및 4단계 분류 중...";
            var devices = await _androidRemoteInstallGateway.ScanConnectedDevicesAsync(cts.Token);
            if (_isDeactivated || version != Volatile.Read(ref _remoteInstallDeviceScanVersion))
            {
                return;
            }

            if (devices.Count == 0)
            {
                RemoteInstallConnectedDevicesSummary = "현재 연결된 ADB 기기가 없습니다. (1·2·3 슬롯으로 무선 ADB 연결 후 확인)";
                return;
            }

            RemoteInstallConnectedDevicesSummary =
                "감지됨: " + string.Join(" / ", devices.Select(static d => $"{d.DisplaySummary} ({d.ClassificationSource})"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isDeactivated && version == Volatile.Read(ref _remoteInstallDeviceScanVersion))
            {
                RemoteInstallConnectedDevicesSummary = $"ADB 기기 스캔 실패: {ex.Message}";
            }
        }
    }

    private void ApplyAdbIpHint(string? ipAddress)
    {
        RemoteInstallTargetDevice = ipAddress ?? string.Empty;
        ErrorMessage = string.Empty;
    }

    private void ApplyBatch456RemoteInstallSlots()
    {
        List<string> moduleNames = [];
        if (!RemoteInstallPromptProject)
        {
            if (string.IsNullOrWhiteSpace(RemoteInstallProjectPath))
            {
                ErrorMessage = RemoteInstallRules.ProjectPathRequiredMessage;
                return;
            }

            var modules = _androidRemoteInstallGateway?.ScanProjectModules(RemoteInstallProjectPath) ?? [];
            moduleNames = modules.Select(static m => m.ModuleName).ToList();
            if (moduleNames.Count == 0 && !string.IsNullOrWhiteSpace(RemoteInstallModule))
            {
                var fallbackMod = RemoteInstallRules.NormalizeModuleName(RemoteInstallModule);
                if (!string.IsNullOrWhiteSpace(fallbackMod))
                {
                    moduleNames.Add(fallbackMod);
                }
            }

            if (moduleNames.Count == 0)
            {
                ErrorMessage = "선택한 폴더에서 Android 앱 모듈(settings.gradle)을 찾지 못했습니다.";
                return;
            }
        }

        var batchTargets = new (SlotKey Slot, RemoteInstallDeviceKind Kind)[]
        {
            (SlotKey.Numpad4, RemoteInstallDeviceKind.Tablet),
            (SlotKey.Numpad5, RemoteInstallDeviceKind.Phone),
            (SlotKey.Numpad6, RemoteInstallDeviceKind.Watch)
        };

        Snippet? lastSaved = null;
        foreach (var (slot, kind) in batchTargets)
        {
            var moduleForKind = RemoteInstallPromptProject
                ? null
                : RemoteInstallRules.RecommendModuleForDeviceKind(moduleNames, kind) ?? moduleNames[0];
            var title = RemoteInstallRules.RecommendDefaultSlotTitle(
                RemoteInstallProjectPath,
                kind,
                RemoteInstallPromptProject);
            var description = RemoteInstallPromptProject
                ? $"{RemoteInstallRules.GetDeviceKindKoreanLabel(kind)} 원격설치 (실행 시 프로젝트 선택)"
                : $"{RemoteInstallRules.GetDeviceKindKoreanLabel(kind)} ({moduleForKind}) 원격설치";
            var saveData = new SnippetSaveData(
                Title: title,
                Content: string.Empty,
                Description: description,
                ImagePath: null,
                ThumbnailPath: null,
                ActionType: SnippetActionType.RemoteInstall,
                RemoteInstallProjectPath: RemoteInstallPromptProject ? null : RemoteInstallProjectPath.Trim(),
                RemoteInstallModule: moduleForKind,
                RemoteInstallDeviceKind: kind,
                RemoteInstallTargetDevice: null,
                RemoteInstallLaunchAfterInstall: RemoteInstallLaunchAfterInstall,
                RemoteInstallPromptProject: RemoteInstallPromptProject);

            var existingId = slot == SlotKey ? _snippetId : null;
            var result = _saveSnippetUseCase.Execute(new SaveSnippetRequest(
                CategoryId,
                slot,
                existingId,
                IsSlotEnabled: true,
                OriginalIsSlotEnabled: true,
                saveData,
                _parentSnippetId));

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "슬롯 4·5·6 일괄 배치에 실패했습니다.";
                return;
            }

            if (result.Snippet is not null)
            {
                lastSaved = result.Snippet;
            }
        }

        if (lastSaved is not null)
        {
            _draft.MarkSaved();
            ErrorMessage = string.Empty;
            _showStatus(RemoteInstallPromptProject
                ? "슬롯 4(태블릿) · 5(폰) · 6(워치) 실행 시 선택형 원격설치 구성을 저장했습니다."
                : "슬롯 4(태블릿) · 5(폰) · 6(워치) 원격설치 구성을 저장했습니다.");
            _afterSave(lastSaved);
        }
    }

    private string? ResolveInitialRemoteInstallProjectPath()
    {
        if (!string.IsNullOrWhiteSpace(_defaultRemoteInstallProjectPath)
            && Directory.Exists(_defaultRemoteInstallProjectPath))
        {
            return _defaultRemoteInstallProjectPath;
        }

        try
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                var watchYouDoinPath = Path.Combine(userProfile, "AndroidStudioProjects", "WatchYouDoin");
                if (Directory.Exists(watchYouDoinPath))
                {
                    return watchYouDoinPath;
                }
            }
        }
        catch
        {
            // Ignore directory discovery errors
        }

        return null;
    }

    private void NotifyActionModeTransition()
    {
        OnPropertyChanged(nameof(ActionType));
        OnPropertyChanged(nameof(SelectedFileActionMode));
        NotifyActionTypePresentationChanged();
        NotifyFileActionModeChanged();
        NotifyTerminalPropertiesChanged();
        OnPropertyChanged(nameof(ShowSpotifyMediaConnectionNotice));
        NotifyImageChanged();
        NotifyDetectedAudioIconChanged();
    }

    private void NotifyTerminalPropertiesChanged()
    {
        OnPropertyChanged(nameof(TerminalCommand));
        OnPropertyChanged(nameof(SelectedTerminalShell));
        OnPropertyChanged(nameof(OpenTerminalWindow));
        OnPropertyChanged(nameof(RunAsAdministrator));
        OnPropertyChanged(nameof(IsTurnOffDisplayPresetActive));
        OnPropertyChanged(nameof(IsAdbPairingPresetActive));
        OnPropertyChanged(nameof(IsBluetoothPresetActive));
        OnPropertyChanged(nameof(IsDefaultBrowserPresetActive));
        OnPropertyChanged(nameof(SelectedDefaultBrowserKey));
        OnPropertyChanged(nameof(IsBluetoothConnectAction));
        OnPropertyChanged(nameof(IsBluetoothDisconnectAction));
        OnPropertyChanged(nameof(BluetoothTarget));
        OnPropertyChanged(nameof(IsCustomTerminalCommandActive));
        OnPropertyChanged(nameof(ShowAdvancedTerminalSettings));
        OnPropertyChanged(nameof(ShowTerminalCommandEditor));
        ErrorMessage = string.Empty;
    }

    private void NotifyImageChanged()
    {
        OnPropertyChanged(nameof(ThumbnailPath));
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(SlotImageMode));
    }

    private void RestoreLastNonFolderActionMode()
    {
        switch (_lastNonFolderPanel)
        {
            case ActionEditorPanel.OpenLaunch:
                IsOpenLaunchAction = true;
                break;
            case ActionEditorPanel.Media:
                IsMediaAction = true;
                break;
            case ActionEditorPanel.SystemUtility:
                IsSystemUtilityAction = true;
                break;
            case ActionEditorPanel.Terminal:
                IsTerminalAction = true;
                break;
            case ActionEditorPanel.Android:
                IsAndroidAction = true;
                break;
            default:
                IsPasteAction = true;
                break;
        }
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

    private void NotifyActionTypePresentationChanged()
    {
        if (EditorPanel != ActionEditorPanel.Folder)
        {
            _lastNonFolderPanel = EditorPanel;
        }

        OnPropertyChanged(nameof(EditorPanel));
        OnPropertyChanged(nameof(IsActionSlotMode));
        OnPropertyChanged(nameof(IsPasteAction));
        OnPropertyChanged(nameof(IsOpenLaunchAction));
        OnPropertyChanged(nameof(IsMediaAction));
        OnPropertyChanged(nameof(IsSystemUtilityAction));
        OnPropertyChanged(nameof(IsTerminalAction));
        OnPropertyChanged(nameof(IsAndroidAction));
        OnPropertyChanged(nameof(IsFolderAction));
        OnPropertyChanged(nameof(ShowTestExecuteButton));
        OnPropertyChanged(nameof(CanTestExecute));
        _testExecuteCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsPasteTextMode));
        OnPropertyChanged(nameof(IsLaunchUrlMode));
        OnPropertyChanged(nameof(IsTimerMode));
        OnPropertyChanged(nameof(IsRemoteInstallMode));
    }

    private void NotifyFileActionModeChanged()
    {
        OnPropertyChanged(nameof(IsFileLaunchMode));
        OnPropertyChanged(nameof(IsFilePasteMode));
        OnPropertyChanged(nameof(FilePathLabel));
        OnPropertyChanged(nameof(FilePickerButtonText));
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

    private void ApplyNormalizedLaunchUrl(string? normalizedLaunchUrl)
    {
        if (!string.IsNullOrWhiteSpace(normalizedLaunchUrl))
        {
            _lastFetchedWebUrl = normalizedLaunchUrl;
        }

        var previousLaunchUrl = LaunchUrl;
        _draft.ApplyNormalizedLaunchUrl(normalizedLaunchUrl);
        if (previousLaunchUrl != LaunchUrl)
        {
            OnPropertyChanged(nameof(LaunchUrl));
        }
    }

    private void ScheduleAutoFetchWebMetadata(string rawUrl)
    {
        if (_webPageMetadataGateway is null || ActionType != SnippetActionType.LaunchUrl)
        {
            return;
        }

        if (!UrlRules.TryNormalize(rawUrl, out var normalizedUrl)
            || !Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri)
            || !WebPageMetadataRules.IsPublicWebUri(uri))
        {
            CancelWebMetadataFetch();
            return;
        }

        if (HasImage && !_hasAutoFetchedWebImage)
        {
            return;
        }

        if (string.Equals(normalizedUrl, _lastFetchedWebUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = DebounceAndFetchWebMetadataAsync(normalizedUrl);
    }

    private async Task DebounceAndFetchWebMetadataAsync(string normalizedUrl)
    {
        var cts = ResetWebMetadataCts();
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(650), cts.Token);
            if (cts.IsCancellationRequested || ActionType != SnippetActionType.LaunchUrl)
            {
                return;
            }

            await FetchWebPageMetadataCoreAsync(normalizedUrl, isManual: false, cts);
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task FetchWebPageMetadataAsync(bool isManual = true)
    {
        if (_webPageMetadataGateway is null)
        {
            WebMetadataStatusMessage = "웹페이지 정보 가져오기가 준비되지 않았습니다.";
            return;
        }

        if (!UrlRules.TryNormalize(LaunchUrl, out var normalizedUrl))
        {
            if (isManual)
            {
                WebMetadataStatusMessage = SnippetRules.LaunchUrlRequiredMessage;
            }

            return;
        }

        var cts = ResetWebMetadataCts();
        try
        {
            await FetchWebPageMetadataCoreAsync(normalizedUrl, isManual, cts);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FetchWebPageMetadataCoreAsync(
        string normalizedUrl,
        bool isManual,
        CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;
        IsFetchingWebMetadata = true;
        WebMetadataStatusMessage = "프로필 사진과 이름을 가져오는 중...";

        string? tempImagePath = null;
        try
        {
            var result = await _webPageMetadataGateway!.FetchAsync(normalizedUrl, cancellationToken);
            if (cancellationToken.IsCancellationRequested || ActionType != SnippetActionType.LaunchUrl)
            {
                TryDeleteTempFile(result.TempImagePath);
                return;
            }

            tempImagePath = result.TempImagePath;
            _lastFetchedWebUrl = normalizedUrl;

            if (!string.IsNullOrWhiteSpace(result.Title) && CanApplyAutoTitle())
            {
                ApplyAutoTitle(result.Title);
            }

            if (!string.IsNullOrWhiteSpace(tempImagePath)
                && _draft.CanStoreImages
                && (isManual || !HasImage || _hasAutoFetchedWebImage))
            {
                ReplaceImageFromPath(tempImagePath, isAutoFetched: true);
            }

            WebMetadataStatusMessage = result.Message ?? string.Empty;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _loggingService?.Log("Web metadata fetch failed in editor.", ex);
            WebMetadataStatusMessage = "웹페이지 정보를 가져오지 못했습니다.";
        }
        finally
        {
            TryDeleteTempFile(tempImagePath);
            if (ReferenceEquals(Volatile.Read(ref _webMetadataCts), cts))
            {
                IsFetchingWebMetadata = false;
            }
        }
    }

    public void OnDeactivated()
    {
        _isDeactivated = true;
        CancelWebMetadataFetch();
        CancelRemoteInstallDeviceScan();
    }

    private CancellationTokenSource ResetRemoteInstallDeviceScanCts()
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _remoteInstallDeviceScanCts, next);
        previous?.Cancel();
        previous?.Dispose();
        return next;
    }

    private void CancelRemoteInstallDeviceScan()
    {
        Interlocked.Increment(ref _remoteInstallDeviceScanVersion);
        var previous = Interlocked.Exchange(ref _remoteInstallDeviceScanCts, null);
        previous?.Cancel();
        previous?.Dispose();
    }

    private CancellationTokenSource ResetWebMetadataCts()
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _webMetadataCts, next);
        previous?.Cancel();
        previous?.Dispose();
        return next;
    }

    private void CancelWebMetadataFetch()
    {
        var previous = Interlocked.Exchange(ref _webMetadataCts, null);
        previous?.Cancel();
        previous?.Dispose();
        IsFetchingWebMetadata = false;
    }

    private static void TryDeleteTempFile(string? tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath))
        {
            return;
        }

        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
        }
    }

    private static IReadOnlyList<SnippetTransferTargetContainer> BuildTransferContainers(
        Guid currentCategoryId,
        string currentCategoryName,
        Guid? currentParentSnippetId,
        SnippetEditorState editorState)
    {
        if (editorState.TransferContainers is { Count: > 0 } containers)
        {
            return containers
                .Select(container => new SnippetTransferTargetContainer(
                    container.CategoryId,
                    container.ParentSnippetId,
                    container.Label,
                    SlotEditCommon.BuildTransferTargetSlots(container.Slots)
                        .Select(slot => new SnippetTransferTargetSlot(slot.SlotKey, slot.Label))
                        .ToList()))
                .ToList();
        }

        return
        [
            new SnippetTransferTargetContainer(
                currentCategoryId,
                currentParentSnippetId,
                currentCategoryName,
                SlotEditCommon.BuildTransferTargetSlots(editorState.TransferTargets)
                    .Select(slot => new SnippetTransferTargetSlot(slot.SlotKey, slot.Label))
                    .ToList())
        ];
    }
}

public sealed record SnippetTransferTargetContainer(
    Guid CategoryId,
    Guid? ParentSnippetId,
    string Label,
    IReadOnlyList<SnippetTransferTargetSlot> Slots);

public sealed record SnippetTransferTargetSlot(SlotKey SlotKey, string Label);

public sealed record AndroidAppModuleOption(string ModuleName, string DisplayLabel);

public sealed record SnippetMediaCommandOption(SnippetMediaCommand Command, string Label)
{
    public static IReadOnlyList<SnippetMediaCommandOption> SystemCommands { get; } =
    [
        new(SnippetMediaCommand.PlayPause, "재생/일시정지"),
        new(SnippetMediaCommand.PreviousTrack, "이전 곡"),
        new(SnippetMediaCommand.NextTrack, "다음 곡"),
        new(SnippetMediaCommand.Stop, "정지"),
        new(SnippetMediaCommand.Mute, "음소거"),
        new(SnippetMediaCommand.VolumeUp, "볼륨 증가"),
        new(SnippetMediaCommand.VolumeDown, "볼륨 감소")
    ];

    public static IReadOnlyList<SnippetMediaCommandOption> SpotifyCommands { get; } =
    [
        new(SnippetMediaCommand.PlayPause, "재생/일시정지"),
        new(SnippetMediaCommand.PreviousTrack, "이전 곡"),
        new(SnippetMediaCommand.NextTrack, "다음 곡"),
        new(SnippetMediaCommand.ToggleShuffle, "셔플 켜기/끄기"),
        new(SnippetMediaCommand.CycleRepeat, "반복 모드 변경"),
        new(SnippetMediaCommand.OpenSpotifyAndResume, "Spotify 앱 열고 재생 시도")
    ];

    public static IReadOnlyList<SnippetMediaCommandOption> All { get; } =
        SystemCommands.Concat(SpotifyCommands).DistinctBy(option => option.Command).ToList();

    public static IReadOnlyList<SnippetMediaCommandOption> ForProvider(SnippetMediaProvider provider) =>
        provider == SnippetMediaProvider.Spotify ? SpotifyCommands : SystemCommands;

    public static SnippetMediaCommand GetValidCommandForProvider(
        SnippetMediaProvider provider,
        SnippetMediaCommand command) =>
        MediaCommandRules.GetValidCommandForProvider(provider, command);
}

public sealed record PasteShortcutModeOption(PasteShortcutMode Mode, string Label)
{
    public static IReadOnlyList<PasteShortcutModeOption> All { get; } =
    [
        new(PasteShortcutMode.CtrlV, "기본 붙여넣기 (Ctrl+V)"),
        new(PasteShortcutMode.CtrlShiftV, "터미널 붙여넣기 (Ctrl+Shift+V)")
    ];
}

public sealed record TerminalShellOption(SnippetTerminalShell Shell, string Label)
{
    public static IReadOnlyList<TerminalShellOption> All { get; } =
    [
        new(SnippetTerminalShell.Cmd, "cmd"),
        new(SnippetTerminalShell.PowerShell, "PowerShell")
    ];
}

public sealed record SnippetMediaProviderOption(SnippetMediaProvider Provider, string Label)
{
    public static IReadOnlyList<SnippetMediaProviderOption> All { get; } =
    [
        new(SnippetMediaProvider.System, "Windows 기본 미디어 제어"),
        new(SnippetMediaProvider.Spotify, "Spotify")
    ];
}
