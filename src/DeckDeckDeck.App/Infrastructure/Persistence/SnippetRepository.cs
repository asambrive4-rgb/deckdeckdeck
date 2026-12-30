// 역할: 슬롯과 다단계 폴더에 저장된 텍스트 스니펫 목록을 데이터베이스에서 추가, 수정, 삭제, 조회, 계층 이동/복사합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.EntityFrameworkCore;
using UseCaseImageFileReference = DeckDeckDeck.App.UseCases.Ports.ImageFileReference;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

public sealed record SnippetTransferResult(Snippet Snippet, IReadOnlyList<ImageFileSet> OverwrittenImageFiles);

public sealed class SnippetRepository : ISnippetRepository
{
    private readonly AppDbContextFactory _dbContextFactory;

    public SnippetRepository(AppDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyList<Snippet> GetByCategoryId(Guid categoryId) =>
        GetChildren(categoryId, parentSnippetId: null);

    public IReadOnlyList<Snippet> GetChildren(Guid categoryId, Guid? parentSnippetId)
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Snippets
            .AsNoTracking()
            .Where(snippet => snippet.CategoryId == categoryId && snippet.ParentSnippetId == parentSnippetId)
            .AsEnumerable()
            .OrderBy(snippet => snippet.SlotKey.GetSortOrder())
            .ToList();
    }

