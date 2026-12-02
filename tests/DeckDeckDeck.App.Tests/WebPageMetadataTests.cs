// 역할: 웹페이지 메타데이터 규칙(제목/이미지 추출, 봇 차단 감지, SSRF 방지), 게이트웨이 다운로드 및 편집 화면 자동 채우기를 검증하는 테스트 모음입니다.
using System.Net;
using System.Net.Http;
using System.Text;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;

public sealed class WebPageMetadataTests
{
    // 1x1 transparent PNG
    internal static readonly byte[] MinimalValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public void RulesExtractYouTubeChannelAvatarAndStripTitleSuffix()
    {
        var uri = new Uri("https://www.youtube.com/@ExampleCreator");
        var html = """
            <html>
              <head>
                <meta property="og:title" content="Example Creator - YouTube" />
                <meta property="og:image" content="https://yt3.googleusercontent.com/avatar123=s900" />
              </head>
            </html>
            """;

        var parsed = WebPageMetadataRules.TryExtractMetadata(uri, html);

        Assert.Equal("Example Creator", parsed.Title);
        Assert.Equal("https://yt3.googleusercontent.com/avatar123=s900", parsed.ImageUrl);
        Assert.False(parsed.IsGenericFallbackImage);
        Assert.True(WebPageMetadataRules.IsCreatorProfilePage(uri));
    }

    [Fact]
    public void RulesRejectLocalhostAndPrivateIpAddresses()
    {
        Assert.False(WebPageMetadataRules.IsPublicWebUri(new Uri("http://localhost:8080/test")));
        Assert.False(WebPageMetadataRules.IsPublicWebUri(new Uri("http://127.0.0.1/admin")));
        Assert.False(WebPageMetadataRules.IsPublicWebUri(new Uri("http://192.168.1.10/router")));
        Assert.False(WebPageMetadataRules.IsPublicWebUri(new Uri("http://10.0.0.5/internal")));
        Assert.False(WebPageMetadataRules.IsPublicWebUri(new Uri("file:///C:/Windows/win.ini")));
        Assert.True(WebPageMetadataRules.IsPublicWebUri(new Uri("https://www.patreon.com/somecreator")));
    }

    [Fact]
    public void RulesDetectPatreonCreatorPagesAndCloudflareChallenge()
    {
        Assert.True(WebPageMetadataRules.IsCreatorProfilePage(new Uri("https://www.patreon.com/somecreator")));
        Assert.False(WebPageMetadataRules.IsCreatorProfilePage(new Uri("https://www.patreon.com/home")));
        Assert.True(WebPageMetadataRules.IsBotChallengeHtml("<title>Just a moment...</title><script>window._cf_chl_opt={};</script>"));
    }

