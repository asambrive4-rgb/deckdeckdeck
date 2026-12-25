// 역할: 윈도우 클립보드에 접근하여 데이터를 읽거나 쓰는 기능을 동기·비동기로 추상화한 인터페이스입니다.
using System.Windows;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public interface IClipboardAdapter : IClipboardTextWriter
{
    IDataObject? GetDataObject();

    void SetDataObject(IDataObject dataObject);

    void SetFileDropList(string filePath);

    Task<IDataObject?> GetDataObjectAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(GetDataObject());

    Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        SetText(text);
        return Task.CompletedTask;
    }

    Task SetDataObjectAsync(IDataObject dataObject, CancellationToken cancellationToken = default)
    {
        SetDataObject(dataObject);
        return Task.CompletedTask;
    }

    Task SetFileDropListAsync(string filePath, CancellationToken cancellationToken = default)
    {
        SetFileDropList(filePath);
        return Task.CompletedTask;
    }
}
