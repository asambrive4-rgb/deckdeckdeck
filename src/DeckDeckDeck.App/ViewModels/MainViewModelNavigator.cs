// 역할: 메인 화면에서 홈, 카테고리, 설정 화면 등으로의 화면 이동 및 뒤로 가기, 외부 파일·URL 드롭 등록 흐름을 제어합니다.
using System.IO;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

internal sealed class MainViewModelNavigator
{
    private const int MaxCachedCategories = 3;

    private readonly MainViewModelNavigatorDependencies _dependencies;
    private readonly Action _enterEditMode;
    private readonly Action _notifyDirectHotkeyCaptureStateChanged;
    private readonly Action _notifyDirectHotkeysChanged;
    private readonly Action? _onCacheInvalidated;
    private readonly MainViewModelViewFactory _viewFactory;
    private readonly Action<string> _showStatus;
    private readonly Action<object> _showViewModel;

    private HomeViewModel? _cachedHome;
    private readonly List<CachedCategoryEntry> _categoryLru = new(MaxCachedCategories);

    public MainViewModelNavigator(
        MainViewModelNavigatorDependencies dependencies,
        MainViewModelViewFactory viewFactory,
        Action<object> showViewModel,
        Action<string> showStatus,
        Action enterEditMode,
        Action notifyDirectHotkeysChanged,
        Action notifyDirectHotkeyCaptureStateChanged,
        Action? onCacheInvalidated = null)
    {
        _dependencies = dependencies;
        _viewFactory = viewFactory;
        _showViewModel = showViewModel;
        _showStatus = showStatus;
        _enterEditMode = enterEditMode;
        _notifyDirectHotkeysChanged = notifyDirectHotkeysChanged;
        _notifyDirectHotkeyCaptureStateChanged = notifyDirectHotkeyCaptureStateChanged;
        _onCacheInvalidated = onCacheInvalidated;
    }

    public void ShowHome()
    {
        _showViewModel(GetOrCreateHome());
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus("홈");
    }

    public void CreateCategory(SlotKey slotKey)
    {
        _enterEditMode();
        _showViewModel(_viewFactory.CreateCategoryEditor(
            slotKey,
            category: null,
            cancel: ShowHome,
            afterSave: _ =>
            {
                InvalidateHome();
                InvalidateCategoryCache();
                ShowHome();
            },
            afterDelete: () =>
            {
                InvalidateHome();
                InvalidateCategoryCache();
                ShowHome();
            }));
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus($"슬롯 {slotKey.GetDisplayText()}에 새 카테고리 만들기");
    }

    public void EditCategory(Category category)
    {
        _enterEditMode();
        _showViewModel(_viewFactory.CreateCategoryEditor(
            category.SlotKey,
            category,
            cancel: ShowHome,
            afterSave: _ =>
            {
                InvalidateHome();
                InvalidateCategoryCache();
                ShowHome();
            },
            afterDelete: () =>
            {
                InvalidateHome();
                InvalidateCategoryCache();
                ShowHome();
            }));
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus($"{category.Name} 편집");
    }

    public void OpenCategory(Category category) =>
        OpenCategory(category, bypassCache: false);

    public void OpenCategory(Category category, bool bypassCache)
    {
        OpenContainer(category, currentFolder: null, bypassCache);
    }

    public void OpenFolder(Category category, Snippet folder)
    {
        OpenContainer(category, folder, bypassCache: false);
    }

    private void OpenContainer(Category category, Snippet? currentFolder, bool bypassCache)
    {
        if (bypassCache)
        {
            InvalidateCategory(category.Id, currentFolder?.Id);
        }

        _showViewModel(GetOrCreateCategory(category, currentFolder));
    }

    private void OpenContainerById(Guid categoryId, Guid? parentSnippetId)
    {
        if (TryShowCachedCategory(categoryId, parentSnippetId))
        {
            return;
        }

        var category = _dependencies.CategoryRepository.GetById(categoryId);

        if (category is null)
        {
            InvalidateCategory(categoryId);
            ShowHome();
            return;
        }

        Snippet? folder = null;
        if (parentSnippetId.HasValue)
        {
            folder = _dependencies.SnippetRepository.GetById(parentSnippetId.Value);
            if (folder is null || folder.CategoryId != categoryId || folder.ActionType != SnippetActionType.Folder)
            {
                OpenContainer(category, currentFolder: null, bypassCache: false);
                return;
            }
        }

        OpenContainer(category, folder, bypassCache: false);
    }

