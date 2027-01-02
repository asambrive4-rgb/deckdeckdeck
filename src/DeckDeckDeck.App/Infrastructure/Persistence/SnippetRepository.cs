// 역할: 슬롯과 다단계 폴더 스니펫을 순수 Microsoft.Data.Sqlite로 데이터베이스에서 추가, 수정, 삭제, 조회, 계층 이동/복사합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.Data.Sqlite;
using UseCaseImageFileReference = DeckDeckDeck.App.UseCases.Ports.ImageFileReference;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

public sealed record SnippetTransferResult(Snippet Snippet, IReadOnlyList<ImageFileSet> OverwrittenImageFiles);

public sealed class SnippetRepository : ISnippetRepository
{
    private const string SelectColumns = """
        "Id", "CategoryId", "ParentSnippetId", "SlotKey", "Title", "Content",
        "ActionType", "PasteShortcutMode", "LaunchPath", "FileActionMode", "LaunchUrl",
        "MediaProvider", "MediaCommand", "TerminalCommand", "TerminalShell", "RunAsAdministrator",
        "OpenTerminalWindow", "TerminalWorkingDirectory", "AdbDeviceIp",
        "RemoteInstallProjectPath", "RemoteInstallModule", "RemoteInstallDeviceKind",
        "RemoteInstallTargetDevice", "RemoteInstallLaunchAfterInstall", "RemoteInstallPromptProject",
        "SlotImageMode", "Description", "ImagePath", "ThumbnailPath",
        "AutoIconPath", "AutoIconSourcePath", "AutoIconSourceLastWriteTimeUtc", "AutoIconSourceLength",
        "CreatedAt", "UpdatedAt"
        """;

    private readonly AppDbContextFactory _dbContextFactory;

    public SnippetRepository(AppDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyList<Snippet> GetByCategoryId(Guid categoryId) =>
        GetChildren(categoryId, parentSnippetId: null);

    public IReadOnlyList<Snippet> GetChildren(Guid categoryId, Guid? parentSnippetId)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        if (parentSnippetId.HasValue)
        {
            command.CommandText = $"""
                SELECT {SelectColumns} FROM "Snippets"
                WHERE "CategoryId" = @categoryId COLLATE NOCASE AND "ParentSnippetId" = @parentId COLLATE NOCASE;
                """;
            SqliteValueCodec.AddParam(command, "@parentId", SqliteValueCodec.FormatGuid(parentSnippetId.Value));
        }
        else
        {
            command.CommandText = $"""
                SELECT {SelectColumns} FROM "Snippets"
                WHERE "CategoryId" = @categoryId COLLATE NOCASE AND "ParentSnippetId" IS NULL;
                """;
        }

        SqliteValueCodec.AddParam(command, "@categoryId", SqliteValueCodec.FormatGuid(categoryId));
        return ReadListOrdered(command);
    }

    public IReadOnlyList<Snippet> GetAllByCategoryId(Guid categoryId)
    {
        using var connection = _dbContextFactory.OpenConnection();
        return QueryByCategoryCore(connection, transaction: null, categoryId);
    }

