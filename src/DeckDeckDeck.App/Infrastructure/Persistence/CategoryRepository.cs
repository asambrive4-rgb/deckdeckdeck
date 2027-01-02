// 역할: 카테고리 정보를 순수 Microsoft.Data.Sqlite로 데이터베이스에 저장, 수정, 삭제, 복사, 이동, 조회합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.Data.Sqlite;
using UseCaseImageFileReference = DeckDeckDeck.App.UseCases.Ports.ImageFileReference;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

public sealed record CategoryTransferResult(Category Category, IReadOnlyList<ImageFileSet> OverwrittenImageFiles);

public sealed class CategoryRepository : ICategoryRepository
{
    private const string SelectColumns =
        "\"Id\", \"SlotKey\", \"Name\", \"Description\", \"ImagePath\", \"ThumbnailPath\", \"CreatedAt\", \"UpdatedAt\"";

    private readonly AppDbContextFactory _dbContextFactory;

    public CategoryRepository(AppDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyList<Category> GetAll()
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM \"Categories\";";

        var list = new List<Category>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadCategory(reader));
        }

        return list.OrderBy(category => category.SlotKey.GetSortOrder()).ToList();
    }

    public Category? GetById(Guid id)
    {
        using var connection = _dbContextFactory.OpenConnection();
        return GetByIdCore(connection, transaction: null, id);
    }

    public Category? GetBySlotKey(SlotKey slotKey)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM \"Categories\" WHERE \"SlotKey\" = @slotKey LIMIT 1;";
        SqliteValueCodec.AddParam(command, "@slotKey", slotKey.ToString());

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadCategory(reader) : null;
    }

    public Category Create(
        SlotKey slotKey,
        string name,
        string? description,
        string? imagePath = null,
        string? thumbnailPath = null)
    {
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

        using var connection = _dbContextFactory.OpenConnection();
        InsertCategory(connection, transaction: null, category);
        return category;
    }

    public Category Update(Guid id, string name, string? description)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var category = GetByIdCore(connection, transaction: null, id)
            ?? throw new InvalidOperationException("카테고리를 찾을 수 없습니다.");
        category.Name = name.Trim();
        category.Description = NormalizeOptionalText(description);
        category.UpdatedAt = DateTime.UtcNow;

        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE "Categories"
            SET "Name" = @name, "Description" = @description, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(category.Id));
        SqliteValueCodec.AddParam(command, "@name", category.Name);
        SqliteValueCodec.AddParam(command, "@description", category.Description);
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(category.UpdatedAt));
        command.ExecuteNonQuery();

        return category;
    }

    public Category Update(
        Guid id,
        string name,
        string? description,
        string? imagePath,
        string? thumbnailPath)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var category = GetByIdCore(connection, transaction: null, id)
            ?? throw new InvalidOperationException("카테고리를 찾을 수 없습니다.");
        category.Name = name.Trim();
        category.Description = NormalizeOptionalText(description);
        category.ImagePath = imagePath;
        category.ThumbnailPath = thumbnailPath;
        category.UpdatedAt = DateTime.UtcNow;

        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE "Categories"
            SET "Name" = @name, "Description" = @description,
                "ImagePath" = @imagePath, "ThumbnailPath" = @thumbnailPath, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(category.Id));
        SqliteValueCodec.AddParam(command, "@name", category.Name);
        SqliteValueCodec.AddParam(command, "@description", category.Description);
        SqliteValueCodec.AddParam(command, "@imagePath", category.ImagePath);
        SqliteValueCodec.AddParam(command, "@thumbnailPath", category.ThumbnailPath);
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(category.UpdatedAt));
        command.ExecuteNonQuery();

        return category;
    }

    public IReadOnlyList<ImageFileSet> Delete(Guid id)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var category = GetByIdCore(connection, transaction, id)
            ?? throw new InvalidOperationException("카테고리를 찾을 수 없습니다.");
        var imageFiles = GetCategoryImageFiles(connection, transaction, category);

        using var deleteCommand = connection.CreateCommand();
        deleteCommand.Transaction = transaction;
        deleteCommand.CommandText = "DELETE FROM \"Categories\" WHERE \"Id\" = @id COLLATE NOCASE;";
        SqliteValueCodec.AddParam(deleteCommand, "@id", SqliteValueCodec.FormatGuid(id));
        deleteCommand.ExecuteNonQuery();

        transaction.Commit();
        return imageFiles;
    }

    public CategoryTransferResult CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var source = GetByIdCore(connection, transaction: null, sourceId)
            ?? throw new InvalidOperationException("카테고리를 찾을 수 없습니다.");

        if (source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 복사할 수 없습니다.");
        }

        var sourceSnippets = SnippetRepository.QueryByCategoryCore(connection, transaction: null, sourceId);

        using var transaction = connection.BeginTransaction();
        var overwrittenImageFiles = RemoveCategoryInSlot(connection, transaction, targetSlotKey);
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
        InsertCategory(connection, transaction, copiedCategory);

        var orderedSourceSnippets = OrderSnippetsTopDown(sourceSnippets);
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
            var cloned = SnippetRepository.CloneSnippet(
                sourceSnippet,
                idMap[sourceSnippet.Id],
                copiedCategory.Id,
                copiedParentId,
                sourceSnippet.SlotKey,
                snippetImageFiles,
                now);
            copiedCategory.Snippets.Add(cloned);
            SnippetRepository.InsertSnippetCore(connection, transaction, cloned);
        }

        transaction.Commit();
        return new CategoryTransferResult(copiedCategory, overwrittenImageFiles);
    }

    public CategoryTransferResult MoveToSlot(Guid sourceId, SlotKey targetSlotKey)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var source = GetByIdCore(connection, transaction, sourceId)
            ?? throw new InvalidOperationException("카테고리를 찾을 수 없습니다.");

        if (source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 이동할 수 없습니다.");
        }

        var overwrittenImageFiles = RemoveCategoryInSlot(connection, transaction, targetSlotKey);
        source.SlotKey = targetSlotKey;
        source.UpdatedAt = DateTime.UtcNow;

        using var updateCommand = connection.CreateCommand();
        updateCommand.Transaction = transaction;
        updateCommand.CommandText = """
            UPDATE "Categories"
            SET "SlotKey" = @slotKey, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        SqliteValueCodec.AddParam(updateCommand, "@id", SqliteValueCodec.FormatGuid(source.Id));
        SqliteValueCodec.AddParam(updateCommand, "@slotKey", source.SlotKey.ToString());
        SqliteValueCodec.AddParam(updateCommand, "@updatedAt", SqliteValueCodec.FormatDateTime(source.UpdatedAt));
        updateCommand.ExecuteNonQuery();

        transaction.Commit();
        return new CategoryTransferResult(source, overwrittenImageFiles);
    }

    private static Category? GetByIdCore(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM \"Categories\" WHERE \"Id\" = @id COLLATE NOCASE LIMIT 1;";
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(id));

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadCategory(reader) : null;
    }

    private static void InsertCategory(SqliteConnection connection, SqliteTransaction? transaction, Category category)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO "Categories" ("Id", "SlotKey", "Name", "Description", "ImagePath", "ThumbnailPath", "CreatedAt", "UpdatedAt")
            VALUES (@id, @slotKey, @name, @description, @imagePath, @thumbnailPath, @createdAt, @updatedAt);
            """;
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(category.Id));
        SqliteValueCodec.AddParam(command, "@slotKey", category.SlotKey.ToString());
        SqliteValueCodec.AddParam(command, "@name", category.Name);
        SqliteValueCodec.AddParam(command, "@description", category.Description);
        SqliteValueCodec.AddParam(command, "@imagePath", category.ImagePath);
        SqliteValueCodec.AddParam(command, "@thumbnailPath", category.ThumbnailPath);
        SqliteValueCodec.AddParam(command, "@createdAt", SqliteValueCodec.FormatDateTime(category.CreatedAt));
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(category.UpdatedAt));
        command.ExecuteNonQuery();
    }

    private static Category ReadCategory(SqliteDataReader reader) => new()
    {
        Id = SqliteValueCodec.ParseGuid(reader.GetString(0)),
        SlotKey = SqliteValueCodec.ParseEnum<SlotKey>(reader.GetString(1)),
        Name = reader.GetString(2),
        Description = SqliteValueCodec.ReadNullableString(reader, 3),
        ImagePath = SqliteValueCodec.ReadNullableString(reader, 4),
        ThumbnailPath = SqliteValueCodec.ReadNullableString(reader, 5),
        CreatedAt = SqliteValueCodec.ParseDateTime(reader.GetString(6)),
        UpdatedAt = SqliteValueCodec.ParseDateTime(reader.GetString(7))
    };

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

    private static IReadOnlyList<ImageFileSet> RemoveCategoryInSlot(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SlotKey slotKey)
    {
        Category? category = null;
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = $"SELECT {SelectColumns} FROM \"Categories\" WHERE \"SlotKey\" = @slotKey LIMIT 1;";
            SqliteValueCodec.AddParam(select, "@slotKey", slotKey.ToString());
            using var reader = select.ExecuteReader();
            if (reader.Read())
            {
                category = ReadCategory(reader);
            }
        }

        if (category is null)
        {
            return [];
        }

        var imageFiles = GetCategoryImageFiles(connection, transaction, category);
        using var deleteCommand = connection.CreateCommand();
        deleteCommand.Transaction = transaction;
        deleteCommand.CommandText = "DELETE FROM \"Categories\" WHERE \"Id\" = @id COLLATE NOCASE;";
        SqliteValueCodec.AddParam(deleteCommand, "@id", SqliteValueCodec.FormatGuid(category.Id));
        deleteCommand.ExecuteNonQuery();

        return imageFiles;
    }

    private static IReadOnlyList<ImageFileSet> GetCategoryImageFiles(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Category category)
    {
        var imageFiles = new List<ImageFileSet> { new(category.ImagePath, category.ThumbnailPath) };
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT \"ImagePath\", \"ThumbnailPath\" FROM \"Snippets\" WHERE \"CategoryId\" = @categoryId COLLATE NOCASE;";
        SqliteValueCodec.AddParam(command, "@categoryId", SqliteValueCodec.FormatGuid(category.Id));

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            imageFiles.Add(new ImageFileSet(
                SqliteValueCodec.ReadNullableString(reader, 0),
                SqliteValueCodec.ReadNullableString(reader, 1)));
        }

        return imageFiles;
    }

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