    private void EditSnippet(Category category, Snippet? currentFolder, SlotKey slotKey, Snippet? snippet)
    {
        _enterEditMode();
        var parentSnippetId = currentFolder?.Id;
        _showViewModel(_viewFactory.CreateSnippetEditor(
            category,
            parentSnippetId,
            slotKey,
            snippet,
            cancel: () => OpenContainerById(category.Id, parentSnippetId),
            afterSave: _ =>
            {
                InvalidateCategoryCache();
                OpenContainerById(category.Id, parentSnippetId);
            },
            afterDelete: () =>
            {
                InvalidateCategoryCache();
                OpenContainerById(category.Id, parentSnippetId);
            }));
    }

    private void ShowSettings(Action returnTo)
    {
        _enterEditMode();
        _showViewModel(_viewFactory.CreateSettings(
            cancel: returnTo,
            afterSave: () =>
            {
                // Settings can change slot enablement and other grid-facing flags.
                InvalidateHome();
                InvalidateCategoryCache();
                returnTo();
            }));
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus("설정");
    }

    public void ShowHotkeys()
    {
        _enterEditMode();
        _showViewModel(_viewFactory.CreateHotkeyList(
            CreateHotkey,
            EditHotkey,
            ShowHome,
            ShowHotkeys,
            NotifyHotkeysChanged));
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus("핫키");
    }

    private void CreateHotkey()
    {
        _enterEditMode();
        _showViewModel(_viewFactory.CreateHotkeyEditor(
            action: null,
            ShowHotkeys,
            _ =>
            {
                ShowHotkeys();
                NotifyHotkeysChanged();
            },
            () =>
            {
                ShowHotkeys();
                NotifyHotkeysChanged();
            },
            _notifyDirectHotkeyCaptureStateChanged));
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus("새 핫키 만들기");
    }

    private void EditHotkey(HotkeyAction action)
    {
        _enterEditMode();
        _showViewModel(_viewFactory.CreateHotkeyEditor(
            action,
            ShowHotkeys,
            _ =>
            {
                ShowHotkeys();
                NotifyHotkeysChanged();
            },
            () =>
            {
                ShowHotkeys();
                NotifyHotkeysChanged();
            },
            _notifyDirectHotkeyCaptureStateChanged));
        // [removed from top bar] 네비 위치 문구 — TopBarTitle과 역할 겹침.
        // _showStatus($"{action.Title} 핫키 편집");
    }

    private void NotifyHotkeysChanged() => _notifyDirectHotkeysChanged();

    private HomeViewModel GetOrCreateHome()
    {
        if (_cachedHome is not null)
        {
            return _cachedHome;
        }

        _cachedHome = _viewFactory.CreateHome(
            OpenCategory,
            EditCategory,
            CreateCategory,
            () => ShowSettings(ShowHome),
            ShowHotkeys,
            ReorderCategory);
        return _cachedHome;
    }

    private CategoryViewModel GetOrCreateCategory(Category category, Snippet? currentFolder)
    {
        var parentSnippetId = currentFolder?.Id;
        if (TryGetCachedCategory(category.Id, parentSnippetId, touch: true, out var cached))
        {
            return cached;
        }

        var categoryId = category.Id;
        Action backAction = currentFolder is null
            ? ShowHome
            : () => OpenContainerById(categoryId, currentFolder.ParentSnippetId);

        var created = _viewFactory.CreateCategory(
            category,
            currentFolder,
            backAction,
            () => ShowSettings(() => OpenContainerById(categoryId, parentSnippetId)),
            (cat, slotKey, snippet) => EditSnippet(cat, currentFolder, slotKey, snippet),
            OpenFolder,
            (source, target) => ReorderSnippet(categoryId, parentSnippetId, source, target),
            (slotKey, payload) => HandleExternalDropToSnippet(categoryId, parentSnippetId, slotKey, payload));
        AddCategoryToCache(category.Id, parentSnippetId, created);
        return created;
    }

