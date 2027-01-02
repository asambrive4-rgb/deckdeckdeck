// 역할: 순수 Microsoft.Data.Sqlite 기반으로 SQLite WAL·동시성 PRAGMA, 단일 연결 스키마 초기화 및 값 변환 헬퍼를 제공합니다.
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DeckDeckDeck.App.Data;

public sealed class AppDbContextFactory
{
    private const int CurrentSchemaVersion = 1;
    private const string PerConnectionPragmas =
        "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;";

    private readonly string _connectionString;

    static AppDbContextFactory()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public AppDbContextFactory(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
    }

    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        ExecuteNonQuery(connection, PerConnectionPragmas);
        return connection;
    }

    public void EnsureCreated()
    {
        // 단일 연결에서 테이블 생성·WAL 설정·버전 확인·마이그레이션을 모두 처리해 기동 시 중복 PRAGMA를 제거한다.
        using var connection = OpenConnection();
        EnsureBaseTables(connection);

        if (GetSchemaVersion(connection) >= CurrentSchemaVersion)
        {
            return;
        }

        ExecuteNonQuery(connection, "PRAGMA journal_mode = WAL;");
        EnsureSnippetColumns(connection);
        EnsureHotkeyActionsTable(connection);
        SetSchemaVersion(connection, CurrentSchemaVersion);
    }

    private static int GetSchemaVersion(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            var result = command.ExecuteScalar();
            return result is null ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static void SetSchemaVersion(SqliteConnection connection, int version)
    {
        ExecuteNonQuery(connection, $"PRAGMA user_version = {version};");
    }

    private static void EnsureBaseTables(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS "Categories" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Categories" PRIMARY KEY,
                "SlotKey" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Description" TEXT NULL,
                "ImagePath" TEXT NULL,
                "ThumbnailPath" TEXT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Categories_SlotKey"
                ON "Categories" ("SlotKey");

            CREATE TABLE IF NOT EXISTS "Snippets" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Snippets" PRIMARY KEY,
                "CategoryId" TEXT NOT NULL,
                "ParentSnippetId" TEXT NULL,
                "SlotKey" TEXT NOT NULL,
                "Title" TEXT NOT NULL,
                "Content" TEXT NOT NULL,
                "ActionType" TEXT NOT NULL DEFAULT 'PasteText',
                "PasteShortcutMode" TEXT NOT NULL DEFAULT 'CtrlV',
                "LaunchPath" TEXT NULL,
                "FileActionMode" TEXT NOT NULL DEFAULT 'Launch',
                "LaunchUrl" TEXT NULL,
                "MediaProvider" TEXT NULL,
                "MediaCommand" TEXT NULL,
                "TerminalCommand" TEXT NULL,
                "TerminalShell" TEXT NULL,
                "RunAsAdministrator" INTEGER NOT NULL DEFAULT 1,
                "OpenTerminalWindow" INTEGER NOT NULL DEFAULT 0,
                "TerminalWorkingDirectory" TEXT NULL,
                "AdbDeviceIp" TEXT NULL,
                "RemoteInstallProjectPath" TEXT NULL,
                "RemoteInstallModule" TEXT NULL,
                "RemoteInstallDeviceKind" TEXT NULL,
                "RemoteInstallTargetDevice" TEXT NULL,
                "RemoteInstallLaunchAfterInstall" INTEGER NOT NULL DEFAULT 1,
                "RemoteInstallPromptProject" INTEGER NOT NULL DEFAULT 0,
                "SlotImageMode" TEXT NOT NULL DEFAULT 'Auto',
                "Description" TEXT NULL,
                "ImagePath" TEXT NULL,
                "ThumbnailPath" TEXT NULL,
                "AutoIconPath" TEXT NULL,
                "AutoIconSourcePath" TEXT NULL,
                "AutoIconSourceLastWriteTimeUtc" TEXT NULL,
                "AutoIconSourceLength" INTEGER NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_Snippets_Categories_CategoryId"
                    FOREIGN KEY ("CategoryId") REFERENCES "Categories" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Snippets_Snippets_ParentSnippetId"
                    FOREIGN KEY ("ParentSnippetId") REFERENCES "Snippets" ("Id") ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS "HotkeyActions" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_HotkeyActions" PRIMARY KEY,
                "Title" TEXT NOT NULL,
                "HotkeyVirtualKey" INTEGER NULL,
                "HotkeyModifiers" INTEGER NOT NULL DEFAULT 0,
                "IsEnabled" INTEGER NOT NULL DEFAULT 1,
                "Content" TEXT NOT NULL DEFAULT '',
                "ActionType" TEXT NOT NULL DEFAULT 'PasteText',
                "PasteShortcutMode" TEXT NOT NULL DEFAULT 'CtrlV',
                "LaunchPath" TEXT NULL,
                "FileActionMode" TEXT NOT NULL DEFAULT 'Launch',
                "LaunchUrl" TEXT NULL,
                "MediaProvider" TEXT NULL,
                "MediaCommand" TEXT NULL,
                "TerminalCommand" TEXT NULL,
                "TerminalShell" TEXT NULL,
                "RunAsAdministrator" INTEGER NOT NULL DEFAULT 1,
                "OpenTerminalWindow" INTEGER NOT NULL DEFAULT 0,
                "TerminalWorkingDirectory" TEXT NULL,
                "AdbDeviceIp" TEXT NULL,
                "SlotImageMode" TEXT NOT NULL DEFAULT 'Auto',
                "Description" TEXT NULL,
                "ImagePath" TEXT NULL,
                "ThumbnailPath" TEXT NULL,
                "AutoIconPath" TEXT NULL,
                "AutoIconSourcePath" TEXT NULL,
                "AutoIconSourceLastWriteTimeUtc" TEXT NULL,
                "AutoIconSourceLength" INTEGER NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_HotkeyActions_HotkeyVirtualKey_HotkeyModifiers"
                ON "HotkeyActions" ("HotkeyVirtualKey", "HotkeyModifiers");

            CREATE TABLE IF NOT EXISTS "Settings" (
                "Key" TEXT NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
                "Value" TEXT NOT NULL
            );
            """);
    }

    private static void EnsureSnippetColumns(SqliteConnection connection)
    {
        var existingColumns = GetTableColumns(connection, "Snippets");
        AddColumnIfMissing(connection, existingColumns, "ActionType", "ALTER TABLE Snippets ADD COLUMN ActionType TEXT NOT NULL DEFAULT 'PasteText'");
        AddColumnIfMissing(connection, existingColumns, "PasteShortcutMode", "ALTER TABLE Snippets ADD COLUMN PasteShortcutMode TEXT NOT NULL DEFAULT 'CtrlV'");
        AddColumnIfMissing(connection, existingColumns, "LaunchPath", "ALTER TABLE Snippets ADD COLUMN LaunchPath TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "FileActionMode", "ALTER TABLE Snippets ADD COLUMN FileActionMode TEXT NOT NULL DEFAULT 'Launch'");
        AddColumnIfMissing(connection, existingColumns, "LaunchUrl", "ALTER TABLE Snippets ADD COLUMN LaunchUrl TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "MediaProvider", "ALTER TABLE Snippets ADD COLUMN MediaProvider TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "MediaCommand", "ALTER TABLE Snippets ADD COLUMN MediaCommand TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "TerminalCommand", "ALTER TABLE Snippets ADD COLUMN TerminalCommand TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "TerminalShell", "ALTER TABLE Snippets ADD COLUMN TerminalShell TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "RunAsAdministrator", "ALTER TABLE Snippets ADD COLUMN RunAsAdministrator INTEGER NOT NULL DEFAULT 1");
        AddColumnIfMissing(connection, existingColumns, "OpenTerminalWindow", "ALTER TABLE Snippets ADD COLUMN OpenTerminalWindow INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, existingColumns, "TerminalWorkingDirectory", "ALTER TABLE Snippets ADD COLUMN TerminalWorkingDirectory TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "AdbDeviceIp", "ALTER TABLE Snippets ADD COLUMN AdbDeviceIp TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "RemoteInstallProjectPath", "ALTER TABLE Snippets ADD COLUMN RemoteInstallProjectPath TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "RemoteInstallModule", "ALTER TABLE Snippets ADD COLUMN RemoteInstallModule TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "RemoteInstallDeviceKind", "ALTER TABLE Snippets ADD COLUMN RemoteInstallDeviceKind TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "RemoteInstallTargetDevice", "ALTER TABLE Snippets ADD COLUMN RemoteInstallTargetDevice TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "RemoteInstallLaunchAfterInstall", "ALTER TABLE Snippets ADD COLUMN RemoteInstallLaunchAfterInstall INTEGER NOT NULL DEFAULT 1");
        AddColumnIfMissing(connection, existingColumns, "RemoteInstallPromptProject", "ALTER TABLE Snippets ADD COLUMN RemoteInstallPromptProject INTEGER NOT NULL DEFAULT 0");
        var addedSlotImageMode = AddColumnIfMissing(connection, existingColumns, "SlotImageMode", "ALTER TABLE Snippets ADD COLUMN SlotImageMode TEXT NOT NULL DEFAULT 'Auto'");
        AddColumnIfMissing(connection, existingColumns, "AutoIconPath", "ALTER TABLE Snippets ADD COLUMN AutoIconPath TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "AutoIconSourcePath", "ALTER TABLE Snippets ADD COLUMN AutoIconSourcePath TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "AutoIconSourceLastWriteTimeUtc", "ALTER TABLE Snippets ADD COLUMN AutoIconSourceLastWriteTimeUtc TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "AutoIconSourceLength", "ALTER TABLE Snippets ADD COLUMN AutoIconSourceLength INTEGER NULL");
        AddColumnIfMissing(connection, existingColumns, "ParentSnippetId", "ALTER TABLE Snippets ADD COLUMN ParentSnippetId TEXT NULL REFERENCES Snippets(Id) ON DELETE CASCADE");

        if (addedSlotImageMode)
        {
            ExecuteNonQuery(
                connection,
                "UPDATE Snippets SET SlotImageMode = 'Custom' WHERE ImagePath IS NOT NULL AND TRIM(ImagePath) <> '';");
        }

        EnsureSnippetHierarchyIndexes(connection);
    }

    private static void EnsureSnippetHierarchyIndexes(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            DROP INDEX IF EXISTS "IX_Snippets_CategoryId_SlotKey";
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Snippets_CategoryId_SlotKey_Root"
            ON "Snippets" ("CategoryId", "SlotKey")
            WHERE "ParentSnippetId" IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Snippets_ParentSnippetId_SlotKey"
            ON "Snippets" ("ParentSnippetId", "SlotKey")
            WHERE "ParentSnippetId" IS NOT NULL;
            """);
    }

    private static void EnsureHotkeyActionsTable(SqliteConnection connection)
    {
        var existingColumns = GetTableColumns(connection, "HotkeyActions");
        AddColumnIfMissing(connection, existingColumns, "FileActionMode", "ALTER TABLE HotkeyActions ADD COLUMN FileActionMode TEXT NOT NULL DEFAULT 'Launch'");
        AddColumnIfMissing(connection, existingColumns, "OpenTerminalWindow", "ALTER TABLE HotkeyActions ADD COLUMN OpenTerminalWindow INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, existingColumns, "TerminalWorkingDirectory", "ALTER TABLE HotkeyActions ADD COLUMN TerminalWorkingDirectory TEXT NULL");
        AddColumnIfMissing(connection, existingColumns, "AdbDeviceIp", "ALTER TABLE HotkeyActions ADD COLUMN AdbDeviceIp TEXT NULL");
        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS IX_HotkeyActions_HotkeyVirtualKey_HotkeyModifiers
            ON HotkeyActions (HotkeyVirtualKey, HotkeyModifiers);
            """);
    }

    private static HashSet<string> GetTableColumns(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{tableName}\")";

        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static bool AddColumnIfMissing(
        SqliteConnection connection,
        HashSet<string> existingColumns,
        string columnName,
        string alterSql)
    {
        if (existingColumns.Contains(columnName))
        {
            return false;
        }

        ExecuteNonQuery(connection, alterSql);
        existingColumns.Add(columnName);
        return true;
    }

    internal static void ExecuteNonQuery(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

internal static class SqliteValueCodec
{
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss.FFFFFFF";

    public static string FormatGuid(Guid value) => value.ToString("D");

    public static Guid ParseGuid(string value) => Guid.Parse(value);

    public static Guid? ParseNullableGuid(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Guid.Parse(reader.GetString(ordinal));

    public static string FormatDateTime(DateTime value) =>
        value.ToString(DateTimeFormat, CultureInfo.InvariantCulture);

    public static DateTime ParseDateTime(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static DateTime? ParseNullableDateTime(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ParseDateTime(reader.GetString(ordinal));

    public static string? ReadNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static int? ReadNullableInt32(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    public static long? ReadNullableInt64(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public static T ParseEnum<T>(string value) where T : struct, Enum =>
        Enum.Parse<T>(value, ignoreCase: true);

    public static T? ParseNullableEnum<T>(SqliteDataReader reader, int ordinal) where T : struct, Enum =>
        reader.IsDBNull(ordinal) ? null : Enum.Parse<T>(reader.GetString(ordinal), ignoreCase: true);

    public static void AddParam(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
