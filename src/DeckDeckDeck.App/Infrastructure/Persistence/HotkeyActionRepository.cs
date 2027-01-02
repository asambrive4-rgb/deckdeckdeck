// 역할: 단축키로 실행할 동작 설정 목록을 순수 Microsoft.Data.Sqlite로 데이터베이스에 영구 저장하고 불러옵니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.Data.Sqlite;
using UseCaseImageFileReference = DeckDeckDeck.App.UseCases.Ports.ImageFileReference;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

public sealed class HotkeyActionRepository : IHotkeyActionRepository
{
    private const string SelectColumns = """
        "Id", "Title", "HotkeyVirtualKey", "HotkeyModifiers", "IsEnabled", "Content",
        "ActionType", "PasteShortcutMode", "LaunchPath", "FileActionMode", "LaunchUrl",
        "MediaProvider", "MediaCommand", "TerminalCommand", "TerminalShell", "RunAsAdministrator",
        "OpenTerminalWindow", "TerminalWorkingDirectory", "AdbDeviceIp", "SlotImageMode",
        "Description", "ImagePath", "ThumbnailPath", "AutoIconPath", "AutoIconSourcePath",
        "AutoIconSourceLastWriteTimeUtc", "AutoIconSourceLength", "CreatedAt", "UpdatedAt"
        """;

    private readonly AppDbContextFactory _dbContextFactory;