    public IReadOnlyList<Snippet> GetAll()
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM \"Snippets\";";
        return ReadListOrdered(command);
    }

    public int CountDescendants(Guid snippetId)
    {
        using var connection = _dbContextFactory.OpenConnection();
        Guid? categoryId = null;
        using (var rootCmd = connection.CreateCommand())
        {
            rootCmd.CommandText = "SELECT \"CategoryId\" FROM \"Snippets\" WHERE \"Id\" = @id COLLATE NOCASE LIMIT 1;";
            SqliteValueCodec.AddParam(rootCmd, "@id", SqliteValueCodec.FormatGuid(snippetId));
            if (rootCmd.ExecuteScalar() is string catText)
            {
                categoryId = SqliteValueCodec.ParseGuid(catText);
            }
        }

        if (categoryId is null)
        {
            return 0;
        }

        var childrenByParent = new Dictionary<Guid, List<Guid>>();
        using (var listCmd = connection.CreateCommand())
        {
            listCmd.CommandText = """
                SELECT "Id", "ParentSnippetId" FROM "Snippets"
                WHERE "CategoryId" = @categoryId COLLATE NOCASE AND "ParentSnippetId" IS NOT NULL;
                """;
            SqliteValueCodec.AddParam(listCmd, "@categoryId", SqliteValueCodec.FormatGuid(categoryId.Value));
            using var reader = listCmd.ExecuteReader();
            while (reader.Read())
            {
                var childId = SqliteValueCodec.ParseGuid(reader.GetString(0));
                var parentId = SqliteValueCodec.ParseGuid(reader.GetString(1));
                if (!childrenByParent.TryGetValue(parentId, out var list))
                {
                    list = [];
                    childrenByParent[parentId] = list;
                }

                list.Add(childId);
            }
        }

        var count = 0;
        var visited = new HashSet<Guid> { snippetId };
        var queue = new Queue<Guid>();
        queue.Enqueue(snippetId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (visited.Add(child))
                {
                    count++;
                    queue.Enqueue(child);
                }
            }
        }

        return count;
    }

    public Snippet? GetById(Guid id)
    {
        using var connection = _dbContextFactory.OpenConnection();
        return GetByIdCore(connection, transaction: null, id);
    }

    public Snippet Create(
        Guid categoryId,
        SlotKey slotKey,
        SnippetSaveData data,
        Guid? parentSnippetId = null)
    {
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

        using var connection = _dbContextFactory.OpenConnection();
        InsertSnippetCore(connection, transaction: null, snippet);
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
        using var connection = _dbContextFactory.OpenConnection();
        var snippet = GetByIdCore(connection, transaction: null, id)
            ?? throw new InvalidOperationException("스니펫을 찾을 수 없습니다.");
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

        UpdateSnippetCore(connection, transaction: null, snippet);
        return snippet;
    }

    public Snippet Update(Guid id, SnippetSaveData data)
    {
        data = data.NormalizeForStorage();
        using var connection = _dbContextFactory.OpenConnection();
        var snippet = GetByIdCore(connection, transaction: null, id)
            ?? throw new InvalidOperationException("스니펫을 찾을 수 없습니다.");
        ApplySaveData(snippet, data);
        snippet.UpdatedAt = DateTime.UtcNow;

        UpdateSnippetCore(connection, transaction: null, snippet);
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
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE "Snippets" SET
                "AutoIconPath" = @autoIconPath,
                "AutoIconSourcePath" = @autoIconSourcePath,
                "AutoIconSourceLastWriteTimeUtc" = @autoIconSourceLastWriteTimeUtc,
                "AutoIconSourceLength" = @autoIconSourceLength
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(id));
        SqliteValueCodec.AddParam(command, "@autoIconPath", autoIcon?.IconPath);
        SqliteValueCodec.AddParam(command, "@autoIconSourcePath", autoIcon?.SourcePath);
        SqliteValueCodec.AddParam(
            command,
            "@autoIconSourceLastWriteTimeUtc",
            autoIcon?.SourceLastWriteTimeUtc is { } dt ? SqliteValueCodec.FormatDateTime(dt) : null);
        SqliteValueCodec.AddParam(command, "@autoIconSourceLength", autoIcon?.SourceLength);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ImageFileSet> Delete(Guid id)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var snippet = GetByIdCore(connection, transaction, id)
            ?? throw new InvalidOperationException("스니펫을 찾을 수 없습니다.");
        var categorySnippets = QueryByCategoryCore(connection, transaction, snippet.CategoryId);
        var subtree = CollectSubtree(categorySnippets, id);
        var imageFiles = subtree
            .Select(item => new ImageFileSet(item.ImagePath, item.ThumbnailPath))
            .ToList();

        DeleteByIdsReverse(connection, transaction, subtree);
        transaction.Commit();
        return imageFiles;
    }

    public IReadOnlyList<ImageFileSet> DeleteChildren(Guid parentSnippetId)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var parent = GetByIdCore(connection, transaction, parentSnippetId);
        if (parent is null)
        {
            return [];
        }

        var categorySnippets = QueryByCategoryCore(connection, transaction, parent.CategoryId);
        var descendants = CollectSubtree(categorySnippets, parentSnippetId)
            .Where(item => item.Id != parentSnippetId)
            .ToList();
        if (descendants.Count == 0)
        {
            return [];
        }

        var imageFiles = descendants
            .Select(item => new ImageFileSet(item.ImagePath, item.ThumbnailPath))
            .ToList();

        DeleteByIdsReverse(connection, transaction, descendants);
        transaction.Commit();
        return imageFiles;
    }

    public SnippetTransferResult CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var source = GetByIdCore(connection, transaction: null, sourceId)
            ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        return CopyToContainerCore(connection, source, source.CategoryId, source.ParentSnippetId, targetSlotKey, copyImageFiles);
    }

    public SnippetTransferResult MoveToSlot(Guid sourceId, SlotKey targetSlotKey)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var source = GetByIdCore(connection, transaction: null, sourceId)
            ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        return MoveToContainerCore(connection, source, source.CategoryId, source.ParentSnippetId, targetSlotKey);
    }

    public Snippet SwapSlots(Guid sourceId, Guid targetId)
    {
        if (sourceId == targetId)
        {
            throw new InvalidOperationException("같은 항목끼리는 교체할 수 없습니다.");
        }

        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var source = GetByIdCore(connection, transaction, sourceId)
            ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        var target = GetByIdCore(connection, transaction, targetId)
            ?? throw new InvalidOperationException("대상 실행 항목을 찾을 수 없습니다.");

        if (source.CategoryId != target.CategoryId || source.ParentSnippetId != target.ParentSnippetId)
        {
            throw new InvalidOperationException("같은 폴더 안의 항목끼리만 교체할 수 있습니다.");
        }

        var sourceSlotKey = source.SlotKey;
        var targetSlotKey = target.SlotKey;
        var now = DateTime.UtcNow;

        // UNIQUE 인덱스 충돌을 피하기 위해 임시 슬롯 키를 거쳐 맞바꾼다.
        UpdateSlotKey(connection, transaction, source.Id, ((SlotKey)(-1)).ToString(), now);
        UpdateSlotKey(connection, transaction, target.Id, sourceSlotKey.ToString(), now);
        UpdateSlotKey(connection, transaction, source.Id, targetSlotKey.ToString(), now);

        transaction.Commit();
        source.SlotKey = targetSlotKey;
        source.UpdatedAt = now;
        return source;
    }

    public SnippetTransferResult CopyToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var source = GetByIdCore(connection, transaction: null, sourceId)
            ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        return CopyToContainerCore(connection, source, targetCategoryId, targetParentSnippetId, targetSlotKey, copyImageFiles);
    }

    public SnippetTransferResult MoveToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var source = GetByIdCore(connection, transaction: null, sourceId)
            ?? throw new InvalidOperationException("원본 실행 항목을 찾을 수 없습니다.");
        return MoveToContainerCore(connection, source, targetCategoryId, targetParentSnippetId, targetSlotKey);
    }

    public IReadOnlyList<Snippet> GetSubtree(Guid rootSnippetId)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var root = GetByIdCore(connection, transaction: null, rootSnippetId);
        if (root is null)
        {
            return [];
        }

        var categorySnippets = QueryByCategoryCore(connection, transaction: null, root.CategoryId);
        return CollectSubtree(categorySnippets, rootSnippetId);
    }

    public SnippetImportRepositoryResult ImportSubtree(
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Snippet rootSnippet,
        IReadOnlyList<Snippet> descendants)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();

        var overwrittenImageFiles = RemoveSnippetInSlot(
            connection,
            transaction,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey);

        InsertSnippetCore(connection, transaction, rootSnippet);
        foreach (var child in descendants)
        {
            InsertSnippetCore(connection, transaction, child);
        }

        transaction.Commit();
        return new SnippetImportRepositoryResult(
            rootSnippet,
            overwrittenImageFiles.Select(ToUseCaseImageFileReference).ToList());
    }

    private static SnippetTransferResult CopyToContainerCore(
        SqliteConnection connection,
        Snippet source,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Func<ImageFileSet, ImageFileSet> copyImageFiles)
    {
        if (source.CategoryId == targetCategoryId
            && source.ParentSnippetId == targetParentSnippetId
            && source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 복사할 수 없습니다.");
        }

        var sourceCategorySnippets = QueryByCategoryCore(connection, transaction: null, source.CategoryId);
        var sourceSubtree = CollectSubtree(sourceCategorySnippets, source.Id);
        if (targetParentSnippetId.HasValue
            && sourceSubtree.Any(item => item.Id == targetParentSnippetId.Value))
        {
            throw new InvalidOperationException("폴더를 자기 자신이나 하위 폴더 안으로 복사할 수 없습니다.");
        }

        using var transaction = connection.BeginTransaction();
        var overwrittenImageFiles = RemoveSnippetInSlot(
            connection,
            transaction,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey);

        var now = DateTime.UtcNow;
        var idMap = sourceSubtree.ToDictionary(item => item.Id, _ => Guid.NewGuid());
        Snippet? copiedRoot = null;

        foreach (var item in sourceSubtree)
        {
            var newId = idMap[item.Id];
            var newParentId = item.Id == source.Id
                ? targetParentSnippetId
                : idMap[item.ParentSnippetId!.Value];
            var newSlotKey = item.Id == source.Id ? targetSlotKey : item.SlotKey;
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
            InsertSnippetCore(connection, transaction, cloned);
        }

        transaction.Commit();
        return new SnippetTransferResult(copiedRoot!, overwrittenImageFiles);
    }

    private static SnippetTransferResult MoveToContainerCore(
        SqliteConnection connection,
        Snippet source,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey)
    {
        if (source.CategoryId == targetCategoryId
            && source.ParentSnippetId == targetParentSnippetId
            && source.SlotKey == targetSlotKey)
        {
            throw new InvalidOperationException("같은 슬롯으로는 이동할 수 없습니다.");
        }

        var sourceCategorySnippets = QueryByCategoryCore(connection, transaction: null, source.CategoryId);
        var sourceSubtree = CollectSubtree(sourceCategorySnippets, source.Id);
        if (targetParentSnippetId.HasValue
            && sourceSubtree.Any(item => item.Id == targetParentSnippetId.Value))
        {
            throw new InvalidOperationException("폴더를 자기 자신이나 하위 폴더 안으로 이동할 수 없습니다.");
        }

        using var transaction = connection.BeginTransaction();
        var overwrittenImageFiles = RemoveSnippetInSlot(
            connection,
            transaction,
            targetCategoryId,
            targetParentSnippetId,
            targetSlotKey);

        var now = DateTime.UtcNow;
        var categoryChanged = source.CategoryId != targetCategoryId;

        using (var moveRoot = connection.CreateCommand())
        {
            moveRoot.Transaction = transaction;
            moveRoot.CommandText = """
                UPDATE "Snippets"
                SET "CategoryId" = @categoryId, "ParentSnippetId" = @parentId,
                    "SlotKey" = @slotKey, "UpdatedAt" = @updatedAt
                WHERE "Id" = @id COLLATE NOCASE;
                """;
            SqliteValueCodec.AddParam(moveRoot, "@id", SqliteValueCodec.FormatGuid(source.Id));
            SqliteValueCodec.AddParam(moveRoot, "@categoryId", SqliteValueCodec.FormatGuid(targetCategoryId));
            SqliteValueCodec.AddParam(moveRoot, "@parentId", targetParentSnippetId is { } pid ? SqliteValueCodec.FormatGuid(pid) : null);
            SqliteValueCodec.AddParam(moveRoot, "@slotKey", targetSlotKey.ToString());
            SqliteValueCodec.AddParam(moveRoot, "@updatedAt", SqliteValueCodec.FormatDateTime(now));
            moveRoot.ExecuteNonQuery();
        }

        if (categoryChanged)
        {
            using var moveChild = connection.CreateCommand();
            moveChild.Transaction = transaction;
            moveChild.CommandText = """
                UPDATE "Snippets" SET "CategoryId" = @categoryId, "UpdatedAt" = @updatedAt
                WHERE "Id" = @id COLLATE NOCASE;
                """;
            var idParam = moveChild.Parameters.Add("@id", SqliteType.Text);
            SqliteValueCodec.AddParam(moveChild, "@categoryId", SqliteValueCodec.FormatGuid(targetCategoryId));
            SqliteValueCodec.AddParam(moveChild, "@updatedAt", SqliteValueCodec.FormatDateTime(now));

            foreach (var descendant in sourceSubtree.Where(item => item.Id != source.Id))
            {
                idParam.Value = SqliteValueCodec.FormatGuid(descendant.Id);
                moveChild.ExecuteNonQuery();
            }
        }

        transaction.Commit();
        source.CategoryId = targetCategoryId;
        source.ParentSnippetId = targetParentSnippetId;
        source.SlotKey = targetSlotKey;
        source.UpdatedAt = now;
        return new SnippetTransferResult(source, overwrittenImageFiles);
    }

    internal static List<Snippet> QueryByCategoryCore(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid categoryId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM \"Snippets\" WHERE \"CategoryId\" = @categoryId COLLATE NOCASE;";
        SqliteValueCodec.AddParam(command, "@categoryId", SqliteValueCodec.FormatGuid(categoryId));
        return ReadListOrdered(command);
    }

    internal static Snippet? GetByIdCore(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM \"Snippets\" WHERE \"Id\" = @id COLLATE NOCASE LIMIT 1;";
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(id));

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSnippet(reader) : null;
    }

    internal static void InsertSnippetCore(SqliteConnection connection, SqliteTransaction? transaction, Snippet snippet)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO "Snippets" (
                "Id", "CategoryId", "ParentSnippetId", "SlotKey", "Title", "Content",
                "ActionType", "PasteShortcutMode", "LaunchPath", "FileActionMode", "LaunchUrl",
                "MediaProvider", "MediaCommand", "TerminalCommand", "TerminalShell", "RunAsAdministrator",
                "OpenTerminalWindow", "TerminalWorkingDirectory", "AdbDeviceIp",
                "RemoteInstallProjectPath", "RemoteInstallModule", "RemoteInstallDeviceKind",
                "RemoteInstallTargetDevice", "RemoteInstallLaunchAfterInstall", "RemoteInstallPromptProject",
                "SlotImageMode", "Description", "ImagePath", "ThumbnailPath",
                "AutoIconPath", "AutoIconSourcePath", "AutoIconSourceLastWriteTimeUtc", "AutoIconSourceLength",
                "CreatedAt", "UpdatedAt"
            ) VALUES (
                @id, @categoryId, @parentSnippetId, @slotKey, @title, @content,
                @actionType, @pasteShortcutMode, @launchPath, @fileActionMode, @launchUrl,
                @mediaProvider, @mediaCommand, @terminalCommand, @terminalShell, @runAsAdmin,
                @openTerminalWindow, @terminalWorkingDirectory, @adbDeviceIp,
                @remoteInstallProjectPath, @remoteInstallModule, @remoteInstallDeviceKind,
                @remoteInstallTargetDevice, @remoteInstallLaunchAfterInstall, @remoteInstallPromptProject,
                @slotImageMode, @description, @imagePath, @thumbnailPath,
                @autoIconPath, @autoIconSourcePath, @autoIconSourceLastWriteTimeUtc, @autoIconSourceLength,
                @createdAt, @updatedAt
            );
            """;
        BindSnippetParameters(command, snippet);
        command.ExecuteNonQuery();
    }

    private static void UpdateSnippetCore(SqliteConnection connection, SqliteTransaction? transaction, Snippet snippet)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE "Snippets" SET
                "Title" = @title, "Content" = @content,
                "ActionType" = @actionType, "PasteShortcutMode" = @pasteShortcutMode,
                "LaunchPath" = @launchPath, "FileActionMode" = @fileActionMode, "LaunchUrl" = @launchUrl,
                "MediaProvider" = @mediaProvider, "MediaCommand" = @mediaCommand,
                "TerminalCommand" = @terminalCommand, "TerminalShell" = @terminalShell,
                "RunAsAdministrator" = @runAsAdmin, "OpenTerminalWindow" = @openTerminalWindow,
                "TerminalWorkingDirectory" = @terminalWorkingDirectory, "AdbDeviceIp" = @adbDeviceIp,
                "RemoteInstallProjectPath" = @remoteInstallProjectPath,
                "RemoteInstallModule" = @remoteInstallModule,
                "RemoteInstallDeviceKind" = @remoteInstallDeviceKind,
                "RemoteInstallTargetDevice" = @remoteInstallTargetDevice,
                "RemoteInstallLaunchAfterInstall" = @remoteInstallLaunchAfterInstall,
                "RemoteInstallPromptProject" = @remoteInstallPromptProject,
                "SlotImageMode" = @slotImageMode, "Description" = @description,
                "ImagePath" = @imagePath, "ThumbnailPath" = @thumbnailPath,
                "AutoIconPath" = @autoIconPath, "AutoIconSourcePath" = @autoIconSourcePath,
                "AutoIconSourceLastWriteTimeUtc" = @autoIconSourceLastWriteTimeUtc,
                "AutoIconSourceLength" = @autoIconSourceLength, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        BindSnippetParameters(command, snippet);
        command.ExecuteNonQuery();
    }

    private static void UpdateSlotKey(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid id,
        string slotKeyText,
        DateTime updatedAt)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE "Snippets" SET "SlotKey" = @slotKey, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(id));
        SqliteValueCodec.AddParam(command, "@slotKey", slotKeyText);
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(updatedAt));
        command.ExecuteNonQuery();
    }

    private static void DeleteByIdsReverse(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<Snippet> nodes)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM \"Snippets\" WHERE \"Id\" = @id COLLATE NOCASE;";
        var idParam = command.Parameters.Add("@id", SqliteType.Text);
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            idParam.Value = SqliteValueCodec.FormatGuid(nodes[i].Id);
            command.ExecuteNonQuery();
        }
    }

    private static List<Snippet> ReadListOrdered(SqliteCommand command)
    {
        var list = new List<Snippet>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadSnippet(reader));
        }

        return list.OrderBy(snippet => snippet.SlotKey.GetSortOrder()).ToList();
    }

    private static Snippet ReadSnippet(SqliteDataReader reader) => new()
    {
        Id = SqliteValueCodec.ParseGuid(reader.GetString(0)),
        CategoryId = SqliteValueCodec.ParseGuid(reader.GetString(1)),
        ParentSnippetId = SqliteValueCodec.ParseNullableGuid(reader, 2),
        SlotKey = SqliteValueCodec.ParseEnum<SlotKey>(reader.GetString(3)),
        Title = reader.GetString(4),
        Content = reader.GetString(5),
        ActionType = SqliteValueCodec.ParseEnum<SnippetActionType>(reader.GetString(6)),
        PasteShortcutMode = SqliteValueCodec.ParseEnum<PasteShortcutMode>(reader.GetString(7)),
        LaunchPath = SqliteValueCodec.ReadNullableString(reader, 8),
        FileActionMode = SqliteValueCodec.ParseEnum<FileActionMode>(reader.GetString(9)),
        LaunchUrl = SqliteValueCodec.ReadNullableString(reader, 10),
        MediaProvider = SqliteValueCodec.ParseNullableEnum<SnippetMediaProvider>(reader, 11),
        MediaCommand = SqliteValueCodec.ParseNullableEnum<SnippetMediaCommand>(reader, 12),
        TerminalCommand = SqliteValueCodec.ReadNullableString(reader, 13),
        TerminalShell = SqliteValueCodec.ParseNullableEnum<SnippetTerminalShell>(reader, 14),
        RunAsAdministrator = reader.GetInt32(15) != 0,
        OpenTerminalWindow = reader.GetInt32(16) != 0,
        TerminalWorkingDirectory = SqliteValueCodec.ReadNullableString(reader, 17),
        AdbDeviceIp = SqliteValueCodec.ReadNullableString(reader, 18),
        RemoteInstallProjectPath = SqliteValueCodec.ReadNullableString(reader, 19),
        RemoteInstallModule = SqliteValueCodec.ReadNullableString(reader, 20),
        RemoteInstallDeviceKind = SqliteValueCodec.ParseNullableEnum<RemoteInstallDeviceKind>(reader, 21),
        RemoteInstallTargetDevice = SqliteValueCodec.ReadNullableString(reader, 22),
        RemoteInstallLaunchAfterInstall = reader.GetInt32(23) != 0,
        RemoteInstallPromptProject = reader.GetInt32(24) != 0,
        SlotImageMode = SqliteValueCodec.ParseEnum<SlotImageMode>(reader.GetString(25)),
        Description = SqliteValueCodec.ReadNullableString(reader, 26),
        ImagePath = SqliteValueCodec.ReadNullableString(reader, 27),
        ThumbnailPath = SqliteValueCodec.ReadNullableString(reader, 28),
        AutoIconPath = SqliteValueCodec.ReadNullableString(reader, 29),
        AutoIconSourcePath = SqliteValueCodec.ReadNullableString(reader, 30),
        AutoIconSourceLastWriteTimeUtc = SqliteValueCodec.ParseNullableDateTime(reader, 31),
        AutoIconSourceLength = SqliteValueCodec.ReadNullableInt64(reader, 32),
        CreatedAt = SqliteValueCodec.ParseDateTime(reader.GetString(33)),
        UpdatedAt = SqliteValueCodec.ParseDateTime(reader.GetString(34))
    };

    private static void BindSnippetParameters(SqliteCommand command, Snippet snippet)
    {
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(snippet.Id));
        SqliteValueCodec.AddParam(command, "@categoryId", SqliteValueCodec.FormatGuid(snippet.CategoryId));
        SqliteValueCodec.AddParam(
            command,
            "@parentSnippetId",
            snippet.ParentSnippetId is { } pid ? SqliteValueCodec.FormatGuid(pid) : null);
        SqliteValueCodec.AddParam(command, "@slotKey", snippet.SlotKey.ToString());
        SqliteValueCodec.AddParam(command, "@title", snippet.Title);
        SqliteValueCodec.AddParam(command, "@content", snippet.Content);
        SqliteValueCodec.AddParam(command, "@actionType", snippet.ActionType.ToString());
        SqliteValueCodec.AddParam(command, "@pasteShortcutMode", snippet.PasteShortcutMode.ToString());
        SqliteValueCodec.AddParam(command, "@launchPath", snippet.LaunchPath);
        SqliteValueCodec.AddParam(command, "@fileActionMode", snippet.FileActionMode.ToString());
        SqliteValueCodec.AddParam(command, "@launchUrl", snippet.LaunchUrl);
        SqliteValueCodec.AddParam(command, "@mediaProvider", snippet.MediaProvider?.ToString());
        SqliteValueCodec.AddParam(command, "@mediaCommand", snippet.MediaCommand?.ToString());
        SqliteValueCodec.AddParam(command, "@terminalCommand", snippet.TerminalCommand);
        SqliteValueCodec.AddParam(command, "@terminalShell", snippet.TerminalShell?.ToString());
        SqliteValueCodec.AddParam(command, "@runAsAdmin", snippet.RunAsAdministrator ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@openTerminalWindow", snippet.OpenTerminalWindow ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@terminalWorkingDirectory", snippet.TerminalWorkingDirectory);
        SqliteValueCodec.AddParam(command, "@adbDeviceIp", snippet.AdbDeviceIp);
        SqliteValueCodec.AddParam(command, "@remoteInstallProjectPath", snippet.RemoteInstallProjectPath);
        SqliteValueCodec.AddParam(command, "@remoteInstallModule", snippet.RemoteInstallModule);
        SqliteValueCodec.AddParam(command, "@remoteInstallDeviceKind", snippet.RemoteInstallDeviceKind?.ToString());
        SqliteValueCodec.AddParam(command, "@remoteInstallTargetDevice", snippet.RemoteInstallTargetDevice);
        SqliteValueCodec.AddParam(command, "@remoteInstallLaunchAfterInstall", snippet.RemoteInstallLaunchAfterInstall ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@remoteInstallPromptProject", snippet.RemoteInstallPromptProject ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@slotImageMode", snippet.SlotImageMode.ToString());
        SqliteValueCodec.AddParam(command, "@description", snippet.Description);
        SqliteValueCodec.AddParam(command, "@imagePath", snippet.ImagePath);
        SqliteValueCodec.AddParam(command, "@thumbnailPath", snippet.ThumbnailPath);
        SqliteValueCodec.AddParam(command, "@autoIconPath", snippet.AutoIconPath);
        SqliteValueCodec.AddParam(command, "@autoIconSourcePath", snippet.AutoIconSourcePath);
        SqliteValueCodec.AddParam(
            command,
            "@autoIconSourceLastWriteTimeUtc",
            snippet.AutoIconSourceLastWriteTimeUtc is { } dt ? SqliteValueCodec.FormatDateTime(dt) : null);
        SqliteValueCodec.AddParam(command, "@autoIconSourceLength", snippet.AutoIconSourceLength);
        SqliteValueCodec.AddParam(command, "@createdAt", SqliteValueCodec.FormatDateTime(snippet.CreatedAt));
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(snippet.UpdatedAt));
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
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid categoryId,
        Guid? parentSnippetId,
        SlotKey slotKey)
    {
        Snippet? snippet = null;
        using (var findCmd = connection.CreateCommand())
        {
            findCmd.Transaction = transaction;
            if (parentSnippetId.HasValue)
            {
                findCmd.CommandText = $"""
                    SELECT {SelectColumns} FROM "Snippets"
                    WHERE "CategoryId" = @categoryId COLLATE NOCASE
                      AND "ParentSnippetId" = @parentId COLLATE NOCASE
                      AND "SlotKey" = @slotKey
                    LIMIT 1;
                    """;
                SqliteValueCodec.AddParam(findCmd, "@parentId", SqliteValueCodec.FormatGuid(parentSnippetId.Value));
            }
            else
            {
                findCmd.CommandText = $"""
                    SELECT {SelectColumns} FROM "Snippets"
                    WHERE "CategoryId" = @categoryId COLLATE NOCASE
                      AND "ParentSnippetId" IS NULL
                      AND "SlotKey" = @slotKey
                    LIMIT 1;
                    """;
            }

            SqliteValueCodec.AddParam(findCmd, "@categoryId", SqliteValueCodec.FormatGuid(categoryId));
            SqliteValueCodec.AddParam(findCmd, "@slotKey", slotKey.ToString());
            using var reader = findCmd.ExecuteReader();
            if (reader.Read())
            {
                snippet = ReadSnippet(reader);
            }
        }

        if (snippet is null)
        {
            return [];
        }

        var categorySnippets = QueryByCategoryCore(connection, transaction, categoryId);
        var subtree = CollectSubtree(categorySnippets, snippet.Id);
        var imageFiles = subtree
            .Select(item => new ImageFileSet(item.ImagePath, item.ThumbnailPath))
            .ToList();

        DeleteByIdsReverse(connection, transaction, subtree);
        return imageFiles;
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
        snippet.AutoIconPath = data.AutoIcon?.IconPath;
        snippet.AutoIconSourcePath = data.AutoIcon?.SourcePath;
        snippet.AutoIconSourceLastWriteTimeUtc = data.AutoIcon?.SourceLastWriteTimeUtc;
        snippet.AutoIconSourceLength = data.AutoIcon?.SourceLength;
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

    private static UseCaseImageFileReference ToUseCaseImageFileReference(ImageFileSet imageFiles) =>
        new(imageFiles.ImagePath, imageFiles.ThumbnailPath);
}
