// 역할: 큰 이미지 파일을 슬롯 화면에 맞게 작은 썸네일 크기로 최적화하여 생성합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeckDeckDeck.App.Infrastructure.Storage;

internal sealed class ThumbnailGenerator
{
    private const int ThumbnailMaxPixels = 96;

    public void CreateThumbnail(string sourcePath, string thumbnailPath)
    {
        int originalWidth;
        int originalHeight;
        using (var probeStream = File.OpenRead(sourcePath))
        {
            var decoder = BitmapDecoder.Create(
                probeStream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
            {
                throw new InvalidOperationException("이미지를 불러올 수 없습니다.");
            }

            originalWidth = decoder.Frames[0].PixelWidth;
            originalHeight = decoder.Frames[0].PixelHeight;
        }

        if (originalWidth <= 0 || originalHeight <= 0)
        {
            throw new InvalidOperationException("이미지를 불러올 수 없습니다.");
        }

        // 원본 4K 이미지를 전체 크기로 디코딩(수십 MB)하지 않고 96px 이하로 직접 디코드한다.
        var thumbnail = new BitmapImage();
        thumbnail.BeginInit();
        thumbnail.CacheOption = BitmapCacheOption.OnLoad;
        thumbnail.UriSource = new Uri(sourcePath, UriKind.Absolute);
        if (originalWidth >= originalHeight)
        {
            thumbnail.DecodePixelWidth = Math.Min(originalWidth, ThumbnailMaxPixels);
        }
        else
        {
            thumbnail.DecodePixelHeight = Math.Min(originalHeight, ThumbnailMaxPixels);
        }

        thumbnail.EndInit();
        thumbnail.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(thumbnail));

        using var stream = File.Create(thumbnailPath);
        encoder.Save(stream);
    }
}