    public HotkeyActionRepository(AppDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyList<HotkeyAction> GetAll()
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM \"HotkeyActions\" ORDER BY \"CreatedAt\", \"Title\";";

        var results = new List<HotkeyAction>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadAction(reader));
        }

        return results;
    }

    public HotkeyAction? GetById(Guid id)
    {
        using var connection = _dbContextFactory.OpenConnection();
        return GetByIdCore(connection, id);
    }

    public HotkeyAction Create(HotkeyActionSaveData data)
    {
        data = data.NormalizeForStorage();
        var now = DateTime.UtcNow;
        var action = new HotkeyAction
        {
            Id = Guid.NewGuid(),
            CreatedAt = now,
            UpdatedAt = now
        };
        ApplySaveData(action, data);

        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO "HotkeyActions" (
                "Id", "Title", "HotkeyVirtualKey", "HotkeyModifiers", "IsEnabled", "Content",
                "ActionType", "PasteShortcutMode", "LaunchPath", "FileActionMode", "LaunchUrl",
                "MediaProvider", "MediaCommand", "TerminalCommand", "TerminalShell", "RunAsAdministrator",
                "OpenTerminalWindow", "TerminalWorkingDirectory", "AdbDeviceIp", "SlotImageMode",
                "Description", "ImagePath", "ThumbnailPath", "AutoIconPath", "AutoIconSourcePath",
                "AutoIconSourceLastWriteTimeUtc", "AutoIconSourceLength", "CreatedAt", "UpdatedAt"
            ) VALUES (
                @id, @title, @vk, @mods, @isEnabled, @content,
                @actionType, @pasteShortcutMode, @launchPath, @fileActionMode, @launchUrl,
                @mediaProvider, @mediaCommand, @terminalCommand, @terminalShell, @runAsAdmin,
                @openTerminalWindow, @terminalWorkingDirectory, @adbDeviceIp, @slotImageMode,
                @description, @imagePath, @thumbnailPath, @autoIconPath, @autoIconSourcePath,
                @autoIconSourceLastWriteTimeUtc, @autoIconSourceLength, @createdAt, @updatedAt
            );
            """;
        BindActionParameters(command, action);
        command.ExecuteNonQuery();

        return action;
    }

    public HotkeyAction Update(Guid id, HotkeyActionSaveData data)
    {
        data = data.NormalizeForStorage();
        using var connection = _dbContextFactory.OpenConnection();
        var action = GetByIdCore(connection, id)
            ?? throw new InvalidOperationException("단축키 동작을 찾을 수 없습니다.");
        ApplySaveData(action, data);
        action.UpdatedAt = DateTime.UtcNow;

        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE "HotkeyActions" SET
                "Title" = @title, "HotkeyVirtualKey" = @vk, "HotkeyModifiers" = @mods,
                "IsEnabled" = @isEnabled, "Content" = @content, "ActionType" = @actionType,
                "PasteShortcutMode" = @pasteShortcutMode, "LaunchPath" = @launchPath,
                "FileActionMode" = @fileActionMode, "LaunchUrl" = @launchUrl,
                "MediaProvider" = @mediaProvider, "MediaCommand" = @mediaCommand,
                "TerminalCommand" = @terminalCommand, "TerminalShell" = @terminalShell,
                "RunAsAdministrator" = @runAsAdmin, "OpenTerminalWindow" = @openTerminalWindow,
                "TerminalWorkingDirectory" = @terminalWorkingDirectory, "AdbDeviceIp" = @adbDeviceIp,
                "SlotImageMode" = @slotImageMode, "Description" = @description,
                "ImagePath" = @imagePath, "ThumbnailPath" = @thumbnailPath,
                "AutoIconPath" = @autoIconPath, "AutoIconSourcePath" = @autoIconSourcePath,
                "AutoIconSourceLastWriteTimeUtc" = @autoIconSourceLastWriteTimeUtc,
                "AutoIconSourceLength" = @autoIconSourceLength, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        BindActionParameters(command, action);
        command.ExecuteNonQuery();

        return action;
    }

    public HotkeyAction SetEnabled(Guid id, bool isEnabled)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var action = GetByIdCore(connection, id)
            ?? throw new InvalidOperationException("단축키 동작을 찾을 수 없습니다.");
        action.IsEnabled = isEnabled;
        action.UpdatedAt = DateTime.UtcNow;

        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE "HotkeyActions" SET "IsEnabled" = @isEnabled, "UpdatedAt" = @updatedAt
            WHERE "Id" = @id COLLATE NOCASE;
            """;
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(action.Id));
        SqliteValueCodec.AddParam(command, "@isEnabled", isEnabled ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(action.UpdatedAt));
        command.ExecuteNonQuery();

        return action;
    }

    public UseCaseImageFileReference Delete(Guid id)
    {
        using var connection = _dbContextFactory.OpenConnection();
        var action = GetByIdCore(connection, id)
            ?? throw new InvalidOperationException("단축키 동작을 찾을 수 없습니다.");
        var imageFiles = new UseCaseImageFileReference(action.ImagePath, action.ThumbnailPath);

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM \"HotkeyActions\" WHERE \"Id\" = @id COLLATE NOCASE;";
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(id));
        command.ExecuteNonQuery();

        return imageFiles;
    }

    private static HotkeyAction? GetByIdCore(SqliteConnection connection, Guid id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM \"HotkeyActions\" WHERE \"Id\" = @id COLLATE NOCASE LIMIT 1;";
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(id));

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAction(reader) : null;
    }

    private static HotkeyAction ReadAction(SqliteDataReader reader) => new()
    {
        Id = SqliteValueCodec.ParseGuid(reader.GetString(0)),
        Title = reader.GetString(1),
        HotkeyVirtualKey = SqliteValueCodec.ReadNullableInt32(reader, 2),
        HotkeyModifiers = (HotkeyModifiers)reader.GetInt32(3),
        IsEnabled = reader.GetInt32(4) != 0,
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
        SlotImageMode = SqliteValueCodec.ParseEnum<SlotImageMode>(reader.GetString(19)),
        Description = SqliteValueCodec.ReadNullableString(reader, 20),
        ImagePath = SqliteValueCodec.ReadNullableString(reader, 21),
        ThumbnailPath = SqliteValueCodec.ReadNullableString(reader, 22),
        AutoIconPath = SqliteValueCodec.ReadNullableString(reader, 23),
        AutoIconSourcePath = SqliteValueCodec.ReadNullableString(reader, 24),
        AutoIconSourceLastWriteTimeUtc = SqliteValueCodec.ParseNullableDateTime(reader, 25),
        AutoIconSourceLength = SqliteValueCodec.ReadNullableInt64(reader, 26),
        CreatedAt = SqliteValueCodec.ParseDateTime(reader.GetString(27)),
        UpdatedAt = SqliteValueCodec.ParseDateTime(reader.GetString(28))
    };

    private static void BindActionParameters(SqliteCommand command, HotkeyAction action)
    {
        SqliteValueCodec.AddParam(command, "@id", SqliteValueCodec.FormatGuid(action.Id));
        SqliteValueCodec.AddParam(command, "@title", action.Title);
        SqliteValueCodec.AddParam(command, "@vk", action.HotkeyVirtualKey);
        SqliteValueCodec.AddParam(command, "@mods", (int)action.HotkeyModifiers);
        SqliteValueCodec.AddParam(command, "@isEnabled", action.IsEnabled ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@content", action.Content);
        SqliteValueCodec.AddParam(command, "@actionType", action.ActionType.ToString());
        SqliteValueCodec.AddParam(command, "@pasteShortcutMode", action.PasteShortcutMode.ToString());
        SqliteValueCodec.AddParam(command, "@launchPath", action.LaunchPath);
        SqliteValueCodec.AddParam(command, "@fileActionMode", action.FileActionMode.ToString());
        SqliteValueCodec.AddParam(command, "@launchUrl", action.LaunchUrl);
        SqliteValueCodec.AddParam(command, "@mediaProvider", action.MediaProvider?.ToString());
        SqliteValueCodec.AddParam(command, "@mediaCommand", action.MediaCommand?.ToString());
        SqliteValueCodec.AddParam(command, "@terminalCommand", action.TerminalCommand);
        SqliteValueCodec.AddParam(command, "@terminalShell", action.TerminalShell?.ToString());
        SqliteValueCodec.AddParam(command, "@runAsAdmin", action.RunAsAdministrator ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@openTerminalWindow", action.OpenTerminalWindow ? 1 : 0);
        SqliteValueCodec.AddParam(command, "@terminalWorkingDirectory", action.TerminalWorkingDirectory);
        SqliteValueCodec.AddParam(command, "@adbDeviceIp", action.AdbDeviceIp);
        SqliteValueCodec.AddParam(command, "@slotImageMode", action.SlotImageMode.ToString());
        SqliteValueCodec.AddParam(command, "@description", action.Description);
        SqliteValueCodec.AddParam(command, "@imagePath", action.ImagePath);
        SqliteValueCodec.AddParam(command, "@thumbnailPath", action.ThumbnailPath);
        SqliteValueCodec.AddParam(command, "@autoIconPath", action.AutoIconPath);
        SqliteValueCodec.AddParam(command, "@autoIconSourcePath", action.AutoIconSourcePath);
        SqliteValueCodec.AddParam(
            command,
            "@autoIconSourceLastWriteTimeUtc",
            action.AutoIconSourceLastWriteTimeUtc is { } dt ? SqliteValueCodec.FormatDateTime(dt) : null);
        SqliteValueCodec.AddParam(command, "@autoIconSourceLength", action.AutoIconSourceLength);
        SqliteValueCodec.AddParam(command, "@createdAt", SqliteValueCodec.FormatDateTime(action.CreatedAt));
        SqliteValueCodec.AddParam(command, "@updatedAt", SqliteValueCodec.FormatDateTime(action.UpdatedAt));
    }

    private static void ApplySaveData(HotkeyAction action, HotkeyActionSaveData data)
    {
        action.Title = data.Title;
        action.HotkeyVirtualKey = data.Gesture is null ? null : (int)data.Gesture.VirtualKey;
        action.HotkeyModifiers = data.Gesture?.Modifiers ?? HotkeyModifiers.None;
        action.IsEnabled = data.IsEnabled;
        action.Content = data.Content;
        action.ActionType = data.ActionType;
        action.PasteShortcutMode = data.PasteShortcutMode;
        action.LaunchPath = data.LaunchPath;
        action.FileActionMode = data.FileActionMode;
        action.LaunchUrl = data.LaunchUrl;
        action.MediaProvider = data.MediaProvider;
        action.MediaCommand = data.MediaCommand;
        action.TerminalCommand = data.TerminalCommand;
        action.TerminalShell = data.TerminalShell;
        action.OpenTerminalWindow = data.OpenTerminalWindow;
        action.TerminalWorkingDirectory = data.TerminalWorkingDirectory;
        action.AdbDeviceIp = data.AdbDeviceIp;
        action.RunAsAdministrator = data.RunAsAdministrator;
        action.SlotImageMode = data.SlotImageMode;
        action.Description = data.Description;
        action.ImagePath = data.ImagePath;
        action.ThumbnailPath = data.ThumbnailPath;
        action.AutoIconPath = data.AutoIcon?.IconPath;
        action.AutoIconSourcePath = data.AutoIcon?.SourcePath;
        action.AutoIconSourceLastWriteTimeUtc = data.AutoIcon?.SourceLastWriteTimeUtc;
        action.AutoIconSourceLength = data.AutoIcon?.SourceLength;
    }
}
