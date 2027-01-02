// 역할: 프로그램 업데이트 시 구버전의 파일 저장 경로를 단일 SQLite 연결·트랜잭션으로 최신 상대 경로로 안전하게 이전합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.Data.Sqlite;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

public sealed class StoredPathMigration : IStoredPathMigrationGateway
{
    private readonly AppDbContextFactory _dbContextFactory;
    private readonly AppStoragePaths _fileStorageService;

    public StoredPathMigration(
        AppDbContextFactory dbContextFactory,
        AppStoragePaths fileStorageService)
    {
        _dbContextFactory = dbContextFactory;
        _fileStorageService = fileStorageService;
    }

    public void NormalizeManagedPaths()
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();

        NormalizeTable(connection, transaction, "Categories", hasAutoIcon: false);
        NormalizeTable(connection, transaction, "Snippets", hasAutoIcon: true);
        NormalizeTable(connection, transaction, "HotkeyActions", hasAutoIcon: true);

        transaction.Commit();
    }

    private void NormalizeTable(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        bool hasAutoIcon)
    {
        var updates = new List<(string Id, string? ImagePath, string? ThumbnailPath, string? AutoIconPath)>();

        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = hasAutoIcon
                ? $"SELECT \"Id\", \"ImagePath\", \"ThumbnailPath\", \"AutoIconPath\" FROM \"{tableName}\";"
                : $"SELECT \"Id\", \"ImagePath\", \"ThumbnailPath\" FROM \"{tableName}\";";

            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var imagePath = SqliteValueCodec.ReadNullableString(reader, 1);
                var thumbnailPath = SqliteValueCodec.ReadNullableString(reader, 2);
                var autoIconPath = hasAutoIcon ? SqliteValueCodec.ReadNullableString(reader, 3) : null;

                var changed = TryNormalize(ref imagePath);
                changed |= TryNormalize(ref thumbnailPath);
                if (hasAutoIcon)
                {
                    changed |= TryNormalize(ref autoIconPath);
                }

                if (changed)
                {
                    updates.Add((id, imagePath, thumbnailPath, autoIconPath));
                }
            }
        }

        if (updates.Count == 0)
        {
            return;
        }

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = hasAutoIcon
            ? $"UPDATE \"{tableName}\" SET \"ImagePath\" = @imagePath, \"ThumbnailPath\" = @thumbnailPath, \"AutoIconPath\" = @autoIconPath WHERE \"Id\" = @id;"
            : $"UPDATE \"{tableName}\" SET \"ImagePath\" = @imagePath, \"ThumbnailPath\" = @thumbnailPath WHERE \"Id\" = @id;";

        var idParam = update.Parameters.Add("@id", SqliteType.Text);
        var imageParam = update.Parameters.Add("@imagePath", SqliteType.Text);
        var thumbParam = update.Parameters.Add("@thumbnailPath", SqliteType.Text);
        var autoIconParam = hasAutoIcon ? update.Parameters.Add("@autoIconPath", SqliteType.Text) : null;

        foreach (var item in updates)
        {
            idParam.Value = item.Id;
            imageParam.Value = (object?)item.ImagePath ?? DBNull.Value;
            thumbParam.Value = (object?)item.ThumbnailPath ?? DBNull.Value;
            if (autoIconParam is not null)
            {
                autoIconParam.Value = (object?)item.AutoIconPath ?? DBNull.Value;
            }

            update.ExecuteNonQuery();
        }
    }

    private bool TryNormalize(ref string? currentValue)
    {
        if (!_fileStorageService.TryGetManagedRelativePath(currentValue, out var relativePath)
            || string.Equals(currentValue, relativePath, StringComparison.Ordinal))
        {
            return false;
        }

        currentValue = relativePath;
        return true;
    }
}
