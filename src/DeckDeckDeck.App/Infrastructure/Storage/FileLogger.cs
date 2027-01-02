// 역할: 프로그램 실행 중 발생하는 오류(스택트레이스 포함) 및 상태 정보를 비동기 배치 큐와 용량 제한 로테이션을 통해 UI 지연 없이 기록합니다.
using System.IO;
using System.Text;
using System.Threading.Channels;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Storage;

public sealed class FileLogger : IAppLogger
{
    private const long MaxLogFileBytes = 5 * 1024 * 1024;
    private static readonly object WriteLock = new();
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Channel<LogEntryItem> LogChannel = Channel.CreateBounded<LogEntryItem>(
        new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        },
        static _ =>
        {
            // DropOldest로 항목이 폐기될 때 _pendingCount를 함께 감소시켜 종료 시 2초 스핀 대기를 막는다.
            Interlocked.Decrement(ref _pendingCount);
        });

    private static int _asyncBackgroundQueueEnabled;
    private static int _workerStarted;
    private static int _pendingCount;

    private readonly AppStoragePaths _fileStorageService;
    private readonly bool? _useAsyncQueueOverride;

    public FileLogger(AppStoragePaths fileStorageService)
        : this(fileStorageService, useAsyncQueueOverride: null)
    {
    }

    internal FileLogger(AppStoragePaths fileStorageService, bool? useAsyncQueueOverride)
    {
        _fileStorageService = fileStorageService;
        _useAsyncQueueOverride = useAsyncQueueOverride;
    }

    public static void EnableAsyncBackgroundQueue()
    {
        Volatile.Write(ref _asyncBackgroundQueueEnabled, 1);
        EnsureBackgroundWorkerStarted();
    }

    public static void FlushPending(TimeSpan timeout)
    {
        if (Volatile.Read(ref _workerStarted) == 0)
        {
            return;
        }

        var deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        while (Volatile.Read(ref _pendingCount) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
        }
    }

    public void Log(string message, Exception? exception = null)
    {
        try
        {
            var entry = exception is null
                ? $"{DateTimeOffset.Now:u} {message}{Environment.NewLine}"
                : $"{DateTimeOffset.Now:u} {message} {exception}{Environment.NewLine}";

            var useAsync = _useAsyncQueueOverride ?? (Volatile.Read(ref _asyncBackgroundQueueEnabled) != 0);
            if (useAsync)
            {
                EnsureBackgroundWorkerStarted();
                Interlocked.Increment(ref _pendingCount);
                if (!LogChannel.Writer.TryWrite(new LogEntryItem(_fileStorageService.LogsPath, entry)))
                {
                    Interlocked.Decrement(ref _pendingCount);
                    WriteEntriesBatch(_fileStorageService.LogsPath, [entry]);
                }

                return;
            }

            WriteEntriesBatch(_fileStorageService.LogsPath, [entry]);
        }
        catch
        {
            // Logging must never interrupt the launcher flow.
        }
    }

    private static void EnsureBackgroundWorkerStarted()
    {
        if (Interlocked.CompareExchange(ref _workerStarted, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(ProcessLogQueueAsync);
    }

    private static async Task ProcessLogQueueAsync()
    {
        var batchByDirectory = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        while (await LogChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batchByDirectory.Clear();
            var drainedCount = 0;

            while (LogChannel.Reader.TryRead(out var item))
            {
                drainedCount++;
                if (!batchByDirectory.TryGetValue(item.LogsPath, out var entries))
                {
                    entries = [];
                    batchByDirectory[item.LogsPath] = entries;
                }

                entries.Add(item.Entry);
                if (drainedCount >= 128)
                {
                    break;
                }
            }

            foreach (var (logsPath, entries) in batchByDirectory)
            {
                try
                {
                    WriteEntriesBatch(logsPath, entries);
                }
                catch
                {
                    // Logging must never crash the background consumer.
                }
            }

            if (drainedCount > 0)
            {
                Interlocked.Add(ref _pendingCount, -drainedCount);
            }
        }
    }

    private static void WriteEntriesBatch(string logsPath, IReadOnlyList<string> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        lock (WriteLock)
        {
            Directory.CreateDirectory(logsPath);
            var logPath = Path.Combine(logsPath, "app.log");
            RotateIfOversized(logPath);

            using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, Utf8NoBom);
            foreach (var entry in entries)
            {
                writer.Write(entry);
            }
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

    private readonly record struct LogEntryItem(string LogsPath, string Entry);
}
