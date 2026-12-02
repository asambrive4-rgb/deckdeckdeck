// 역할: 메인 화면 표시 시 필요한 카테고리 슬롯 배치와 창 위치, 환경설정을 한 번에 불러와 화면에 제공합니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.UseCases;

public sealed class PrepareSnippetActionUseCase
{
    public PrepareSnippetActionResult Execute(PrepareSnippetActionRequest request)
    {
        var shouldHideBeforeExecute = ExecutableActionTypeCatalog.ShouldHideBeforeExecute(
            request.Action.ActionType,
            request.Action.FileActionMode,
            request.Settings.AutoHideAfterPaste);

        return new PrepareSnippetActionResult(shouldHideBeforeExecute);
    }
}

/// <summary>
/// Decides paste-palette Z-order policy from settings. Window visibility/minimized
/// handling stays in the window adapter.
/// </summary>
public sealed class PreparePastePalettePresentationUseCase
{
    public PreparePastePalettePresentationResult Execute(PreparePastePalettePresentationRequest request)
    {
        var zOrderMode = request.Settings.BringWindowToFrontOnHotkey
            ? PastePaletteZOrderMode.BringToFrontTemporarily
            : PastePaletteZOrderMode.SendToBottom;

        return new PreparePastePalettePresentationResult(zOrderMode);
    }
}

public sealed class SaveWindowPlacementUseCase
{
    private readonly IAppLogger? _logger;
    private readonly ISettingsRepository _settingsRepository;

    public SaveWindowPlacementUseCase(
        ISettingsRepository settingsRepository,
        IAppLogger? logger = null)
    {
        _settingsRepository = settingsRepository;
        _logger = logger;
    }

    public void Execute(SaveWindowPlacementRequest request)
    {
        try
        {
            _settingsRepository.SaveWindowPlacement(
                request.Left,
                request.Top,
                request.ScreenDeviceName);
        }
        catch (Exception ex)
        {
            _logger?.Log("Window placement save failed.", ex);
        }
    }
}

public sealed class LoadSettingsUseCase : ILoadSettingsUseCase
{
    private readonly ISettingsRepository _settingsRepository;

    public LoadSettingsUseCase(ISettingsRepository settingsRepository)
    {
        _settingsRepository = settingsRepository;
    }

    public AppSettings Execute()
    {
        return _settingsRepository.Load();
    }
}

public sealed class LoadHomeGridUseCase
{
    private readonly ICategoryRepository _categoryRepository;
    private readonly ISettingsRepository _settingsRepository;

    public LoadHomeGridUseCase(
        ICategoryRepository categoryRepository,
        ISettingsRepository settingsRepository)
    {
        _categoryRepository = categoryRepository;
        _settingsRepository = settingsRepository;
    }

    public HomeGridState Execute()
    {
        return new HomeGridState(
            _categoryRepository.GetAll(),
            _settingsRepository.Load());
    }
}

public sealed class LoadCategoryGridUseCase
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly ISnippetRepository _snippetRepository;

    public LoadCategoryGridUseCase(
        ISnippetRepository snippetRepository,
        ISettingsRepository settingsRepository)
    {
        _snippetRepository = snippetRepository;
        _settingsRepository = settingsRepository;
    }

    public CategoryGridState Execute(Guid categoryId, Guid? parentSnippetId = null)
    {
        var allCategorySnippets = _snippetRepository.GetAllByCategoryId(categoryId);
        var children = allCategorySnippets
            .Where(snippet => snippet.ParentSnippetId == parentSnippetId)
            .ToList();
        var folderChildCounts = allCategorySnippets
            .Where(snippet => snippet.ParentSnippetId.HasValue)
            .GroupBy(snippet => snippet.ParentSnippetId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());

        return new CategoryGridState(
            children,
            _settingsRepository.Load(),
            folderChildCounts);
    }
}

public sealed record PrepareSnippetActionRequest(
    ExecutableAction Action,
    AppSettings Settings)
{
    public PrepareSnippetActionRequest(Snippet snippet, AppSettings settings)
        : this(ExecutableAction.FromSnippet(snippet), settings)
    {
    }
}

public sealed record PrepareSnippetActionResult(bool ShouldHideBeforeExecute);

public sealed record PreparePastePalettePresentationRequest(AppSettings Settings);

public enum PastePaletteZOrderMode
{
    BringToFrontTemporarily,
    SendToBottom
}

public sealed record PreparePastePalettePresentationResult(PastePaletteZOrderMode ZOrderMode);

public sealed record SaveWindowPlacementRequest(
    double Left,
    double Top,
    string ScreenDeviceName);

public sealed record HomeGridState(
    IReadOnlyList<Category> Categories,
    AppSettings Settings);

public sealed record CategoryGridState(
    IReadOnlyList<Snippet> Snippets,
    AppSettings Settings,
    IReadOnlyDictionary<Guid, int>? FolderChildCounts = null);
