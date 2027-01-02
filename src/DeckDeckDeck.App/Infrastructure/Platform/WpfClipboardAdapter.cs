// 역할: WinRT Clipboard(Win+V 기록 비오염) 및 WPF 클립보드 비동기 재시도·메모리 스냅샷 복원·임시 이미지 정리를 통해 텍스트·파일·이미지를 안정적으로 처리합니다.
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using DeckDeckDeck.App.UseCases.Ports;
using Windows.ApplicationModel.DataTransfer;
using WpfClipboard = System.Windows.Clipboard;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDataObject = System.Windows.DataObject;
using WpfIDataObject = System.Windows.IDataObject;
using WpfTextDataFormat = System.Windows.TextDataFormat;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class WpfClipboardAdapter : IClipboardAdapter, IClipboardImageReader
{
    private const int ClipboardCantOpenHResult = unchecked((int)0x800401D0);
    private const int MaxRetryCount = 5;
    private const int RetryDelayMs = 15;
    private const string TempImageFilePrefix = "deckdeckdeck-clip-";
    private static readonly TimeSpan StaleTempFileMaxAge = TimeSpan.FromHours(24);
    private static int _staleCleanupExecuted;

    private static readonly string[] SnapshotFormats =
    [
        WpfDataFormats.UnicodeText,
        WpfDataFormats.Text,
        WpfDataFormats.Html,
        WpfDataFormats.Rtf,
        WpfDataFormats.FileDrop,
        WpfDataFormats.Bitmap
    ];

    public WpfIDataObject? GetDataObject() => ExecuteWithRetry(CaptureDataObjectSnapshot);

    public Task<WpfIDataObject?> GetDataObjectAsync(CancellationToken cancellationToken = default) =>
        ExecuteWithRetryAsync(CaptureDataObjectSnapshot, cancellationToken);

    public void SetText(string text) => ExecuteWithRetry(() => SetTextCore(text));

    public Task SetTextAsync(string text, CancellationToken cancellationToken = default) =>
        ExecuteWithRetryAsync(() => SetTextCore(text), cancellationToken);

    public void SetDataObject(WpfIDataObject dataObject) =>
        ExecuteWithRetry(() => SetDataObjectCore(dataObject));

    public Task SetDataObjectAsync(WpfIDataObject dataObject, CancellationToken cancellationToken = default) =>
        ExecuteWithRetryAsync(() => SetDataObjectCore(dataObject), cancellationToken);

    public void SetFileDropList(string filePath) =>
        ExecuteWithRetry(() => SetFileDropListCore(filePath));

    public Task SetFileDropListAsync(string filePath, CancellationToken cancellationToken = default) =>
        ExecuteWithRetryAsync(() => SetFileDropListCore(filePath), cancellationToken);

    public string? TryReadImageToTempFile()
    {
        return ExecuteWithRetry(() =>
        {
            if (WpfClipboard.ContainsImage())
            {
                var image = WpfClipboard.GetImage();
                if (image is not null)
                {
                    return SaveBitmapSourceToTempPng(image);
                }
            }

            if (WpfClipboard.ContainsFileDropList())
            {
                var files = WpfClipboard.GetFileDropList();
                if (files.Count == 1 && !string.IsNullOrWhiteSpace(files[0]) && File.Exists(files[0]))
                {
                    return TryDecodeImageFileToTempPng(files[0]!);
                }
            }

            return null;
        });
    }

    private static WpfIDataObject? CaptureDataObjectSnapshot()
    {
        var raw = WpfClipboard.GetDataObject();
        if (raw is null)
        {
            return null;
        }

        // 라이브 OLE 프록시 대신 표준 포맷을 메모리 스냅샷으로 복사해 덮어쓰기 후 지연 렌더링 무효화를 방지한다.
        var snapshot = new WpfDataObject();
        var copiedAny = false;
        foreach (var format in SnapshotFormats)
        {
            try
            {
                if (!raw.GetDataPresent(format, autoConvert: false))
                {
                    continue;
                }

                var data = raw.GetData(format, autoConvert: false);
                if (data is not null)
                {
                    snapshot.SetData(format, data, autoConvert: false);
                    copiedAny = true;
                }
            }
            catch
            {
                // 일부 특수 포맷 읽기 실패는 무시하고 나머지 포맷을 보존한다.
            }
        }

        return copiedAny ? snapshot : raw;
    }

    private static bool SetTextCore(string text)
    {
        if (TrySetTextWithoutHistory(text))
        {
            return true;
        }

        WpfClipboard.SetText(text, WpfTextDataFormat.UnicodeText);
        return true;
    }

    private static bool SetDataObjectCore(WpfIDataObject dataObject)
    {
        WpfClipboard.SetDataObject(dataObject, copy: true);
        return true;
    }

    private static bool SetFileDropListCore(string filePath)
    {
        WpfClipboard.SetDataObject(CreateFileDropDataObject(filePath), copy: true);
        return true;
    }

    private static string SaveBitmapSourceToTempPng(BitmapSource source)
    {
        var tempDir = GetManagedClipboardTempDirectory();
        Directory.CreateDirectory(tempDir);
        TryCleanupStaleTempFilesOnce(tempDir);

        var tempPath = Path.Combine(tempDir, $"{TempImageFilePrefix}{Guid.NewGuid():N}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(tempPath);
        encoder.Save(stream);
        return tempPath;
    }

    private static string GetManagedClipboardTempDirectory() =>
        Path.Combine(Path.GetTempPath(), "DeckDeckDeck", "clipboard");

    private static void TryCleanupStaleTempFilesOnce(string managedTempDir)
    {
        if (Interlocked.Exchange(ref _staleCleanupExecuted, 1) != 0)
        {
            return;
        }

        var utcNow = DateTime.UtcNow;
        var rootTemp = Path.GetTempPath();
        _ = Task.Run(() =>
        {
            CleanupStaleTempFiles(managedTempDir, StaleTempFileMaxAge, utcNow);
            CleanupStaleTempFiles(rootTemp, StaleTempFileMaxAge, utcNow);
        });
    }

    internal static void CleanupStaleTempFiles(string directory, TimeSpan maxAge, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(directory, $"{TempImageFilePrefix}*.png"))
            {
                try
                {
                    var lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
                    if (utcNow - lastWriteUtc >= maxAge)
                    {
                        File.Delete(filePath);
                    }
                }
                catch
                {
                    // 사용 중이거나 삭제할 수 없는 임시 파일은 무시한다.
                }
            }
        }
        catch
        {
            // 임시 디렉터리 열거 실패는 클립보드 기능에 영향을 주지 않는다.
        }
    }

    private static string? TryDecodeImageFileToTempPng(string filePath)
    {
        try
        {
            using var input = File.OpenRead(filePath);
            var decoder = BitmapDecoder.Create(
                input,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            return decoder.Frames.Count > 0
                ? SaveBitmapSourceToTempPng(decoder.Frames[0])
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal static WpfDataObject CreateFileDropDataObject(string filePath)
    {
        var files = new StringCollection { filePath };
        var dataObject = new WpfDataObject();
        dataObject.SetFileDropList(files);
        dataObject.SetData("Preferred DropEffect", new MemoryStream([5, 0, 0, 0]));
        return dataObject;
    }

    private static bool TrySetTextWithoutHistory(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            var options = new ClipboardContentOptions
            {
                IsAllowedInHistory = false,
                IsRoamable = false
            };

            return Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(package, options);
        }
        catch
        {
            return false;
        }
    }

    private static T ExecuteWithRetry<T>(Func<T> operation)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return operation();
            }
            catch (COMException ex) when (ex.HResult == ClipboardCantOpenHResult && attempt < MaxRetryCount)
            {
                Thread.Sleep(RetryDelayMs);
            }
        }
    }

    private static async Task<T> ExecuteWithRetryAsync<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current?.Dispatcher;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // 비-UI(MTA) 스레드에서 복원이 실행돼도 STA ThreadStateException이 나지 않도록 Dispatcher로 마샬링한다.
                if (dispatcher is not null && !dispatcher.CheckAccess())
                {
                    return await dispatcher.InvokeAsync(operation, System.Windows.Threading.DispatcherPriority.Normal, cancellationToken);
                }

                return operation();
            }
            catch (COMException ex) when (ex.HResult == ClipboardCantOpenHResult && attempt < MaxRetryCount)
            {
                await Task.Delay(RetryDelayMs, cancellationToken);
            }
        }
    }
}
