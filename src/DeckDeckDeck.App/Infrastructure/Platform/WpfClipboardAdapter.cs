// 역할: WinRT Clipboard(Win+V 기록 비오염) 및 WPF 클립보드 재시도·메모리 스냅샷 복원과 이미지 읽기를 통해 텍스트·파일·이미지를 안정적으로 처리합니다.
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

    private static readonly string[] SnapshotFormats =
    [
        WpfDataFormats.UnicodeText,
        WpfDataFormats.Text,
        WpfDataFormats.Html,
        WpfDataFormats.Rtf,
        WpfDataFormats.FileDrop,
        WpfDataFormats.Bitmap
    ];

    public WpfIDataObject? GetDataObject()
    {
        return ExecuteWithRetry(() =>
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
        });
    }

    public void SetText(string text)
    {
        ExecuteWithRetry(() =>
        {
            if (TrySetTextWithoutHistory(text))
            {
                return true;
            }

            WpfClipboard.SetText(text, WpfTextDataFormat.UnicodeText);
            return true;
        });
    }

    public void SetDataObject(WpfIDataObject dataObject)
    {
        ExecuteWithRetry(() =>
        {
            WpfClipboard.SetDataObject(dataObject, copy: true);
            return true;
        });
    }

    public void SetFileDropList(string filePath)
    {
        ExecuteWithRetry(() =>
        {
            WpfClipboard.SetDataObject(CreateFileDropDataObject(filePath), copy: true);
            return true;
        });
    }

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

    private static string SaveBitmapSourceToTempPng(BitmapSource source)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"deckdeckdeck-clip-{Guid.NewGuid():N}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(tempPath);
        encoder.Save(stream);
        return tempPath;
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
}
