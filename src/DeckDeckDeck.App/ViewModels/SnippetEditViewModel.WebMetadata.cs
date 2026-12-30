// 역할: 스니펫 편집 화면의 웹 주소(URL) 정규화 및 웹페이지 메타데이터(제목·설명·아이콘) 자동·수동 불러오기를 담당하는 부분 클래스입니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;

namespace DeckDeckDeck.App.ViewModels;

public sealed partial class SnippetEditViewModel
{
    private void ApplyNormalizedLaunchUrl(string? normalizedLaunchUrl)
    {
        if (!string.IsNullOrWhiteSpace(normalizedLaunchUrl))
        {
            _lastFetchedWebUrl = normalizedLaunchUrl;
        }

        var previousLaunchUrl = LaunchUrl;
        _draft.ApplyNormalizedLaunchUrl(normalizedLaunchUrl);
        if (previousLaunchUrl != LaunchUrl)
        {
            OnPropertyChanged(nameof(LaunchUrl));
        }
    }

    private void ScheduleAutoFetchWebMetadata(string rawUrl)
    {
        if (_webPageMetadataGateway is null || ActionType != SnippetActionType.LaunchUrl)
        {
            return;
        }

        if (!UrlRules.TryNormalize(rawUrl, out var normalizedUrl)
            || !Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri)
            || !WebPageMetadataRules.IsPublicWebUri(uri))
        {
            CancelWebMetadataFetch();
            return;
        }

        if (HasImage && !_hasAutoFetchedWebImage)
        {
            return;
        }

        if (string.Equals(normalizedUrl, _lastFetchedWebUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = DebounceAndFetchWebMetadataAsync(normalizedUrl);
    }

    private async Task DebounceAndFetchWebMetadataAsync(string normalizedUrl)
    {
        var cts = ResetWebMetadataCts();
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(650), cts.Token);
            if (cts.IsCancellationRequested || ActionType != SnippetActionType.LaunchUrl)
            {
                return;
            }

            await FetchWebPageMetadataCoreAsync(normalizedUrl, isManual: false, cts);
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task FetchWebPageMetadataAsync(bool isManual = true)
    {
        if (_webPageMetadataGateway is null)
        {
            WebMetadataStatusMessage = "웹페이지 정보 가져오기가 준비되지 않았습니다.";
            return;
        }

        if (!UrlRules.TryNormalize(LaunchUrl, out var normalizedUrl))
        {
            if (isManual)
            {
                WebMetadataStatusMessage = SnippetRules.LaunchUrlRequiredMessage;
            }

            return;
        }

        var cts = ResetWebMetadataCts();
        try
        {
            await FetchWebPageMetadataCoreAsync(normalizedUrl, isManual, cts);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FetchWebPageMetadataCoreAsync(
        string normalizedUrl,
        bool isManual,
        CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;
        IsFetchingWebMetadata = true;
        WebMetadataStatusMessage = "프로필 사진과 이름을 가져오는 중...";

        string? tempImagePath = null;
        try
        {
            var result = await _webPageMetadataGateway!.FetchAsync(normalizedUrl, cancellationToken);
            if (cancellationToken.IsCancellationRequested || ActionType != SnippetActionType.LaunchUrl)
            {
                TryDeleteTempFile(result.TempImagePath);
                return;
            }

            tempImagePath = result.TempImagePath;
            _lastFetchedWebUrl = normalizedUrl;

            if (!string.IsNullOrWhiteSpace(result.Title) && CanApplyAutoTitle())
            {
                ApplyAutoTitle(result.Title);
            }

            if (!string.IsNullOrWhiteSpace(tempImagePath)
                && _draft.CanStoreImages
                && (isManual || !HasImage || _hasAutoFetchedWebImage))
            {
                ReplaceImageFromPath(tempImagePath, isAutoFetched: true);
            }

            WebMetadataStatusMessage = result.Message ?? string.Empty;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _loggingService?.Log("Web metadata fetch failed in editor.", ex);
            WebMetadataStatusMessage = "웹페이지 정보를 가져오지 못했습니다.";
        }
        finally
        {
            TryDeleteTempFile(tempImagePath);
            if (ReferenceEquals(Volatile.Read(ref _webMetadataCts), cts))
            {
                IsFetchingWebMetadata = false;
            }
        }
    }

    private CancellationTokenSource ResetWebMetadataCts()
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _webMetadataCts, next);
        previous?.Cancel();
        previous?.Dispose();
        return next;
    }

    private void CancelWebMetadataFetch()
    {
        var previous = Interlocked.Exchange(ref _webMetadataCts, null);
        previous?.Cancel();
        previous?.Dispose();
        IsFetchingWebMetadata = false;
    }
}
