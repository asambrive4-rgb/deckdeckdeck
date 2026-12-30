// 역할: 오류 로그가 지정된 형식과 날짜별 파일에 안전하게 기록되는지 검증하는 단위 테스트 모음입니다.
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.Composition;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using DeckDeckDeck.App.Views;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;
public sealed class FileLoggerTests
{
    [Fact]
    public void FileLoggerWritesAppLog()
    {
        var services = CreateServices();
        var logPath = Path.Combine(services.Storage.LogsPath, "app.log");

        services.FileLogger.Log("Paste failed.");

        Assert.True(File.Exists(logPath));
        Assert.Contains("Paste failed.", File.ReadAllText(logPath));
    }

    [Fact]
    public void FileLoggerAsyncQueueFlushesAllPendingEntriesToDisk()
    {
        var services = CreateServices();
        var asyncLogger = new FileLogger(services.Storage, useAsyncQueueOverride: true);
        var logPath = Path.Combine(services.Storage.LogsPath, "app.log");

        asyncLogger.Log("Async batch line 1");
        asyncLogger.Log("Async batch line 2");
        FileLogger.FlushPending(TimeSpan.FromSeconds(3));

        Assert.True(File.Exists(logPath));
        var content = File.ReadAllText(logPath);
        Assert.Contains("Async batch line 1", content);
        Assert.Contains("Async batch line 2", content);
    }

    [Fact]
    public void WebPageMetadataGatewayCleansUpStaleTempAvatarFilesOnly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ddd-webmeta-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var staleFile = Path.Combine(tempDir, "web-avatar-old.png");
            var freshFile = Path.Combine(tempDir, "web-avatar-new.png");
            var unrelatedFile = Path.Combine(tempDir, "other.png");
            File.WriteAllText(staleFile, "old");
            File.WriteAllText(freshFile, "new");
            File.WriteAllText(unrelatedFile, "keep");

            var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(staleFile, now.AddHours(-25));
            File.SetLastWriteTimeUtc(freshFile, now.AddHours(-1));
            File.SetLastWriteTimeUtc(unrelatedFile, now.AddHours(-48));

            WebPageMetadataGateway.CleanupStaleTempFiles(tempDir, TimeSpan.FromHours(24), now);

            Assert.False(File.Exists(staleFile));
            Assert.True(File.Exists(freshFile));
            Assert.True(File.Exists(unrelatedFile));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