    private void ReorderCategory(SlotKey sourceSlotKey, SlotKey targetSlotKey)
    {
        try
        {
            var result = _dependencies.MoveCategorySlotUseCase.Execute(
                new MoveCategorySlotRequest(sourceSlotKey, targetSlotKey, OverwriteConfirmed: false));

            if (result.NeedsOverwriteConfirmation)
            {
                if (!_dependencies.DialogAdapter.Confirm(
                    "카테고리 이동",
                    $"슬롯 {targetSlotKey.GetDisplayText()}에 이미 '{result.ExistingTargetName}' 카테고리가 있습니다.\n기존 카테고리와 안의 실행 항목을 덮어쓸까요?"))
                {
                    return;
                }

                result = _dependencies.MoveCategorySlotUseCase.Execute(
                    new MoveCategorySlotRequest(sourceSlotKey, targetSlotKey, OverwriteConfirmed: true));
            }

            if (result.IsNoOp)
            {
                return;
            }

            if (!result.Succeeded)
            {
                _showStatus(result.ErrorMessage ?? "카테고리 이동에 실패했습니다.");
                return;
            }

            InvalidateHome();
            InvalidateCategoryCache();
            ShowHome();
            _showStatus($"슬롯 {targetSlotKey.GetDisplayText()}로 카테고리를 이동했습니다.");
        }
        catch (Exception)
        {
            _showStatus("카테고리 이동에 실패했습니다.");
        }
    }

    private void ReorderSnippet(Guid categoryId, Guid? parentSnippetId, SlotKey sourceSlotKey, SlotKey targetSlotKey)
    {
        try
        {
            var result = _dependencies.MoveSnippetSlotUseCase.Execute(
                new MoveSnippetSlotRequest(
                    categoryId,
                    sourceSlotKey,
                    targetSlotKey,
                    SlotConflictResolution.None,
                    ParentSnippetId: parentSnippetId));

            if (result.NeedsOverwriteConfirmation)
            {
                var childNotice = result.ExistingTargetDescendantCount > 0
                    ? $"\n(덮어쓰기를 선택하면 폴더 안의 하위 항목 {result.ExistingTargetDescendantCount}개도 함께 삭제됩니다.)"
                    : string.Empty;
                var choice = _dependencies.DialogAdapter.ConfirmSnippetSlotConflict(
                    "실행 항목 이동",
                    $"슬롯 {targetSlotKey.GetDisplayText()}에 이미 '{result.ExistingTargetName}' 실행 항목이 있습니다.\n두 항목의 위치를 교체할까요, 아니면 기존 항목을 덮어쓸까요?{childNotice}");
                if (choice == SlotConflictResolution.None)
                {
                    return;
                }

                result = _dependencies.MoveSnippetSlotUseCase.Execute(
                    new MoveSnippetSlotRequest(
                        categoryId,
                        sourceSlotKey,
                        targetSlotKey,
                        choice,
                        ParentSnippetId: parentSnippetId));
            }

            if (result.IsNoOp)
            {
                return;
            }

            if (!result.Succeeded)
            {
                _showStatus(result.ErrorMessage ?? "실행 항목 이동에 실패했습니다.");
                return;
            }

            InvalidateCategoryCache();
            OpenContainerById(categoryId, parentSnippetId);
            _showStatus(result.WasSwapped
                ? $"슬롯 {sourceSlotKey.GetDisplayText()}와 {targetSlotKey.GetDisplayText()}의 실행 항목을 교체했습니다."
                : $"슬롯 {targetSlotKey.GetDisplayText()}로 실행 항목을 이동했습니다.");
        }
        catch (Exception)
        {
            _showStatus("실행 항목 이동에 실패했습니다.");
        }
    }

    private void HandleExternalDropToSnippet(
        Guid categoryId,
        Guid? parentSnippetId,
        SlotKey slotKey,
        ExternalSlotDropPayload payload)
    {
        try
        {
            SnippetSaveData saveData;
            if (payload.Kind == ExternalSlotDropKind.FileOrFolder)
            {
                var path = payload.Value.Trim();
                var title = DeriveDropFileTitle(path);
                var autoIcon = _dependencies.SnippetImageResolver?.PrepareAutoIcon(
                    SnippetActionType.LaunchFile,
                    path,
                    null);
                saveData = new SnippetSaveData(
                    Title: title,
                    Content: string.Empty,
                    Description: string.Empty,
                    ImagePath: null,
                    ThumbnailPath: null,
                    ActionType: SnippetActionType.LaunchFile,
                    LaunchPath: path,
                    SlotImageMode: SlotImageMode.Auto,
                    AutoIcon: autoIcon,
                    LaunchUrl: null,
                    MediaProvider: null,
                    MediaCommand: null,
                    PasteShortcutMode: PasteShortcutMode.CtrlV,
                    TerminalCommand: null,
                    TerminalShell: null,
                    RunAsAdministrator: false,
                    FileActionMode: FileActionMode.Launch);
            }
            else
            {
                if (!UrlRules.TryNormalize(payload.Value, out var normalizedUrl))
                {
                    _showStatus("올바른 웹페이지 주소(URL)가 아닙니다.");
                    return;
                }

                var title = DeriveDropUrlTitle(normalizedUrl);
                saveData = new SnippetSaveData(
                    Title: title,
                    Content: string.Empty,
                    Description: string.Empty,
                    ImagePath: null,
                    ThumbnailPath: null,
                    ActionType: SnippetActionType.LaunchUrl,
                    LaunchPath: null,
                    SlotImageMode: SlotImageMode.Auto,
                    AutoIcon: null,
                    LaunchUrl: normalizedUrl,
                    MediaProvider: null,
                    MediaCommand: null,
                    PasteShortcutMode: PasteShortcutMode.CtrlV,
                    TerminalCommand: null,
                    TerminalShell: null,
                    RunAsAdministrator: false,
                    FileActionMode: FileActionMode.Launch);
            }

            var result = _dependencies.SaveSnippetUseCase.Execute(
                new SaveSnippetRequest(
                    categoryId,
                    slotKey,
                    SnippetId: null,
                    IsSlotEnabled: true,
                    OriginalIsSlotEnabled: true,
                    saveData,
                    parentSnippetId));

            if (!result.Succeeded || result.Snippet is null)
            {
                _showStatus(result.ErrorMessage ?? "드롭한 항목을 슬롯에 등록하지 못했습니다.");
                return;
            }

            InvalidateCategoryCache();
            OpenContainerById(categoryId, parentSnippetId);
            _showStatus($"슬롯 {slotKey.GetDisplayText()}에 '{result.Snippet.Title}' 추가됨.");
        }
        catch (Exception)
        {
            _showStatus("드롭한 항목을 슬롯에 등록하지 못했습니다.");
        }
    }

