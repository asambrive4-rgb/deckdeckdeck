// 역할: 백업 파일 저장 및 이전 데이터를 임시 보관하고 복원하는 파일 입출력을 처리합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using System.IO;
using Microsoft.Data.Sqlite;

namespace DeckDeckDeck.App.Infrastructure.Storage;

internal sealed class BackupRestoreFileStore
{
    private readonly AppStoragePaths _fileStorageService;
    private readonly FileLogger? _loggingService;

    public BackupRestoreFileStore(
        AppStoragePaths fileStorageService,
        FileLogger? loggingService = null)
    {
        _fileStorageService = fileStorageService;
        _loggingService = loggingService;
    }

    private const string WalSuffix = "-wal";
    private const string ShmSuffix = "-shm";

    public void ReplaceCurrentData(string extractedDirectory, string currentSnapshotDirectory)
    {
        Directory.CreateDirectory(currentSnapshotDirectory);
        // 풀에 열린 연결이 있으면 WAL 체크포인트가 독점 락을 얻지 못하므로 먼저 풀을 비운다.
        SqliteConnection.ClearAllPools();
        TryCheckpointWal(_fileStorageService.DatabasePath);
        SqliteConnection.ClearAllPools();

        try
        {
            MoveCurrentDataToSnapshot(currentSnapshotDirectory);
            RestoreExtractedData(extractedDirectory);
        }
        catch
        {
            TryRestoreCurrentData(currentSnapshotDirectory);
            throw;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private void MoveCurrentDataToSnapshot(string currentSnapshotDirectory)
    {
        MoveDatabaseWithSidecars(
            _fileStorageService.DatabasePath,
            Path.Combine(currentSnapshotDirectory, BackupArchive.DatabaseEntryName));
        MoveDirectoryIfExists(
            _fileStorageService.ImagesPath,
            Path.Combine(currentSnapshotDirectory, BackupArchive.ImagesEntryRoot));
        MoveDirectoryIfExists(
            _fileStorageService.IconCachePath,
            Path.Combine(currentSnapshotDirectory, BackupArchive.IconCacheEntryRoot));
    }

    private void RestoreExtractedData(string extractedDirectory)
    {
        Directory.CreateDirectory(_fileStorageService.AppDataPath);
        // 잔존 WAL/SHM 파일이 복원된 새 DB에 합쳐져 손상되는 것을 방지한다.
        DeleteDatabaseSidecars(_fileStorageService.DatabasePath);
        File.Copy(
            Path.Combine(extractedDirectory, BackupArchive.DatabaseEntryName),
            _fileStorageService.DatabasePath,
            overwrite: false);

        MoveDirectoryIfExists(
            Path.Combine(extractedDirectory, BackupArchive.ImagesEntryRoot),
            _fileStorageService.ImagesPath);
        MoveDirectoryIfExists(
            Path.Combine(extractedDirectory, BackupArchive.IconCacheEntryRoot),
            _fileStorageService.IconCachePath);

        _fileStorageService.EnsureCreated();
    }

    private void TryRestoreCurrentData(string currentSnapshotDirectory)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            DeleteFileIfExists(_fileStorageService.DatabasePath);
            DeleteDatabaseSidecars(_fileStorageService.DatabasePath);
            DeleteDirectoryIfExists(_fileStorageService.ImagesPath);
            DeleteDirectoryIfExists(_fileStorageService.IconCachePath);

            MoveDatabaseWithSidecars(
                Path.Combine(currentSnapshotDirectory, BackupArchive.DatabaseEntryName),
                _fileStorageService.DatabasePath);
            MoveDirectoryIfExists(
                Path.Combine(currentSnapshotDirectory, BackupArchive.ImagesEntryRoot),
                _fileStorageService.ImagesPath);
            MoveDirectoryIfExists(
                Path.Combine(currentSnapshotDirectory, BackupArchive.IconCacheEntryRoot),
                _fileStorageService.IconCachePath);
            _fileStorageService.EnsureCreated();
        }
        catch (Exception ex)
        {
            _loggingService?.Log("Restore rollback failed.", ex);
        }
    }

    private static void TryCheckpointWal(string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            return;
        }

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        catch
        {
            // Best-effort WAL checkpoint before file swap.
        }
    }

    private static void MoveDatabaseWithSidecars(string sourceDatabasePath, string destinationDatabasePath)
    {
        MoveFileIfExists(sourceDatabasePath, destinationDatabasePath);
        MoveFileIfExists(sourceDatabasePath + WalSuffix, destinationDatabasePath + WalSuffix);
        MoveFileIfExists(sourceDatabasePath + ShmSuffix, destinationDatabasePath + ShmSuffix);
    }

    private static void DeleteDatabaseSidecars(string databasePath)
    {
        DeleteFileIfExists(databasePath + WalSuffix);
        DeleteFileIfExists(databasePath + ShmSuffix);
    }

    private static void MoveFileIfExists(string sourcePath, string destinationPath)
    {
        if (!File.Exists(sourcePath))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        File.Move(sourcePath, destinationPath);
    }

    private static void MoveDirectoryIfExists(string sourcePath, string destinationPath)
    {
        if (!Directory.Exists(sourcePath))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        Directory.Move(sourcePath, destinationPath);
    }

    private static void DeleteFileIfExists(string filePath)
    {
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }

    private static void DeleteDirectoryIfExists(string directoryPath)
    {
        if (Directory.Exists(directoryPath))
        {
            Directory.Delete(directoryPath, recursive: true);
        }
    }
}