    public IReadOnlyList<Snippet> GetAllByCategoryId(Guid categoryId)
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Snippets
            .AsNoTracking()
            .Where(snippet => snippet.CategoryId == categoryId)
            .AsEnumerable()
            .OrderBy(snippet => snippet.SlotKey.GetSortOrder())
            .ToList();
    }

    public IReadOnlyList<Snippet> GetAll()
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Snippets
            .AsNoTracking()
            .AsEnumerable()
            .OrderBy(snippet => snippet.SlotKey.GetSortOrder())
            .ToList();
    }

    public int CountDescendants(Guid snippetId)
    {
        using var dbContext = _dbContextFactory.Create();
        var root = dbContext.Snippets
            .AsNoTracking()
            .FirstOrDefault(item => item.Id == snippetId);
        if (root is null)
        {
            return 0;
        }

        var categorySnippets = dbContext.Snippets
            .AsNoTracking()
            .Where(item => item.CategoryId == root.CategoryId)
            .ToList();

        return CollectSubtree(categorySnippets, snippetId).Count - 1;
    }

    public Snippet? GetById(Guid id)
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Snippets
            .AsNoTracking()
            .FirstOrDefault(snippet => snippet.Id == id);
    }

    public Snippet Create(
        Guid categoryId,
        SlotKey slotKey,
        SnippetSaveData data,
        Guid? parentSnippetId = null)
    {
        using var dbContext = _dbContextFactory.Create();

        data = data.NormalizeForStorage();
        var now = DateTime.UtcNow;
        var snippet = new Snippet
        {
            Id = Guid.NewGuid(),
            CategoryId = categoryId,
            ParentSnippetId = parentSnippetId,
            SlotKey = slotKey,
            CreatedAt = now,
            UpdatedAt = now
        };
        ApplySaveData(snippet, data);

        dbContext.Snippets.Add(snippet);
        dbContext.SaveChanges();

        return snippet;
    }

    public Snippet Create(
        Guid categoryId,
        SlotKey slotKey,
        string title,
        string content,
        string? description,
        string? imagePath = null,
        string? thumbnailPath = null,
        SnippetActionType actionType = SnippetActionType.PasteText,
        string? launchPath = null,
        SlotImageMode slotImageMode = SlotImageMode.Auto,
        AutoIconCacheEntry? autoIcon = null,
        string? launchUrl = null,
        SnippetMediaProvider? mediaProvider = null,
        SnippetMediaCommand? mediaCommand = null,
        PasteShortcutMode pasteShortcutMode = PasteShortcutMode.CtrlV,
        string? terminalCommand = null,
        SnippetTerminalShell? terminalShell = null,
        bool runAsAdministrator = true,
        FileActionMode fileActionMode = FileActionMode.Launch)
    {
        return Create(
            categoryId,
            slotKey,
            new SnippetSaveData(
                title,
                content,
                description,
                imagePath,
                thumbnailPath,
                actionType,
                launchPath,
                slotImageMode,
                autoIcon,
                launchUrl,
                mediaProvider,
                mediaCommand,
                pasteShortcutMode,
                terminalCommand,
                terminalShell,
                runAsAdministrator,
                fileActionMode));
    }

    public Snippet Update(Guid id, string title, string content, string? description)
    {
        using var dbContext = _dbContextFactory.Create();

        var snippet = dbContext.Snippets.First(item => item.Id == id);
        var data = new SnippetSaveData(
                title,
                content,
                description,
                snippet.ImagePath,
                snippet.ThumbnailPath,
                SnippetActionType.PasteText,
                SlotImageMode: snippet.SlotImageMode,
                AutoIcon: AutoIconCacheEntry.FromSnippet(snippet))
            .NormalizeForStorage();
        ApplySaveData(snippet, data);
        snippet.UpdatedAt = DateTime.UtcNow;

        dbContext.SaveChanges();

        return snippet;
    }

    public Snippet Update(
        Guid id,
        SnippetSaveData data)
    {
        using var dbContext = _dbContextFactory.Create();

        data = data.NormalizeForStorage();
        var snippet = dbContext.Snippets.First(item => item.Id == id);
        ApplySaveData(snippet, data);
        snippet.UpdatedAt = DateTime.UtcNow;

        dbContext.SaveChanges();

        return snippet;
    }

    public Snippet Update(
        Guid id,
        string title,
        string content,
        string? description,
        string? imagePath,
        string? thumbnailPath,
        SnippetActionType actionType = SnippetActionType.PasteText,
        string? launchPath = null,
        SlotImageMode slotImageMode = SlotImageMode.Auto,
        AutoIconCacheEntry? autoIcon = null,
        string? launchUrl = null,
        SnippetMediaProvider? mediaProvider = null,
        SnippetMediaCommand? mediaCommand = null,
        PasteShortcutMode pasteShortcutMode = PasteShortcutMode.CtrlV,
        string? terminalCommand = null,
        SnippetTerminalShell? terminalShell = null,
        bool runAsAdministrator = true,
        FileActionMode fileActionMode = FileActionMode.Launch)
    {
        return Update(
            id,
            new SnippetSaveData(
                title,
                content,
                description,
                imagePath,
                thumbnailPath,
                actionType,
                launchPath,
                slotImageMode,
                autoIcon,
                launchUrl,
                mediaProvider,
                mediaCommand,
                pasteShortcutMode,
                terminalCommand,
                terminalShell,
                runAsAdministrator,
                fileActionMode));
    }

    public void UpdateAutoIcon(Guid id, AutoIconCacheEntry? autoIcon)
    {
        using var dbContext = _dbContextFactory.Create();

        var snippet = dbContext.Snippets.First(item => item.Id == id);
        SetAutoIcon(snippet, autoIcon);

        dbContext.SaveChanges();
    }

    public IReadOnlyList<ImageFileSet> Delete(Guid id)
    {
        using var dbContext = _dbContextFactory.Create();

        var snippet = dbContext.Snippets.First(item => item.Id == id);
        var categorySnippets = dbContext.Snippets
            .Where(item => item.CategoryId == snippet.CategoryId)
            .ToList();
        var subtree = CollectSubtree(categorySnippets, id);
        var imageFiles = subtree
            .Select(item => new ImageFileSet(item.ImagePath, item.ThumbnailPath))
            .ToList();

        for (var i = subtree.Count - 1; i >= 0; i--)
        {
            dbContext.Snippets.Remove(subtree[i]);
        }

        dbContext.SaveChanges();
        return imageFiles;
    }

    public IReadOnlyList<ImageFileSet> DeleteChildren(Guid parentSnippetId)
    {
        using var dbContext = _dbContextFactory.Create();

        var parent = dbContext.Snippets
            .AsNoTracking()
            .FirstOrDefault(item => item.Id == parentSnippetId);
        if (parent is null)
        {
            return [];
        }

        var categorySnippets = dbContext.Snippets
            .Where(item => item.CategoryId == parent.CategoryId)
            .ToList();
        var subtree = CollectSubtree(categorySnippets, parentSnippetId);
        var descendants = subtree.Where(item => item.Id != parentSnippetId).ToList();
        if (descendants.Count == 0)
        {
            return [];
        }

        var imageFiles = descendants
            .Select(item => new ImageFileSet(item.ImagePath, item.ThumbnailPath))
            .ToList();

        for (var i = descendants.Count - 1; i >= 0; i--)
        {
            dbContext.Snippets.Remove(descendants[i]);
        }

        dbContext.SaveChanges();
        return imageFiles;
    }

    public SnippetTransferResult CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        var source = GetById(sourceId) ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        return CopyToContainer(sourceId, source.CategoryId, source.ParentSnippetId, targetSlotKey, copyImageFiles);
    }

    public SnippetTransferResult MoveToSlot(Guid sourceId, SlotKey targetSlotKey)
    {
        var source = GetById(sourceId) ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        return MoveToContainer(sourceId, source.CategoryId, source.ParentSnippetId, targetSlotKey);
    }

    public Snippet SwapSlots(Guid sourceId, Guid targetId)
    {
        if (sourceId == targetId)
        {
            throw new InvalidOperationException("같은 항목끼리는 교체할 수 없습니다.");
        }

        using var dbContext = _dbContextFactory.Create();
        var source = dbContext.Snippets.First(item => item.Id == sourceId);
        var target = dbContext.Snippets.First(item => item.Id == targetId);

        if (source.CategoryId != target.CategoryId || source.ParentSnippetId != target.ParentSnippetId)
        {
            throw new InvalidOperationException("같은 폴더 안의 항목끼리만 교체할 수 있습니다.");
        }

        var sourceSlotKey = source.SlotKey;
        var targetSlotKey = target.SlotKey;
        var now = DateTime.UtcNow;

        using var transaction = dbContext.Database.BeginTransaction();
        // UNIQUE 인덱스 충돌을 피하기 위해 임시 슬롯 키를 거쳐 맞바꾼다.
        source.SlotKey = (SlotKey)(-1);
        dbContext.SaveChanges();

        target.SlotKey = sourceSlotKey;
        target.UpdatedAt = now;
        dbContext.SaveChanges();

        source.SlotKey = targetSlotKey;
        source.UpdatedAt = now;
        dbContext.SaveChanges();

        transaction.Commit();
        return source;
    }

    public SnippetTransferResult CopyToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        using var dbContext = _dbContextFactory.Create();
        var source = dbContext.Snippets
            .AsNoTracking()
            .First(item => item.Id == sourceId);

        if (source.CategoryId == targetCategoryId
            && source.ParentSnippetId == targetParentSnippetId
            && source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 복사할 수 없습니다.");
        }

        var sourceCategorySnippets = dbContext.Snippets
            .AsNoTracking()
            .Where(item => item.CategoryId == source.CategoryId)
            .ToList();
        var sourceSubtree = CollectSubtree(sourceCategorySnippets, sourceId);

        if (targetParentSnippetId.HasValue
            && sourceSubtree.Any(item => item.Id == targetParentSnippetId.Value))
        {
            throw new InvalidOperationException("폴더를 자기 자신이나 하위 폴더 안으로 복사할 수 없습니다.");
        }

        using var transaction = dbContext.Database.BeginTransaction();
        var overwrittenImageFiles = RemoveSnippetInSlot(
            dbContext,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey);

        var now = DateTime.UtcNow;
        var idMap = sourceSubtree.ToDictionary(item => item.Id, _ => Guid.NewGuid());
        Snippet? copiedRoot = null;

        foreach (var item in sourceSubtree)
        {
            var newId = idMap[item.Id];
            var newParentId = item.Id == sourceId
                ? targetParentSnippetId
                : idMap[item.ParentSnippetId!.Value];
            var newSlotKey = item.Id == sourceId ? targetSlotKey : item.SlotKey;
            var snippetImageFiles = copyImageFiles(new ImageFileSet(item.ImagePath, item.ThumbnailPath));
            var cloned = CloneSnippet(
                item,
                newId,
                targetCategoryId,
                newParentId,
                newSlotKey,
                snippetImageFiles,
                now);

            copiedRoot ??= cloned;
            dbContext.Snippets.Add(cloned);
        }

        dbContext.SaveChanges();
        transaction.Commit();

        return new SnippetTransferResult(copiedRoot!, overwrittenImageFiles);
    }

    public SnippetTransferResult MoveToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey)
    {
        using var dbContext = _dbContextFactory.Create();
        var source = dbContext.Snippets.First(item => item.Id == sourceId);

        if (source.CategoryId == targetCategoryId
            && source.ParentSnippetId == targetParentSnippetId
            && source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 이동할 수 없습니다.");
        }

        var sourceCategorySnippets = dbContext.Snippets
            .Where(item => item.CategoryId == source.CategoryId)
            .ToList();
        var sourceSubtree = CollectSubtree(sourceCategorySnippets, sourceId);

        if (targetParentSnippetId.HasValue
            && sourceSubtree.Any(item => item.Id == targetParentSnippetId.Value))
        {
            throw new InvalidOperationException("폴더를 자기 자신이나 하위 폴더 안으로 이동할 수 없습니다.");
        }

        using var transaction = dbContext.Database.BeginTransaction();
        var overwrittenImageFiles = RemoveSnippetInSlot(
            dbContext,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey);

        var now = DateTime.UtcNow;
        var categoryChanged = source.CategoryId != targetCategoryId;

        source.CategoryId = targetCategoryId;
        source.ParentSnippetId = targetParentSnippetId;
        source.SlotKey = targetSlotKey;
        source.UpdatedAt = now;

        if (categoryChanged)
        {
            foreach (var descendant in sourceSubtree.Where(item => item.Id != sourceId))
            {
                descendant.CategoryId = targetCategoryId;
                descendant.UpdatedAt = now;
            }
        }

        dbContext.SaveChanges();
        transaction.Commit();

        return new SnippetTransferResult(source, overwrittenImageFiles);
    }

    internal static Snippet CloneSnippet(
        Snippet source,
        Guid newId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        ImageFileSet imageFiles,
        DateTime now)
    {
        return new Snippet
        {
            Id = newId,
            CategoryId = targetCategoryId,
            ParentSnippetId = targetParentSnippetId,
            SlotKey = targetSlotKey,
            Title = source.Title,
            Content = source.Content,
            ActionType = source.ActionType,
            PasteShortcutMode = source.PasteShortcutMode,
            LaunchPath = source.LaunchPath,
            FileActionMode = source.FileActionMode,
            LaunchUrl = source.LaunchUrl,
            MediaProvider = source.MediaProvider,
            MediaCommand = source.MediaCommand,
            TerminalCommand = source.TerminalCommand,
            TerminalShell = source.TerminalShell,
            OpenTerminalWindow = source.OpenTerminalWindow,
            TerminalWorkingDirectory = source.TerminalWorkingDirectory,
            AdbDeviceIp = source.AdbDeviceIp,
            RunAsAdministrator = source.RunAsAdministrator,
            RemoteInstallProjectPath = source.RemoteInstallProjectPath,
            RemoteInstallModule = source.RemoteInstallModule,
            RemoteInstallDeviceKind = source.RemoteInstallDeviceKind,
            RemoteInstallTargetDevice = source.RemoteInstallTargetDevice,
            RemoteInstallLaunchAfterInstall = source.RemoteInstallLaunchAfterInstall,
            RemoteInstallPromptProject = source.RemoteInstallPromptProject,
            SlotImageMode = source.SlotImageMode,
            Description = source.Description,
            ImagePath = imageFiles.ImagePath,
            ThumbnailPath = imageFiles.ThumbnailPath,
            AutoIconPath = source.AutoIconPath,
            AutoIconSourcePath = source.AutoIconSourcePath,
            AutoIconSourceLastWriteTimeUtc = source.AutoIconSourceLastWriteTimeUtc,
            AutoIconSourceLength = source.AutoIconSourceLength,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    internal static List<Snippet> CollectSubtree(IReadOnlyList<Snippet> allCategorySnippets, Guid rootId)
    {
        var byId = allCategorySnippets.ToDictionary(item => item.Id);
        if (!byId.TryGetValue(rootId, out var root))
        {
            return [];
        }

        var childrenByParent = allCategorySnippets
            .Where(item => item.ParentSnippetId.HasValue)
            .GroupBy(item => item.ParentSnippetId!.Value)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(item => item.SlotKey.GetSortOrder()).ToList());

        var result = new List<Snippet>();
        var queue = new Queue<Snippet>();
        var visited = new HashSet<Guid> { root.Id };
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            result.Add(current);

            if (!childrenByParent.TryGetValue(current.Id, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (visited.Add(child.Id))
                {
                    queue.Enqueue(child);
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<ImageFileSet> RemoveSnippetInSlot(
        AppDbContext dbContext,
        Guid categoryId,
        Guid? parentSnippetId,
        SlotKey slotKey)
    {
        var snippet = dbContext.Snippets.FirstOrDefault(item =>
            item.CategoryId == categoryId
            && item.ParentSnippetId == parentSnippetId
            && item.SlotKey == slotKey);

        if (snippet is null)
        {
            return [];
        }

        var categorySnippets = dbContext.Snippets
            .Where(item => item.CategoryId == categoryId)
            .ToList();
        var subtree = CollectSubtree(categorySnippets, snippet.Id);
        var imageFiles = subtree
            .Select(item => new ImageFileSet(item.ImagePath, item.ThumbnailPath))
            .ToList();

        for (var i = subtree.Count - 1; i >= 0; i--)
        {
            dbContext.Snippets.Remove(subtree[i]);
        }

        dbContext.SaveChanges();
        return imageFiles;
    }

    private static void SetAutoIcon(Snippet snippet, AutoIconCacheEntry? autoIcon)
    {
        snippet.AutoIconPath = autoIcon?.IconPath;
        snippet.AutoIconSourcePath = autoIcon?.SourcePath;
        snippet.AutoIconSourceLastWriteTimeUtc = autoIcon?.SourceLastWriteTimeUtc;
        snippet.AutoIconSourceLength = autoIcon?.SourceLength;
    }

    private static void ApplySaveData(Snippet snippet, SnippetSaveData data)
    {
        snippet.Title = data.Title;
        snippet.Content = data.Content;
        snippet.ActionType = data.ActionType;
        snippet.PasteShortcutMode = data.PasteShortcutMode;
        snippet.LaunchPath = data.LaunchPath;
        snippet.FileActionMode = data.FileActionMode;
        snippet.LaunchUrl = data.LaunchUrl;
        snippet.MediaProvider = data.MediaProvider;
        snippet.MediaCommand = data.MediaCommand;
        snippet.TerminalCommand = data.TerminalCommand;
        snippet.TerminalShell = data.TerminalShell;
        snippet.OpenTerminalWindow = data.OpenTerminalWindow;
        snippet.TerminalWorkingDirectory = data.TerminalWorkingDirectory;
        snippet.AdbDeviceIp = data.AdbDeviceIp;
        snippet.RunAsAdministrator = data.RunAsAdministrator;
        snippet.RemoteInstallProjectPath = data.RemoteInstallProjectPath;
        snippet.RemoteInstallModule = data.RemoteInstallModule;
        snippet.RemoteInstallDeviceKind = data.RemoteInstallDeviceKind;
        snippet.RemoteInstallTargetDevice = data.RemoteInstallTargetDevice;
        snippet.RemoteInstallLaunchAfterInstall = data.RemoteInstallLaunchAfterInstall;
        snippet.RemoteInstallPromptProject = data.RemoteInstallPromptProject;
        snippet.SlotImageMode = data.SlotImageMode;
        snippet.Description = data.Description;
        snippet.ImagePath = data.ImagePath;
        snippet.ThumbnailPath = data.ThumbnailPath;
        SetAutoIcon(snippet, data.AutoIcon);
    }

    IReadOnlyList<UseCaseImageFileReference> ISnippetRepository.Delete(Guid id) =>
        Delete(id).Select(ToUseCaseImageFileReference).ToList();

    IReadOnlyList<UseCaseImageFileReference> ISnippetRepository.DeleteChildren(Guid parentSnippetId) =>
        DeleteChildren(parentSnippetId).Select(ToUseCaseImageFileReference).ToList();

    SnippetTransferRepositoryResult ISnippetRepository.CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<UseCaseImageFileReference, UseCaseImageFileReference> copyImageFiles)
    {
        var result = CopyToSlot(
            sourceId,
            targetSlotKey,
            imageFiles =>
            {
                var copied = copyImageFiles(ToUseCaseImageFileReference(imageFiles));
                return new ImageFileSet(copied.ImagePath, copied.ThumbnailPath);
            });

        return new SnippetTransferRepositoryResult(
            result.Snippet,
            result.OverwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    SnippetTransferRepositoryResult ISnippetRepository.MoveToSlot(
        Guid sourceId,
        SlotKey targetSlotKey)
    {
        var result = MoveToSlot(sourceId, targetSlotKey);

        return new SnippetTransferRepositoryResult(
            result.Snippet,
            result.OverwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    SnippetTransferRepositoryResult ISnippetRepository.CopyToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Func<UseCaseImageFileReference, UseCaseImageFileReference> copyImageFiles)
    {
        var result = CopyToContainer(
            sourceId,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey,
            imageFiles =>
            {
                var copied = copyImageFiles(ToUseCaseImageFileReference(imageFiles));
                return new ImageFileSet(copied.ImagePath, copied.ThumbnailPath);
            });

        return new SnippetTransferRepositoryResult(
            result.Snippet,
            result.OverwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    SnippetTransferRepositoryResult ISnippetRepository.MoveToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey)
    {
        var result = MoveToContainer(sourceId, targetCategoryId, targetParentSnippetId, targetSlotKey);

        return new SnippetTransferRepositoryResult(
            result.Snippet,
            result.OverwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    public IReadOnlyList<Snippet> GetSubtree(Guid rootSnippetId)
    {
        var root = GetById(rootSnippetId);
        if (root is null)
        {
            return [];
        }

        var categorySnippets = GetAllByCategoryId(root.CategoryId);
        return CollectSubtree(categorySnippets, rootSnippetId);
    }

    public SnippetImportRepositoryResult ImportSubtree(
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Snippet rootSnippet,
        IReadOnlyList<Snippet> descendants)
    {
        using var dbContext = _dbContextFactory.Create();
        using var transaction = dbContext.Database.BeginTransaction();

        var overwrittenImageFiles = RemoveSnippetInSlot(
            dbContext,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey);

        dbContext.Snippets.Add(rootSnippet);
        foreach (var child in descendants)
        {
            dbContext.Snippets.Add(child);
        }

        dbContext.SaveChanges();
        transaction.Commit();

        return new SnippetImportRepositoryResult(
            rootSnippet,
            overwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    private static UseCaseImageFileReference ToUseCaseImageFileReference(ImageFileSet imageFiles) =>
        new(imageFiles.ImagePath, imageFiles.ThumbnailPath);
}

