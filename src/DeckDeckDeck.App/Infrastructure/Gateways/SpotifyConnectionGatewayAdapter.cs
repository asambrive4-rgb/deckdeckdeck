// 역할: 스포티파이(Spotify) 계정 연동을 위한 웹 인증 요청과 로그인 토큰 관리를 담당합니다.
using DeckDeckDeck.App.UseCases.Ports;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class SpotifyConnectionGatewayAdapter : ISpotifyConnectionGateway
{
    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const string Scopes = "user-read-playback-state user-modify-playback-state";

    internal static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly HttpClient _httpClient;
    private readonly ISpotifyAuthorizationCallbackListener _callbackListener;
    private readonly IUrlLaunchGateway _urlLaunchService;

    public SpotifyConnectionGatewayAdapter(
        IUrlLaunchGateway urlLaunchService,
        HttpClient? httpClient = null)
        : this(urlLaunchService, httpClient, callbackListener: null)
    {
    }

    internal SpotifyConnectionGatewayAdapter(
        IUrlLaunchGateway urlLaunchService,
        HttpClient? httpClient,
        ISpotifyAuthorizationCallbackListener? callbackListener)
    {
        _urlLaunchService = urlLaunchService;
        _httpClient = httpClient ?? SharedHttpClient;
        _callbackListener = callbackListener ?? new SpotifyAuthorizationCallbackListener();
    }

    public string DashboardUrl => "https://developer.spotify.com/dashboard";

    public string RedirectUri => "http://127.0.0.1:53682/spotify-callback/";

    public async Task<SpotifyConnectionGatewayResult> ConnectAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new SpotifyConnectionGatewayResult(false, "Spotify Client ID를 입력해 주세요.");
        }

        try
        {
            var trimmedClientId = clientId.Trim();
            var redirectUri = new Uri(RedirectUri);
            var state = CreateRandomBase64UrlString(32);
            var codeVerifier = CreateRandomBase64UrlString(64);
            var codeChallenge = CreateCodeChallenge(codeVerifier);
            var authorizeUrl = BuildAuthorizeUrl(trimmedClientId, redirectUri, state, codeChallenge);
            using var callbackCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var callbackTask = _callbackListener.WaitForCallbackAsync(redirectUri, state, callbackCancellation.Token);

            if (!await TryLaunchAuthorizeUrlAsync(authorizeUrl, callbackCancellation, callbackTask))
            {
                return new SpotifyConnectionGatewayResult(false, "Spotify 로그인 페이지를 열지 못했습니다.");
            }

            var callback = await callbackTask;
            if (!callback.Succeeded || string.IsNullOrWhiteSpace(callback.Code))
            {
                return new SpotifyConnectionGatewayResult(false, callback.ErrorMessage ?? "Spotify 인증에 실패했습니다.");
            }

            var token = await ExchangeCodeAsync(trimmedClientId, redirectUri, callback.Code, codeVerifier, cancellationToken);
            if (token is null)
            {
                return new SpotifyConnectionGatewayResult(false, "Spotify 토큰을 받지 못했습니다.");
            }

            return new SpotifyConnectionGatewayResult(
                true,
                AccessToken: token.AccessToken,
                RefreshToken: token.RefreshToken,
                ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn),
                DisplayName: "Spotify 계정");
        }
        catch (HttpRequestException)
        {
            return new SpotifyConnectionGatewayResult(false, "Spotify 서버에 연결하지 못했습니다. 네트워크를 확인해 주세요.");
        }
        catch (JsonException)
        {
            return new SpotifyConnectionGatewayResult(false, "Spotify 응답을 읽지 못했습니다.");
        }
        catch (TaskCanceledException)
        {
            return new SpotifyConnectionGatewayResult(false, "Spotify 연결 시간이 초과되었습니다.");
        }
    }

    private async Task<bool> TryLaunchAuthorizeUrlAsync(
        string authorizeUrl,
        CancellationTokenSource callbackCancellation,
        Task<SpotifyAuthorizationCallbackResult> callbackTask)
    {
        try
        {
            if (_urlLaunchService.TryLaunch(authorizeUrl))
            {
                return true;
            }
        }
        catch (Exception) when (!callbackTask.IsCompleted)
        {
        }
        catch (Exception)
        {
        }

        await CancelCallbackAsync(callbackCancellation, callbackTask);
        return false;
    }

    private static async Task CancelCallbackAsync(
        CancellationTokenSource callbackCancellation,
        Task<SpotifyAuthorizationCallbackResult> callbackTask)
    {
        await callbackCancellation.CancelAsync();
        try
        {
            await callbackTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string BuildAuthorizeUrl(
        string clientId,
        Uri redirectUri,
        string state,
        string codeChallenge)
    {
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["scope"] = Scopes,
            ["redirect_uri"] = redirectUri.ToString(),
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = codeChallenge,
            ["state"] = state
        };

        return $"{AuthorizeEndpoint}?{BuildQuery(query)}";
    }

    private async Task<SpotifyTokenResponse?> ExchangeCodeAsync(
        string clientId,
        Uri redirectUri,
        string code,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri.ToString(),
            ["client_id"] = clientId,
            ["code_verifier"] = codeVerifier
        });
        using var response = await _httpClient.PostAsync(TokenEndpoint, content, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        return SpotifyTokenResponse.FromJson(document.RootElement);
    }

    private static string CreateCodeChallenge(string codeVerifier)
    {
        var bytes = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));

        return Base64UrlEncode(bytes);
    }

    private static string CreateRandomBase64UrlString(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);

        return Base64UrlEncode(bytes);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string BuildQuery(IReadOnlyDictionary<string, string> values)
    {
        return string.Join(
            "&",
            values.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
    }

    private sealed record SpotifyTokenResponse(string AccessToken, string RefreshToken, int ExpiresIn)
    {
        public static SpotifyTokenResponse? FromJson(JsonElement element)
        {
            if (!element.TryGetProperty("access_token", out var accessTokenElement)
                || !element.TryGetProperty("refresh_token", out var refreshTokenElement))
            {
                return null;
            }

            var accessToken = accessTokenElement.GetString();
            var refreshToken = refreshTokenElement.GetString();
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken))
            {
                return null;
            }

            var expiresIn = element.TryGetProperty("expires_in", out var expiresInElement)
                && expiresInElement.TryGetInt32(out var parsedExpiresIn)
                    ? parsedExpiresIn
                    : 3600;

            return new SpotifyTokenResponse(accessToken, refreshToken, expiresIn);
        }
    }
}