    [Fact]
    public async Task GatewayDownloadsCreatorProfileAvatarAsTempPng()
    {
        var services = CreateServices();
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://www.youtube.com/@Creator")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        <html><head>
                          <meta property="og:title" content="테스트 크리에이터 - YouTube" />
                          <meta property="og:image" content="https://yt3.googleusercontent.com/avatar.png" />
                        </head></html>
                        """,
                        Encoding.UTF8,
                        "text/html")
                };
            }

            if (request.RequestUri.AbsoluteUri == "https://yt3.googleusercontent.com/avatar.png")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(MinimalValidPngBytes)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        var gateway = new WebPageMetadataGateway(services.Storage, httpClient);

        var result = await gateway.FetchAsync("https://www.youtube.com/@Creator");

        Assert.Equal(WebPageMetadataFetchStatus.Succeeded, result.Status);
        Assert.Equal("테스트 크리에이터", result.Title);
        Assert.False(string.IsNullOrWhiteSpace(result.TempImagePath));
        Assert.True(File.Exists(result.TempImagePath));
        File.Delete(result.TempImagePath!);
    }

    [Fact]
    public async Task GatewayReturnsBlockedGuidanceWithoutFaviconFallbackForBlockedCreatorPage()
    {
        var services = CreateServices();
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler(request =>
        {
            requestedUrls.Add(request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<title>Just a moment...</title>", Encoding.UTF8, "text/html")
            };
        });

        using var httpClient = new HttpClient(handler);
        var gateway = new WebPageMetadataGateway(services.Storage, httpClient);

        var result = await gateway.FetchAsync("https://www.patreon.com/somecreator");

        Assert.Equal(WebPageMetadataFetchStatus.Blocked, result.Status);
        Assert.Null(result.TempImagePath);
        Assert.Contains("클립보드 붙여넣기", result.Message);
        Assert.Single(requestedUrls);
    }

    [Fact]
    public async Task SnippetEditViewModelAppliesFetchedAvatarAndAutoTitleAndSupportsClipboardPaste()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "웹", null);
        var fetchedTemp = Path.Combine(services.Storage.TempPath, $"fetched-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(fetchedTemp, MinimalValidPngBytes);
        var pastedTemp = Path.Combine(services.Storage.TempPath, $"pasted-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(pastedTemp, MinimalValidPngBytes);

        var saveUseCase = new SaveSnippetUseCase(services.SnippetRepository, services.SettingsRepository, null, services.ImageFileRepository);
        var transferUseCase = new TransferSnippetUseCase(services.SnippetRepository, services.SettingsRepository, saveUseCase, services.ImageFileRepository);
        var viewModel = new SnippetEditViewModel(
            category,
            SlotKey.Numpad1,
            snippet: null,
            new LoadSnippetEditorStateUseCase(services.SnippetRepository, services.SettingsRepository, services.CategoryRepository)
                .Execute(new LoadSnippetEditorStateRequest(category.Id, SlotKey.Numpad1, null)),
            saveUseCase,
            new DeleteSnippetUseCase(services.SnippetRepository, services.ImageFileRepository),
            transferUseCase,
            new RecordingDialogAdapter(),
            () => { },
            _ => { },
            () => { },
            _ => { },
            services.ImageFileRepository,
            services.FileLogger,
            services.SnippetImageResolver,
            services.StoredImagePathResolver,
            webPageMetadataGateway: new StubWebPageMetadataGateway(
                new WebPageMetadataFetchResult(
                    WebPageMetadataFetchStatus.Succeeded,
                    "크리에이터 채널",
                    fetchedTemp,
                    "프로필 사진과 이름을 가져왔습니다.")),
            clipboardImageReader: new StubClipboardImageReader(pastedTemp));

        viewModel.IsOpenLaunchAction = true;
        viewModel.IsLaunchUrlMode = true;
        viewModel.LaunchUrl = "https://youtube.com/@creator";

        await viewModel.FetchWebPageMetadataAsync(isManual: true);

        Assert.Equal("크리에이터 채널", viewModel.SnippetTitle);
        Assert.True(viewModel.HasImage);
        Assert.False(File.Exists(fetchedTemp));

        // 직접 입력한 제목은 덮어쓰지 않고 유지되는지 확인
        viewModel.SnippetTitle = "내 직접 이름";
        var fetchedTemp2 = Path.Combine(services.Storage.TempPath, $"fetched2-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(fetchedTemp2, MinimalValidPngBytes);
        await viewModel.FetchWebPageMetadataAsync(isManual: true);
        Assert.Equal("내 직접 이름", viewModel.SnippetTitle);

        // 클립보드 이미지 붙여넣기 커맨드 확인
        viewModel.PasteImageFromClipboardCommand.Execute(null);
        Assert.True(viewModel.HasImage);
        Assert.Equal("클립보드 이미지를 적용했습니다.", viewModel.WebMetadataStatusMessage);
        Assert.False(File.Exists(pastedTemp));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubWebPageMetadataGateway(WebPageMetadataFetchResult result) : IWebPageMetadataGateway
    {
        public Task<WebPageMetadataFetchResult> FetchAsync(string url, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class StubClipboardImageReader(string? tempPath) : IClipboardImageReader
    {
        public string? TryReadImageToTempFile() => tempPath;
    }
}