    private static string DeriveDropFileTitle(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(trimmed))
        {
            var dirName = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(dirName) ? trimmed : dirName;
        }

        var fileName = Path.GetFileNameWithoutExtension(trimmed);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            return fileName;
        }

        var fallback = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(fallback) ? trimmed : fallback;
    }

    private static string DeriveDropUrlTitle(string normalizedUrl)
    {
        if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.Host;
            return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Length > 4
                ? host[4..]
                : host;
        }

        return normalizedUrl;
    }

    private bool TryShowCachedCategory(Guid categoryId, Guid? parentSnippetId)
    {
        if (!TryGetCachedCategory(categoryId, parentSnippetId, touch: true, out var cached))
        {
            return false;
        }

        _showViewModel(cached);
        return true;
    }

    private bool TryGetCachedCategory(
        Guid categoryId,
        Guid? parentSnippetId,
        bool touch,
        out CategoryViewModel viewModel)
    {
        for (var i = 0; i < _categoryLru.Count; i++)
        {
            var entry = _categoryLru[i];
            if (entry.CategoryId != categoryId || entry.ParentSnippetId != parentSnippetId)
            {
                continue;
            }

            if (touch && i < _categoryLru.Count - 1)
            {
                _categoryLru.RemoveAt(i);
                _categoryLru.Add(entry);
            }

            viewModel = entry.ViewModel;
            return true;
        }

        viewModel = null!;
        return false;
    }

    private void AddCategoryToCache(Guid categoryId, Guid? parentSnippetId, CategoryViewModel viewModel)
    {
        // Replace any prior entry for the same container (defensive if factory is called twice).
        for (var i = _categoryLru.Count - 1; i >= 0; i--)
        {
            if (_categoryLru[i].CategoryId == categoryId && _categoryLru[i].ParentSnippetId == parentSnippetId)
            {
                _categoryLru.RemoveAt(i);
            }
        }

        _categoryLru.Add(new CachedCategoryEntry(categoryId, parentSnippetId, viewModel));
        while (_categoryLru.Count > MaxCachedCategories)
        {
            _categoryLru.RemoveAt(0);
        }
    }

    private void InvalidateHome()
    {
        _cachedHome = null;
        _onCacheInvalidated?.Invoke();
    }

    private void InvalidateCategory(Guid categoryId, Guid? parentSnippetId)
    {
        _categoryLru.RemoveAll(entry => entry.CategoryId == categoryId && entry.ParentSnippetId == parentSnippetId);
        _onCacheInvalidated?.Invoke();
    }

    private void InvalidateCategory(Guid categoryId)
    {
        _categoryLru.RemoveAll(entry => entry.CategoryId == categoryId);
        _onCacheInvalidated?.Invoke();
    }

    private void InvalidateCategoryCache()
    {
        _categoryLru.Clear();
        _onCacheInvalidated?.Invoke();
    }

    private readonly record struct CachedCategoryEntry(
        Guid CategoryId,
        Guid? ParentSnippetId,
        CategoryViewModel ViewModel);
}
