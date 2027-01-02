// 역할: 각 화면 경로(홈, 카테고리, 설정 등)에 알맞은 서브 뷰모델을 생성해주는 팩토리입니다.
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;

namespace DeckDeckDeck.App.ViewModels;

internal sealed class MainViewModelViewFactory
{
    private readonly MainViewModelNavigatorDependencies _dependencies;
    private readonly Func<Snippet, Task> _executeSnippet;
    private readonly Func<ExecutableAction, Task> _testExecuteAction;
    private readonly Action<string> _showStatus;

    public MainViewModelViewFactory(
        MainViewModelNavigatorDependencies dependencies,
        Func<Snippet, Task> executeSnippet,
        Func<ExecutableAction, Task> testExecuteAction,
        Action<string> showStatus)
    {
        _dependencies = dependencies;
        _executeSnippet = executeSnippet;
        _testExecuteAction = testExecuteAction;
        _showStatus = showStatus;
    }

    public HomeViewModel CreateHome(
        Action<Category> openCategory,
        Action<Category> editCategory,
        Action<SlotKey> createCategory,
        Action showSettings,
        Action showHotkeys,
        Action<SlotKey, SlotKey> reorderCategory)
    {
        return new HomeViewModel(
            _dependencies.LoadHomeGridUseCase.Execute(),
            _dependencies.SlotGridViewModelFactory,
            openCategory,
            editCategory,
            createCategory,
            showSettings,
            showHotkeys,
            reorderCategory);
    }

    public CategoryViewModel CreateCategory(
        Category category,
        Snippet? currentFolder,
        Action back,
        Action showSettings,
        Action<Category, SlotKey, Snippet?> editSnippet,
        Action<Category, Snippet> openFolder,
        Action<SlotKey, SlotKey> reorderSnippet,
        Action<SlotKey, ExternalSlotDropPayload>? onExternalDrop = null)
    {
        return new CategoryViewModel(
            category,
            _dependencies.LoadCategoryGridUseCase.Execute(category.Id, currentFolder?.Id),
            _dependencies.SlotGridViewModelFactory,
            back,
            showSettings,
            editSnippet,
            _executeSnippet,
            reorderSnippet,
            _dependencies.SlotTimerCoordinator,
            _dependencies.AndroidRemoteInstallGateway,
            currentFolder,
            openFolder,
            onExternalDrop);
    }

    public CategoryEditViewModel CreateCategoryEditor(
        SlotKey slotKey,
        Category? category,
        Action cancel,
        Action<Category> afterSave,
        Action afterDelete)
    {
        return new CategoryEditViewModel(
            slotKey,
            category,
            _dependencies.LoadCategoryEditorStateUseCase.Execute(
                new LoadCategoryEditorStateRequest(slotKey, category?.Id)),
            _dependencies.SaveCategoryUseCase,
            _dependencies.DeleteCategoryUseCase,
            _dependencies.TransferCategoryUseCase,
            _dependencies.DialogAdapter,
            cancel,
            afterSave,
            afterDelete,
            _showStatus,
            _dependencies.ImageFileRepository,
            _dependencies.Logger,
            _dependencies.StoredImagePathResolver);
    }

    public SnippetEditViewModel CreateSnippetEditor(
        Category category,
        Guid? parentSnippetId,
        SlotKey slotKey,
        Snippet? snippet,
        Action cancel,
        Action<Snippet> afterSave,
        Action afterDelete)
    {
        return new SnippetEditViewModel(
            category,
            slotKey,
            snippet,
            _dependencies.LoadSnippetEditorStateUseCase.Execute(
                new LoadSnippetEditorStateRequest(category.Id, slotKey, snippet?.Id, parentSnippetId)),
            _dependencies.SaveSnippetUseCase,
            _dependencies.DeleteSnippetUseCase,
            _dependencies.TransferSnippetUseCase,
            _dependencies.DialogAdapter,
            cancel,
            afterSave,
            afterDelete,
            _showStatus,
            _dependencies.ImageFileRepository,
            _dependencies.Logger,
            _dependencies.SnippetImageResolver,
            _dependencies.StoredImagePathResolver,
            _dependencies.AndroidRemoteInstallGateway,
            parentSnippetId,
            _dependencies.WebPageMetadataGateway,
            _dependencies.ClipboardImageReader,
            _dependencies.ExportSnippetPackageUseCase,
            _dependencies.ImportSnippetPackageUseCase,
            _testExecuteAction);
    }

    public SettingsViewModel CreateSettings(
        Action cancel,
        Action afterSave)
    {
        return new SettingsViewModel(
            _dependencies.SettingsRepository,
            _dependencies.SaveAppPreferencesUseCase,
            _dependencies.CreateManualBackupUseCase,
            _dependencies.RestoreBackupUseCase,
            _dependencies.StartupRegistrationUseCase,
            _dependencies.SpotifyConnectionUseCase,
            _dependencies.ClipboardTextWriter,
            _dependencies.DialogAdapter,
            cancel,
            afterSave,
            _showStatus,
            _dependencies.Logger,
            autoSaveOnChange: true);
    }

    public HotkeyListViewModel CreateHotkeyList(
        Action addHotkey,
        Action<HotkeyAction> editHotkey,
        Action back,
        Action reload,
        Action notifyHotkeysChanged)
    {
        return new HotkeyListViewModel(
            _dependencies.HotkeyActionRepository.GetAll(),
            _dependencies.SetHotkeyActionEnabledUseCase,
            _dependencies.DeleteHotkeyActionUseCase,
            _dependencies.DialogAdapter,
            addHotkey,
            editHotkey,
            back,
            reload,
            notifyHotkeysChanged,
            _showStatus);
    }

    public HotkeyEditViewModel CreateHotkeyEditor(
        HotkeyAction? action,
        Action cancel,
        Action<HotkeyAction> afterSave,
        Action afterDelete,
        Action notifyHotkeyCaptureStateChanged)
    {
        return new HotkeyEditViewModel(
            action,
            new HotkeyActionEditorState(SpotifyConnectionState.FromSettings(_dependencies.SettingsRepository.Load())),
            _dependencies.SaveHotkeyActionUseCase,
            _dependencies.DeleteHotkeyActionUseCase,
            _dependencies.DialogAdapter,
            cancel,
            afterSave,
            afterDelete,
            notifyHotkeyCaptureStateChanged,
            _showStatus,
            _dependencies.ImageFileRepository,
            _dependencies.Logger,
            _dependencies.SnippetImageResolver,
            _dependencies.StoredImagePathResolver,
            _testExecuteAction);
    }
}
