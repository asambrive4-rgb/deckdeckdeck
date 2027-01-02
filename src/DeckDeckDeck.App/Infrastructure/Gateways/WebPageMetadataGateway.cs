// 역할: 웹페이지 URL에서 제목과 크리에이터 프로필 사진 또는 사이트 파비콘을 내려받아 임시 PNG 파일로 저장합니다.
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Media.Imaging;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class WebPageMetadataGateway : IWebPageMetadataGateway
{
    private const int MaxHtmlBytes = 512 * 1024;
    private const int MaxImageBytes = 5 * 1024 * 1024;
    private const string TempAvatarFilePrefix = "web-avatar-";
    private static readonly TimeSpan StaleTempFileMaxAge = TimeSpan.FromHours(24);
    private static int _staleSweepTriggered;

    private static readonly HttpClient SharedHttpClient = CreateDefaultHttpClient();

    private readonly HttpClient _httpClient;
    private readonly IAppLogger? _logger;
    private readonly AppStoragePaths _storagePaths;

    public WebPageMetadataGateway(
        AppStoragePaths storagePaths,
        HttpClient? httpClient = null,
        IAppLogger? logger = null)
    {
        _storagePaths = storagePaths;
        _httpClient = httpClient ?? SharedHttpClient;
        _logger = logger;
    }

    public async Task<WebPageMetadataFetchResult> FetchAsync(
        string url,
        CancellationToken cancellationToken = default)
    {
        if (!UrlRules.TryNormalize(url, out var normalizedUrl)
            || !Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var requestUri)
            || !WebPageMetadataRules.IsPublicWebUri(requestUri))
        {
            return new WebPageMetadataFetchResult(
                WebPageMetadataFetchStatus.Failed,
                Message: "올바른 공개 http/https 웹 주소를 입력해 주세요.");
        }

        try
        {
            var (response, finalUri) = await SendWithSafeRedirectsAsync(CreatePageRequest, requestUri, cancellationToken)
                .ConfigureAwait(false);
            if (response is null)
            {
                return new WebPageMetadataFetchResult(
                    WebPageMetadataFetchStatus.Failed,
                    Message: "허용되지 않는 네트워크 주소로 리디렉션되었습니다.");
            }

            using (response)
            {
                var isCreatorPage = WebPageMetadataRules.IsCreatorProfilePage(finalUri);

                if (IsBlockedStatusCode(response.StatusCode))
                {
                    return await HandleBlockedOrFallbackAsync(finalUri, isCreatorPage, cancellationToken).ConfigureAwait(false);
                }

                if (!response.IsSuccessStatusCode)
                {
                    return isCreatorPage
                        ? CreateBlockedCreatorResult()
                        : await TryFaviconResultAsync(finalUri, title: null, cancellationToken).ConfigureAwait(false);
                }

                var html = await ReadBoundedStringAsync(response.Content, MaxHtmlBytes, cancellationToken).ConfigureAwait(false);
                if (WebPageMetadataRules.IsBotChallengeHtml(html))
                {
                    return await HandleBlockedOrFallbackAsync(finalUri, isCreatorPage, cancellationToken).ConfigureAwait(false);
                }

                var parsed = WebPageMetadataRules.TryExtractMetadata(finalUri, html);
                if (!string.IsNullOrWhiteSpace(parsed.ImageUrl) && !parsed.IsGenericFallbackImage)
                {
                    var imagePath = await TryDownloadAsPngTempFileAsync(parsed.ImageUrl, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(imagePath))
                    {
                        var message = string.IsNullOrWhiteSpace(parsed.Title)
                            ? "프로필 사진을 가져왔습니다."
                            : "프로필 사진과 이름을 가져왔습니다.";
                        return new WebPageMetadataFetchResult(
                            WebPageMetadataFetchStatus.Succeeded,
                            parsed.Title,
                            imagePath,
                            message);
                    }
                }

                if (isCreatorPage)
                {
                    return !string.IsNullOrWhiteSpace(parsed.Title)
                        ? new WebPageMetadataFetchResult(
                            WebPageMetadataFetchStatus.TitleOnly,
                            parsed.Title,
                            Message: "이름은 가져왔지만 프로필 사진을 추출하지 못했습니다. 브라우저에서 이미지를 복사한 뒤 '클립보드 붙여넣기'를 이용해 주세요.")
                        : CreateBlockedCreatorResult();
                }

                return await TryFaviconResultAsync(finalUri, parsed.Title, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Log("Web metadata fetch failed.", ex);
            return new WebPageMetadataFetchResult(
                WebPageMetadataFetchStatus.Failed,
                Message: "웹페이지 정보를 가져오지 못했습니다. URL 또는 인터넷 연결을 확인해 주세요.");
        }
    }

    private async Task<WebPageMetadataFetchResult> HandleBlockedOrFallbackAsync(
        Uri finalUri,
        bool isCreatorPage,
        CancellationToken cancellationToken)
    {
        if (isCreatorPage)
        {
            return CreateBlockedCreatorResult();
        }

        return await TryFaviconResultAsync(finalUri, title: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WebPageMetadataFetchResult> TryFaviconResultAsync(
        Uri pageUri,
        string? title,
        CancellationToken cancellationToken)
    {
        var faviconUrl = WebPageMetadataRules.BuildGoogleFaviconUrl(pageUri);
        var faviconPath = await TryDownloadAsPngTempFileAsync(faviconUrl, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(faviconPath))
        {
            return new WebPageMetadataFetchResult(
                WebPageMetadataFetchStatus.Succeeded,
                title,
                faviconPath,
                string.IsNullOrWhiteSpace(title)
                    ? "사이트 아이콘을 가져왔습니다."
                    : "사이트 아이콘과 이름을 가져왔습니다.");
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            return new WebPageMetadataFetchResult(
                WebPageMetadataFetchStatus.TitleOnly,
                title,
                Message: "사이트 이름만 가져왔습니다.");
        }

        return new WebPageMetadataFetchResult(
            WebPageMetadataFetchStatus.Failed,
            Message: "이 페이지에서 이미지와 이름을 가져오지 못했습니다.");
    }

    private async Task<string?> TryDownloadAsPngTempFileAsync(
        string imageUrl,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var imageUri)
            || !WebPageMetadataRules.IsPublicWebUri(imageUri))
        {
            return null;
        }

        try
        {
            var (response, _) = await SendWithSafeRedirectsAsync(CreateImageRequest, imageUri, cancellationToken)
                .ConfigureAwait(false);
            if (response is null)
            {
                return null;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var bytes = await ReadBoundedBytesAsync(response.Content, MaxImageBytes, cancellationToken).ConfigureAwait(false);
                if (bytes is null || bytes.Length == 0)
                {
                    return null;
                }

                return SaveDecodedPngToTempFile(bytes);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private string? SaveDecodedPngToTempFile(byte[] imageBytes)
    {
        try
        {
            using var memory = new MemoryStream(imageBytes);
            var decoder = BitmapDecoder.Create(
                memory,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var frame = decoder.Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
            {
                return null;
            }

            Directory.CreateDirectory(_storagePaths.TempPath);
            SweepStaleTempFilesOnce(_storagePaths.TempPath);
            var tempPath = Path.Combine(_storagePaths.TempPath, $"{TempAvatarFilePrefix}{Guid.NewGuid():N}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var output = File.Create(tempPath);
            encoder.Save(output);
            return tempPath;
        }
        catch
        {
            return null;
        }
    }

    private static void SweepStaleTempFilesOnce(string tempDirectory)
    {
        if (Interlocked.Exchange(ref _staleSweepTriggered, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() => CleanupStaleTempFiles(tempDirectory, StaleTempFileMaxAge, DateTime.UtcNow));
    }

    internal static void CleanupStaleTempFiles(string directory, TimeSpan maxAge, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(directory, $"{TempAvatarFilePrefix}*.png"))
            {
                try
                {
                    if (utcNow - File.GetLastWriteTimeUtc(filePath) >= maxAge)
                    {
                        File.Delete(filePath);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static WebPageMetadataFetchResult CreateBlockedCreatorResult() =>
        new(
            WebPageMetadataFetchStatus.Blocked,
            Message: "이 사이트는 프로필 사진 자동 가져오기가 제한됩니다. 브라우저에서 프로필 사진을 복사한 뒤 '클립보드 붙여넣기'를 눌러 주세요.");

    private static bool IsBlockedStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    private static HttpRequestMessage CreatePageRequest(Uri requestUri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.AcceptLanguage.ParseAdd("ko-KR,ko;q=0.9,en-US;q=0.8,en;q=0.7");
        return request;
    }

    private static int _codePagesRegistered;

    private static HttpRequestMessage CreateImageRequest(Uri imageUri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, imageUri);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        request.Headers.Accept.ParseAdd("image/png,image/jpeg,image/webp,image/*,*/*;q=0.8");
        return request;
    }

    private async Task<(HttpResponseMessage? Response, Uri FinalUri)> SendWithSafeRedirectsAsync(
        Func<Uri, HttpRequestMessage> createRequest,
        Uri initialUri,
        CancellationToken cancellationToken)
    {
        const int maxRedirects = 5;
        var currentUri = initialUri;

        for (var hop = 0; hop <= maxRedirects; hop++)
        {
            if (!WebPageMetadataRules.IsPublicWebUri(currentUri))
            {
                return (null, currentUri);
            }

            using var request = createRequest(currentUri);
            var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!IsRedirectStatusCode(response.StatusCode))
            {
                var finalUri = response.RequestMessage?.RequestUri ?? currentUri;
                if (!WebPageMetadataRules.IsPublicWebUri(finalUri))
                {
                    response.Dispose();
                    return (null, finalUri);
                }

                return (response, finalUri);
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || hop == maxRedirects)
            {
                return (null, currentUri);
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            // 리다이렉트 요청을 보내기 전에 먼저 사설 IP·루프백 여부를 차단해 SSRF를 원천 방어한다.
            if (!WebPageMetadataRules.IsPublicWebUri(nextUri))
            {
                return (null, nextUri);
            }

            currentUri = nextUri;
        }

        return (null, currentUri);
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        // 대형 웹페이지(예: YouTube)도 <head> 메타데이터는 앞쪽에 있으므로 512KB 초과 시 버리지 않고 앞부분만 사용한다.
        var bytes = await ReadBoundedBytesAsync(content, maxBytes, cancellationToken, allowTruncate: true).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return string.Empty;
        }

        return DecodeHtmlBytes(bytes, content.Headers.ContentType?.CharSet);
    }

    internal static string DecodeHtmlBytes(byte[] bytes, string? contentTypeCharset)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        var encoding = TryResolveEncoding(contentTypeCharset)
            ?? TryDetectHtmlMetaEncoding(bytes)
            ?? Encoding.UTF8;

        var text = encoding.GetString(bytes);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static Encoding? TryDetectHtmlMetaEncoding(byte[] bytes)
    {
        var sniffLength = Math.Min(bytes.Length, 4096);
        var headAscii = Encoding.ASCII.GetString(bytes, 0, sniffLength);
        var charsetMatch = System.Text.RegularExpressions.Regex.Match(
            headAscii,
            @"charset\s*=\s*[""']?\s*(?<charset>[a-zA-Z0-9._-]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!charsetMatch.Success)
        {
            return null;
        }

        return TryResolveEncoding(charsetMatch.Groups["charset"].Value);
    }

    private static Encoding? TryResolveEncoding(string? rawCharset)
    {
        if (string.IsNullOrWhiteSpace(rawCharset))
        {
            return null;
        }

        var charset = rawCharset.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(charset))
        {
            return null;
        }

        if (charset.Equals("utf8", StringComparison.OrdinalIgnoreCase)
            || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8;
        }

        EnsureCodePagesRegistered();
        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void EnsureCodePagesRegistered()
    {
        if (Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken,
        bool allowTruncate = false)
    {
        if (!allowTruncate && content.Headers.ContentLength is { } declaredLength && declaredLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var totalRead = 0;

        while (true)
        {
            var remaining = maxBytes - totalRead;
            if (remaining <= 0)
            {
                break;
            }

            var toRead = allowTruncate ? Math.Min(buffer.Length, remaining) : buffer.Length;
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (!allowTruncate && totalRead > maxBytes)
            {
                return null;
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
    }
}
