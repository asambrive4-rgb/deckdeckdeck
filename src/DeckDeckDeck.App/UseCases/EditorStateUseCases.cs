// 역할: 카테고리나 슬롯 편집 창을 열 때 필요한 기존 설정과 옵션 목록을 불러와 준비합니다.
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.UseCases;

public sealed class LoadCategoryEditorStateUseCase
{
    private readonly ICategoryRepository _categoryRepository;
    private readonly ISettingsRepository _settingsStore;

    public LoadCategoryEditorStateUseCase(
        ICategoryRepository categoryRepository,
        ISettingsRepository settingsStore)
    {
        _categoryRepository = categoryRepository;
        _settingsStore = settingsStore;
    }

    public CategoryEditorState Execute(LoadCategoryEditorStateRequest request)
    {
        var settings = _settingsStore.Load();
        var isSlotEnabled = !settings.EnabledCategorySlotKeys.TryGetValue(request.SlotKey, out var enabled)
            || enabled;
        var categoriesBySlot = _categoryRepository
            .GetAll()
            .Where(category => !request.CategoryId.HasValue || category.Id != request.CategoryId.Value)
            .ToDictionary(category => category.SlotKey);
        var transferTargets = SlotKeyCatalog.All
            .Where(slotKey => slotKey != request.SlotKey)
            .Select(slotKey =>
            {
                categoriesBySlot.TryGetValue(slotKey, out var category);
                return new TransferTargetState(slotKey, category?.Name);
            })
            .ToList();

        return new CategoryEditorState(isSlotEnabled, transferTargets);
    }
}

public sealed class LoadSnippetEditorStateUseCase
{
    private readonly ICategoryRepository? _categoryRepository;
    private readonly ISettingsRepository _settingsStore;
    private readonly ISnippetRepository _snippetRepository;

    public LoadSnippetEditorStateUseCase(
        ISnippetRepository snippetRepository,
        ISettingsRepository settingsStore,
        ICategoryRepository? categoryRepository = null)
    {
        _snippetRepository = snippetRepository;
        _settingsStore = settingsStore;
        _categoryRepository = categoryRepository;
    }

    public SnippetEditorState Execute(LoadSnippetEditorStateRequest request)
    {
        var settings = _settingsStore.Load();
        var isSlotEnabled = !settings.EnabledSnippetSlotKeys.TryGetValue(request.SlotKey, out var enabled)
            || enabled;

        // 카테고리 목록이 있으면 전체 스니펫을 1회만 조회하고 ToLookup으로 O(N) 처리해 4회 중복 DB 조회를 제거한다.
        IReadOnlyList<Snippet>? allSnippets = null;
        IReadOnlyList<Snippet> allCategorySnippets;
        if (_categoryRepository is not null)
        {
            allSnippets = _snippetRepository.GetAll();
            allCategorySnippets = allSnippets
                .Where(snippet => snippet.CategoryId == request.CategoryId)
                .ToList();
        }
        else
        {
            allCategorySnippets = _snippetRepository.GetAllByCategoryId(request.CategoryId);
        }

        var currentContainerSnippets = allCategorySnippets
            .Where(snippet => snippet.ParentSnippetId == request.ParentSnippetId)
            .ToList();
        var transferTargets = BuildSlotTargets(
            currentContainerSnippets,
            isCurrentContainer: true,
            request.SlotKey,
            request.SnippetId);

        var adbIpHints = allCategorySnippets
            .Where(static s => !string.IsNullOrWhiteSpace(s.AdbDeviceIp))
            .OrderBy(static s => s.SlotKey.GetSortOrder())
            .Select(static s => new AdbSlotIpHint(s.SlotKey, s.Title, s.AdbDeviceIp!.Trim()))
            .ToList();

        var defaultProjectPath = allCategorySnippets
            .Select(static s => s.RemoteInstallProjectPath)
            .FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));

        var existingDescendantCount = request.SnippetId.HasValue
            ? CountDescendantsInMemory(allCategorySnippets, request.SnippetId.Value)
            : 0;

        var transferContainers = allSnippets is not null
            ? BuildTransferContainers(allSnippets, request)
            : null;

        return new SnippetEditorState(
            isSlotEnabled,
            transferTargets,
            SpotifyConnectionState.FromSettings(settings),
            adbIpHints,
            defaultProjectPath,
            transferContainers,
            existingDescendantCount);
    }

    private static int CountDescendantsInMemory(IReadOnlyList<Snippet> categorySnippets, Guid rootId)
    {
        var childrenByParent = categorySnippets
            .Where(s => s.ParentSnippetId.HasValue)
            .ToLookup(s => s.ParentSnippetId!.Value);
        var count = 0;
        var visited = new HashSet<Guid> { rootId };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootId);
        while (queue.Count > 0)
        {
            foreach (var child in childrenByParent[queue.Dequeue()])
            {
                if (visited.Add(child.Id))
                {
                    count++;
                    queue.Enqueue(child.Id);
                }
            }
        }

        return count;
    }

    private IReadOnlyList<TransferContainerState>? BuildTransferContainers(
        IReadOnlyList<Snippet> allSnippets,
        LoadSnippetEditorStateRequest request)
    {
        if (_categoryRepository is null)
        {
            return null;
        }

        var categories = _categoryRepository.GetAll();
        var snippetsByCategory = allSnippets.ToLookup(snippet => snippet.CategoryId);
        var excludedFolderIds = CollectExcludedFolderIds(allSnippets, request.SnippetId);
        var containers = new List<TransferContainerState>();

        foreach (var category in categories)
        {
            var categorySnippets = snippetsByCategory[category.Id].ToList();

            AddContainerAndFolders(
                containers,
                category.Id,
                parentSnippetId: null,
                label: category.Name,
                categorySnippets,
                excludedFolderIds,
                request);
        }

        return containers;
    }

    private static void AddContainerAndFolders(
        List<TransferContainerState> containers,
        Guid categoryId,
        Guid? parentSnippetId,
        string label,
        IReadOnlyList<Snippet> categorySnippets,
        HashSet<Guid> excludedFolderIds,
        LoadSnippetEditorStateRequest request)
    {
        var isCurrentContainer = categoryId == request.CategoryId && parentSnippetId == request.ParentSnippetId;
        var containerSnippets = categorySnippets
            .Where(snippet => snippet.ParentSnippetId == parentSnippetId)
            .ToList();

        containers.Add(new TransferContainerState(
            categoryId,
            parentSnippetId,
            label,
            BuildSlotTargets(containerSnippets, isCurrentContainer, request.SlotKey, request.SnippetId)));

        var childFolders = containerSnippets
            .Where(snippet => snippet.ActionType == SnippetActionType.Folder && !excludedFolderIds.Contains(snippet.Id))
            .OrderBy(snippet => snippet.SlotKey.GetSortOrder());

        foreach (var folder in childFolders)
        {
            AddContainerAndFolders(
                containers,
                categoryId,
                folder.Id,
                $"{label} › {folder.Title}",
                categorySnippets,
                excludedFolderIds,
                request);
        }
    }

    private static IReadOnlyList<TransferTargetState> BuildSlotTargets(
        IReadOnlyList<Snippet> containerSnippets,
        bool isCurrentContainer,
        SlotKey currentSlotKey,
        Guid? currentSnippetId)
    {
        var snippetsBySlot = containerSnippets
            .Where(snippet => !currentSnippetId.HasValue || snippet.Id != currentSnippetId.Value)
            .ToDictionary(snippet => snippet.SlotKey);

        return SlotKeyCatalog.All
            .Where(slotKey => !isCurrentContainer || slotKey != currentSlotKey)
            .Select(slotKey =>
            {
                snippetsBySlot.TryGetValue(slotKey, out var snippet);
                return new TransferTargetState(slotKey, snippet?.Title);
            })
            .ToList();
    }

    private static HashSet<Guid> CollectExcludedFolderIds(IReadOnlyList<Snippet> allSnippets, Guid? rootSnippetId)
    {
        var excluded = new HashSet<Guid>();
        if (!rootSnippetId.HasValue)
        {
            return excluded;
        }

        var childrenByParent = allSnippets
            .Where(snippet => snippet.ParentSnippetId.HasValue)
            .GroupBy(snippet => snippet.ParentSnippetId!.Value)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Id).ToList());

        var queue = new Queue<Guid>();
        excluded.Add(rootSnippetId.Value);
        queue.Enqueue(rootSnippetId.Value);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children))
            {
                continue;
            }

            foreach (var childId in children)
            {
                if (excluded.Add(childId))
                {
                    queue.Enqueue(childId);
                }
            }
        }

        return excluded;
    }
}

