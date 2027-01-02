// 역할: 화면 이동 제어기(Navigator)가 필요로 하는 저장소, 유스케이스 및 화면 생성 의존성들을 묶어둔 데이터 구조입니다.
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

internal sealed record MainViewModelNavigatorDependencies(
    LoadHomeGridUseCase LoadHomeGridUseCase,
    LoadCategoryGridUseCase LoadCategoryGridUseCase,
    ICategoryRepository CategoryRepository,
    ISnippetRepository SnippetRepository,
    LoadCategoryEditorStateUseCase LoadCategoryEditorStateUseCase,
    LoadSnippetEditorStateUseCase LoadSnippetEditorStateUseCase,
    IHotkeyActionRepository HotkeyActionRepository,
    ISettingsRepository SettingsRepository,
    SaveCategoryUseCase SaveCategoryUseCase,
    DeleteCategoryUseCase DeleteCategoryUseCase,
    TransferCategoryUseCase TransferCategoryUseCase,
    MoveCategorySlotUseCase MoveCategorySlotUseCase,
    SaveSnippetUseCase SaveSnippetUseCase,
    DeleteSnippetUseCase DeleteSnippetUseCase,
    TransferSnippetUseCase TransferSnippetUseCase,
    MoveSnippetSlotUseCase MoveSnippetSlotUseCase,
    SaveHotkeyActionUseCase SaveHotkeyActionUseCase,
    SetHotkeyActionEnabledUseCase SetHotkeyActionEnabledUseCase,
    DeleteHotkeyActionUseCase DeleteHotkeyActionUseCase,
    ISaveAppPreferencesUseCase SaveAppPreferencesUseCase,
    ICreateManualBackupUseCase CreateManualBackupUseCase,
    IRestoreBackupUseCase RestoreBackupUseCase,
    IStartupRegistrationUseCase StartupRegistrationUseCase,
    IDialogAdapter DialogAdapter,
    SlotGridViewModelFactory SlotGridViewModelFactory,
    IImageFileRepository? ImageFileRepository,
    IAppLogger? Logger,
    ISnippetImageResolver? SnippetImageResolver,
    IStoredImagePathResolver? StoredImagePathResolver,
    ISpotifyConnectionUseCase SpotifyConnectionUseCase,
    IClipboardTextWriter ClipboardTextWriter,
    SlotTimerCoordinator? SlotTimerCoordinator = null,
    IAndroidRemoteInstallGateway? AndroidRemoteInstallGateway = null,
    IWebPageMetadataGateway? WebPageMetadataGateway = null,
    IClipboardImageReader? ClipboardImageReader = null,
    ExportSnippetPackageUseCase? ExportSnippetPackageUseCase = null,
    ImportSnippetPackageUseCase? ImportSnippetPackageUseCase = null);
