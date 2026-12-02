// 역할: 카테고리 정보를 데이터베이스에 저장하고 수정, 삭제, 조회하는 데이터베이스 연동을 담당합니다.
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

public sealed record CategoryTransferResult(Category Category, IReadOnlyList<ImageFileSet> OverwrittenImageFiles);

public sealed class CategoryRepository : ICategoryRepository
{
    private readonly AppDbContextFactory _dbContextFactory;

    public CategoryRepository(AppDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyList<Category> GetAll()
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Categories
            .AsNoTracking()
            .AsEnumerable()
            .OrderBy(category => category.SlotKey.GetSortOrder())
            .ToList();
    }

    public Category? GetById(Guid id)
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Categories
            .AsNoTracking()
            .FirstOrDefault(category => category.Id == id);
    }

    public Category? GetBySlotKey(SlotKey slotKey)
    {
        using var dbContext = _dbContextFactory.Create();

        return dbContext.Categories
            .AsNoTracking()
            .FirstOrDefault(category => category.SlotKey == slotKey);
    }

    public Category Create(
        SlotKey slotKey,
        string name,
        string? description,
        string? imagePath = null,
        string? thumbnailPath = null)
    {
        using var dbContext = _dbContextFactory.Create();

        var now = DateTime.UtcNow;
        var category = new Category
        {
            Id = Guid.NewGuid(),
            SlotKey = slotKey,
            Name = name.Trim(),
            Description = NormalizeOptionalText(description),
            ImagePath = imagePath,
            ThumbnailPath = thumbnailPath,
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.Categories.Add(category);
        dbContext.SaveChanges();

        return category;
    }

    public Category Update(Guid id, string name, string? description)
    {
        using var dbContext = _dbContextFactory.Create();

        var category = dbContext.Categories.First(item => item.Id == id);
        UpdateText(category, name, description);

        dbContext.SaveChanges();

        return category;
    }

    public Category Update(
        Guid id,
        string name,
        string? description,
        string? imagePath,
        string? thumbnailPath)
    {
        using var dbContext = _dbContextFactory.Create();

        var category = dbContext.Categories.First(item => item.Id == id);
        UpdateText(category, name, description);
        category.ImagePath = imagePath;
        category.ThumbnailPath = thumbnailPath;

        dbContext.SaveChanges();

        return category;
    }

    public IReadOnlyList<ImageFileSet> Delete(Guid id)
    {
        using var dbContext = _dbContextFactory.Create();

        var category = dbContext.Categories
            .Include(item => item.Snippets)
            .First(item => item.Id == id);
        var imageFiles = GetImageFiles(category);

        dbContext.Categories.Remove(category);
        dbContext.SaveChanges();

        return imageFiles;
    }

    public CategoryTransferResult CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        using var dbContext = _dbContextFactory.Create();
        var source = dbContext.Categories
            .AsNoTracking()
            .Include(item => item.Snippets)
            .First(item => item.Id == sourceId);

        if (source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 복사할 수 없습니다.");
        }

        using var transaction = dbContext.Database.BeginTransaction();
        var overwrittenImageFiles = RemoveCategoryInSlot(dbContext, targetSlotKey);
        var now = DateTime.UtcNow;
        var categoryImageFiles = copyImageFiles(new ImageFileSet(source.ImagePath, source.ThumbnailPath));
        var copiedCategory = new Category
        {
            Id = Guid.NewGuid(),
            SlotKey = targetSlotKey,
            Name = source.Name,
            Description = source.Description,
            ImagePath = categoryImageFiles.ImagePath,
            ThumbnailPath = categoryImageFiles.ThumbnailPath,
            CreatedAt = now,
            UpdatedAt = now
        };

        var orderedSourceSnippets = OrderSnippetsTopDown(source.Snippets);
        var idMap = orderedSourceSnippets.ToDictionary(snippet => snippet.Id, _ => Guid.NewGuid());

        foreach (var sourceSnippet in orderedSourceSnippets)
        {
            var snippetImageFiles = copyImageFiles(new ImageFileSet(
                sourceSnippet.ImagePath,
                sourceSnippet.ThumbnailPath));
            var copiedParentId = sourceSnippet.ParentSnippetId is { } parentId
                && idMap.TryGetValue(parentId, out var mappedParentId)
                ? mappedParentId
                : (Guid?)null;
            copiedCategory.Snippets.Add(SnippetRepository.CloneSnippet(
                sourceSnippet,
                idMap[sourceSnippet.Id],
                copiedCategory.Id,
                copiedParentId,
                sourceSnippet.SlotKey,
                snippetImageFiles,
                now));
        }

        dbContext.Categories.Add(copiedCategory);
        dbContext.SaveChanges();
        transaction.Commit();

        return new CategoryTransferResult(copiedCategory, overwrittenImageFiles);
    }

    public CategoryTransferResult MoveToSlot(Guid sourceId, SlotKey targetSlotKey)
    {
        using var dbContext = _dbContextFactory.Create();
        var source = dbContext.Categories.First(item => item.Id == sourceId);

        if (source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 이동할 수 없습니다.");
        }

        using var transaction = dbContext.Database.BeginTransaction();
        var overwrittenImageFiles = RemoveCategoryInSlot(dbContext, targetSlotKey);

        source.SlotKey = targetSlotKey;
        source.UpdatedAt = DateTime.UtcNow;
        dbContext.SaveChanges();
        transaction.Commit();

        return new CategoryTransferResult(source, overwrittenImageFiles);
    }

    private static List<Snippet> OrderSnippetsTopDown(IReadOnlyList<Snippet> snippets)
    {
        var roots = snippets
            .Where(item => !item.ParentSnippetId.HasValue)
            .OrderBy(item => item.SlotKey.GetSortOrder())
            .ToList();

        var ordered = new List<Snippet>(snippets.Count);
        var seen = new HashSet<Guid>();
        foreach (var root in roots)
        {
            foreach (var item in SnippetRepository.CollectSubtree(snippets, root.Id))
            {
                if (seen.Add(item.Id))
                {
                    ordered.Add(item);
                }
            }
        }

        return ordered;
    }

    private static IReadOnlyList<ImageFileSet> RemoveCategoryInSlot(AppDbContext dbContext, SlotKey slotKey)
    {
        var category = dbContext.Categories
            .Include(item => item.Snippets)
            .FirstOrDefault(item => item.SlotKey == slotKey);

        if (category is null)
        {
            return [];
        }

        var imageFiles = GetImageFiles(category);
        dbContext.Categories.Remove(category);
        dbContext.SaveChanges();

        return imageFiles;
    }

    private static IReadOnlyList<ImageFileSet> GetImageFiles(Category category) =>
        category.Snippets
            .Select(snippet => new ImageFileSet(snippet.ImagePath, snippet.ThumbnailPath))
            .Prepend(new ImageFileSet(category.ImagePath, category.ThumbnailPath))
            .ToList();

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void UpdateText(Category category, string name, string? description)
    {
        category.Name = name.Trim();
        category.Description = NormalizeOptionalText(description);
        category.UpdatedAt = DateTime.UtcNow;
    }

    IReadOnlyList<UseCaseImageFileReference> ICategoryRepository.Delete(Guid id) =>
        Delete(id).Select(ToUseCaseImageFileReference).ToList();

    CategoryTransferRepositoryResult ICategoryRepository.CopyToSlot(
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

        return new CategoryTransferRepositoryResult(
            result.Category,
            result.OverwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    CategoryTransferRepositoryResult ICategoryRepository.MoveToSlot(
        Guid sourceId,
        SlotKey targetSlotKey)
    {
        var result = MoveToSlot(sourceId, targetSlotKey);

        return new CategoryTransferRepositoryResult(
            result.Category,
            result.OverwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    private static UseCaseImageFileReference ToUseCaseImageFileReference(ImageFileSet imageFiles) =>
        new(imageFiles.ImagePath, imageFiles.ThumbnailPath);
}