public sealed record LoadCategoryEditorStateRequest(SlotKey SlotKey, Guid? CategoryId);

public sealed record LoadSnippetEditorStateRequest(
    Guid CategoryId,
    SlotKey SlotKey,
    Guid? SnippetId,
    Guid? ParentSnippetId = null);

public sealed record CategoryEditorState(
    bool IsSlotEnabled,
    IReadOnlyList<TransferTargetState> TransferTargets);

public sealed record TransferContainerState(
    Guid CategoryId,
    Guid? ParentSnippetId,
    string Label,
    IReadOnlyList<TransferTargetState> Slots);

public sealed record SnippetEditorState(
    bool IsSlotEnabled,
    IReadOnlyList<TransferTargetState> TransferTargets,
    SpotifyConnectionState SpotifyConnection,
    IReadOnlyList<AdbSlotIpHint>? AdbSlotIpHints = null,
    string? DefaultRemoteInstallProjectPath = null,
    IReadOnlyList<TransferContainerState>? TransferContainers = null,
    int ExistingDescendantCount = 0);

public sealed record AdbSlotIpHint(SlotKey SlotKey, string Title, string IpAddress)
{
    public string DisplayLabel =>
        string.IsNullOrWhiteSpace(Title)
            ? $"슬롯 {SlotKey.GetDisplayText()}: {IpAddress}"
            : $"슬롯 {SlotKey.GetDisplayText()} ({Title}): {IpAddress}";
}

public sealed record TransferTargetState(SlotKey SlotKey, string? ExistingTitle);

public sealed record SpotifyConnectionState(
    bool IsConnected,
    string? DisplayName = null,
    bool NeedsReconnection = false)
{
    public static SpotifyConnectionState FromSettings(AppSettings settings)
    {
        var isConnected = !string.IsNullOrWhiteSpace(settings.SpotifyClientId)
            && !string.IsNullOrWhiteSpace(settings.SpotifyAccessToken)
            && !string.IsNullOrWhiteSpace(settings.SpotifyRefreshToken);

        return new SpotifyConnectionState(
            isConnected,
            string.IsNullOrWhiteSpace(settings.SpotifyConnectedUserDisplayName)
                ? null
                : settings.SpotifyConnectedUserDisplayName,
            NeedsReconnection: !isConnected && settings.SpotifyTokenDecryptionFailed);
    }
}
