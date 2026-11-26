// 역할: 프로그램 실행 중 발생하는 오류(스택트레이스 포함) 및 상태 정보를 동시성 안전·용량 제한 로테이션 로그 파일로 기록합니다.
using System.IO;
using System.Text;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Storage;

public sealed class FileLogger : IAppLogger
{
    private const long MaxLogFileBytes = 5 * 1024 * 1024;
    private static readonly object WriteLock = new();
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly AppStoragePaths _fileStorageService;

    public FileLogger(AppStoragePaths fileStorageService)
    {
        _fileStorageService = fileStorageService;
    }

    public void Log(string message, Exception? exception = null)
    {
        try
        {
            var entry = exception is null
                ? $"{DateTimeOffset.Now:u} {message}{Environment.NewLine}"
                : $"{DateTimeOffset.Now:u} {message} {exception}{Environment.NewLine}";

            lock (WriteLock)
            {
                Directory.CreateDirectory(_fileStorageService.LogsPath);
                var logPath = Path.Combine(_fileStorageService.LogsPath, "app.log");
                RotateIfOversized(logPath);

                using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, Utf8NoBom);
                writer.Write(entry);
            }
        }
        catch
        {
            // Logging must never interrupt the launcher flow.
        }
    }

    private static void RotateIfOversized(string logPath)
    {
        if (!File.Exists(logPath))
        {
            return;
        }

        var info = new FileInfo(logPath);
        if (info.Length < MaxLogFileBytes)
        {
            return;
        }

        var archivePath = logPath + ".1";
        File.Move(logPath, archivePath, overwrite: true);
    }
}
