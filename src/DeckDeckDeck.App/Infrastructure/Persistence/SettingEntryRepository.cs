// 역할: 프로그램의 개별 설정 키와 값을 순수 SQLite 명령으로 데이터베이스에 저장하고 조회합니다.
using DeckDeckDeck.App.Data;

namespace DeckDeckDeck.App.Infrastructure.Persistence;

internal sealed class SettingEntryRepository
{
    private readonly AppDbContextFactory _dbContextFactory;

    public SettingEntryRepository(AppDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyDictionary<string, string> LoadAll()
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Key\", \"Value\" FROM \"Settings\";";

        using var reader = command.ExecuteReader();
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            results[reader.GetString(0)] = reader.GetString(1);
        }

        return results;
    }

    public string? TryGetValue(string key)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Value\" FROM \"Settings\" WHERE \"Key\" = @key LIMIT 1;";
        SqliteValueCodec.AddParam(command, "@key", key);
        return command.ExecuteScalar() as string;
    }

    public void EnsureDefaults(IEnumerable<KeyValuePair<string, string>> defaults)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO \"Settings\" (\"Key\", \"Value\") VALUES (@key, @value);";
        var keyParam = command.Parameters.Add("@key", Microsoft.Data.Sqlite.SqliteType.Text);
        var valueParam = command.Parameters.Add("@value", Microsoft.Data.Sqlite.SqliteType.Text);

        foreach (var setting in defaults)
        {
            keyParam.Value = setting.Key;
            valueParam.Value = setting.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void Upsert(string key, string value)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO "Settings" ("Key", "Value") VALUES (@key, @value)
            ON CONFLICT("Key") DO UPDATE SET "Value" = excluded."Value";
            """;
        SqliteValueCodec.AddParam(command, "@key", key);
        SqliteValueCodec.AddParam(command, "@value", value);
        command.ExecuteNonQuery();
    }

    public void UpsertMany(IEnumerable<KeyValuePair<string, string>> values)
    {
        using var connection = _dbContextFactory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO "Settings" ("Key", "Value") VALUES (@key, @value)
            ON CONFLICT("Key") DO UPDATE SET "Value" = excluded."Value";
            """;
        var keyParam = command.Parameters.Add("@key", Microsoft.Data.Sqlite.SqliteType.Text);
        var valueParam = command.Parameters.Add("@value", Microsoft.Data.Sqlite.SqliteType.Text);

        foreach (var value in values)
        {
            keyParam.Value = value.Key;
            valueParam.Value = value.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}
