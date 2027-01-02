// 역할: System.Drawing 없이 앱 리소스 아이콘을 WPF 이미지와 Win32 트레이 HICON 핸들로 제공합니다.
using System.Collections;
using System.IO;
using System.Resources;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeckDeckDeck.App.Native;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class AppIconProvider
{
    private const string IconResourceName = "assets/brand/deckduck/app-icon.ico";
    private const string IconResourceUri =
        "pack://application:,,,/DeckDeckDeck.App;component/assets/brand/deckduck/app-icon.ico";
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const uint IconVersion = 0x00030000;
    private const int IdiApplication = 32512;

    private readonly object _syncRoot = new();
    private byte[]? _iconBytes;
    private ImageSource? _windowIcon;

    public ImageSource? GetWindowIcon()
    {
        lock (_syncRoot)
        {
            if (_windowIcon is not null)
            {
                return _windowIcon;
            }

            var iconBytes = GetIconBytesLocked();
            if (iconBytes is null)
            {
                return null;
            }

            try
            {
                using var stream = new MemoryStream(iconBytes);
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                var frame = decoder.Frames
                    .OrderByDescending(item => item.PixelWidth)
                    .ThenByDescending(item => item.PixelHeight)
                    .FirstOrDefault();
                frame?.Freeze();
                _windowIcon = frame;
                return _windowIcon;
            }
            catch
            {
                return null;
            }
        }
    }

    public IntPtr CreateTrayIconHandle(out bool ownsHandle)
    {
        ownsHandle = false;
        byte[]? iconBytes;
        lock (_syncRoot)
        {
            iconBytes = GetIconBytesLocked();
        }

        if (iconBytes is { Length: > 6 })
        {
            try
            {
                var cx = Math.Max(16, User32.GetSystemMetrics(SmCxSmIcon));
                var cy = Math.Max(16, User32.GetSystemMetrics(SmCySmIcon));
                var handle = CreateBestIconHandleFromIco(iconBytes, cx, cy);
                if (handle != IntPtr.Zero)
                {
                    ownsHandle = true;
                    return handle;
                }
            }
            catch
            {
                // 기본 시스템 아이콘으로 폴백한다.
            }
        }

        return User32.LoadIcon(IntPtr.Zero, new IntPtr(IdiApplication));
    }

    private static IntPtr CreateBestIconHandleFromIco(byte[] icoBytes, int desiredWidth, int desiredHeight)
    {
        var count = BitConverter.ToUInt16(icoBytes, 4);
        if (count == 0 || icoBytes.Length < 6 + (count * 16))
        {
            return IntPtr.Zero;
        }

        var bestIndex = -1;
        var bestScore = int.MaxValue;
        for (var i = 0; i < count; i++)
        {
            var entryOffset = 6 + (i * 16);
            var width = icoBytes[entryOffset] == 0 ? 256 : icoBytes[entryOffset];
            var height = icoBytes[entryOffset + 1] == 0 ? 256 : icoBytes[entryOffset + 1];
            var score = Math.Abs(width - desiredWidth) + Math.Abs(height - desiredHeight);
            if (score < bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        if (bestIndex < 0)
        {
            return IntPtr.Zero;
        }

        var selectedOffset = 6 + (bestIndex * 16);
        var bytesInRes = BitConverter.ToUInt32(icoBytes, selectedOffset + 8);
        var imageOffset = BitConverter.ToUInt32(icoBytes, selectedOffset + 12);
        if (imageOffset + bytesInRes > icoBytes.Length)
        {
            return IntPtr.Zero;
        }

        var iconData = new byte[bytesInRes];
        Buffer.BlockCopy(icoBytes, (int)imageOffset, iconData, 0, (int)bytesInRes);
        return User32.CreateIconFromResourceEx(
            iconData,
            bytesInRes,
            fIcon: true,
            IconVersion,
            desiredWidth,
            desiredHeight,
            flags: 0);
    }

    private byte[]? GetIconBytesLocked()
    {
        if (_iconBytes is not null)
        {
            return _iconBytes;
        }

        _iconBytes = LoadIconBytesFromAssemblyResource()
            ?? LoadIconBytesFromApplicationResource();
        return _iconBytes;
    }

    private static byte[]? LoadIconBytesFromAssemblyResource()
    {
        try
        {
            var assembly = typeof(AppIconProvider).Assembly;
            var resourceName = $"{assembly.GetName().Name}.g.resources";
            using var resourceStream = assembly.GetManifestResourceStream(resourceName);
            if (resourceStream is null)
            {
                return null;
            }

            using var reader = new ResourceReader(resourceStream);
            foreach (DictionaryEntry entry in reader)
            {
                if (entry.Key is not string key
                    || !string.Equals(key, IconResourceName, StringComparison.OrdinalIgnoreCase)
                    || entry.Value is not Stream iconStream)
                {
                    continue;
                }

                using var buffer = new MemoryStream();
                iconStream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static byte[]? LoadIconBytesFromApplicationResource()
    {
        try
        {
            var resourceInfo = Application.GetResourceStream(new Uri(IconResourceUri, UriKind.Absolute));
            if (resourceInfo is null)
            {
                return null;
            }

            using var stream = resourceInfo.Stream;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
